using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>Ported from the WebUI's <c>channelTuner.test.ts</c>.</summary>
public sealed class ChannelTunerTests
{
    private const long Minute = 60_000;
    private static readonly long T0 = FakeLiveClock.T0;
    private static DateTimeOffset At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);

    private sealed class Kit
    {
        public FakeLiveClock Clock { get; } = new();
        public List<TunerState> States { get; } = [];
        public List<CancellationToken> Asked { get; } = [];
        public List<Exception> Failures { get; } = [];
        public ChannelTuner Tuner { get; }
        public TunerState Last => States[^1];

        /// <summary>The answers in order; the last one repeats.</summary>
        public Kit(params Func<FakeLiveClock, Task<TvPlayTune>>[] answers)
        {
            Tuner = new(Clock, (_, ct) =>
            {
                Asked.Add(ct);
                return answers[Math.Min(Asked.Count, answers.Length) - 1](Clock);
            }, Failures.Add);
            Tuner.Changed += States.Add;
        }

        public Kit Start(string channelId = "ch")
        {
            Tuner.Start(channelId);
            Clock.Flush();
            return this;
        }

        public string PlayKey => Assert.IsType<TunerOnAir>(Last).PlayKey;
        public long FileId => Assert.IsType<TunerOnAir>(Last).Tune.FileId;
        public int Plays => States.OfType<TunerOnAir>().Select(state => state.PlayKey).Distinct().Count();
    }

    private static Func<FakeLiveClock, Task<TvPlayTune>> OnAir(string programId, string fileId, long slotEndMs, double position = 2045, string? item = null)
        => clock => Task.FromResult(new TvPlayTune
        {
            Status = "on_air", Mode = "scheduled", ServerTime = At(clock.NowMs), LineupRevision = "rev", FileId = fileId, MediaItemId = item,
            StartPositionSeconds = position, SlotEndAt = At(slotEndMs), Program = Program(programId, slotEndMs),
        });

    private static TvPlayProgram Program(string id, long endMs) => new() { Id = id, Title = id, StartAt = At(T0 - 2045_000), EndAt = At(endMs) };

    private static Func<FakeLiveClock, Task<TvPlayTune>> Unavailable(double seconds) => clock => Task.FromResult(new TvPlayTune
    {
        Status = "unavailable", Mode = "scheduled", ServerTime = At(clock.NowMs), Reason = "no_program", RetryAfterSeconds = seconds,
    });

    private static Func<FakeLiveClock, Task<TvPlayTune>> Live(string? programId, long endMs = 0, long clockAheadMs = 0) => clock => Task.FromResult(new TvPlayTune
    {
        Status = "session_required", Mode = "live", ServerTime = At(clock.NowMs - clockAheadMs), LineupRevision = "rev",
        Program = programId == null ? null : Program(programId, endMs),
    });

    private static Func<FakeLiveClock, Task<TvPlayTune>> Fails(Exception? error = null) => _ => Task.FromException<TvPlayTune>(error ?? Problems.Dropped());

    // --- at a program boundary

    [Fact]
    public void ALateEndOfTheProgramBeforeChangesNothing()
    {
        var kit = new Kit(OnAir("first", "4217", T0 + Minute), OnAir("second", "4218", T0 + 31 * Minute, 0)).Start();
        var first = kit.PlayKey;
        kit.Clock.Advance(Minute + 1_000);
        var second = kit.PlayKey;
        Assert.NotEqual(first, second);
        kit.Tuner.ProgramEnded(first);
        kit.Clock.Advance(5_000);
        Assert.Equal((second, 4218L, 2, 2), (kit.PlayKey, kit.FileId, kit.Asked.Count, kit.Plays));
        Assert.Empty(kit.States.OfType<TunerUnavailable>());
    }

    [Fact]
    public void TheTuneInFlightDecidesWhatFollowsAnEnd()
    {
        var answer = new TaskCompletionSource<TvPlayTune>();
        var kit = new Kit(OnAir("first", "4217", T0 + Minute), _ => answer.Task).Start();
        var first = kit.PlayKey;
        kit.Clock.Advance(Minute + 1_000);
        kit.Tuner.ProgramEnded(first);
        kit.Clock.Flush();
        Assert.Equal(2, kit.Asked.Count);
        Assert.False(kit.Asked[1].IsCancellationRequested);
        answer.SetResult(OnAir("second", "4218", T0 + 31 * Minute, 0)(kit.Clock).Result);
        kit.Clock.Advance(5_000);
        Assert.Equal((4218L, 2, 2), (kit.FileId, kit.Asked.Count, kit.Plays));
    }

    [Fact]
    public void AnEndJustBeforeTheSlotEndHoldsThePictureAndOneWellBeforeItSaysNothingIsPlaying()
    {
        var kit = new Kit(OnAir("first", "4217", T0 + Minute), OnAir("second", "4218", T0 + 31 * Minute, 0)).Start();
        kit.Clock.Advance(Minute - 5_000);
        kit.Tuner.ProgramEnded(kit.PlayKey);
        Assert.IsType<TunerOnAir>(kit.Last);
        kit.Clock.Advance(5_500);
        Assert.Equal((4218L, 2), (kit.FileId, kit.Asked.Count));

        var early = new Kit(OnAir("first", "4217", T0 + Minute), OnAir("second", "4218", T0 + 31 * Minute, 0)).Start();
        early.Clock.Advance(20_000);
        early.Tuner.ProgramEnded(early.PlayKey);
        Assert.True(Assert.IsType<TunerUnavailable>(early.Last).Between);
        Assert.Single(early.Asked);
        early.Clock.Advance(41_000);
        Assert.Equal((4218L, 2), (early.FileId, early.Asked.Count));
    }

    [Fact]
    public void AnAnswerThatStillNamesTheEndedProgramWaitsAndDoesNotLoop()
    {
        // The server's clock has not crossed the boundary this device's has.
        var first = OnAir("first", "4217", T0 + Minute);
        var kit = new Kit(first, first, first, OnAir("second", "4218", T0 + 31 * Minute, 0)).Start();
        kit.Clock.Advance(Minute + 450);
        kit.Tuner.ProgramEnded(kit.PlayKey);
        kit.Clock.Flush();
        Assert.Equal(3, kit.Asked.Count);
        Assert.True(Assert.IsType<TunerUnavailable>(kit.Last).Between);
        kit.Clock.Advance(900);
        Assert.Equal(3, kit.Asked.Count);
        kit.Clock.Advance(200);
        Assert.Equal((4218L, 4, 2), (kit.FileId, kit.Asked.Count, kit.Plays));
    }

    [Fact]
    public void RunsThirtyBoundariesWithOneTuneAndOneNewPlayEachWhateverTheOrder()
    {
        const long slot = 10_000;
        var kit = new Kit(clock =>
        {
            var index = (clock.NowMs - T0) / slot;
            return OnAir($"p{index}", (5000 + index).ToString(), T0 + (index + 1) * slot, 0)(clock);
        }).Start();
        kit.Clock.Advance(1_000);
        for (var boundary = 1; boundary <= 30; boundary++)
        {
            var ending = kit.PlayKey;
            var fileEndsAt = new[] { -300, 100, 500 }[boundary % 3];
            kit.Clock.Advance(slot - 1_000 + fileEndsAt);
            kit.Tuner.ProgramEnded(ending);
            kit.Clock.Advance(1_000 - fileEndsAt);
            Assert.Equal(5000 + boundary, kit.FileId);
        }
        Assert.Equal((31, 31), (kit.Plays, kit.Asked.Count));
        Assert.Empty(kit.States.OfType<TunerUnavailable>());
    }

    // --- one channel

    [Fact]
    public void DropsTheAnswerForTheChannelBeforeAndSaysNothingAfterItWasStopped()
    {
        var slow = new TaskCompletionSource<TvPlayTune>();
        var kit = new Kit(_ => slow.Task, OnAir("on-b", "4300", T0 + 30 * Minute));
        kit.Tuner.Start("a");
        kit.Tuner.Start("b");
        Assert.True(kit.Asked[0].IsCancellationRequested);
        kit.Clock.Flush();
        slow.SetResult(OnAir("on-a", "4200", T0 + 30 * Minute)(kit.Clock).Result);
        kit.Clock.Flush();
        Assert.Equal(("b", 4300L), (kit.Last.ChannelId, kit.FileId));
        var said = kit.States.Count;
        kit.Tuner.Stop();
        kit.Clock.Advance(60 * Minute);
        Assert.Equal(said, kit.States.Count);
        Assert.Null(kit.Tuner.State);
    }

    [Fact]
    public void WaitsOutAnUnavailableChannelForAsLongAsTheServerSaid()
    {
        var kit = new Kit(Unavailable(45), OnAir("back", "4217", T0 + 30 * Minute, 0)).Start();
        Assert.False(Assert.IsType<TunerUnavailable>(kit.Last).Between);
        kit.Clock.Advance(44_000);
        Assert.Single(kit.Asked);
        kit.Clock.Advance(1_500);
        Assert.Equal(4217, kit.FileId);
    }

    [Fact]
    public void AChannelOutsideTheLineupIsAskedAboutAgainOnlyWhenTheLineupChanges()
    {
        var kit = new Kit(Fails(Problems.Of(404, "not_found")), OnAir("back", "4217", T0 + 30 * Minute)).Start();
        Assert.Equal(new TunerNotFound("ch"), kit.Last);
        Assert.Empty(kit.Failures);
        kit.Tuner.Verify();
        kit.Tuner.Recheck();
        kit.Tuner.ScheduleMayHaveChanged(lineupChanged: false);
        kit.Clock.Advance(10 * Minute);
        Assert.Single(kit.Asked);
        kit.Tuner.ScheduleMayHaveChanged(lineupChanged: true);
        kit.Clock.Advance(2_000);
        Assert.Equal(4217, kit.FileId);
    }

    [Fact]
    public void CarriesTheCatalogItemAndThePlaceInTheFileTheTuneNames()
    {
        var kit = new Kit(OnAir("a", "4217", T0 + Minute, item: "episode:a")).Start();
        var tune = Assert.IsType<TunerOnAir>(kit.Last).Tune;
        Assert.Equal("episode:a", tune.MediaItemId);
        Assert.Equal((2045.0, 2057.5), (tune.LivePositionSeconds(T0), tune.LivePositionSeconds(T0 + 12_500)));
        Assert.IsType<TunerUnavailable>(new Kit(OnAir("a", "not-a-file", T0 + Minute)).Start().Last);
    }

    [Fact]
    public void LeavesTheStreamAloneWhenACheckFailsAndSaysUnreachableOnlyWithoutOne()
    {
        var ok = OnAir("same", "4217", T0 + 30 * Minute);
        var kit = new Kit(ok, Fails(), ok).Start();
        kit.Tuner.Verify();
        kit.Clock.Advance(2_500);
        Assert.Equal((3, 1), (kit.Asked.Count, kit.Plays));
        Assert.Empty(kit.States.OfType<TunerError>());
        // "TV channels are off" has to be heard while a program plays, too.
        Assert.Single(kit.Failures);

        var down = new Kit(Fails(), Fails(), ok).Start();
        Assert.IsType<TunerError>(down.Last);
        down.Clock.Advance(2_100);
        Assert.Equal(2, down.Asked.Count);
        down.Clock.Advance(4_000);
        Assert.Equal(2, down.Asked.Count);
        down.Clock.Advance(1_100);
        Assert.Equal(4217, down.FileId);
    }

    [Fact]
    public void NoticesASlotThatEndedWhileTheDeviceSleptByTheWallClock()
    {
        var kit = new Kit(OnAir("first", "4217", T0 + 5 * Minute), OnAir("second", "4218", T0 + 35 * Minute, 0)).Start();
        // Timers stand still while a device sleeps; the clock does not.
        kit.Clock.Sleep(20 * Minute);
        kit.Clock.Advance(30_000);
        Assert.Equal((4218L, 2), (kit.FileId, kit.Asked.Count));
    }

    // --- schedule events

    [Fact]
    public void AnswersABurstOfLineupChangesWithOneTuneAndAsksNothingForAScheduleChangeWhileAProgramPlays()
    {
        var kit = new Kit(OnAir("same", "4217", T0 + 30 * Minute)).Start();
        for (var i = 0; i < 20; i++)
        {
            kit.Tuner.ScheduleMayHaveChanged(lineupChanged: false);
            kit.Clock.Advance(1_000);
        }
        Assert.Single(kit.Asked);
        for (var i = 0; i < 5; i++) kit.Tuner.ScheduleMayHaveChanged(lineupChanged: true);
        kit.Clock.Advance(2_000);
        Assert.Equal((2, 1), (kit.Asked.Count, kit.Plays));
    }

    [Fact]
    public void NeverCutsATuneInFlightShortAndAsksOnceMoreAfterIt()
    {
        var slow = new TaskCompletionSource<TvPlayTune>();
        var kit = new Kit(Unavailable(300), _ => slow.Task, OnAir("filled", "4217", T0 + 30 * Minute, 0)).Start();
        kit.Tuner.Verify();
        for (var i = 0; i < 4; i++)
        {
            kit.Tuner.ScheduleMayHaveChanged(lineupChanged: true);
            kit.Tuner.Verify();
            kit.Clock.Advance(1_000);
        }
        Assert.Equal(2, kit.Asked.Count);
        Assert.False(kit.Asked[1].IsCancellationRequested);
        slow.SetResult(Unavailable(300)(kit.Clock).Result);
        kit.Clock.Advance(100);
        Assert.Equal((4217L, 3), (kit.FileId, kit.Asked.Count));
    }

    // --- a live channel

    [Fact]
    public void ALiveChannelIsAskedAboutAgainWhenItsProgramEndsAndKeepsItsPictureWhenThatFails()
    {
        var kit = new Kit(Live("news", T0 + 2 * Minute), Fails(), Live("weather", T0 + 30 * Minute)).Start();
        Assert.Equal("news", Assert.IsType<TunerLive>(kit.Last).Program?.Id);
        kit.Clock.Advance(2 * Minute + 1_500);
        Assert.Equal(2, kit.Asked.Count);
        Assert.Empty(kit.States.OfType<TunerError>());
        Assert.Equal("news", Assert.IsType<TunerLive>(kit.Last).Program?.Id);
        kit.Clock.Advance(Minute);
        Assert.Equal("weather", Assert.IsType<TunerLive>(kit.Last).Program?.Id);
    }

    [Fact]
    public void TimesTheNextAskByTheServersClock()
    {
        // The device is two minutes ahead of the server; the program has a minute left by the server's clock.
        var kit = new Kit(clock => Live("news", clock.NowMs - Minute, 2 * Minute)(clock)).Start();
        kit.Clock.Advance(30_000);
        Assert.Single(kit.Asked);
    }

    [Fact]
    public void ALiveChannelWithNoProgramStaysLiveAndIsAskedAgainInAFewMinutes()
    {
        var kit = new Kit(Live(null)).Start();
        Assert.Equal(new TunerLive("ch", null), kit.Last);
        kit.Clock.Advance(5 * Minute + 1_000);
        Assert.Equal(2, kit.Asked.Count);
    }

    [Fact]
    public void TuningAnotherChannelFromWithinAnAnswerDropsTheRestOfThatAnswer()
    {
        var kit = new Kit(Fails(Problems.Of(404, "not_found")), Live("news", T0 + 2 * Minute));
        kit.Tuner.Changed += state => { if (state is TunerNotFound) kit.Tuner.Start("first"); };
        kit.Start("gone");
        kit.Clock.Flush();
        Assert.Equal("first", Assert.IsType<TunerLive>(kit.Last).ChannelId);
        kit.Clock.Advance(Minute);
        Assert.Equal(2, kit.Asked.Count);
    }
}
