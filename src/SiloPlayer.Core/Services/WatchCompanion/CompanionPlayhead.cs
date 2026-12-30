namespace SiloPlayer.Core.Services.WatchCompanion;

/// <summary>
/// What a text shown for one place in the file knows of the playhead since (official <c>followPlayhead</c>). Once the playhead goes back before that place,
/// the text would tell of things to come.
/// </summary>
/// <param name="Seek">The last seek of the player's that was checked.</param>
/// <param name="Seen">The furthest the playhead has been, up to the text's place. A replay starts it again where it lands.</param>
/// <param name="ReplayTo">Where the companion's own replay is headed, until it arrives.</param>
internal readonly record struct CompanionPlayhead(PlayerSeek? Seek, double Seen, double? ReplayTo)
{
    /// <summary>The video may settle this far from where a seek was headed, so a smaller move back is not one.</summary>
    private const double SettleSeconds = 2;

    /// <summary>The playhead of a text that is now shown for the place <paramref name="at"/>.</summary>
    public static CompanionPlayhead At(double at, PlayerSeek? seek) => new(seek, at, null);

    /// <summary>
    /// Whether the playhead went back before <paramref name="upTo"/>, the place a text is shown for. The viewer's own seek there counts whatever its size. In a
    /// Watch Party a move back that no seek of this player explains is someone else's; elsewhere it is a stream that starts again, which shows its beginning
    /// for a moment. A replay the companion started keeps the text.
    /// </summary>
    public (CompanionPlayhead Playhead, bool Behind) Follow(double upTo, double now, PlayerSeek? seek, bool inRoom)
    {
        var replayTo = ReplayTo;
        if (seek != null && !ReferenceEquals(seek, Seek))
        {
            if (!seek.Replay && seek.To < upTo) return (At(seek.To, seek), true);
            replayTo = seek.Replay ? seek.To : null;
        }
        if (!inRoom) return (this with { Seek = seek, ReplayTo = replayTo }, false);
        var at = Math.Min(now, upTo);
        var furthest = Math.Min(Seen, upTo);
        var arrived = replayTo is { } target && Math.Abs(now - target) <= SettleSeconds;
        if (!arrived && furthest - at > SettleSeconds) return (At(at, seek), true);
        return (new(seek, arrived ? at : Math.Max(furthest, at), arrived ? null : replayTo), false);
    }
}
