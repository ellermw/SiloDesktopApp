using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

public sealed class OnNowScheduleTests
{
    private static readonly DateTimeOffset T0 = TvTestClock.Start;

    private static TvOnNowProgram Slot(string id, double fromMinutes, double toMinutes)
        => new() { Program = new() { Id = id, Title = id, StartAt = T0.AddMinutes(fromMinutes), EndAt = T0.AddMinutes(toMinutes) } };

    private static TvOnNowItem Item(TvOnNowProgram? now, params TvOnNowProgram[] upcoming)
        => new() { Channel = new() { Id = "ch" }, Now = now, Next = upcoming.FirstOrDefault(), Upcoming = upcoming.Length > 0 ? new(upcoming) : null };

    [Fact]
    public void AnItemIsWalkedByTheClockAndSaysNothingOnceItRunsOut()
    {
        var item = Item(Slot("a", 0, 10), Slot("b", 10, 20), Slot("c", 25, 30));
        string Said(double minutes) { var at = OnNowSchedule.At(item, T0.AddMinutes(minutes)); return $"{at.Now?.Program.Id ?? "-"} {string.Join(',', at.Upcoming.Select(slot => slot.Program.Id))}"; }
        Assert.Equal("a b,c", Said(5));
        Assert.Equal("b c", Said(10));
        Assert.Equal("- c", Said(22));
        Assert.Equal("- ", Said(30));
        Assert.Equal(T0.AddMinutes(10), OnNowSchedule.NextStep(item, T0.AddMinutes(5)));
        Assert.Equal(T0.AddMinutes(25), OnNowSchedule.NextStep(item, T0.AddMinutes(20)));
        Assert.Null(OnNowSchedule.NextStep(item, T0.AddMinutes(30)));
    }

    [Fact]
    public void TheListIsOutOfDateAtTheFirstEndOrTheFirstGapToFill()
    {
        Assert.Equal(T0.AddMinutes(7), OnNowSchedule.NextChange([Item(Slot("film", 0, 90)), Item(Slot("short", 0, 7))]));
        Assert.Equal(T0.AddMinutes(3), OnNowSchedule.NextChange([Item(Slot("film", 0, 90)), Item(null, Slot("after", 3, 60))]));
        Assert.Null(OnNowSchedule.NextChange([Item(null)]));
        Assert.Null(OnNowSchedule.NextChange([]));
    }

    [Fact]
    public void ProgressStaysInsideTheProgram()
    {
        Assert.Equal(0.5, OnNowSchedule.Progress(T0, T0.AddMinutes(10), T0.AddMinutes(5)));
        Assert.Equal(1, OnNowSchedule.Progress(T0, T0.AddMinutes(10), T0.AddMinutes(50)));
        Assert.Equal(0, OnNowSchedule.Progress(T0, T0.AddMinutes(10), T0.AddMinutes(-5)));
        Assert.Equal(0, OnNowSchedule.Progress(T0, T0, T0));
    }

    private static (TvHarness H, OnNowRefreshTimer Timer, Func<int> Asked) Timed()
    {
        var h = new TvHarness();
        var asked = 0;
        return (h, new OnNowRefreshTimer(h.Reads, () => asked++, h.Post), () => asked);
    }

    [Fact]
    public void AsksAMomentAfterTheInstantAndNoMoreOftenThanTheGap()
    {
        var (h, timer, asked) = Timed();
        using var _ = h;
        timer.Arm(T0.AddSeconds(30));
        h.Advance(30.5);
        Assert.Equal(0, asked());
        h.Advance(1);
        Assert.Equal(1, asked());
        // The answer names the same moment again: asked again, at the gap.
        timer.Arm(T0.AddSeconds(30));
        h.Advance(19);
        Assert.Equal(1, asked());
        h.Advance(2);
        Assert.Equal(2, asked());
        // Clips of a few seconds do not turn into a request every few seconds.
        for (var clip = 0; clip < 30; clip++) { timer.Arm(h.Clock.Now.AddSeconds(1)); h.Advance(2); }
        Assert.InRange(asked(), 4, 5);
    }

    [Fact]
    public void OnlyAnArmedTimerReceivesWindowAndClockEvents()
    {
        using var h = new TvHarness();
        var posts = 0;
        using var timer = new OnNowRefreshTimer(h.Reads, () => { }, _ => posts++);
        h.Reads.WindowShown = false;
        Assert.Equal(0, posts);
        timer.Arm(null);
        h.Reads.WindowShown = true;
        Assert.Equal(1, posts);
        timer.Disarm();
        h.Clock.Note(TimeSpan.FromMinutes(1));
        h.Reads.WindowShown = false;
        Assert.Equal(1, posts);
        timer.Arm(null);
        h.Clock.Note(TimeSpan.FromMinutes(2));
        Assert.Equal(2, posts);
    }

    [Fact]
    public void WithNothingToWaitForAsksEveryFiveMinutesAndNothingWhileDisarmedOrHidden()
    {
        var (h, timer, asked) = Timed();
        using var _ = h;
        timer.Arm(null);
        h.Advance(TimeSpan.FromMinutes(4.9));
        Assert.Equal(0, asked());
        h.Advance(TimeSpan.FromMinutes(0.2));
        Assert.Equal(1, asked());
        timer.Disarm();
        h.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(1, asked());

        timer.Arm(h.Clock.Now.AddMinutes(1));
        h.Reads.WindowShown = false;
        h.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(1, asked());
        // Back in sight with the moment past: asked at once.
        h.Reads.WindowShown = true;
        h.Advance(0.1);
        Assert.Equal(2, asked());
    }

    [Fact]
    public void ALongWaitIsTakenInStepsAndTheServersClockDecides()
    {
        var (h, timer, asked) = Timed();
        using var _ = h;
        timer.Arm(T0.AddHours(30));
        h.Advance(TimeSpan.FromHours(29));
        Assert.Equal(0, asked());
        // The server's clock is found to be an hour ahead of this PC's.
        h.Clock.Note(TimeSpan.FromHours(1));
        h.Advance(1.5);
        Assert.Equal(1, asked());
    }

    [Fact]
    public void TheServersClockIgnoresTheTimeAnAnswerTakes()
    {
        var clock = new TvServerClock(new TvTestClock());
        var changed = 0;
        clock.Changed += () => changed++;
        clock.Note(TimeSpan.FromMilliseconds(240));
        Assert.Equal((TimeSpan.Zero, 0), (clock.Offset, changed));
        clock.Note(clock.Measure(T0.AddMinutes(3)));
        clock.Note(TimeSpan.FromMinutes(3) + TimeSpan.FromMilliseconds(100));
        Assert.Equal((TimeSpan.FromMinutes(3), 1), (clock.Offset, changed));
        Assert.Equal(T0.AddMinutes(3), clock.Now);
    }
}
