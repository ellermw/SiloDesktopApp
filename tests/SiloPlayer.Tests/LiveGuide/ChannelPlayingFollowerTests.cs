using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

/// <summary>One channel followed by the clock (WebUI <c>useTVPlaying.test.tsx</c>).</summary>
public sealed class ChannelPlayingFollowerTests
{
    /// <summary>A channel whose schedule is clips end to end from the epoch: the one on air is the one this instant falls in.</summary>
    private sealed class Channel
    {
        public readonly TvHarness H = new();
        public TimeSpan Clip = TimeSpan.FromSeconds(10);
        public int Listed = 5;
        public bool Withheld;
        public (int Status, string Type)? Error;
        public TaskCompletionSource? Gate;

        public Channel() => H.Respond = async request =>
        {
            if (!request.Path.EndsWith("on-now")) return TvHarness.Json("""{"state":"available","allowed":true}""");
            var now = H.Time.GetUtcNow();
            if (Gate != null) await Gate.Task;
            if (Error is { } error) return TvHarness.Problem(error.Status, error.Type);
            var index = Index(now);
            var upcoming = Enumerable.Range(1, Listed).Select(after => Slot(index + after)).ToList();
            var slots = (Withheld ? "\"reason\":\"no_program\"" : "\"now\":" + Slot(index))
                + (upcoming.Count > 0 ? $",\"next\":{upcoming[0]},\"upcoming\":[{string.Join(',', upcoming)}]" : "");
            return TvHarness.Json(TvJson.OnNow("rev-1", now, [TvJson.Item("ch-1", slots)]));
        };

        private long Index(DateTimeOffset at) => at.UtcTicks / Clip.Ticks;
        private string Slot(long index) => TvJson.Slot($"clip-{index}", new(index * Clip.Ticks, TimeSpan.Zero), new((index + 1) * Clip.Ticks, TimeSpan.Zero));
        public string OnAir(int after = 0) => $"clip-{Index(H.Time.GetUtcNow()) + after}";
        public int Reads => H.Count("on-now");

        public ChannelPlayingFollower Follow()
        {
            var follower = new ChannelPlayingFollower(H.Reads, "ch-1", H.Post);
            H.Pump();
            return follower;
        }
    }

    [Fact]
    public void AsksTheChannelsOwnReadForFiveAheadAndNotTheLineup()
    {
        var c = new Channel();
        using var _ = c.H;
        using var follower = c.Follow();
        Assert.Equal(c.OnAir(), follower.Current.Now!.Program.Id);
        Assert.Equal(5, follower.Current.Upcoming.Count);
        var asked = Assert.Single(c.H.Requests);
        Assert.Equal("channel_id=ch-1 limit=1 upcoming=5", string.Join(' ', asked.Query.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}={pair.Value}")));
        var item = follower.Current.AsItem()!;
        Assert.Same(item.Next, item.Upcoming![0]);
        Assert.Null(item.Reason);
    }

    [Fact]
    public void EachClipIsOnAirInItsTurnWithNoRequestUntilTheListIsAboutToRunOut()
    {
        var c = new Channel();
        using var _ = c.H;
        using var follower = c.Follow();
        for (var step = 0; step < 4; step++)
        {
            c.H.Advance(10);
            Assert.Equal(c.OnAir(), follower.Current.Now!.Program.Id);
            Assert.Equal(c.OnAir(1), follower.Current.Upcoming[0].Program.Id);
        }
        // The fifth listed clip starts at 50 s: nothing is read before it does.
        c.H.Advance(9);
        Assert.Equal(1, c.Reads);
        c.H.Advance(2.5);
        Assert.Equal(2, c.Reads);
        // From then on about every forty seconds, and always right.
        c.H.Advance(TimeSpan.FromMinutes(5));
        Assert.InRange(c.Reads, 8, 10);
        Assert.Equal(c.OnAir(), follower.Current.Now!.Program.Id);
    }

    [Fact]
    public void NeverReadsMoreOftenThanTheFloorNorLessOftenThanFiveMinutes()
    {
        var c = new Channel { Clip = TimeSpan.FromSeconds(2), Listed = 1 };
        using var _ = c.H;
        using (c.Follow())
        {
            c.H.Advance(60);
            Assert.InRange(c.Reads - 1, 10, 12);
        }

        var films = new Channel { Clip = TimeSpan.FromHours(2) };
        using var __ = films.H;
        using var follower = films.Follow();
        films.H.Advance(TimeSpan.FromMinutes(4.9));
        Assert.Equal(1, films.Reads);
        films.H.Advance(TimeSpan.FromMinutes(0.2));
        Assert.Equal(2, films.Reads);
    }

    [Fact]
    public void EverythingThatFollowsTheChannelSharesOneRead()
    {
        var c = new Channel();
        using var _ = c.H;
        using var first = c.Follow();
        using var second = c.Follow();
        Assert.True(second.Current.Known);
        Assert.Equal(1, c.Reads);
        c.H.Advance(52);
        Assert.Equal(2, c.Reads);
    }

    [Fact]
    public void AHiddenWindowReadsNothingAndOnceOnItsReturn()
    {
        var c = new Channel();
        using var _ = c.H;
        using var follower = c.Follow();
        c.H.Reads.WindowShown = false;
        c.H.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, c.Reads);
        // The list ran out meanwhile: nothing is known, and nothing is said.
        Assert.Null(follower.Current.Now);
        Assert.Empty(follower.Current.Upcoming);
        c.H.Reads.WindowShown = true;
        c.H.Advance(0.1);
        Assert.Equal(2, c.Reads);
        Assert.Equal(c.OnAir(), follower.Current.Now!.Program.Id);
    }

