namespace SiloPlayer.Core.Services.LiveTv;

public enum LiveTimelineChange
{
    /// <summary>The playlist has segments that were not there before.</summary>
    Grown,
    /// <summary>Nothing new.</summary>
    Same,
    /// <summary>An older copy than one that was read before, or another timeline altogether: it changes nothing.</summary>
    Behind,
}

/// <summary>The playlist as last read, on the continuous timeline.</summary>
/// <param name="Start">Its first second.</param>
/// <param name="End">Its end.</param>
/// <param name="Segment">Its target duration: about how far its end moves at a time.</param>
/// <param name="HoldBack">How far before its end the playlist itself says to play, when it does.</param>
/// <param name="ReliableSeeks">Every segment so far could be put on the timeline.</param>
public sealed record LiveWindow(double Start, double End, double Segment, double? HoldBack, bool ReliableSeeks)
{
    /// <summary>The player's own window. The source has already chosen where to begin.</summary>
    public bool Direct { get; init; }
}

/// <summary>One uninterrupted run of distinct picture deliveries, in seconds. Failed remembers any failed transfer on this load.</summary>
public readonly record struct LivePictureDelivery(long Generation, double Seconds, double LastDuration, bool Failed);

/// <summary>
/// One continuous timeline over a live playlist. The server starts the stream's own timestamps over
/// each time its source comes back, so a segment's place is counted here instead: the first one ever
/// seen starts at ten seconds, and each one after it where the one before ended. Every run of
/// segments with timestamps that follow each other is moved by one offset, which its first segment to
/// be read gives (<see cref="LiveTsRetimer"/>). Safe to use from any thread.
/// </summary>
public sealed class LiveTimelineMap
{
    /// <summary>Where the first segment starts: room below it for the decode times of its first pictures.</summary>
    public const double FirstStart = 10;
    // A player that is behind may still ask for a segment that has left the playlist.
    private const int KeptBehind = 64;

    private readonly record struct Place(double Start, double Duration, long Run, long Discontinuity, bool Delivered = false);

    private readonly object _gate = new();
    private readonly SortedDictionary<long, Place> _places = [];
    private readonly Dictionary<long, long> _offsets = [];
    private long _last = -1;
    private long _run;
    private long _shift;
    private double _pictureSeconds;
    private long? _lastPicture;
    private LivePictureDelivery _delivery;
    private long _delay = LiveTsRetimer.TicksPerSecond / 4;
    private bool _reliable = true;
    private LiveWindow? _window;

    /// <summary>Null until a playlist with a segment was read.</summary>
    public LiveWindow? Window { get { lock (_gate) return _window; } }

    /// <summary>The oldest segment still on this timeline, including those kept behind the playlist.</summary>
    public double? RetainedStart { get { lock (_gate) return _places.Count == 0 ? null : _places.Values.First().Start; } }

    /// <summary>Actual media delivered, counted once per sequence even across playlist refreshes and seeks.</summary>
    public double PictureSecondsSent { get { lock (_gate) return _pictureSeconds; } }

    public LivePictureDelivery PictureDelivery { get { lock (_gate) return _delivery; } }

    public void PictureFailed()
    {
        lock (_gate)
        {
            _lastPicture = null;
            _delivery = new(_delivery.Generation + 1, 0, 0, true);
        }
    }

    public void PictureSent(long sequence)
    {
        lock (_gate)
        {
            if (!_places.TryGetValue(sequence, out var place) || sequence == _lastPicture) return;
            if (_lastPicture is { } last && (sequence != last + 1 || place.Delivered))
                _delivery = new(_delivery.Generation + 1, 0, 0, _delivery.Failed);
            _lastPicture = sequence;
            if (place.Delivered) return;
            _places[sequence] = place with { Delivered = true };
            _pictureSeconds += place.Duration;
            _delivery = _delivery with { Seconds = _delivery.Seconds + place.Duration, LastDuration = place.Duration };
        }
    }

