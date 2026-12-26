using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>What a channel shows at an instant, and what follows from there.</summary>
public readonly record struct PlayingAt(TvOnNowProgram? Now, IReadOnlyList<TvOnNowProgram> Upcoming);

/// <summary>An On Now item stepped by the clock (WebUI <c>lib/tv/onNow.ts</c>). Instants are the server's.</summary>
public static class OnNowSchedule
{
    /// <summary>
    /// An item is for the instant it was read, and its programs each carry their own start and end, so between reads the
    /// list is walked by the clock. Programs that have ended are dropped; when the list runs out nothing is known, and
    /// nothing is said.
    /// </summary>
    public static PlayingAt At(TvOnNowItem item, DateTimeOffset at)
    {
        TvOnNowProgram? now = null;
        List<TvOnNowProgram>? upcoming = null;
        foreach (var slot in Slots(item))
        {
            if (slot.Program.EndAt <= at) continue;
            if (slot.Program.StartAt > at) (upcoming ??= []).Add(slot);
            else now ??= slot;
        }
        return new(now, upcoming ?? []);
    }

    /// <summary>The next instant at which what <see cref="At"/> says changes; null when none does.</summary>
    public static DateTimeOffset? NextStep(TvOnNowItem item, DateTimeOffset at)
    {
        DateTimeOffset? next = null;
        foreach (var slot in Slots(item))
        {
            if (slot.Program.StartAt > at && !(slot.Program.StartAt >= next)) next = slot.Program.StartAt;
            if (slot.Program.EndAt > at && !(slot.Program.EndAt >= next)) next = slot.Program.EndAt;
        }
        return next;
    }

    /// <summary>
    /// When what these channels show is next out of date: the earliest end of a program on air, or the start of what follows
    /// on a channel with nothing on. Null when no channel names such an instant.
    /// </summary>
    public static DateTimeOffset? NextChange(IEnumerable<TvOnNowItem> items)
    {
        DateTimeOffset? earliest = null;
        foreach (var item in items)
        {
            var at = item.Now?.Program.EndAt ?? item.Next?.Program.StartAt;
            if (at != null && !(at >= earliest)) earliest = at;
        }
        return earliest;
    }

    /// <summary>How far through a program an instant is, from 0 to 1.</summary>
    public static double Progress(DateTimeOffset start, DateTimeOffset end, DateTimeOffset now)
        => end > start ? Math.Clamp((now - start) / (end - start), 0, 1) : 0;

    private static IEnumerable<TvOnNowProgram> Slots(TvOnNowItem item) => item.Now == null ? item.Following : item.Following.Prepend(item.Now);
}

/// <summary>
/// Asks for a refresh once the server's clock passes the moment what is on screen goes out of date (WebUI
/// <c>useRefreshAt</c>). Programs can be seconds long, so it asks at most every twenty seconds however short they are;
/// with no moment to wait for it asks every five minutes. While the window is hidden it waits, and asks when it is back if
/// the moment has passed. Used from the view's thread; <c>post</c> queues the timer's news to it (it never runs it in place).
/// </summary>
public sealed class OnNowRefreshTimer : IDisposable
{
    public static readonly TimeSpan Idle = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(20);
    // A moment past the instant, so the server has moved on when it is asked.
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(1);

    private readonly TvReadCoordinator _reads;
    private readonly Action<Action> _post;
    private readonly Action _refresh;
    private readonly ITimer _timer;
    private DateTimeOffset? _due;
    private TimeSpan _gap = MinimumGap;
    private bool _armed;
    private DateTimeOffset _idleFrom;
    private DateTimeOffset _last = DateTimeOffset.MinValue;
    private bool _disposed;

    public OnNowRefreshTimer(TvReadCoordinator reads, Action refresh, Action<Action> post)
    {
        _reads = reads;
        _refresh = refresh;
        _post = post;
        _timer = reads.Time.CreateTimer(_ => Fired(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Waits for <paramref name="due"/> (the server's time; null for nothing to wait for). Say it again whenever what is on
    /// screen changes: saying the same again changes nothing. A partial search is asked again sooner, so
    /// <paramref name="gap"/> can be shorter than the usual least time between two askings.
    /// </summary>
    public void Arm(DateTimeOffset? due, TimeSpan? gap = null)
    {
        if (_disposed || _armed && _due == due && _gap == (gap ?? MinimumGap)) return;
        if (!_armed)
        {
            _reads.WindowShownChanged += Rearm;
            _reads.Clock.Changed += Rearm;
        }
        (_armed, _due, _gap, _idleFrom) = (true, due, gap ?? MinimumGap, _reads.Time.GetUtcNow());
        Schedule();
    }

    /// <summary>Asks nothing until it is armed again: while a read is out, or after one failed.</summary>
    public void Disarm()
    {
        if (!_armed) return;
        _armed = false;
        _reads.WindowShownChanged -= Rearm;
        _reads.Clock.Changed -= Rearm;
        Schedule();
    }

    private void Rearm() => _post(Schedule);

    private void Schedule()
    {
        if (_disposed) return;
        if (!_armed || !_reads.WindowShown)
        {
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }
        var wait = Remaining();
        // A program can be days long; a long wait is taken in steps, looked at again each time.
        _timer.Change(wait < TimeSpan.Zero ? TimeSpan.Zero : wait > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : wait, Timeout.InfiniteTimeSpan);
    }

    private TimeSpan Remaining()
    {
        var now = _reads.Time.GetUtcNow();
        var untilDue = _due is { } due ? due + Slack - (now + _reads.Clock.Offset) : (_last > _idleFrom ? _last : _idleFrom) + Idle - now;
        var untilAllowed = _last == DateTimeOffset.MinValue ? TimeSpan.Zero : _last + _gap - now;
        return untilDue > untilAllowed ? untilDue : untilAllowed;
    }

    private void Fired() => _post(() =>
    {
        if (_disposed || !_armed || !_reads.WindowShown) return;
        // A step of a long wait, or armed for something else since the timer rang.
        var early = Remaining() > TimeSpan.Zero;
        if (!early) _last = _reads.Time.GetUtcNow();
        Schedule();
        if (!early) _refresh();
    });

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disarm();
        _timer.Dispose();
    }
}
