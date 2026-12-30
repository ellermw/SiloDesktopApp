using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;
using static SiloPlayer.Tests.LiveTv.LiveKit;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>Ported from <c>liveSession.limits.test.ts</c>, <c>.followup</c> and <c>.away</c>: starts that never answer, heartbeats, and a viewer who is elsewhere.</summary>
public sealed class LiveSessionLimitsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyDirectRestartsAfterSourceChangedAndOnlyUpToTheBound(bool direct)
    {
        var kit = new LiveKit(new DirectCapabilities());
        kit.OnStart = (_, _, _) => Task.FromResult(direct ? Direct($"s{kit.Starts.Count}") : Session($"s{kit.Starts.Count}"));
        kit.On("ch-a");
        for (var i = 0; i <= (direct ? LiveSessionRules.MaxRestarts : 0); i++)
        {
            var id = kit.Playing.Session.Id;
            kit.OnRead = _ => Over(id, "source_changed");
            kit.Controller.PlayerFailed();
            kit.Clock.Advance(10_000);
        }
        Assert.Equal(direct ? LiveSessionRules.MaxRestarts + 1 : 1, kit.Starts.Count);
        Assert.Equal("source_changed", Assert.IsType<LiveEnded>(kit.Controller.State).Reason);
        Assert.Equal(kit.Starts.Count, kit.LineupChanges);
    }

    [Fact]
    public void APlainReadAfterHeldReadRefusalStillHasTheOriginalDeadline()
    {
        var kit = new LiveKit(new DirectCapabilities { HoldsReads = true })
        {
            OnStart = (_, _, _) => Task.FromResult(Session("s", "starting")),
        };
        kit.OnRead = _ => kit.Reads.Count == 1 ? throw Problems.Of(422, "validation_failed")
            : new TaskCompletionSource<TvPlaySession>().Task;
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(LiveSessionRules.StartGiveUpMs - 1);
        Assert.Equal([10, null], kit.ReadOptions.Select(read => read.Wait));
        Assert.False(kit.ReadOptions[1].Token.IsCancellationRequested);
        kit.Clock.Advance(1);
        Assert.True(kit.ReadOptions[1].Token.IsCancellationRequested);
        Assert.Equal(["s"], kit.Stops);
        Assert.Equal(LiveRefusalKind.Unavailable, kit.Refused.Refusal.Kind);
    }

    [Fact]
    public void AReadThatNeverAnswersCannotExtendTheStartDeadline()
    {
        var kit = new LiveKit(new DirectCapabilities { HoldsReads = true })
        {
            OnStart = (_, _, _) => Task.FromResult(Session("s", "starting")),
            OnRead = _ => new TaskCompletionSource<TvPlaySession>().Task,
        };
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(LiveSessionRules.StartGiveUpMs);
        Assert.True(Assert.Single(kit.ReadOptions).Token.IsCancellationRequested);
        Assert.Equal(["s"], kit.Stops);
        Assert.Equal(LiveRefusalKind.Unavailable, kit.Refused.Refusal.Kind);
    }

    /// <summary>A server that answers nothing, or refuses the connection, until <see cref="Up"/>.</summary>
    private sealed class Silent
    {
        public LiveKit Kit { get; } = new();
        public bool Up { get; set; }
        public List<(double Seconds, TvPlaySessionStart Body, CancellationToken Token)> Asked { get; } = [];

        public Silent(bool hangs)
        {
            Kit.OnStart = (channelId, body, ct) =>
            {
                Asked.Add(((Kit.Clock.NowMs - FakeLiveClock.T0) / 1000.0, body, ct));
                if (Up) return Task.FromResult(Session("ok-" + channelId, channel: channelId));
                if (!hangs) throw Problems.Dropped();
                var never = new TaskCompletionSource<TvPlaySession>();
                ct.Register(() => never.TrySetCanceled());
                return never.Task;
            };
        }
    }

    [Fact]
    public void AStartThatNeverAnswersHasADeadlineIsAskedAgainAndDoesNotHoldUpTheNextChannel()
    {
        var silent = new Silent(hangs: true);
        var kit = silent.Kit;
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(34_000);
        Assert.False(silent.Asked[0].Token.IsCancellationRequested);
        kit.Clock.Advance(12_500);
        Assert.True(silent.Asked[0].Token.IsCancellationRequested);
        Assert.Equal(["id-2", "id-2"], silent.Asked.Select(asked => asked.Body.AttemptId));
        Assert.Equal(new LiveRecovering("ch-a"), kit.Controller.State);
        silent.Up = true;
        kit.Controller.Watch("ch-b");
        kit.Clock.Flush();
        Assert.Equal("ch-b", kit.Playing.ChannelId);
    }

    [Fact]
    public void AStartIsAskedAgainFurtherApartForTenMinutesAlwaysAsTheSameStart()
    {
        var silent = new Silent(hangs: false) { Up = true };
        var kit = silent.Kit.On("ch-a");
        silent.Up = false;
        silent.Asked.Clear();
        kit.Controller.Watch("ch-b");
        kit.Clock.Advance(9 * 60_000);
        Assert.Equal([0d, 1, 3, 7, 15, 30, 45], silent.Asked.Take(7).Select(asked => asked.Seconds));
        // The server takes a repeat only when it says the same.
        Assert.Single(silent.Asked.Select(asked => asked.Body).Distinct());
        Assert.Equal("ok-ch-a", silent.Asked[0].Body.ReplaceSessionId);
        Assert.Equal(new LiveRecovering("ch-b"), kit.Controller.State);

        kit.Clock.Advance(2 * 60_000);
        var count = silent.Asked.Count;
        kit.Clock.Advance(30 * 60_000);
        Assert.Equal(count, silent.Asked.Count);
        Assert.Equal(new LiveRefused("ch-b", new(LiveRefusalKind.Unreachable)), kit.Controller.State);
        // The player has given up, so nothing is kept alive behind it.
        Assert.Contains("ok-ch-a", kit.Stops);
        silent.Up = true;
        kit.Controller.Retry();
        kit.Clock.Flush();
        Assert.Equal("ch-b", kit.Playing.ChannelId);
    }

    [Fact]
    public void AStartGoesOutAtOnceWhenTheNetworkIsBack()
    {
        var silent = new Silent(hangs: false);
        silent.Kit.Controller.Watch("ch-a");
        silent.Kit.Clock.Advance(16_000);
        var count = silent.Asked.Count;
        silent.Up = true;
        silent.Kit.Controller.NetworkBack();
        silent.Kit.Clock.Flush();
        Assert.Equal(count + 1, silent.Asked.Count);
        Assert.Equal("ch-a", silent.Kit.Playing.ChannelId);
    }

    [Fact]
    public void BringsTheChannelBackByItselfAfterTheServerHasBeenAway()
    {
        var silent = new Silent(hangs: false) { Up = true };
        var kit = silent.Kit.On("ch-a");
        silent.Up = false;
        kit.Controller.SessionEnded("ok-ch-a", "server_stopping");
        kit.Clock.Advance(20_000);
        Assert.Equal(new LiveRecovering("ch-a"), kit.Controller.State);
        silent.Up = true;
        kit.Clock.Advance(15_000);
        Assert.Equal("ch-a", kit.Playing.ChannelId);
    }

    [Fact]
    public void StartsAnewWhenTheSessionItMadeRanOutBeforeItsAnswerGotThroughButNotForEver()
    {
        var kit = new LiveKit();
        kit.OnStart = (channelId, _, _) => kit.Starts.Count switch
        {
            1 => throw Problems.Dropped(),
            2 => Over("ran-out", "expired"),
            _ => Task.FromResult(Session("s", channel: channelId)),
        };
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(15_000);
        Assert.Equal("s", kit.Playing.Session.Id);
        Assert.NotEqual(kit.Starts[1].Body.AttemptId, kit.Starts[2].Body.AttemptId);
        Assert.Empty(kit.Seen.OfType<LiveRefused>());

        var dead = new LiveKit();
        dead.OnStart = (_, _, _) => dead.Starts.Count % 2 == 1 ? throw Problems.Dropped() : Over("s-" + dead.Starts.Count, "expired");
        dead.Controller.Watch("ch-a");
        dead.Clock.Advance(60 * 60_000);
        Assert.InRange(dead.Starts.Count, 2, 59);
        Assert.IsType<LiveRefused>(dead.Controller.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStartIsNotAskedAgainAfterAnAnswerThatStaysTheSame(bool ownerChanged)
    {
        var kit = new LiveKit { OnStart = (_, _, _) => throw (ownerChanged ? (Exception)new TvPlayOwnerChangedException() : new ApiException("unknown", "a proxy", 403)) };
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(60_000);
        Assert.Single(kit.Starts);
        Assert.Equal(LiveRefusalKind.Error, kit.Refused.Refusal.Kind);
    }

    [Fact]
    public void AHungStartDoesNotHoldThePlayerUpAfterLeavingAndWhatItMadeIsStopped()
    {
        var hung = new TaskCompletionSource<TvPlaySession>();
        var kit = new LiveKit();
        kit.OnStart = (channelId, _, _) => kit.Starts.Count == 1 ? hung.Task : Task.FromResult(Session("ok-" + channelId, channel: channelId));
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        kit.Controller.Leave();
        kit.On("ch-b");
        hung.SetResult(Session("made-by-the-hung-start"));
        kit.Clock.Flush();
        Assert.Equal(["made-by-the-hung-start"], kit.Stops);
        Assert.Equal("ch-b", kit.Playing.ChannelId);
    }

    [Fact]
    public void KeepsTheHeartbeatUnseenWithAHealthyPictureAndSendsNoneWhileOffline()
    {
        var kit = new LiveKit { Hidden = true }.On("ch-a");
        kit.Clock.Advance(31_000);
        Assert.Equal(2, kit.Beats.Count);
        (kit.Hidden, kit.Offline) = (false, true);
        kit.Clock.Advance(60_000);
        Assert.Equal(2, kit.Beats.Count);
        kit.Offline = false;
        kit.Clock.Advance(16_000);
        Assert.Equal(3, kit.Beats.Count);
    }

    [Fact]
    public void DoesNotStartANewSessionUnseenWithoutAPictureButBringsOneThatWasRunningBack()
    {
        var kit = new LiveKit { Hidden = true }.On("ch-a");
        kit.Controller.SessionEnded("session-1", "expired");
        kit.Clock.Advance(120_000);
        Assert.Single(kit.Starts);
        kit.Hidden = false;
        kit.Clock.Advance(2_500);
        Assert.Equal("session-2", kit.Playing.Session.Id);

        var running = new LiveKit { Hidden = true }.On("ch-a");
        running.Controller.PlaybackRunning();
        running.Controller.SessionEnded("session-1", "expired");
        running.Clock.Flush();
        Assert.Equal("session-2", running.Playing.Session.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GivesASessionUpAfterTenMinutesUnseen(bool playerFailed)
    {
        var kit = new LiveKit().On("ch-a");
        kit.Hidden = true;
        if (playerFailed) kit.Controller.PlayerFailed();
        else
        {
            kit.OnStart = (_, _, _) => throw Problems.Dropped();
            kit.Controller.Watch("ch-b");
        }
        kit.Clock.Advance(9 * 60_000);
        Assert.Empty(kit.Stops);
        kit.Clock.Advance(70_000);
        Assert.Equal(["session-1"], kit.Stops);
        Assert.Equal(LiveRefusalKind.Unreachable, kit.Refused.Refusal.Kind);
        var beats = kit.Beats.Count;
        kit.Clock.Advance(3 * 60 * 60_000);
        Assert.Equal(beats, kit.Beats.Count);
    }

    [Fact]
    public void TheNetworkComingBackDoesNotCutAWaitShortThatTheServerAskedFor()
    {
        var refused = new LiveKit { OnStart = (_, _, _) => throw Problems.Of(503, "dependency_unavailable", retryAfter: 300) };
        refused.Controller.Watch("ch-a");
        refused.Clock.Advance(60_000);
        Assert.Equal(FakeLiveClock.T0 + 300_000, refused.Refused.Refusal.RetryAtMs);
        refused.Controller.NetworkBack();
        refused.Clock.Advance(230_000);
        Assert.Single(refused.Starts);
        refused.Clock.Advance(11_000);
        Assert.Equal(2, refused.Starts.Count);

        var busy = new LiveKit { OnRead = _ => throw Problems.Of(503, "dependency_unavailable", retryAfter: 60) }.On("ch-a");
        busy.Controller.PlayerFailed();
        busy.Clock.Advance(2_000);
        busy.Controller.NetworkBack();
        busy.Clock.Flush();
        Assert.Single(busy.Reads);
    }

    [Fact]
    public void WaitsLongerEachTimeAChannelIsStoppedForNotBecomingReady()
    {
        var at = new List<long>();
        var kit = new LiveKit { OnRead = id => Task.FromResult(Session(id, "starting")) };
        kit.OnStart = (_, _, _) =>
        {
            at.Add(kit.Clock.NowMs);
            return Task.FromResult(Session("s", "starting"));
        };
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(5 * 60_000);
        var gaps = at.Zip(at.Skip(1), (before, after) => after - before).ToArray();
        Assert.True(gaps.Length >= 2 && gaps[1] > gaps[0] + 5_000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SendsNoStartAtAllWhenTheViewerLeftBeforeTheRequestWentOut(bool failed)
    {
        var ready = new TaskCompletionSource<string>();
        var kit = new LiveKit { OnInstallation = () => failed ? throw Problems.Dropped() : ready.Task };
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        kit.Controller.Leave();
        ready.SetResult("install-1");
        kit.Clock.Advance(15_000);
        Assert.Empty(kit.Starts);
        kit.OnInstallation = () => Task.FromResult("install-1");
        kit.On("ch-b");
    }

    [Fact]
    public void CountsAChannelsTimeToBecomeReadyFromItsOwnStart()
    {
        var first = new TaskCompletionSource<TvPlaySession>();
        var kit = new LiveKit();
        kit.OnStart = (channelId, _, _) => kit.Starts.Count == 1 ? first.Task : Task.FromResult(Session("b", "starting", channel: channelId));
        kit.OnRead = id => Task.FromResult(Session(id, kit.Clock.NowMs - FakeLiveClock.T0 < 34_000 ? "starting" : "ready"));
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        kit.Controller.Watch("ch-b");
        kit.Clock.Advance(34_000);
        first.SetResult(Session("a"));
        kit.Clock.Advance(1_500);
        Assert.Equal("ch-b", kit.Playing.ChannelId);
    }

    [Fact]
    public void ReadsASessionWhosePlayerFailedBeforeLoadingItAgainOnTheWayBackToIt()
    {
        var kit = new LiveKit { OnRead = id => Over(id, "ingest_ended") };
        kit.OnStart = (channelId, _, _) => kit.Starts.Count == 2 ? throw Problems.Limit(null) : Task.FromResult(Session($"session-{kit.Starts.Count}", channel: channelId));
        kit.On("ch-a");
        kit.Controller.PlayerFailed();
        kit.Controller.Watch("ch-b");
        kit.Clock.Flush();
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(50);
        // Not the stale "ready" it held: the read says the session is over, and a new one starts.
        Assert.Contains("session-1", kit.Reads);
        Assert.Equal(3, kit.Starts.Count);
    }

    // --- follow-ups

    [Fact]
    public void AHeartbeatThatNeverAnswersIsGivenUpAndTheNextOnesAreStillSent()
    {
        var kit = new LiveKit { OnBeat = _ => new TaskCompletionSource<TvPlaySession>().Task }.On("ch-a");
        kit.Clock.Advance(5 * 60_000);
        Assert.True(kit.Beats.Count >= 10);
        Assert.True(kit.Beats[0].Token.IsCancellationRequested);
        Assert.IsType<LivePlaying>(kit.Controller.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TakesALateFirstAnswerAndNeverStopsTheSessionItsOwnRepeatAdopted(bool repeatAnswers)
    {
        var first = new TaskCompletionSource<TvPlaySession>();
        var kit = new LiveKit();
        kit.OnStart = (_, _, _) => kit.Starts.Count == 1 ? first.Task
            : repeatAnswers ? Task.FromResult(Session("s-same")) : new TaskCompletionSource<TvPlaySession>().Task;
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(40_000);
        first.SetResult(Session("s-same"));
        kit.Clock.Advance(6_000);
        Assert.Equal("s-same", kit.Playing.Session.Id);
        Assert.Empty(kit.Stops);
    }

    [Fact]
    public void AStreamSetUpAnewUnderARunningSessionIsWaitedForHoweverLongItHasBeenWatched()
    {
        var kit = new LiveKit().On("ch-a");
        kit.OnRead = id => Task.FromResult(Session(id, kit.Reads.Count < 4 ? "starting" : "ready"));
        kit.Clock.Advance(60_000);
        kit.Controller.PlayerFailed();
        kit.Clock.Advance(1_300);
        Assert.IsType<LiveStarting>(kit.Controller.State);
        kit.Clock.Advance(4_000);
        Assert.Equal("session-1", kit.Playing.Session.Id);
        Assert.Empty(kit.Stops);
    }

    [Fact]
    public void DoesNotKeepTheChannelTheyLeftAliveForGood()
    {
        var kit = new LiveKit().On("ch-a");
        kit.Controller.Unsettled("ch-b");
        kit.Clock.Advance(60_000);
        kit.Controller.Unsettled("ch-b");
        Assert.Empty(kit.Stops);
        kit.Clock.Advance(2 * 60_000 + 2_000);
        Assert.Equal(["session-1"], kit.Stops);
        Assert.IsType<LiveIdle>(kit.Controller.State);
    }

    [Theory]
    [InlineData("ch-a")]
    [InlineData("ch-b")]
    public void KeepsItWhenTheViewerComesBackOrTheNextChannelTurnsOutToBeLive(string next)
    {
        var kit = new LiveKit().On("ch-a");
        kit.Controller.Unsettled("ch-b");
        kit.Clock.Advance(60_000);
        kit.Controller.Watch(next);
        kit.Clock.Advance(5 * 60_000);
        Assert.Empty(kit.Stops);
        Assert.Equal(next, kit.Playing.ChannelId);
    }

    [Fact]
    public void DoesNotStartTheChannelTheyLeftAgainWhenItsSessionEnds()
    {
        var kit = new LiveKit().On("ch-a");
        kit.Controller.Unsettled("ch-b");
        kit.Controller.SessionEnded("session-1", "ingest_ended");
        kit.Clock.Advance(5 * 60_000);
        Assert.Single(kit.Starts);
        Assert.IsType<LiveIdle>(kit.Controller.State);
    }

    [Fact]
    public void AHeartbeatThatSaysTheStreamIsSetUpAnewCountsTheTimeToBecomeReadyFromThen()
    {
        var kit = new LiveKit { OnRead = id => Task.FromResult(Session(id, "starting")) };
        kit.OnStart = (channelId, _, _) => kit.Starts.Count == 2 ? throw Problems.Limit(null) : Task.FromResult(Session($"session-{kit.Starts.Count}", channel: channelId));
        kit.OnBeat = id => Task.FromResult(Session(id, kit.Beats.Count >= 4 ? "starting" : "ready"));
        kit.On("ch-a");
        kit.Clock.Advance(61_000);
        kit.Controller.Watch("ch-b");
        kit.Clock.Flush();
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(3_000);
        // Waited for, not given up at once as a channel that never started.
        Assert.Empty(kit.Stops);
        Assert.Equal("ch-a", Assert.IsType<LiveStarting>(kit.Controller.State).ChannelId);
    }

    [Fact]
    public void TheStallsAHeartbeatTellsOfAreTheSessionsAndStartOverWithTheNext()
    {
        var kit = new LiveKit().On("ch-a");
        kit.Controller.Stalled(new(3_000, true));
        kit.Controller.Stalled(new(2_000, false));
        kit.Controller.Stalled(new(4_000, true));
        kit.Clock.Advance(20_000);
        Assert.Equal(new TvPlayStalls(2, 9_000), kit.Beats[^1].Stalls);
        kit.On("ch-b");
        Assert.Equal(new TvPlayStalls(0, 0), kit.Controller.Stalls);
    }
}
