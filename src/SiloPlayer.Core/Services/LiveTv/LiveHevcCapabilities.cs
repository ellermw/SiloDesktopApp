using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// Asks for a channel's own HEVC and HDR, and for H.264 where that came to nothing (the WebUI's
/// <c>liveHevc.ts</c>). What a channel did is remembered for as long as the app runs. Safe to use from
/// any thread.
/// </summary>
/// <param name="serverTakes">The server's <c>live_hevc</c>: without it nothing is said, and H.264 plays.</param>
/// <param name="limitKbps">The most the viewer lets a stream take; null for no limit.</param>
public sealed class LiveHevcCapabilities(Func<Task<bool>> serverTakes, Func<Task<int?>> limitKbps, TimeProvider? time = null,
    TvPlaybackGate? gate = null) : ILiveCapabilityProvider
{
    // libmpv decodes Main and Main 10, and brings HDR down by itself on a screen without it.
    private const int MaxWidth = 3840, MaxHeight = 2160;
    /// <summary>What is not known by then is not waited for: a 4K channel must not run over a limit nobody has read yet.</summary>
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(2);
    /// <summary>For a refusal of HEVC that names no time.</summary>
    private const long LeftOutMs = 10 * 60_000;
    private static readonly IReadOnlyDictionary<string, object?> Nothing = new Dictionary<string, object?>();

    /// <summary>Why a channel is not asked for as HEVC at the moment.</summary>
    /// <param name="UntilMs">From then on it is again.</param>
    /// <param name="Rests">The server lets the HEVC rest and will give it again; else it failed here, or was not asked for.</param>
    private sealed record Mark(long UntilMs, bool Rests);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, Mark> _marks = [];

    /// <summary>The app's own: the capability of the profile, and the bitrate it allows on this connection.</summary>
    public static LiveHevcCapabilities For(SiloApiClient client, TvPlaybackGate gate, Func<bool> isMetered)
        => new(async () => (await gate.ReadAsync().ConfigureAwait(false))?.LiveHevc == true,
            new LiveBitrateLimit(client, isMetered).ReadAsync, gate: gate);

    public bool SupportsDirect => gate?.Current?.LiveDirect == true;
    public bool HoldsReads => gate?.Current?.LiveQuickStart == true;
    public void Invalidate() => gate?.Invalidate();

    private long NowMs => _time.GetUtcNow().ToUnixTimeMilliseconds();

    public void Prepare() => _ = PrepareAsync();

    private async Task PrepareAsync()
    {
        try { await AskAsync().ConfigureAwait(false); }
        catch (Exception) { /* The start asks again, and says what follows. */ }
    }

    public async Task<IReadOnlyDictionary<string, object?>> ForStartAsync(string channelId, bool allowDirect = true)
    {
        Mark? exclusion;
        lock (_gate)
            exclusion = _marks.TryGetValue(channelId, out var mark) && NowMs < mark.UntilMs ? mark : null;
        if (exclusion != null && (!allowDirect || gate == null)) return Nothing;
        try { return await AskAsync(exclusion, allowDirect).WaitAsync(AnswerWithin, _time).ConfigureAwait(false); }
        catch (Exception)
        {
            // Left out this once: should H.264 be refused, the viewer may try again.
            lock (_gate)
                if (!_marks.TryGetValue(channelId, out var current) || current.UntilMs <= NowMs)
                    _marks[channelId] = new(0, false);
            return Nothing;
        }
    }

    private async Task<IReadOnlyDictionary<string, object?>> AskAsync(Mark? exclusion = null, bool allowDirect = true)
    {
        var hevc = await serverTakes().ConfigureAwait(false) && exclusion == null;
        var direct = allowDirect && SupportsDirect;
        if (!hevc && !direct) return Nothing;
        var limit = await limitKbps().ConfigureAwait(false);
        if (!hevc && limit is > 0) return Nothing;
        var says = new Dictionary<string, object?>();
        if (hevc)
        {
            says["video_codecs"] = new[] { "hevc" };
            says["dynamic_ranges"] = new[] { "hdr10", "hlg" };
        }
        says["max_width"] = MaxWidth;
        says["max_height"] = MaxHeight;
        if (limit is > 0) says["max_bitrate"] = limit.Value * 1000L;
        else if (direct)
        {
            // Only a local decoder failure rules out direct HEVC, not a server-side rest.
            var failedHere = exclusion?.UntilMs == long.MaxValue;
            var formats = new Dictionary<string, object?>
            {
                ["video_codecs"] = failedHere ? new[] { "h264", "mpeg2video" } : new[] { "h264", "hevc", "mpeg2video" },
                ["audio_codecs"] = new[] { "aac", "aac_latm", "ac3", "eac3", "mp2" },
            };
            if (!failedHere) formats["dynamic_ranges"] = new[] { "hdr10", "hlg" };
            formats["interlaced"] = true;
            says["direct"] = formats;
        }
        return says;
    }

    public void HevcFailed(string channelId)
    {
        lock (_gate) _marks[channelId] = new(long.MaxValue, false);
    }

    /// <summary>
    /// What follows a start that came to nothing, for a channel that can come in two forms. The server
    /// rests each by itself after a failure, and may give H.264 while the HEVC rests, or not convert at all.
    /// <list type="bullet">
    /// <item>HEVC that is refused, but not for a limit or a right of the viewer's: the other form is asked
    /// for at once. H.264 never leads to that, so there is one such try to each refusal of HEVC.</item>
    /// <item>H.264 that the server won't give while the HEVC rests: the HEVC is the only way, and it is
    /// asked for again when its rest is over.</item>
    /// <item>H.264 that the server won't give after the HEVC failed here: the viewer may try the HEVC
    /// again, which may have played for hours before. Not when only a place to convert is missing: that
    /// may come free.</item>
    /// </list>
    /// </summary>
    public LiveRefusal AfterRefusal(string channelId, LiveRefusal refusal, bool hevc)
    {
        lock (_gate)
        {
            var now = NowMs;
            if (hevc)
            {
                var rests = refusal.Kind == LiveRefusalKind.Unavailable;
                if (!rests && refusal.Kind != LiveRefusalKind.Error) return refusal;
                _marks[channelId] = new((rests ? refusal.RetryAtMs : null) ?? now + LeftOutMs, rests);
                return LiveRefusal.AskOther;
            }
            if (!_marks.TryGetValue(channelId, out var mark)) return refusal;
            bool At(params ReadOnlySpan<LiveStreamLimit> limits) => refusal.Kind == LiveRefusalKind.StreamLimit && limits.Contains(refusal.Limit);
            var isDenied = refusal.Kind == LiveRefusalKind.Unsupported || At(LiveStreamLimit.ConversionOff);
            // A rest that is over gives nothing to wait for: the HEVC would have been asked for by now.
            if (mark.Rests && now < mark.UntilMs)
            {
                if (isDenied || At(LiveStreamLimit.ConversionLimit, LiveStreamLimit.ConversionTooSlow))
                {
                    // The viewer's own try, which may come sooner, asks for the HEVC as well.
                    _marks[channelId] = mark with { UntilMs = 0 };
                    return new(LiveRefusalKind.Unavailable, RetryAtMs: mark.UntilMs, Again: true);
                }
                // Neither can be had: whichever comes back first.
                return refusal is { Kind: LiveRefusalKind.Unavailable, RetryAtMs: { } retryAt }
                    ? refusal with { RetryAtMs = Math.Min(retryAt, mark.UntilMs) } : refusal;
            }
            if (!isDenied) return refusal;
            _marks.Remove(channelId);
            return refusal with { Again = true };
        }
    }
}

