using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;
using static SiloPlayer.Tests.LiveTv.LiveKit;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>Ported from the WebUI's <c>liveSession.test.ts</c>, which is the specification of this class.</summary>
public sealed class LiveSessionControllerTests
{
    // --- starting a live channel

    [Fact]
    public void ADirectSessionPlaysOnlyOnceItsStreamAddressArrivesAndKeepsItsHeartbeats()
    {
        var kit = new LiveKit(new DirectCapabilities())
        {
            OnStart = (_, _, _) => Task.FromResult(Direct("s") with { StreamUrl = null }),
            OnRead = id => Task.FromResult(Direct(id)),
            OnBeat = id => Task.FromResult(Direct(id)),
        };
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(999);
        Assert.IsType<LiveStarting>(kit.Controller.State);
        kit.Clock.Advance(1);
        Assert.Equal(Direct("s").StreamUrl, kit.Playing.Session.MediaUrl);
        var load = kit.Playing.LoadKey;
        kit.Clock.Advance(31_000);
        Assert.Equal(2, kit.BeatsOf("s"));
        Assert.Equal(load, kit.Playing.LoadKey);
    }

    [Fact]
    public void AnOlderNodeGetsOneNewAttemptWithoutDirectAndKeepsHevc()
    {
        var forms = new DirectCapabilities();
        var kit = new LiveKit(forms);
        kit.OnStart = (channel, _, _) => kit.Starts.Count == 1
            ? throw Problems.Of(422, "validation_failed") : Task.FromResult(Session("hls", channel: channel));
        kit.On("ch-a");
        Assert.Equal(2, kit.Starts.Count);
        Assert.True(kit.Starts[0].Body.ClientCapabilities.ContainsKey("direct"));
        Assert.False(kit.Starts[1].Body.ClientCapabilities.ContainsKey("direct"));
        Assert.True(kit.Starts[1].Body.ClientCapabilities.ContainsKey("video_codecs"));
        Assert.NotEqual(kit.Starts[0].Body.AttemptId, kit.Starts[1].Body.AttemptId);
        Assert.Equal(1, forms.Invalidations);
        Assert.Equal(0, forms.HevcFailures);
        Assert.Empty(kit.Seen.OfType<LiveRefused>());
        kit.On("ch-b");
        Assert.True(kit.Starts[^1].Body.ClientCapabilities.ContainsKey("direct"));
    }

