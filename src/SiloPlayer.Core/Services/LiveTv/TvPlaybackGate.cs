using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.LiveTv;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// Whether live channels can be played here: the capability document, read once for each profile and
/// again after five minutes, or when something said that it changed. A server without the route, one
/// with TV turned off, and a profile that may not use it all come to the same: null, and nothing else
/// is asked.
/// </summary>
public sealed class TvPlaybackGate(SiloApiClient client, TvPlaybackApi api, TimeProvider? time = null)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private ApiIdentityContext _owner;
    private TvPlayCapabilities? _known;
    private long? _readAt;
    private Task<TvPlayCapabilities?>? _reading;
    private long _generation;

    /// <summary>What the current profile's document said, when it has been read and says that live channels play here.</summary>
    public TvPlayCapabilities? Current
    {
        get
        {
            var owner = client.CaptureIdentityContext();
            lock (_gate) return owner == _owner && _known is { PlaysLive: true } known ? known : null;
        }
    }

    /// <summary>The document was read and may say something else than before. Raised on whatever thread read it.</summary>
    public event Action? Changed;

    /// <summary>The document when live channels play here, else null. Never throws for a server that does not answer. Callers share one read.</summary>
    public async Task<TvPlayCapabilities?> ReadAsync(CancellationToken ct = default)
        => await ReadDocumentAsync(ct).ConfigureAwait(false) is { PlaysLive: true } live ? live : null;

    /// <summary>
    /// The profile's document whatever it allows, for what Settings offers a profile with Live TV; null for a server without one.
    /// The same read, kept as long.
    /// </summary>
    public async Task<TvPlayCapabilities?> ReadDocumentAsync(CancellationToken ct = default)
    {
        Task<TvPlayCapabilities?> reading;
        var owner = client.CaptureIdentityContext();
        if (owner.ProfileId == null) return null;
        lock (_gate)
        {
            if (owner != _owner)
            {
                _owner = owner;
                _known = null;
                _readAt = null;
                _reading = null;
                _generation++;
            }
            if (_readAt is { } at && _time.GetElapsedTime(at) < Fresh) return _known;
            reading = _reading ??= FetchAsync(owner, _generation);
        }
        return await reading.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The document may have changed: the next read asks the server again. What is known stands until then.</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _readAt = null;
            _reading = null;
            _generation++;
        }
    }

    private async Task<TvPlayCapabilities?> FetchAsync(ApiIdentityContext owner, long generation)
    {
        // Not under the caller's lock.
        await Task.Yield();
        TvPlayCapabilities? answer = null;
        var answered = true;
        try { answer = await api.CapabilitiesAsync(owner).ConfigureAwait(false); }
        catch (Exception error)
        {
            // "This server does not have it" is an answer, kept as long as any other. One that did not get
            // through is asked again by whoever asks next.
            answered = error is ApiException { StatusCode: 404 or 405 or 501 };
        }
        bool changed;
        lock (_gate)
        {
            if (owner != _owner || generation != _generation) return answer;
            _reading = null;
            if (!answered) return _known;
            changed = answer?.Revision != _known?.Revision || (answer?.PlaysLive == true) != (_known?.PlaysLive == true);
            _known = answer;
            _readAt = _time.GetTimestamp();
        }
        if (changed) Changed?.Invoke();
        return answer;
    }
}
