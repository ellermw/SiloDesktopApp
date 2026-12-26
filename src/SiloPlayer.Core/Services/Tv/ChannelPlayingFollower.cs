using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>What one channel plays now and after, kept right by the clock between reads.</summary>
/// <param name="Channel">The channel as its read gave it; null before the answer, and when it left the lineup.</param>
/// <param name="Now">The program on air at this moment; null when nothing plays.</param>
/// <param name="Reason">Why nothing is on, as the read said, while it still holds.</param>
/// <param name="Upcoming">The programs that follow, in time order, as far as the last read listed them.</param>
public sealed record ChannelPlaying(TvChannel? Channel, TvOnNowProgram? Now, string? Reason, IReadOnlyList<TvOnNowProgram> Upcoming)
{
    public static readonly ChannelPlaying Unknown = new(null, null, null, []);

    /// <summary>An answer is in: no <see cref="Now"/> means nothing is playing.</summary>
    public bool Known => Channel != null;

    /// <summary>The same as a lineup's item, for the views that draw one. Null before the answer.</summary>
    public TvOnNowItem? AsItem() => Channel == null ? null : new()
    {
        Channel = Channel,
        Now = Now,
        Reason = Now == null ? Reason ?? "no_program" : null,
        Next = Upcoming.Count > 0 ? Upcoming[0] : null,
        Upcoming = Upcoming.Count > 0 ? new(Upcoming) : null,
    };
}

/// <summary>
/// Follows what a channel is playing (WebUI <c>useTVPlaying</c>), for the places a lineup's item cannot say: that one is for
/// the instant it was read. The channel's own read lists the five programs after the one on air, and between reads the list
/// is walked by the clock, so "now" and "next" change at each program's own start and end with no request. It is read again
/// as its last listed program starts, no sooner than five seconds after the last answer and at least every five minutes;
/// never while the window is hidden, and once on its return if due. Everyone who follows the same channel shares one read.
/// <para>Used from the view's thread; <c>post</c> queues answers and timers to it (it never runs them in place), and <see cref="Changed"/> is raised there.</para>
/// </summary>
public sealed class ChannelPlayingFollower : IDisposable
{
    private static readonly TimeSpan Floor = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(1);
    // An answer that lists nothing the profile may play says only that the ten slots the server looked at hold nothing: on a
    // channel of short clips that is a minute or two. It is asked again this soon, not at the idle refresh.
    private static readonly TimeSpan NothingListed = TimeSpan.FromSeconds(30);
    // A read that failed is asked again after five seconds, then twice as long each time, up to a minute.
    private static readonly TimeSpan RetryMost = TimeSpan.FromMinutes(1);

    private readonly TvReadCoordinator _reads;
    private readonly Action<Action> _post;
    private readonly TvRead<TvOnNowItem> _read;
    private readonly TvRead<TvOnNowItem>.TvWatch _watch;
    private readonly ITimer _step;
    private readonly ITimer _refresh;
    private int _attempts;
    private DateTimeOffset _armedFor;
    private int _posted;
    private bool _disposed;

    public ChannelPlayingFollower(TvReadCoordinator reads, string channelId, Action<Action> post)
    {
        ChannelId = channelId;
        _reads = reads;
        _post = post;
        _step = reads.Time.CreateTimer(_ => Post(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _refresh = reads.Time.CreateTimer(_ => _post(AskAgain), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _reads.WindowShownChanged += Post;
        _reads.Clock.Changed += Post;
        _read = reads.ChannelOnNow(channelId);
        _watch = _read.Watch(Post);
        Update();
    }

    public string ChannelId { get; }
    public ChannelPlaying Current { get; private set; } = ChannelPlaying.Unknown;
    public event Action? Changed;

    /// <summary>The channel is not in this profile's lineup, or live TV is off: only a change of the lineup asks again.</summary>
    public bool IsGone { get; private set; }

    private void Post()
    {
        if (Interlocked.Exchange(ref _posted, 1) != 0) return;
        _post(() =>
        {
            Interlocked.Exchange(ref _posted, 0);
            if (!_disposed) Update();
        });
    }

    private void Update()
    {
        var state = _read.State;
        var now = _reads.Clock.Now;
        if (state is { Data: not null, Error: null }) _attempts = 0;
        // Gone comes first: an answer from before the channel left is still held, and is not what it plays any more.
        var wasGone = IsGone;
        IsGone = Api.TvProblems.IsNotFound(state.Error) || Api.TvProblems.IsDisabled(state.Error);
        var item = IsGone ? null : state.Data;

        var step = item == null ? null : OnNowSchedule.NextStep(item, now);
        _step.Change(step is { } at ? Longest(at - now, TimeSpan.FromMilliseconds(50)) : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        ArmRefresh(state);

        var playing = item == null ? new PlayingAt(null, []) : OnNowSchedule.At(item, now);
        // A program that has started since replaces the reason, which was for the instant of the read.
        var next = item == null ? ChannelPlaying.Unknown
            : new(item.Channel, playing.Now, playing.Now != null ? null : item.Reason ?? "no_program", playing.Upcoming);
        if (wasGone == IsGone && Same(Current, next)) return;
        Current = next;
        Changed?.Invoke();
    }

    private void ArmRefresh(TvReadState<TvOnNowItem> state)
    {
        TimeSpan? wait = null;
        if (!state.IsFetching && !IsGone && _reads.WindowShown && state.HeardAt != default)
        {
            var due = state.HeardAt + Until(state);
            var left = due - _reads.Time.GetUtcNow();
            wait = left < TimeSpan.Zero ? TimeSpan.Zero : left;
            _armedFor = state.HeardAt;
        }
        _refresh.Change(wait ?? Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>How long after the last answer it is asked again.</summary>
    private TimeSpan Until(TvReadState<TvOnNowItem> state)
    {
        if (state.Error != null || state.Data is not { } item)
            return TimeSpan.FromSeconds(Math.Min(RetryMost.TotalSeconds, Floor.TotalSeconds * Math.Pow(2, Math.Min(_attempts, 10))));
        // It runs out as its last listed program starts: nothing known follows. With no list, as the program on air ends.
        DateTimeOffset? runsOut = item.Following.Count > 0 ? item.Following[^1].Program.StartAt : item.Now?.Program.EndAt;
        if (runsOut is not { } end) return NothingListed;
        var after = Longest(end + Slack - _reads.Clock.Offset - state.HeardAt, Floor);
        return after < OnNowRefreshTimer.Idle ? after : OnNowRefreshTimer.Idle;
    }

    private void AskAgain()
    {
        if (_disposed) return;
        var state = _read.State;
        // Somebody else's request for the channel has come back since this was armed: its answer arms it again.
        if (state.IsFetching || state.HeardAt != _armedFor || !_reads.WindowShown) return;
        if (state.Error != null) _attempts++;
        _ = _read.RefreshAsync();
    }

    private static TimeSpan Longest(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static bool Same(ChannelPlaying a, ChannelPlaying b)
        => ReferenceEquals(a.Channel, b.Channel) && ReferenceEquals(a.Now, b.Now) && a.Reason == b.Reason && a.Upcoming.Count == b.Upcoming.Count
            && a.Upcoming.Zip(b.Upcoming).All(pair => ReferenceEquals(pair.First, pair.Second));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _reads.WindowShownChanged -= Post;
        _reads.Clock.Changed -= Post;
        _step.Dispose();
        _refresh.Dispose();
        _watch.Dispose();
    }
}
