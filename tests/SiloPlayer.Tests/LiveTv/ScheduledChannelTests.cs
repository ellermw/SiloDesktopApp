using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>When a scheduled channel's programs start and are tried again, and where the picture is beside the channel.</summary>
public sealed class ScheduledChannelTests
{
    private sealed class Kit
    {
        public FakeLiveClock Clock { get; } = new();
        public List<ProgramStart> Starts { get; } = [];
        public List<string> Said { get; } = [];
        public ScheduledChannel Channel { get; }

        public Kit() => Channel = new(Clock, Starts.Add, () => Said.Add("stop"), () => Said.Add("recheck"), key => Said.Add("ended " + key));

        public long Last => Starts[^1].Attempt;

        /// <summary>The tuner names a program that is this far in.</summary>
        public void Tune(string playKey, double position = 100)
            => Channel.Tuned(new("ch", new(4217, "movie", position, Clock.NowMs + 3_600_000, new TvPlayProgram { Id = playKey }, "rev", Clock.NowMs, 0), playKey));

        public Kit Playing(string playKey = "one", double position = 100)
        {
            Tune(playKey, position);
            Channel.Shown(Last);
            return this;
        }

        /// <summary>The picture runs, or stands, for so long, from this second of the file.</summary>
        public double Watch(double seconds, double from, bool playing = true)
        {
            for (var passed = 0d; passed < seconds; passed += 0.5)
            {
                Channel.Look(new(from, 7200, playing));
                Clock.Advance(500);
                if (playing) from += 0.5;
            }
            return from;
        }
    }

    [Theory]
    [InlineData(100, -4, 96)]
    [InlineData(2, -2, 0)]
    [InlineData(100, 6, 106)]
    public void TheLiveEdgeFollowsTheAcceptedVersionAndCannotLeakIntoANewAttempt(double tuned, double offset, double start)
    {
        var kit = new Kit().Playing(position: tuned);
        var oldAttempt = kit.Last;
        Assert.True(kit.Channel.AlignVersion(oldAttempt, offset));
        Assert.Equal(start, kit.Channel.GoLive());
        kit.Clock.Advance(3_000);
        Assert.Equal(start + 3, kit.Channel.LivePosition);
        kit.Tune("next", position: 1);
        Assert.False(kit.Channel.AlignVersion(oldAttempt, offset));
        Assert.Equal(1, kit.Channel.LivePosition);
    }

    [Fact]
    public void AProgramStartsOnceAndTheSameAnswerLeavesItAlone()
    {
        var kit = new Kit().Playing();
        kit.Clock.Advance(20_000);
        kit.Tune("one", 121);
        Assert.Single(kit.Starts);
        Assert.Empty(kit.Said);
        // The channel is where the last answer said.
        Assert.Equal(121, kit.Channel.LivePosition);
        kit.Clock.Advance(4_000);
        Assert.Equal(125, kit.Channel.LivePosition);
    }

    [Fact]
    public void ANewProgramTakesTheOldOnesPlace()
    {
        var kit = new Kit().Playing();
        kit.Tune("two", 0);
        Assert.Equal(["stop"], kit.Said);
        Assert.Equal("two", kit.Starts[1].OnAir.PlayKey);
        Assert.False(kit.Channel.HasPicture);
        // What the one before still says is not about this one.
        Assert.False(kit.Channel.Shown(kit.Starts[0].Attempt));
        Assert.False(kit.Channel.Fail(kit.Starts[0].Attempt, ProgramFailure.Passing));
        kit.Channel.End(kit.Starts[0].Attempt, new(7200, 7200, false));
        Assert.Equal(["stop"], kit.Said);
        Assert.True(kit.Channel.Running);
    }