    public LiveTimelineChange Apply(LivePlaylistDocument playlist)
    {
        if (playlist.Segments.Count == 0) return LiveTimelineChange.Same;
        lock (_gate)
        {
            var newest = playlist.Segments[^1].Sequence;
            if (newest < _last) return LiveTimelineChange.Behind;
            var grown = newest > _last;
            // How the playlist counts its discontinuities is its own; two copies are lined up by a segment both hold.
            foreach (var segment in playlist.Segments)
                if (_places.TryGetValue(segment.Sequence, out var known))
                {
                    _shift = known.Discontinuity - segment.Discontinuity;
                    break;
                }
            foreach (var segment in playlist.Segments)
            {
                if (segment.Sequence <= _last) continue;
                var discontinuity = segment.Discontinuity + _shift;
                Place place;
                if (_last < 0) place = new(FirstStart, segment.Duration, _run, discontinuity);
                else
                {
                    var before = _places[_last];
                    // Segments that were never seen leave no hole: the picture goes on with what there is,
                    // and what follows is moved up to it like a run of its own.
                    var follows = segment.Sequence == _last + 1 && discontinuity == before.Discontinuity;
                    place = new(before.Start + before.Duration, segment.Duration, follows ? before.Run : ++_run, discontinuity);
                }
                _places[segment.Sequence] = place;
                _last = segment.Sequence;
            }
            Forget(playlist.MediaSequence - KeptBehind);
            var end = _places[_last];
            var start = _places.TryGetValue(playlist.MediaSequence, out var first) ? first.Start : _window?.Start ?? FirstStart;
            _window = new(start, end.Start + end.Duration, playlist.TargetDuration, playlist.HoldBack, _reliable);
            return grown ? LiveTimelineChange.Grown : LiveTimelineChange.Same;
        }
    }

    /// <summary>When the segment starts on the timeline, in seconds; null for one that was never listed or left long ago.</summary>
    public double? StartOf(long sequence)
    {
        lock (_gate) return _places.TryGetValue(sequence, out var place) ? place.Start : null;
    }

    /// <summary>What the segment's timestamps are moved by, in 90 kHz ticks, once a segment of its run has been read.</summary>
    public long? OffsetOf(long sequence)
    {
        lock (_gate) return _places.TryGetValue(sequence, out var place) && _offsets.TryGetValue(place.Run, out var offset) ? offset : null;
    }

    /// <summary>
    /// The segment's first picture has this timestamp. Answers what its run is moved by: the first
    /// segment of a run to say so decides, whichever that is, and the rest follow it.
    /// </summary>
    public long? Learn(long sequence, long firstPictureTicks)
    {
        lock (_gate)
        {
            if (!_places.TryGetValue(sequence, out var place)) return null;
            if (_offsets.TryGetValue(place.Run, out var known)) return known;
            return _offsets[place.Run] = (long)Math.Round(place.Start * LiveTsRetimer.TicksPerSecond) - firstPictureTicks;
        }
    }

    /// <summary>
    /// How long before they are shown the pictures of this load are decoded, in 90 kHz ticks: a quarter of a
    /// second, or as long as any of its segments needed. The same for all, because FFmpeg drops the
    /// pictures of a segment that begins to be decoded before the one in front of it is.
    /// </summary>
    public long DelayOf(long needed)
    {
        lock (_gate) return _delay = Math.Max(_delay, needed);
    }

    /// <summary>A segment went to the player with the timestamps it had: places on the timeline may be wrong from here on.</summary>
    public void MarkUnreliable()
    {
        lock (_gate)
        {
            _reliable = false;
            if (_window != null) _window = _window with { ReliableSeeks = false };
        }
    }

    private void Forget(long before)
    {
        var gone = _places.Keys.TakeWhile(sequence => sequence < before && sequence != _last).ToArray();
        if (gone.Length == 0) return;
        foreach (var sequence in gone) _places.Remove(sequence);
        var oldestRun = _places.Values.First().Run;
        foreach (var run in _offsets.Keys.Where(run => run < oldestRun).ToArray()) _offsets.Remove(run);
    }
}
