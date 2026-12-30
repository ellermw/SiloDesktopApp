namespace SiloPlayer.Core.Services.WatchCompanion;

/// <summary>
/// The point a viewer paused at, for the pause card and "So far" (official <c>usePausePoint</c>).
///
/// A pause starts when the video goes from playing to paused and takes the number the player gave it. Its point is the position
/// of its own progress report, once the server has accepted that report and the pause has lasted two seconds. A late receipt of
/// another pause and the later reports of the same one (a seek while paused, the periodic report) never move it. The point
/// outlives the pause, so what the viewer was shown stays until they pause somewhere else.
///
/// The end of the media is not a pause, though the video pauses itself there. Going back before the point drops the point and the
/// pause (see <see cref="CompanionPlayhead"/>): what was shown for it tells of things after the new playhead. Minimizing the player,
/// or a wait of the Watch Party, drops a pause that has no point yet. The number of a dropped pause is spent.
/// </summary>
internal sealed class PausePointTracker(CompanionStore store, TimeProvider clock)
{
    /// <summary>A pause counts as a sustained pause after this long.</summary>
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(2);

    private sealed class Pause
    {
        /// <summary>The number the player gave the pause; null until the player says.</summary>
        public long? Owner;
        /// <summary>Where the playhead was when the pause began, until its report says where the video paused.</summary>
        public double From;
        // A delayed first receipt may be for a seek while paused, not the provisional starting place.
        public double Ceiling = double.PositiveInfinity;
        /// <summary>Where the pause's own report said the video paused: the first such report, never a later one.</summary>
        public double? Anchor;
        public bool Held;
        public bool Dismissed;
        public ITimer? Timer;
    }

    private bool _paused;
    // The number the player gave last, and the newest one a pause here took, so a number is never taken twice.
    private long _number;
    private long _lastOwner;
    private (long PauseNumber, double Position)? _receipt;
    private Pause? _pause;
    private CompanionPlayhead _playhead;

    /// <summary>Whole seconds from the start of the video; null before the first sustained pause.</summary>
    public int? Point { get; private set; }
    /// <summary>True while the pause that set the point goes on.</summary>
    public bool Holding => _pause is { Held: true, Anchor: not null };
    /// <summary>True once the viewer closed the card of this pause.</summary>
    public bool Dismissed => _pause?.Dismissed == true;

    /// <summary>Another file is another timeline.</summary>
    public void Reset()
    {
        Drop();
        Point = null;
        _lastOwner = _number;
        _playhead = default;
    }

    /// <param name="now">The playhead.</param>
    /// <param name="ended">Playback stands at the end of the media, where the video pauses itself.</param>
    /// <param name="ceiling">An ordinary seek's pending or just-confirmed position when this pause begins.</param>
    public void Observe(bool paused, long pauseNumber, double now, bool ended = false, double? ceiling = null)
    {
        if (paused != _paused)
        {
            _paused = paused;
            Drop();
            if (paused && !ended) _pause = Begin(now, ceiling);
        }
        if (ended) Drop();
        _number = pauseNumber;
        if (_pause is { Owner: null } pause && pauseNumber > _lastOwner) pause.Owner = _lastOwner = pauseNumber;
        Advance();
    }

    /// <summary>The last report the server accepted, when it said the video was paused; null after a report of play.</summary>
    public void Accept((long PauseNumber, double Position)? receipt)
    {
        _receipt = receipt;
        Advance();
    }

    public void Dismiss()
    {
        if (_pause != null) _pause.Dismissed = true;
    }

    /// <summary>Checks the pause and the point against the playhead and the player's last seek.</summary>
    /// <param name="enabled">False while nothing is shown for a pause (the player is minimized) or the video pauses by itself (a Watch Party waits).</param>
    public void Follow(double now, PlayerSeek? seek, bool inRoom, bool enabled)
    {
        // The place of what is shown, or about to be: the pause's own report may still be out.
        if (_pause is { Anchor: null } pending && seek is { Replay: false } && !ReferenceEquals(seek, _playhead.Seek))
            pending.Ceiling = Math.Min(pending.Ceiling, seek.To);
        var pausedAt = _pause is { } held ? held.Anchor ?? held.From : 0;
        (_playhead, var behind) = _playhead.Follow(Math.Max(Point ?? 0, pausedAt), now, seek, inRoom);
        if (behind)
        {
            // The last point can still be behind the playhead when a later pause is not.
            if (pausedAt > _playhead.Seen) Drop();
            if (Point > _playhead.Seen) Point = null;
        }
        if (!enabled && !Holding) Drop();
        if (_pause == null && (_paused || !enabled) && _number > _lastOwner) _lastOwner = _number;
    }

    private void Drop()
    {
        _pause?.Timer?.Dispose();
        _pause = null;
    }

    private Pause Begin(double now, double? ceiling)
    {
        var pause = new Pause { From = now, Ceiling = ceiling ?? double.PositiveInfinity };
        pause.Timer = clock.CreateTimer(_ => store.Mutate(() =>
        {
            if (!ReferenceEquals(_pause, pause)) return;
            pause.Held = true;
            Advance();
        }), null, Hold, Timeout.InfiniteTimeSpan);
        return pause;
    }

    private void Advance()
    {
        if (_pause is not { } pause) return;
        if (pause.Anchor == null && _receipt is { } receipt && pause.Owner == receipt.PauseNumber)
        {
            if (Math.Floor(receipt.Position) > pause.Ceiling) { Drop(); return; }
            pause.Anchor = receipt.Position;
        }
        if (pause.Held && pause.Anchor is { } anchor) Point = (int)Math.Floor(Math.Max(0, anchor));
    }
}