    [Fact]
    public void AStartThatFailedInPassingIsTriedAgainLaterEachTime()
    {
        var kit = new Kit();
        kit.Tune("one");
        foreach (var wait in new[] { 5_000, 15_000, 30_000, 60_000, 60_000 })
        {
            var tries = kit.Starts.Count;
            Assert.True(kit.Channel.Fail(kit.Last, ProgramFailure.Passing));
            Assert.Equal(ProgramFailure.Passing, kit.Channel.Failure);
            kit.Clock.Advance(wait - 1);
            Assert.Equal(tries, kit.Starts.Count);
            kit.Clock.Advance(1);
            Assert.Equal(tries + 1, kit.Starts.Count);
            Assert.Null(kit.Channel.Failure);
        }
        Assert.DoesNotContain("recheck", kit.Said);
        // It starts where the channel is by then.
        Assert.Equal(270, kit.Channel.LivePosition);
    }

    [Fact]
    public void TheServersOwnWaitCountsWhenItIsLonger()
    {
        var kit = new Kit();
        kit.Tune("one");
        kit.Channel.Fail(kit.Last, ProgramFailure.Passing, retryAfterSeconds: 2);
        kit.Clock.Advance(5_000);
        Assert.Equal(2, kit.Starts.Count);
        kit.Channel.Fail(kit.Last, ProgramFailure.Passing, retryAfterSeconds: 40);
        kit.Clock.Advance(39_000);
        Assert.Equal(2, kit.Starts.Count);
        kit.Clock.Advance(1_000);
        Assert.Equal(3, kit.Starts.Count);
    }

    [Fact]
    public void APictureThatHeldForAWhileStartsTheWaitsAnew()
    {
        var kit = new Kit();
        kit.Tune("one");
        kit.Channel.Fail(kit.Last, ProgramFailure.Passing);
        kit.Clock.Advance(5_000);
        kit.Channel.Shown(kit.Last);
        kit.Watch(31, 105);
        kit.Channel.Fail(kit.Last, ProgramFailure.Passing);
        kit.Clock.Advance(5_000);
        Assert.Equal(3, kit.Starts.Count);

        // One that breaks right after every start still backs off.
        kit.Channel.Shown(kit.Last);
        kit.Watch(3, 140);
        kit.Channel.Fail(kit.Last, ProgramFailure.Passing);
        kit.Clock.Advance(14_000);
        Assert.Equal(3, kit.Starts.Count);
    }

    [Fact]
    public void ARefusedProgramWaitsForTheNextAndTheScheduleIsAskedAgain()
    {
        var kit = new Kit();
        kit.Tune("one");
        kit.Channel.Fail(kit.Last, ProgramFailure.Refused);
        Assert.Equal(["stop", "recheck"], kit.Said);
        kit.Clock.Advance(600_000);
        kit.Tune("one", 700);
        kit.Clock.Advance(600_000);
        Assert.Single(kit.Starts);
        kit.Tune("two", 0);
        Assert.Equal(2, kit.Starts.Count);
    }

    [Fact]
    public void TheNextProgramIsNotTriedSoonerThanTheWaitEither()
    {
        var kit = new Kit();
        kit.Tune("one");
        kit.Channel.Fail(kit.Last, ProgramFailure.Refused);
        kit.Clock.Advance(1_000);
        kit.Tune("two", 0);
        Assert.Single(kit.Starts);
        Assert.Equal(ProgramFailure.Refused, kit.Channel.Failure);
        kit.Clock.Advance(4_000);
        Assert.Equal("two", kit.Starts[1].OnAir.PlayKey);
    }

    [Fact]
    public void AnItemTheProfileCannotReadCostsOnlyItsOwnSlot()
    {
        var kit = new Kit();
        kit.Tune("one");
        kit.Channel.Fail(kit.Last, ProgramFailure.Missing);
        Assert.Equal(["stop"], kit.Said);
        kit.Clock.Advance(1_000);
        kit.Tune("two", 0);
        Assert.Equal(2, kit.Starts.Count);
    }

    [Fact]
    public void AnotherChannelStartsWithNothingHeldAgainstIt()
    {
        var kit = new Kit();
        kit.Tune("one");
        kit.Channel.Fail(kit.Last, ProgramFailure.Passing);
        kit.Channel.Reset();
        kit.Tune("other");
        Assert.Equal(2, kit.Starts.Count);
        kit.Channel.Fail(kit.Last, ProgramFailure.Passing);
        kit.Clock.Advance(5_000);
        Assert.Equal(3, kit.Starts.Count);
    }

