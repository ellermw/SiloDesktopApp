namespace SiloPlayer.Core.Services.WatchCompanion;

/// <summary>
/// The point a viewer paused at, for the pause card and "So far" (official <c>usePausePoint</c>).
///
/// A pause starts when the video goes from playing to paused and takes the number the player gave it. Its point is the position
/// of its own progress report, once the server has accepted that report and the pause has lasted two seconds. A late receipt of
/// another pause and the later reports of the same one (a seek while paused, the periodic report) never move it. The point
/// outlives the pause, so what the viewer was shown stays until they pause somewhere else.
/// </summary>
internal sealed class PausePointTracker(CompanionStore store, TimeProvider clock)
{
    /// <summary>A pause counts as a sustained pause after this long.</summary>
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(2);

    private sealed class Pause
    {
        /// <summary>The number the player gave the pause; null until the player says.</summary>
        public long? Owner;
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

    /// <summary>Whole seconds from the start of the video; null before the first sustained pause.</summary>
    public int? Point { get; private set; }
    /// <summary>True while the pause that set the point goes on.</summary>
    public bool Holding => _pause is { Held: true, Anchor: not null };
    /// <summary>True once the viewer closed the card of this pause.</summary>
    public bool Dismissed => _pause?.Dismissed == true;

    /// <summary>Another file is another timeline.</summary>
    public void Reset()
    {
        _pause?.Timer?.Dispose();
        _pause = null;
        Point = null;
        _lastOwner = _number;
    }

    public void Observe(bool paused, long pauseNumber)
    {
        if (paused != _paused)
        {
            _paused = paused;
            _pause?.Timer?.Dispose();
            _pause = paused ? Begin() : null;
        }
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

    private Pause Begin()
    {
        var pause = new Pause();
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
        if (pause.Anchor == null && _receipt is { } receipt && pause.Owner == receipt.PauseNumber) pause.Anchor = receipt.Position;
        if (pause.Held && pause.Anchor is { } anchor) Point = (int)Math.Floor(Math.Max(0, anchor));
    }
}