    [Fact]
    public void ASourceRefusalIsFinalEvenWhenThePlayerTakesDirect()
    {
        var kit = new LiveKit(new DirectCapabilities()) { OnStart = (_, _, _) => throw Problems.Of(422, "tv_source_refused") };
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(60_000);
        Assert.Single(kit.Starts);
        Assert.Equal(LiveRefusalKind.SourceRefused, kit.Refused.Refusal.Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMissingStreamRouteOrNoDirectPictureReplacesItUntilTheNextPick(bool missingRoute)
    {
        var forms = new DirectCapabilities();
        var kit = new LiveKit(forms);
        kit.OnStart = (channel, body, _) => Task.FromResult(body.ClientCapabilities.ContainsKey("direct")
            ? Direct($"s{kit.Starts.Count}", channel) : Session($"s{kit.Starts.Count}", channel: channel));
        kit.On("ch-a");
        kit.Controller.PlayerFailed(noPicture: !missingRoute, directUnavailable: missingRoute);
        kit.Clock.Flush();
        Assert.Equal("s1", kit.Starts[1].Body.ReplaceSessionId);
        Assert.False(kit.Playing.Session.IsDirect);
        Assert.Equal(missingRoute ? 1 : 0, forms.Invalidations);
        Assert.Equal(0, forms.HevcFailures);
        kit.Controller.SessionEnded("s2", "upstream_lost");
        kit.Clock.Flush();
        Assert.False(kit.Starts[2].Body.ClientCapabilities.ContainsKey("direct"));
        kit.On("ch-b").On("ch-a");
        Assert.True(kit.Playing.Session.IsDirect);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AChangeReleasesImmediatelyAndARefusalStartsThePreviousChannelAnew(bool direct, bool supported)
    {
        var kit = new LiveKit(new DirectCapabilities { SupportsDirect = supported });
        kit.OnStart = (channel, _, _) => channel == "ch-b" ? throw Problems.Limit("source")
            : Task.FromResult(direct ? Direct($"s{kit.Starts.Count}") : Session($"s{kit.Starts.Count}"));
        kit.On("ch-a");
        kit.Controller.Unsettled("ch-b");
        Assert.Equal(["s1"], kit.Releases);
        kit.Controller.SessionEnded("s1", "stopped");
        kit.Controller.Watch("ch-b");
        kit.Clock.Flush();
        Assert.Null(kit.Starts[1].Body.ReplaceSessionId);
        Assert.Equal("ch-a", kit.Refused.BackTo);
        kit.On("ch-a");
        Assert.Equal("s3", kit.Playing.Session.Id);
        Assert.Empty(kit.Reads);
        Assert.Equal(["s1"], kit.Stops);
    }

    [Fact]
    public void ANewChannelWaitsForTheReleaseAndAQuickReturnNeverResumesAStoppedSession()
    {
        var release = new TaskCompletionSource();
        var kit = new LiveKit(new DirectCapabilities()) { OnStop = () => release.Task }.On("ch-a");
        kit.Controller.Unsettled("ch-b");
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        Assert.Single(kit.Starts);
        release.SetResult();
        kit.Clock.Flush();
        Assert.Equal("session-2", kit.Playing.Session.Id);
        Assert.Null(kit.Starts[^1].Body.ReplaceSessionId);
    }

    [Fact]
    public void AStartingChannelCanAnswerAtOnceAndTheNextReadThenWaitsASecond()
    {
        var kit = new LiveKit(new DirectCapabilities { HoldsReads = true })
        {
            OnStart = (_, _, _) => Task.FromResult(Session("s", "starting")),
        };
        var pending = new TaskCompletionSource<TvPlaySession>();
        kit.OnRead = id => kit.Reads.Count == 1 ? Task.FromResult(Session(id, "starting")) : pending.Task;
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(999);
        Assert.Equal(10, Assert.Single(kit.ReadOptions).Wait);
        kit.Clock.Advance(1);
        Assert.Equal([10, 10], kit.ReadOptions.Select(read => read.Wait));
        kit.Clock.Advance(750);
        kit.OnRead = id => Task.FromResult(Direct(id));
        pending.SetResult(Session("s", "starting"));
        kit.Clock.Flush();
        Assert.True(kit.Playing.Session.IsDirect);
        Assert.Equal(3, kit.Reads.Count);
    }

    [Fact]
    public void ARefusedHeldReadTurnsIntoNormalPollingForThisSessionOnly()
    {
        var kit = new LiveKit(new DirectCapabilities { HoldsReads = true })
        {
            OnStart = (channel, _, _) => Task.FromResult(Session(channel, "starting", channel: channel)),
        };
        kit.OnRead = id => kit.Reads.Count == 1 ? throw Problems.Of(422, "validation_failed") : Task.FromResult(Session(id, channel: id));
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(999);
        Assert.Single(kit.Reads);
        kit.Clock.Advance(1);
        kit.On("ch-b");
        Assert.Equal([10, null, 10], kit.ReadOptions.Select(read => read.Wait));
    }

    [Fact]
    public void ANewReadAndLeavingEachCancelThePreviousHeldRead()
    {
        var kit = new LiveKit(new DirectCapabilities { HoldsReads = true })
        {
            OnStart = (_, _, _) => Task.FromResult(Session("s", "starting")),
            OnRead = _ => new TaskCompletionSource<TvPlaySession>().Task,
        };
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        kit.Controller.SessionEnded("s", "expired");
        Assert.True(kit.ReadOptions[0].Token.IsCancellationRequested);
        Assert.False(kit.ReadOptions[1].Token.IsCancellationRequested);
        kit.Controller.Leave();
        Assert.True(kit.ReadOptions[1].Token.IsCancellationRequested);
    }

    [Fact]
    public void StartsASessionAndHandsOutItsAddressOnceItIsReady()
    {
        var kit = new LiveKit(maxTimeshift: 0);
        kit.Controller.Watch("ch-a");
        Assert.Equal("ch-a", Assert.IsType<LiveStarting>(kit.Controller.State).ChannelId);
        kit.Clock.Flush();
        Assert.Equal("/api/v2/tv/live/s/grant-session-1/master.m3u8", kit.Playing.Session.MasterUrl);
        var body = kit.Starts.Single().Body;
        Assert.Equal(("install-1", "id-1", "id-2", (string?)null, (int?)0),
            (body.InstallationId, body.PlayerInstanceId, body.AttemptId, body.ReplaceSessionId, body.MaxTimeshiftWindowSeconds));
        Assert.Empty(body.ClientCapabilities);
    }

    [Fact]
    public void ReadsAStartingSessionUntilItIsReadyAndGivesNoAddressBefore()
    {
        var kit = new LiveKit { OnStart = (_, _, _) => Task.FromResult(Session("s", "starting")) };
        kit.OnRead = id => Task.FromResult(Session(id, kit.Reads.Count < 3 ? "starting" : "ready"));
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(2_000);
        Assert.IsType<LiveStarting>(kit.Controller.State);
        kit.Clock.Advance(1_000);
        Assert.Single(kit.Seen.OfType<LivePlaying>());
        Assert.Equal("s", kit.Playing.Session.Id);
    }

    [Fact]
    public void GivesUpAChannelThatNeverBecomesReadyStopsItAndTriesAgainLater()
    {
        var kit = new LiveKit
        {
            OnStart = (_, _, _) => Task.FromResult(Session("session-1", "starting")),
            OnRead = id => Task.FromResult(Session(id, "starting")),
        };
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(LiveSessionRules.StartGiveUpMs + 2_000);
        Assert.Equal(LiveRefusalKind.Unavailable, kit.Refused.Refusal.Kind);
        Assert.Contains("session-1", kit.Stops);
        kit.Clock.Advance(6_000);
        Assert.Equal(2, kit.Starts.Count);
    }

    [Fact]
    public void RepeatsAStartWhoseAnswerWasLostWithTheSameAttemptId()
    {
        var kit = new LiveKit();
        kit.OnStart = (_, _, _) => kit.Starts.Count == 1 ? throw Problems.Dropped() : Task.FromResult(Session("s"));
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(1_500);
        Assert.Equal("s", kit.Playing.Session.Id);
        Assert.Equal(["id-2", "id-2"], kit.Starts.Select(start => start.Body.AttemptId));
    }

    [Fact]
    public void MakesANewAttemptIdAfterARefusalAndDoesNotAskAFullLimitAgainByItself()
    {
        var kit = new LiveKit();
        kit.OnStart = (_, _, _) => kit.Starts.Count == 1 ? throw Problems.Limit("source") : Task.FromResult(Session("s"));
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        Assert.Equal(new LiveRefusal(LiveRefusalKind.StreamLimit, LiveStreamLimit.Source), kit.Refused.Refusal);
        kit.Clock.Advance(120_000);
        Assert.Single(kit.Starts);
        kit.Controller.Retry();
        kit.Clock.Flush();
        Assert.Equal("s", kit.Playing.Session.Id);
        Assert.NotEqual(kit.Starts[0].Body.AttemptId, kit.Starts[1].Body.AttemptId);
    }

    [Fact]
    public void SaysAChannelCannotBePlayedAndNeverAsksAgainByItself()
    {
        var kit = new LiveKit { OnStart = (_, _, _) => throw Problems.Of(422, "tv_unsupported_source") };
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        Assert.Equal(LiveRefusalKind.Unsupported, kit.Refused.Refusal.Kind);
        Assert.Equal(["ch-a"], kit.Unsupported);
        kit.Clock.Advance(300_000);
        Assert.Single(kit.Starts);
    }

    [Fact]
    public void WaitsAsLongAsTheServerAsksWhenTheSourceCannotBeReachedThenStartsAnew()
    {
        var kit = new LiveKit();
        kit.OnStart = (_, _, _) => kit.Starts.Count == 1 ? throw Problems.Of(503, "dependency_unavailable", retryAfter: 20) : Task.FromResult(Session("s"));
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(19_000);
        Assert.Equal(LiveRefusalKind.Unavailable, kit.Refused.Refusal.Kind);
        Assert.Single(kit.Starts);
        kit.Clock.Advance(1_500);
        Assert.Equal("s", kit.Playing.Session.Id);
        Assert.NotEqual(kit.Starts[0].Body.AttemptId, kit.Starts[1].Body.AttemptId);
    }

    [Theory]
    [InlineData("not_found", 404, LiveRefusalKind.NotFound)]
    [InlineData("capability_disabled", 409, LiveRefusalKind.Disabled)]
    [InlineData("capability_unsupported", 501, LiveRefusalKind.Disabled)]
    [InlineData("permission_denied", 403, LiveRefusalKind.Denied)]
    [InlineData("tv_stream_stopped", 409, LiveRefusalKind.Stopped)]
    [InlineData("tv_source_refused", 422, LiveRefusalKind.SourceRefused)]
    [InlineData("idempotency_conflict", 409, LiveRefusalKind.Error)]
    [InlineData("internal_error", 500, LiveRefusalKind.Error)]
    public void ReadsAProblemOnceAndLeavesTheNextTryToTheViewer(string type, int status, LiveRefusalKind kind)
    {
        var kit = new LiveKit { OnStart = (_, _, _) => throw Problems.Of(status, type) };
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(30 * 60_000);
        Assert.Equal(kind, kit.Refused.Refusal.Kind);
        Assert.Single(kit.Starts);
    }

    [Fact]
    public void ARepeatingClipIsSaidAndNotStartedAgainByItself()
    {
        var kit = new LiveKit { OnStart = (_, _, _) => throw Problems.Of(503, "dependency_unavailable", "repeating_clip", 30) };
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(30 * 60_000);
        Assert.Equal(LiveRefusalKind.RepeatingClip, kit.Refused.Refusal.Kind);
        Assert.Single(kit.Starts);
    }

    [Fact]
    public void AnotherInstallationIsReadOnceMoreAndThenRefused()
    {
        var kit = new LiveKit { OnStart = (_, _, _) => throw Problems.Of(409, "installation_changed") };
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(60_000);
        Assert.Equal(LiveRefusalKind.Error, kit.Refused.Refusal.Kind);
        Assert.Equal(2, kit.Starts.Count);
        Assert.NotEqual(kit.Starts[0].Body.AttemptId, kit.Starts[1].Body.AttemptId);
        kit.OnStart = (_, _, _) => Task.FromResult(Session("s"));
        kit.Controller.Retry();
        kit.Clock.Flush();
        Assert.Equal("s", kit.Playing.Session.Id);
    }

    [Fact]
    public void ASessionWithoutAnAddressIsNotHandedToThePlayer()
    {
        var kit = new LiveKit { OnStart = (_, _, _) => Task.FromResult(Session("s") with { MasterUrl = null }) };
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        Assert.IsType<LiveStarting>(kit.Controller.State);
        kit.Clock.Advance(1_000);
        Assert.NotNull(kit.Playing.Session.MasterUrl);
    }

    // --- switching channels

    [Fact]
    public void ASwitchNamesTheSessionItReplacesAndKeepsOnePlayerId()
    {
        var kit = new LiveKit().On("ch-a").On("ch-b");
        Assert.Equal(("ch-b", "session-1", "id-1"), (kit.Starts[1].ChannelId, kit.Starts[1].Body.ReplaceSessionId, kit.Starts[1].Body.PlayerInstanceId));
        Assert.NotEqual(kit.Starts[0].Body.AttemptId, kit.Starts[1].Body.AttemptId);
        // The server ended the old session itself: no stop is sent for it.
        Assert.Empty(kit.Stops);
    }

    [Fact]
    public void StopsWhatAStartMadeWhenTheViewerHasAlreadyLeft()
    {
        var answer = new TaskCompletionSource<TvPlaySession>();
        var kit = new LiveKit { OnStart = (_, _, _) => answer.Task };
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        kit.Controller.Leave();
        answer.SetResult(Session("late"));
        kit.Clock.Flush();
        Assert.IsType<LiveIdle>(kit.Controller.State);
        Assert.Equal(["late"], kit.Stops);
    }

    // --- a running session

    [Fact]
    public void HeartbeatsAtTheIntervalTheSessionGivesSayingWhetherItIsPaused()
    {
        var kit = new LiveKit().On("ch-a");
        kit.Clock.Advance(15_000);
        kit.Controller.SetPaused(true);
        kit.Clock.Advance(15_000);
        Assert.Equal([("session-1", false), ("session-1", true)], kit.Beats.Select(beat => (beat.Id, beat.Paused)));
    }

    [Fact]
    public void StopsTheSessionAndItsHeartbeatWhenTheViewerLeavesAndOnlyOnce()
    {
        var kit = new LiveKit().On("ch-a");
        kit.Controller.Leave();
        kit.Controller.Leave();
        kit.Clock.Advance(60_000);
        Assert.Equal(["session-1"], kit.Stops);
        Assert.Empty(kit.Beats);
        Assert.IsType<LiveIdle>(kit.Controller.State);
    }

    [Theory]
    [InlineData("heartbeat")]
    [InlineData("event")]
    [InlineData("player")]
    public void KeepsAPausedPictureWhenItsSessionRanOutUntilTheViewerPlaysIt(string from)
    {
        var kit = new LiveKit { OnRead = id => Over(id, "expired") }.On("ch-a");
        var before = kit.Playing;
        kit.Controller.SetPaused(true);
        if (from == "heartbeat") kit.OnBeat = id => Over(id, "expired");
        else if (from == "event") kit.Controller.SessionEnded("session-1", "expired");
        else kit.Controller.PlayerFailed();
        kit.Clock.Advance(30 * 60_000);
        // The same load: the player on screen is the one the viewer paused.
        Assert.True(kit.Playing.Resting);
        Assert.Equal(before.LoadKey, kit.Playing.LoadKey);
        Assert.Single(kit.Starts);
        kit.Controller.Retry();
        kit.Clock.Advance(10);
        Assert.Equal("session-2", kit.Playing.Session.Id);
        Assert.False(kit.Playing.Resting);
        Assert.Empty(kit.Seen.OfType<LiveEnded>());
    }

    [Fact]
    public void StartsANewSessionInPlaceOfAPausedOneThatLivesWhenItsPlayerHadFailed()
    {
        var kit = new LiveKit().On("ch-a");
        kit.Controller.SetPaused(true);
        kit.Controller.PlayerFailed();
        kit.Clock.Advance(60_000);
        Assert.True(kit.Playing.Resting);
        // It is still this player's, and still paused.
        Assert.Equal(("session-1", true), (kit.Beats[^1].Id, kit.Beats[^1].Paused));
        kit.Controller.Retry();
        kit.Clock.Flush();
        Assert.Equal("session-2:2", kit.Playing.LoadKey);
        Assert.Equal("session-1", kit.Starts[1].Body.ReplaceSessionId);
    }

    [Theory]
    [InlineData("ingest_ended")]
    [InlineData("server_stopping")]
    [InlineData("source_changed")]
    [InlineData("stopped_by_admin")]
    [InlineData("access_changed")]
    [InlineData("repeating_clip")]
    [InlineData("outranked")]
    [InlineData("unsupported_source")]
    [InlineData("replaced")]
    public void KeepsAPausedPictureHoweverItsSessionEnded(string reason)
    {
        var kit = new LiveKit().On("ch-a");
        kit.Controller.SetPaused(true);
        kit.Controller.SessionEnded("session-1", reason);
        kit.Clock.Advance(60_000);
        Assert.True(kit.Playing.Resting);
        Assert.Single(kit.Starts);
        kit.Controller.Retry();
        kit.Clock.Flush();
        Assert.Equal("session-2:2", kit.Playing.LoadKey);
    }

    [Fact]
    public void ReadsWhyASessionEndedWhenAHeartbeatSaysItIsOver()
    {
        var kit = new LiveKit { OnBeat = _ => throw Problems.Of(410, "tv_session_ended"), OnRead = id => Over(id, "access_changed") }.On("ch-a");
        kit.Clock.Advance(15_000);
        Assert.Equal(new LiveEnded("ch-a", "access_changed"), kit.Controller.State);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("ingest_ended")]
    [InlineData("upstream_lost")]
    [InlineData("server_stopping")]
    public void StartsAgainByItselfWithANewAttempt(string reason)
    {
        var kit = new LiveKit().On("ch-a");
        kit.Controller.SessionEnded("session-1", reason);
        kit.Clock.Flush();
        Assert.Equal("session-2", kit.Playing.Session.Id);
        Assert.NotEqual(kit.Starts[0].Body.AttemptId, kit.Starts[1].Body.AttemptId);
        Assert.Null(kit.Starts[1].Body.ReplaceSessionId);
    }

    [Theory]
    [InlineData("access_changed")]
    [InlineData("profile_changed")]
    [InlineData("signed_out")]
    [InlineData("replaced")]
    [InlineData("stopped")]
    [InlineData("stopped_by_admin")]
    [InlineData("repeating_clip")]
    [InlineData("outranked")]
    [InlineData("a_reason_of_a_newer_server")]
    public void DoesNotStartAgainByItself(string reason)
    {
        var kit = new LiveKit().On("ch-a");
        // Not in the first seconds, when it could be this viewer's own change.
        kit.Clock.Advance(10_000);
        kit.Controller.SessionEnded("session-1", reason);
        kit.Clock.Advance(60_000);
        Assert.Equal(new LiveEnded("ch-a", reason), kit.Controller.State);
        Assert.Single(kit.Starts);
        Assert.Empty(kit.Stops);
    }

    [Fact]
    public void StopsStartingAgainWhenTheChannelKeepsEndingUnlessItPlayedForAWhile()
    {
        var kit = new LiveKit().On("ch-a");
        for (var round = 1; round <= 4; round++)
        {
            kit.Controller.SessionEnded($"session-{round}", "ingest_ended");
            kit.Clock.Flush();
        }
        Assert.Equal(new LiveEnded("ch-a", "ingest_ended"), kit.Controller.State);
        Assert.Equal(4, kit.Starts.Count);

        var steady = new LiveKit().On("ch-a");
        for (var round = 1; round <= 6; round++)
        {
            steady.Controller.PlaybackSettled(steady.Playing.LoadKey);
            steady.Controller.SessionEnded($"session-{round}", "ingest_ended");
            steady.Clock.Flush();
        }
        Assert.Equal("session-7", steady.Playing.Session.Id);
    }

    [Fact]
    public void TellsTheLineupToReloadWhenTheSourceWasChangedAndIgnoresAnotherPlayersEnd()
    {
        var kit = new LiveKit().On("ch-a");
        kit.Controller.SessionEnded("someone-else", "signed_out");
        Assert.IsType<LivePlaying>(kit.Controller.State);
        kit.Controller.SessionEnded("session-1", "source_changed");
        Assert.Equal(1, kit.LineupChanges);
        Assert.Equal(new LiveEnded("ch-a", "source_changed"), kit.Controller.State);
    }

    // --- quick channel changes

    [Fact]
    public void EveryStartOfQuickChangesEndsPlayingReplacedOrStopped()
    {
        var pending = new List<(string ChannelId, TvPlaySessionStart Body, Action Answer)>();
        var live = new HashSet<string>();
        var kit = new LiveKit();
        kit.OnStart = (channelId, body, _) =>
        {
            var answer = new TaskCompletionSource<TvPlaySession>();
            pending.Add((channelId, body, () =>
            {
                if (body.ReplaceSessionId != null) live.Remove(body.ReplaceSessionId);
                live.Add("s-" + channelId);
                answer.SetResult(Session("s-" + channelId, channel: channelId));
            }));
            return answer.Task;
        };
        void Answer(int index)
        {
            pending[index].Answer();
            kit.Clock.Flush();
            foreach (var stopped in kit.Stops) live.Remove(stopped);
        }
        kit.Controller.Watch("ch-x");
        kit.Clock.Flush();
        Answer(0);
        kit.Controller.Watch("ch-dead");
        kit.Clock.Advance(5_000);
        kit.Controller.Watch("ch-b");
        kit.Clock.Flush();
        // It goes out at once, though the one before has not answered.
        Assert.Equal(("ch-b", "s-ch-x"), (pending[2].ChannelId, pending[2].Body.ReplaceSessionId));
        Answer(2);
        Assert.Equal("ch-b", kit.Playing.ChannelId);
        Answer(1);
        Assert.Equal("ch-b", kit.Playing.ChannelId);
        Assert.Equal(["s-ch-b"], live);
    }

    [Fact]
    public void SettlesOnTheLastOfSeveralQuickPicksWithoutStartingTheOnesBetween()
    {
        var kit = new LiveKit { OnStart = (_, _, _) => new TaskCompletionSource<TvPlaySession>().Task };
        foreach (var channelId in new[] { "ch-a", "ch-b", "ch-c", "ch-d" })
        {
            kit.Controller.Watch(channelId);
            kit.Clock.Advance(100);
        }
        Assert.Equal("ch-d", Assert.IsType<LiveStarting>(kit.Controller.State).ChannelId);
        kit.Clock.Advance(300);
        Assert.Equal(["ch-a", "ch-d"], kit.StartedChannels);
    }

    // --- a player that cannot go on

    [Fact]
    public void WaitsBeforeItReadsTheSessionThenLoadsAgainWhenTheSessionLives()
    {
        var kit = new LiveKit().On("ch-a");
        var before = kit.Playing.LoadKey;
        kit.Controller.PlayerFailed();
        Assert.IsType<LiveRecovering>(kit.Controller.State);
        Assert.Empty(kit.Reads);
        kit.Clock.Advance(1_100);
        Assert.Single(kit.Reads);
        Assert.NotEqual(before, kit.Playing.LoadKey);
    }

    [Fact]
    public void DoesNotHammerAServerItCannotReachAndAfterTenMinutesItSaysSo()
    {
        var kit = new LiveKit().On("ch-a");
        kit.OnRead = _ => throw Problems.Dropped();
        kit.Controller.PlayerFailed();
        kit.Clock.Advance(20_000);
        Assert.InRange(kit.Reads.Count, 1, 4);
        kit.Clock.Advance(9 * 60_000);
        Assert.IsType<LiveRecovering>(kit.Controller.State);
        kit.Clock.Advance(2 * 60_000);
        Assert.Equal(LiveRefusalKind.Unreachable, kit.Refused.Refusal.Kind);
        Assert.Equal(["session-1"], kit.Stops);
        var (reads, beats) = (kit.Reads.Count, kit.Beats.Count);
        Assert.InRange(reads, 1, 45);
        kit.Clock.Advance(300_000);
        Assert.Equal((reads, beats), (kit.Reads.Count, kit.Beats.Count));
        // And when the server is back, the viewer's own try plays.
        kit.OnRead = id => Task.FromResult(Session(id));
        kit.Controller.Retry();
        kit.Clock.Flush();
        Assert.Equal("session-2", kit.Playing.Session.Id);
    }

    [Fact]
    public void BacksOffTheSameWayWhenTheSessionLivesAndThePlayerKeepsFailing()
    {
        var kit = new LiveKit().On("ch-a");
        for (var second = 0; second < 20; second++)
        {
            kit.Controller.PlayerFailed();
            kit.Clock.Advance(1_000);
        }
        Assert.InRange(kit.Seen.OfType<LivePlaying>().Select(state => state.LoadKey).Distinct().Count() - 1, 1, 4);
    }

    [Fact]
    public void StopsAChannelThatNeverPlaysDespiteSuccessfulHeartbeatsBetweenFailures()
    {
        var kit = new LiveKit().On("ch-a");
        for (var load = 0; load < 7; load++)
        {
            kit.Clock.Advance(100_000);
            kit.Controller.PlayerFailed();
        }
        Assert.NotEmpty(kit.Beats);
        Assert.Single(kit.Stops);
        Assert.Equal(LiveRefusalKind.Unreachable, kit.Refused.Refusal.Kind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WaitsAsLongAsTheServerAsksBeforeTheNextRead(bool problem)
    {
        var kit = new LiveKit().On("ch-a");
        kit.OnRead = id => kit.Reads.Count > 1 ? Task.FromResult(Session(id))
            : throw (problem ? Problems.Of(503, "dependency_unavailable", retryAfter: 12) : new SiloPlayer.Core.Api.ApiException("unknown", "a proxy", 503, null, 12));
        kit.Controller.PlayerFailed();
        kit.Clock.Advance(11_000);
        Assert.Single(kit.Reads);
        kit.Clock.Advance(3_000);
        Assert.IsType<LivePlaying>(kit.Controller.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AsksNothingWhileOfflineOrUnseenAndGoesOnWhenItIsBack(bool offline)
    {
        var kit = new LiveKit().On("ch-a");
        (kit.Offline, kit.Hidden) = (offline, !offline);
        kit.Controller.PlayerFailed();
        kit.Clock.Advance(60_000);
        Assert.Empty(kit.Reads);
        Assert.IsType<LiveRecovering>(kit.Controller.State);
        kit.Offline = kit.Hidden = false;
        kit.Controller.NetworkBack();
        kit.Clock.Flush();
        Assert.IsType<LivePlaying>(kit.Controller.State);
    }

    [Fact]
    public void StopsTryingADeadChannelAfterTenMinutesAndLeavesTheNextTryToTheViewer()
    {
        var kit = new LiveKit { OnStart = (_, _, _) => throw Problems.Of(503, "dependency_unavailable") };
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(30 * 60_000);
        Assert.Equal(new LiveRefusal(LiveRefusalKind.Unavailable), kit.Refused.Refusal);
        var made = kit.Starts.Count;
        Assert.InRange(made, 2, 14);
        kit.Clock.Advance(30 * 60_000);
        Assert.Equal(made, kit.Starts.Count);
    }

    [Fact]
    public void ANoPictureFailureOfHevcStartsAnewWithoutItInPlaceOfTheSessionThatFailed()
    {
        var capabilities = new Hevc();
        var kit = new LiveKit(capabilities);
        kit.OnStart = (channelId, body, _) => Task.FromResult(Session($"session-{kit.Starts.Count}", channel: channelId) with
        {
            Playback = System.Text.Json.JsonDocument.Parse($$$"""{"video":{"codec":"{{{(body.ClientCapabilities.Count > 0 ? "hevc" : "h264")}}}"}}""").RootElement,
        });
        kit.On("ch-a");
        kit.Controller.PlayerFailed(noPicture: true);
        kit.Clock.Flush();
        Assert.Equal(["ch-a"], capabilities.Failed);
        Assert.Empty(kit.Starts[1].Body.ClientCapabilities);
        Assert.Equal("session-1", kit.Starts[1].Body.ReplaceSessionId);
        Assert.False(kit.Playing.Session.IsHevc);
        // The same failure on H.264 is the session's to look into.
        kit.Controller.PlayerFailed(noPicture: true);
        Assert.IsType<LiveRecovering>(kit.Controller.State);
    }

    [Fact]
    public void ARefusalOfHevcAsksOnceForTheOtherForm()
    {
        var capabilities = new Hevc { AskOther = true };
        var kit = new LiveKit(capabilities);
        kit.OnStart = (channelId, body, _) => body.ClientCapabilities.Count > 0 ? throw Problems.Of(503, "dependency_unavailable") : Task.FromResult(Session("plain", channel: channelId));
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        Assert.Equal("plain", kit.Playing.Session.Id);
        Assert.Equal(2, kit.Starts.Count);
        Assert.Empty(kit.Seen.OfType<LiveRefused>());
    }

    private sealed class Hevc : ILiveCapabilityProvider
    {
        private bool _leftOut;
        public bool AskOther { get; init; }
        public List<string> Failed { get; } = [];
        public Task<IReadOnlyDictionary<string, object?>> ForStartAsync(string channelId, bool allowDirect = true) => Task.FromResult<IReadOnlyDictionary<string, object?>>(
            _leftOut ? new Dictionary<string, object?>() : new Dictionary<string, object?> { ["video_codecs"] = new[] { "hevc" } });
        public void HevcFailed(string channelId) { Failed.Add(channelId); _leftOut = true; }
        public LiveRefusal AfterRefusal(string channelId, LiveRefusal refusal, bool hevc)
        {
            if (!AskOther || !hevc) return refusal;
            _leftOut = true;
            return LiveRefusal.AskOther;
        }
    }
}
