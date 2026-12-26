using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services.HomeOnNow;

/// <summary>
/// The one shared answer to "what Live TV may this profile see on Home": one capability read per profile and access
/// grant, kept five minutes and shared by concurrent callers. A server without Live TV is an answer too, so it is not
/// asked again for the same five minutes.
/// </summary>
public sealed class HomeOnNowStore(HomeOnNowApi api, TimeProvider? clock = null)
{
    public static readonly TimeSpan CapabilitiesStaleAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private (ApiIdentityContext Identity, long Access) _owner;
    private Task<HomeOnNowCapabilities?>? _read;
    private DateTimeOffset _readAt;
    private long _rowsRevision;

    public HomeOnNowApi Api => api;
    public TimeProvider Clock { get; } = clock ?? TimeProvider.System;

    /// <summary>Grows with every write of the rows from this PC, so a Home that is kept reads them again.</summary>
    public long RowsRevision => Interlocked.Read(ref _rowsRevision);
    public void NoteRowsWritten() => Interlocked.Increment(ref _rowsRevision);

    public Task<HomeOnNowCapabilities?> GetCapabilitiesAsync(ApiRequestContext context, CancellationToken ct = default)
    {
        var owner = (api.Client.CaptureIdentityContext(), context.AccessGeneration);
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
        return await api.GetCapabilitiesAsync(context, timeout.Token).ConfigureAwait(false);
    }

    /// <summary>The next caller asks the server again.</summary>
    public void Invalidate()
    {
        lock (_gate) _read = null;
    }
}