    [Fact]
    public void WithoutAProgramNothingIsTried()
    {
        var kit = new Kit().Playing();
        kit.Channel.Off();
        Assert.Equal(["stop"], kit.Said);
        Assert.False(kit.Channel.HasPicture);
        Assert.Equal(0, kit.Channel.LivePosition);

        kit.Tune("two");
        kit.Channel.Fail(kit.Last, ProgramFailure.Passing);
        kit.Channel.Off();
        kit.Clock.Advance(60_000);
        Assert.Equal(2, kit.Starts.Count);
        // Its wait is over by the time there is something on again.
        kit.Tune("three", 0);
        Assert.Equal(3, kit.Starts.Count);
    }

    [Fact]
    public void AStreamThatStopsShortHasFailedAndOneThatDoesNotIsOver()
    {
        var kit = new Kit().Playing();
        kit.Channel.End(kit.Last, new(7100, 7200, false));
        Assert.Equal(ProgramFailure.Passing, kit.Channel.Failure);
        kit.Clock.Advance(5_000);
        kit.Channel.Shown(kit.Last);
        kit.Said.Clear();
        kit.Channel.End(kit.Last, new(7195, 7200, false));
        Assert.Equal(["ended one"], kit.Said);
        // Its last picture stands until the channel says what is next.
        Assert.True(kit.Channel.HasPicture);
    }

    // --- live, or behind it

    [Fact]
    public void WhatAStartTookIsNotTheViewersDelay()
    {
        var kit = new Kit().Playing();
        // The first picture came nine seconds after the start was asked for.
        kit.Clock.Advance(9_000);
        Assert.True(kit.Channel.AtLive);
        kit.Watch(20, 100);
        Assert.True(kit.Channel.AtLive);
    }

    [Fact]
    public void APauseFallsBehindAndGoingLiveComesBack()
    {
        var kit = new Kit().Playing();
        var at = kit.Watch(3, 100);
        at = kit.Watch(4, at, playing: false);
        Assert.True(kit.Channel.AtLive);
        at = kit.Watch(3, at, playing: false);
        Assert.False(kit.Channel.AtLive);
        // Playing on does not catch up.
        kit.Watch(5, at);
        Assert.False(kit.Channel.AtLive);

        var live = kit.Channel.GoLive();
        Assert.Equal(kit.Channel.LivePosition, live);
        Assert.False(kit.Channel.AtLive);
        // The picture stands where it was until the seek is through: that is not where it was sent.
        kit.Channel.Look(new(at, 7200, false));
        Assert.False(kit.Channel.AtLive);
        kit.Clock.Advance(1_500);
        kit.Channel.Look(new(live, 7200, false));
        Assert.True(kit.Channel.AtLive);
        kit.Watch(4, live);
        Assert.True(kit.Channel.AtLive);
    }

    [Theory]
    [InlineData(40)] // refused: the original picture continues
    [InlineData(20)] // superseded by a rewind
    public void AnUnsuccessfulGoLiveCanBeTriedAgain(double from)
    {
        var kit = new Kit().Playing();
        kit.Watch(2, 100);
        kit.Channel.Look(new(40, 7200, true));
        kit.Channel.GoLive();
        kit.Watch(2, from);
        Assert.False(kit.Channel.AtLive);
        kit.Watch(16, from + 2);
        Assert.False(kit.Channel.AtLive);
        var target = kit.Channel.GoLive();
        kit.Clock.Advance(7_000);
        kit.Channel.Look(new(target, 7200, false));
        Assert.True(kit.Channel.AtLive);
        kit.Watch(7, target, playing: false);
        Assert.False(kit.Channel.AtLive);
    }

