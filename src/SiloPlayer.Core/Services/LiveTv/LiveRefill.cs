using SiloPlayer.Core.Models.LiveTv;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>A piece of a stall to count: how much longer the picture stood still, and whether it is a new one.</summary>
public readonly record struct LiveStallPiece(long Ms, bool IsNew);

/// <summary>
/// What a live channel's player does when it runs out of video. It goes on with the first bit that
/// arrives after a single hiccup. The second time it stops within a few minutes, the picture is
/// held still until a few seconds are loaded, and plays that much further behind live from then on.
/// </summary>
public sealed class LiveRefill
{
    /// <summary>Loaded ahead when a held picture goes on.</summary>
    public const double RefillSeconds = 5;
    /// <summary>Held no longer than this.</summary>
    public const long RefillLimitMs = 5_000;
    // A picture that stopped this recently is held when it stops again.
    private const long AgainWithinMs = 5 * 60_000;
    // With no rewind the channel holds its newest 24 seconds: past this, a hold would drop the picture out of them.
    private const double NoRewindFurthestSeconds = 14;
    // A picture that stops for less than this has not stalled to anyone's eye.
    private const long StallCountsMs = 250;

    private long? _sinceMs;
    private long _toldMs;
    private long? _lastMs;
    private bool _holding;

    /// <summary>A session's stalls in all, with one more piece: at most what the server takes, or it would refuse the heartbeat.</summary>
    public static TvPlayStalls Add(TvPlayStalls total, LiveStallPiece piece)
        => new(Math.Min(total.Count + (piece.IsNew ? 1 : 0), 100_000), Math.Min(total.Ms + piece.Ms, 86_400_000));

    public bool Active => _sinceMs != null;

    /// <summary>The picture ran out of video. <paramref name="behindEnd"/> is how far it is from the playlist's end.</summary>
    public void Stopped(long nowMs, double windowSeconds, double behindEnd)
    {
        if (_sinceMs != null) return;
        _sinceMs = nowMs;
        _toldMs = 0;
        var again = _lastMs is { } last && nowMs - last <= AgainWithinMs;
        _holding = again && (windowSeconds > 0 || behindEnd <= NoRewindFurthestSeconds);
    }

    /// <summary>Whether the picture is to stand still although some of it may have arrived.</summary>
    public bool Holds(long nowMs, double loadedAhead)
    {
        if (_sinceMs is not { } since || !_holding) return false;
        if (loadedAhead >= RefillSeconds || nowMs - since >= RefillLimitMs) _holding = false;
        return _holding;
    }

    /// <summary>What the picture has stood still since this was last asked. A stall is counted while it lasts: the viewer may leave during it.</summary>
    public LiveStallPiece? Stalled(long nowMs)
    {
        if (_sinceMs is not { } since) return null;
        var stood = nowMs - since;
        if (stood < StallCountsMs || stood == _toldMs) return null;
        var piece = new LiveStallPiece(stood - _toldMs, _toldMs == 0);
        _toldMs = stood;
        _lastMs = since;
        return piece;
    }

    /// <summary>The picture moves again, or the viewer did something else.</summary>
    public void Ended()
    {
        _sinceMs = null;
        _holding = false;
    }
}