    [Fact]
    public void NamesWhatFollowsWhileTheProgramOnAirIsWithheldAndAsksSoonWhenNothingIsListed()
    {
        var c = new Channel { Withheld = true };
        using var _ = c.H;
        using (var follower = c.Follow())
        {
            Assert.Null(follower.Current.Now);
            Assert.Equal("no_program", follower.Current.Reason);
            Assert.Equal(c.OnAir(1), follower.Current.Upcoming[0].Program.Id);
            c.H.Advance(10);
            Assert.Equal(c.OnAir(), follower.Current.Now!.Program.Id);
            Assert.Null(follower.Current.Reason);
        }

        var empty = new Channel { Withheld = true, Listed = 0 };
        using var __ = empty.H;
        using var waiting = empty.Follow();
        Assert.True(waiting.Current.Known);
        empty.H.Advance(29);
        Assert.Equal(1, empty.Reads);
        empty.H.Advance(2);
        Assert.Equal(2, empty.Reads);
    }

    [Fact]
    public void AReadThatKeepsFailingIsAskedLessAndLessOften()
    {
        var c = new Channel();
        using var _ = c.H;
        using var follower = c.Follow();
        c.Error = (500, "internal");
        c.H.Advance(52);
        Assert.Equal(2, c.Reads);
        // After 5 s, 10 s and 20 s: three more in 36 s.
        c.H.Advance(36);
        Assert.Equal(5, c.Reads);
        // And no more than one a minute from there.
        c.H.Advance(TimeSpan.FromMinutes(3));
        Assert.InRange(c.Reads, 6, 9);
        c.Error = null;
        c.H.Advance(61);
        Assert.Equal(c.OnAir(), follower.Current.Now!.Program.Id);
    }

    [Fact]
    public void BacksOffAlsoWhenNoReadHasEverAnswered()
    {
        var c = new Channel { Error = (503, "unavailable") };
        using var _ = c.H;
        using var follower = c.Follow();
        Assert.False(follower.Current.Known);
        c.H.Advance(TimeSpan.FromMinutes(3));
        Assert.InRange(c.Reads, 5, 8);
    }

    [Fact]
    public void AChannelThatIsGoneOrLiveTurnedOffIsNotAskedAgain()
    {
        var c = new Channel();
        using var _ = c.H;
        using var follower = c.Follow();
        c.Error = (404, "not_found");
        c.H.Advance(52);
        // The answer from before it left is still held, and is not what it plays any more.
        Assert.False(follower.Current.Known);
        Assert.True(follower.IsGone);
        c.H.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(2, c.Reads);

        var off = new Channel { Error = (409, "capability_disabled") };
        using var __ = off.H;
        using var turnedOff = off.Follow();
        off.H.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal((1, 1), (off.Reads, off.H.Count("capabilities")));
    }

    [Fact]
    public async Task TheServersClockIsMeasuredAsTheAnswerArrivesAndDecidesWhatIsOn()
    {
        var c = new Channel { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var _ = c.H;
        using var follower = c.Follow();
        Assert.False(follower.Current.Known);
        // The answer was written three seconds before it arrived: the server reads as three seconds behind, no more.
        c.H.Advance(3);
        c.Gate.SetResult();
        await c.H.Until(() => follower.Current.Known);
        Assert.Equal(TimeSpan.FromSeconds(-3), c.H.Clock.Offset);
    }

    [Fact]
    public void ALeftFollowerKeepsNoTimerAndAsksNothing()
    {
        var c = new Channel();
        using var _ = c.H;
        var follower = c.Follow();
        follower.Changed += () => Assert.Fail("A follower that was left still speaks.");
        follower.Dispose();
        c.H.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, c.Reads);
    }
}