    [Fact]
    public void GoLiveCountsBufferingAfterThePositionAlreadyNamesTheTarget()
    {
        var kit = new Kit().Playing();
        kit.Watch(2, 100);
        kit.Channel.Look(new(40, 7200, true));
        var target = kit.Channel.GoLive();
        kit.Clock.Advance(500);
        kit.Channel.Look(new(target, 7200, true));
        kit.Watch(8, target, playing: false);
        var at = kit.Watch(10, target);
        Assert.True(kit.Channel.AtLive);
        kit.Watch(6, at, playing: false);
        Assert.False(kit.Channel.AtLive);
    }

    [Fact]
    public void GoLiveIgnoresTheOldPositionWithTheNewTransportOffset()
    {
        var kit = new Kit().Playing();
        kit.Watch(2, 100);
        kit.Channel.Look(new(40, 7200, true));
        var target = kit.Channel.GoLive();
        kit.Clock.Advance(500);
        kit.Channel.Look(new(target + 40, 7200, false));
        Assert.False(kit.Channel.AtLive);
        kit.Clock.Advance(7_000);
        kit.Watch(10, target);
        Assert.True(kit.Channel.AtLive);
    }

    [Fact]
    public void GoLiveDoesNotCountAConfirmedPauseAsBuffering()
    {
        var kit = new Kit().Playing();
        kit.Watch(2, 100);
        kit.Channel.Look(new(40, 7200, true));
        var target = kit.Channel.GoLive();
        kit.Clock.Advance(7_000);
        kit.Channel.Look(new(target, 7200, false) { ConfirmedPaused = true });
        Assert.True(kit.Channel.AtLive);
        kit.Watch(6, target, playing: false);
        kit.Watch(1, target);
        Assert.False(kit.Channel.AtLive);
    }

    [Fact]
    public void PausedBeforeTheFirstStepStillFallsBehind()
    {
        var kit = new Kit().Playing();
        kit.Watch(7, 100, playing: false);
        Assert.False(kit.Channel.AtLive);
    }

    [Fact]
    public void ASeekBackIsBehindAtOnce()
    {
        var kit = new Kit().Playing();
        kit.Watch(3, 100);
        kit.Channel.Look(new(73, 7200, true));
        Assert.False(kit.Channel.AtLive);
    }

    // --- what an error means

    [Fact]
    public void ErrorsAreToldApart()
    {
        Assert.Equal(ProgramFailure.Passing, ScheduledChannel.FailureOf(new HttpRequestException()));
        Assert.Equal(ProgramFailure.Passing, ScheduledChannel.FailureOf(new InvalidOperationException("The stream stalled.")));
        Assert.Equal(ProgramFailure.Passing, ScheduledChannel.FailureOf(Problems.Of(503, "dependency_unavailable")));
        Assert.Equal(ProgramFailure.Passing, ScheduledChannel.FailureOf(Problems.Of(429, "too_many_streams")));
        Assert.Equal(ProgramFailure.Passing, ScheduledChannel.FailureOf(Problems.Of(409, "installation_changed")));
        Assert.Equal(ProgramFailure.Refused, ScheduledChannel.FailureOf(Problems.Of(403, "permission_denied")));
        Assert.Equal(ProgramFailure.Refused, ScheduledChannel.FailureOf(Problems.Of(404, "not_found")));
        Assert.Equal(ProgramFailure.Passing, ScheduledChannel.FailureOf(new PlaybackPlanTerminalException("stream_limit_reached", null, retryable: true)));
        Assert.Equal(ProgramFailure.Refused, ScheduledChannel.FailureOf(new PlaybackPlanTerminalException("no_route", null, retryable: false)));
        Assert.Equal(ProgramFailure.Passing, ScheduledChannel.FailureOf(new PlaybackPlanTerminalException("session_expired", null, retryable: false)));
        Assert.Equal(ProgramFailure.Missing, ScheduledChannel.LookupFailureOf(Problems.Of(404, "not_found")));
        Assert.Equal(ProgramFailure.Passing, ScheduledChannel.LookupFailureOf(Problems.Of(500, "internal")));
    }
}
