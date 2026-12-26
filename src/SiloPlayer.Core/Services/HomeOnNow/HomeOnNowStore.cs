using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Core.Services.HomeOnNow;

/// <summary>
/// The one shared answer to "what Live TV may this profile see on Home": one capability read per profile and access
/// grant, kept five minutes and shared by concurrent callers. A server without Live TV is an answer too, so it is not
/// asked again for the same five minutes.
/// </summary>
public sealed class HomeOnNowStore : IDisposable
{
    private readonly LiveTvCapabilityStore? _ownedCapabilities;
    internal TvReadCoordinator Tv { get; }

    public HomeOnNowStore(HomeOnNowApi api, TimeProvider? clock = null, TvReadCoordinator? tv = null)
    {
        Api = api;
        Clock = clock ?? TimeProvider.System;
        if (tv == null)
        {
            var live = new TvApi(api.Client);
            _ownedCapabilities = new LiveTvCapabilityStore(live, api.Client, time: clock);
            tv = new TvReadCoordinator(live, api.Client, _ownedCapabilities, new TvServerClock(clock), time: clock);
        }
        Tv = tv;
        Tv.ListsWritten += NoteListsWritten;
    }

    public void Dispose()
    {
        Tv.ListsWritten -= NoteListsWritten;
        if (_ownedCapabilities == null) return;
        Tv.Dispose();
        _ownedCapabilities.Dispose();
    }

    public static readonly TimeSpan CapabilitiesStaleAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private (ApiIdentityContext Identity, long Access) _owner;
    private Task<HomeOnNowCapabilities?>? _read;
    private DateTimeOffset _readAt;
    private long _rowsRevision;

    public HomeOnNowApi Api { get; }
    public TimeProvider Clock { get; }

    /// <summary>Writes and TV frames missed by a cached Home are caught on activation.</summary>
    public long RowsRevision => Interlocked.Read(ref _rowsRevision) + Tv.FrameRevision;
    public event Action? RowsWritten;

    private void NoteListsWritten(ApiIdentityContext owner)
    {
        if (Api.Client.IsCurrentIdentityContext(owner)) NoteRowsWritten();
    }

    public void NoteRowsWritten(ApiRequestContext? context = null)
    {
        var current = Api.Client.CaptureContext();
        if (context is { } saved && (saved.AuthenticationGeneration != current.AuthenticationGeneration
            || saved.ProfileId != current.ProfileId || saved.BaseUrl != current.BaseUrl)) return;
        Invalidate();
        Interlocked.Increment(ref _rowsRevision);
        RowsWritten?.Invoke();
    }

    public Task<HomeOnNowCapabilities?> GetCapabilitiesAsync(ApiRequestContext context, CancellationToken ct = default)
    {
        var owner = (Api.Client.CaptureIdentityContext(), context.AccessGeneration);
        Task<HomeOnNowCapabilities?> read;
        lock (_gate)
        {
            var stale = _read == null || !_owner.Equals(owner) || _read.IsFaulted || _read.IsCanceled
                || (_read.IsCompleted && Clock.GetUtcNow() - _readAt >= CapabilitiesStaleAfter);
            if (stale)
            {
                _owner = owner;
                _readAt = Clock.GetUtcNow();
                _read = ReadAsync(context);
            }
            read = _read!;
        }
        return read.WaitAsync(ct);
    }

    private async Task<HomeOnNowCapabilities?> ReadAsync(ApiRequestContext context)
    {
        using var timeout = new CancellationTokenSource(ReadTimeout);
        return await Api.GetCapabilitiesAsync(context, timeout.Token).ConfigureAwait(false);
    }

    /// <summary>The next caller asks the server again.</summary>
    public void Invalidate()
    {
        lock (_gate) _read = null;
    }
}
