namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// The end of a live playlist as it stands now, between one reading of it and the next. A playlist
/// grows by a segment at a time while the picture and the channel move on every instant: measured
/// against the end as last read, the distance behind live would saw by a segment's length.
/// </summary>
public sealed class LiveEdge
{
    // How long a reading counts toward where the end is now.
    private const long MemoryMs = 90_000;

    // What each reading said the end was, less the clock's seconds then.
    private readonly List<(double Seconds, long AtMs)> _offsets = [];
    private LiveWindow? _last;

    /// <summary>The playlist was read. One with the same end as the last says nothing new.</summary>
    public void Note(LiveWindow list, long nowMs)
    {
        if (_last is { } last && last.End == list.End)
        {
            _last = list;
            return;
        }
        // A timeline that starts over keeps nothing of the old one, and neither does a device clock that was set back.
        if ((_last != null && list.End < _last.End) || (_offsets.Count > 0 && nowMs < _offsets[^1].AtMs)) _offsets.Clear();
        _last = list;
        _offsets.Add((list.End - nowMs / 1000d, nowMs));
        _offsets.RemoveAll(offset => offset.AtMs != nowMs && nowMs - offset.AtMs > MemoryMs);
    }

    public void Reset()
    {
        _offsets.Clear();
        _last = null;
    }

    /// <summary>
    /// The end now; null before a first reading. The reading that came soonest after its segment is the
    /// best one, so the furthest of the last minute and a half counts. It never runs more than two
    /// segments, or a burst of a source that sends in bursts, past what was read: a channel whose source
    /// has stalled is not growing.
    /// </summary>
    public double? End(long nowMs)
    {
        if (_last is not { } last || _offsets.Count == 0) return null;
        var now = nowMs / 1000d + _offsets.Max(offset => offset.Seconds);
        var ahead = Math.Max(2 * last.Segment, last.HoldBack ?? 0);
        return Math.Min(Math.Max(now, last.End), last.End + ahead);
    }
}

/// <summary>Where the stream can be played now, on the playlist's own timeline.</summary>
/// <param name="Earliest">The earliest second to go back to: inside the playlist and inside the session's window.</param>
/// <param name="Live">Where "live" plays, as a place to seek to: a few seconds before the playlist's end as last read.</param>
/// <param name="LiveNow">The live point now, which runs on between readings of the playlist.</param>
/// <param name="End">The playlist's end as last read.</param>
/// <param name="At">Where the picture is.</param>
/// <param name="Delay">How far before the playlist's end "live" is, for this playlist's segments.</param>
public sealed record LivePosition(double Earliest, double Live, double LiveNow, double End, double At, double Delay)
{
    public bool Direct { get; init; }

    public static LivePosition Of(LiveWindow list, double? endNow, double at, double windowSeconds)
    {
        if (list.Direct)
        {
            // There is no three-segment safety margin in a plain stream. The initial burst is the
            // buffer, not rewind time from before the viewer tuned in.
            var buffer = list.HoldBack ?? 0;
            var point = Math.Max(list.Start, list.End - buffer);
            var first = Math.Min(point, Math.Max(list.Start, list.End - Math.Max(0, windowSeconds)));
            return new(first, point, Math.Max(point, (endNow ?? list.End) - buffer), list.End, at, buffer) { Direct = true };
        }
        var delay = LiveFollow.For(list.Segment, list.HoldBack).Delay;
        var live = Math.Max(list.Start, list.End - delay);
        // One segment in from the playlist's start, which is the next to go.
        var earliest = windowSeconds > 0 ? Math.Min(live, Math.Max(list.Start + list.Segment, list.End - windowSeconds)) : live;
        return new(earliest, live, Math.Max(live, (endNow ?? list.End) - delay), list.End, at, delay);
    }
}

/// <summary>What the timeline of a live channel shows, in seconds behind live.</summary>
/// <param name="AtLive">The viewer follows live: the thumb is at the end and stays there.</param>
/// <param name="Behind">How far behind live the picture is; 0 at live.</param>
/// <param name="Available">How far back the viewer can go now.</param>
/// <param name="Span">The whole bar: the session's window, which does not change as the playlist fills.</param>
/// <param name="Seekable">There is a window worth dragging. Without one the bar is shown full and is not a control.</param>
public sealed record LiveTimelineView(bool AtLive, double Behind, double Available, double Span, bool Seekable, bool CanBack, bool CanForward)
{
    /// <summary>A move that ends this close to live goes to live.</summary>
    public const double SnapToLiveSeconds = 2;
    /// <summary>A window shorter than this is no timeline worth dragging.</summary>
    public const double MinWindowSeconds = 30;
    // While the picture plays the distance behind live is steady: a reading this far off is a real change.
    private const double SteadySeconds = 1.5;

    public static LiveTimelineView Of(LivePosition? now, bool following, double windowSeconds, bool direct = false)
    {
        var seekable = windowSeconds >= MinWindowSeconds;
        var span = Math.Max(1, direct || now?.Direct == true ? windowSeconds : windowSeconds - (now?.Delay ?? LiveFollow.For(2).Delay));
        if (now == null) return new(following, 0, 0, span, seekable, false, false);
        var available = Math.Min(span, Math.Max(0, now.LiveNow - now.Earliest));
        var behind = following ? 0 : Math.Min(span, Math.Max(0, now.LiveNow - now.At));
        // A viewer at live goes back from the live point, or from the picture when it trails that.
        var from = following ? Math.Min(now.Live, now.At) : now.At;
        return new(following, behind, available, span, seekable, seekable && from - now.Earliest >= 1, seekable && !following);
    }

    /// <summary>
    /// The distance behind live to show. While the picture plays it does not change, so a reading a
    /// second or so off the last one is the edge's own unevenness; a paused picture falls behind every second.
    /// </summary>
    public static double Steady(double? shown, double next, bool playing)
        => shown is { } last && playing && Math.Abs(next - last) < SteadySeconds ? last : next;

    /// <summary>"−1:32": how far behind live, as the bar shows it.</summary>
    public static string Clock(double behind)
    {
        var seconds = (long)Math.Max(0, Math.Round(behind, MidpointRounding.AwayFromZero));
        return seconds >= 3600 ? FormattableString.Invariant($"−{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}")
            : FormattableString.Invariant($"−{seconds / 60}:{seconds % 60:00}");
    }
}