/// <summary>
/// The profile's own bitrate limit on this connection, as library playback reads it. Kept for the few
/// seconds between a channel's tune, which has it read ahead, and its start.
/// </summary>
public sealed class LiveBitrateLimit(SiloApiClient client, Func<bool> isMetered, TimeProvider? time = null)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(15);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private ApiIdentityContext _owner;
    private bool _metered;
    private Task<int?>? _reading;
    private long _askedAt;

    /// <summary>In kilobits a second; null for no limit. Callers share one read. One that failed is made again.</summary>
    public Task<int?> ReadAsync() => Task.Run(() =>
    {
        // Ask Windows off the UI thread, even on a cache hit: the connection may have changed.
        var metered = isMetered();
        var owner = client.CaptureIdentityContext();
        lock (_gate)
        {
            if (_reading is { IsFaulted: false, IsCanceled: false } known && owner == _owner && metered == _metered
                && _time.GetElapsedTime(_askedAt) < Fresh) return known;
            (_owner, _metered, _askedAt) = (owner, metered, _time.GetTimestamp());
            return _reading = ReadLimitAsync(metered);
        }
    });

    private async Task<int?> ReadLimitAsync(bool metered)
        => (await PlaybackQualityPreferences.ReadAsync(client, null, CancellationToken.None, metered: metered, forPlaybackStart: true).ConfigureAwait(false)).BandwidthCapKbps;
}
