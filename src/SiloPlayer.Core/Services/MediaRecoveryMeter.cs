using System.Collections.Concurrent;
using System.Diagnostics;

namespace SiloPlayer.Core.Services;

/// <summary>Measures upstream media reads for the current clean playback window.</summary>
public sealed class MediaRecoveryMeter
{
    public const int MinimumCleanPlayedMs = 120_000;
    private const int MinimumSegmentBytes = 262_144;
    private readonly ConcurrentDictionary<Response, byte> _responses = new();
    private long _resetAt = long.MinValue;

    // The player serializes the clock and meter reset with summary publication.
    public Action<MediaRecoveryMeter>? OnMediaTrouble { get; init; }
    public void ReportMediaTrouble()
    {
        if (OnMediaTrouble is { } notify) notify(this);
        else ResetRecovery();
    }

    public Response BeginResponse(bool isSegment)
    {
        var response = new Response(this, isSegment);
        _responses.TryAdd(response, 0);
        return response;
    }

    public void ResetRecovery() => ResetRecovery(Stopwatch.GetTimestamp());

    internal void ResetRecovery(long at)
    {
        Volatile.Write(ref _resetAt, at);
        foreach (var entry in _responses)
            if (entry.Key.Finished && entry.Key.Epoch != at) _responses.TryRemove(entry.Key, out _);
    }

    public int? HeadroomKbps(long cleanPlayedMs)
    {
        if (cleanPlayedMs < MinimumCleanPlayedMs) return null;
        var resetAt = Volatile.Read(ref _resetAt);
        var segments = new List<(long First, long Last)>();
        var sustained = new List<(long First, long Last)>();
        long segmentBytes = 0, sustainedBytes = 0;
        foreach (var entry in _responses)
        {
            if (!entry.Key.TryRead(resetAt, out var bytes, out var first, out var last, out var segment)) continue;
            var span = ElapsedMs(last - first);
            if (segment && bytes >= MinimumSegmentBytes && span >= 10)
            {
                segments.Add((first, last));
                segmentBytes += bytes;
            }
            if (span >= 1_000)
            {
                sustained.Add((first, last));
                sustainedBytes += bytes;
            }
        }

        var segmentMs = segments.Count >= 8 ? CoveredMs(segments) : 0;
        var segmentRate = segmentMs >= 100 ? (int)Math.Clamp(segmentBytes * 3.2 / segmentMs, 100, 1_000_000) : 0;
        var sustainedMs = CoveredMs(sustained);
        var sustainedRate = sustainedMs >= 1_000 ? (int)Math.Min(sustainedBytes * 8d / sustainedMs, 1_000_000) : 0;
        var rate = Math.Max(segmentRate, sustainedRate);
        return rate >= 100 ? rate : null;
    }

    private static double ElapsedMs(long ticks) => ticks * 1_000d / Stopwatch.Frequency;

    private static double CoveredMs(List<(long First, long Last)> spans)
    {
        if (spans.Count == 0) return 0;
        spans.Sort(static (a, b) => a.First.CompareTo(b.First));
        long covered = 0, end = spans[0].First;
        foreach (var (first, last) in spans)
        {
            if (last <= end) continue;
            covered += last - Math.Max(first, end);
            end = last;
        }
        return ElapsedMs(covered);
    }

    // Each HTTP body has one writer. Summary readers take a stable snapshot
    // or omit a concurrently updated sample, without making delivery wait.
    public sealed class Response : IDisposable
    {
        private readonly MediaRecoveryMeter _owner;
        private readonly bool _isSegment;
        private long _epoch = long.MinValue;
        private long _bytes, _first, _last;
        private bool _started, _crossedReset, _backpressured, _complete;
        private int _revision;
        private bool _finished;

        internal Response(MediaRecoveryMeter owner, bool isSegment) => (_owner, _isSegment) = (owner, isSegment);
        internal bool Finished => Volatile.Read(ref _finished);
        internal long Epoch => _epoch;

        public void Read(int bytes) => Read(bytes, Stopwatch.GetTimestamp());

        internal void Read(int bytes, long at)
        {
            var epoch = Volatile.Read(ref _owner._resetAt);
            if (at < epoch)
            {
                _started = true;
                return;
            }
            Interlocked.Increment(ref _revision);
            var crossing = _epoch != epoch && _started;
            if (_epoch != epoch || !_started)
            {
                _crossedReset = crossing;
                _epoch = epoch;
                _bytes = 0;
                _first = at;
            }
            _started = true;
            // A crossing read may still contain pre-reset bytes from the
            // socket. Its timestamp anchors the fresh window.
            if (!crossing) _bytes += bytes;
            _last = at;
            Interlocked.Increment(ref _revision);
        }

        // A blocked write can stretch the receiving span and leave buffered
        // bytes in the socket across a reset. Exclude the response throughout.
        public void MarkBackpressure() => Volatile.Write(ref _backpressured, true);
        public void Complete() => Volatile.Write(ref _complete, true);
        public void Dispose()
        {
            Volatile.Write(ref _finished, true);
            var span = ElapsedMs(_last - _first);
            var segment = _isSegment && _complete && !_crossedReset && _bytes >= MinimumSegmentBytes && span >= 10;
            if (_backpressured || _epoch != Volatile.Read(ref _owner._resetAt) || (!segment && span < 1_000))
                _owner._responses.TryRemove(this, out _);
        }

        internal bool TryRead(long epoch, out long bytes, out long first, out long last, out bool segment)
        {
            var revision = Volatile.Read(ref _revision);
            var observedEpoch = _epoch;
            bytes = _bytes;
            first = _first;
            last = _last;
            segment = _isSegment && Volatile.Read(ref _complete) && !_crossedReset;
            var backpressured = Volatile.Read(ref _backpressured);
            Thread.MemoryBarrier();
            return (revision & 1) == 0 && revision == Volatile.Read(ref _revision) &&
                !backpressured && observedEpoch == epoch && bytes > 0;
        }
    }
}
