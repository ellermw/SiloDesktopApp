using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>
/// Official silo-server #5512 (60ee51229): a session that expired while the player still plays (idle expiry after the PC
/// slept, a client stop, an unknown id) answers its session requests 404, and the player starts one replacement at its
/// position instead of reopening the dead URL or ending in an error. 503 keeps the same attempt; a typed final 410 still
/// leaves. A media 404, or a proxy's generic media 410, decides nothing by itself: it only prompts the owned check. The
/// player's own branch (PlayerService.RecoverInterruptedStreamCoreAsync) is driven natively by the expired-session-resume
/// fixture; these tests drive the manager calls it makes.
/// </summary>
public sealed class PlaybackExpiredSessionTests
{
    private const string Ended = "playback_session_ended";
    private const string PausedTimeout = "playback_session_paused_timeout";
    private const string Direct = "original_http";
    private const string Hls = "server_transcode_hls";

    // ---- The rules ----

    [Theory]
    [InlineData(404, "not_found", null, true)]
    [InlineData(404, "playback_session_not_found", null, true)]
    [InlineData(404, "unknown", null, true)] // A 404 without a body.
    [InlineData(404, "unknown", "playback_transport_superseded", false)]
    [InlineData(404, "playback_transport_superseded", null, false)]
    [InlineData(410, Ended, null, false)]
    [InlineData(410, PausedTimeout, null, false)]
    [InlineData(410, "unknown", null, false)] // A proxy node's generic 410.
    [InlineData(503, "dependency_unavailable", null, false)]
    [InlineData(500, "internal_error", null, false)]
    public void OnlyASessionRequests404SaysTheAttemptIsGone(int status, string code, string? problemType, bool missing)
    {
        var error = new ApiException(code, "Synthetic answer.", status) { ProblemType = problemType };
        Assert.Equal(missing, PlaybackSessionEndRules.IsSessionMissing(error));
    }

    [Fact]
    public void AProxysGenericMedia410AndANetworkFailureDecideNothing()
    {
        var proxyGone = new ApiException("unknown", "HTTP 410", 410);
        Assert.Null(PlaybackSessionEndRules.Classify(proxyGone));
        Assert.False(PlaybackSessionEndRules.IsSessionMissing(proxyGone));
        Assert.False(PlaybackSessionEndRules.IsSessionMissing(new HttpRequestException("Synthetic network failure.")));
        Assert.False(PlaybackSessionEndRules.IsSessionMissing(new TaskCanceledException()));
        Assert.False(PlaybackSessionEndRules.IsSessionMissing(null));
    }

    // ---- Progress first (unchanged) ----

    [Fact]
    public async Task ProgressFirstExpiryStillRaisesOneReconnectAfterThreeFailedReports()
    {
        var wire = new ExpiryWire();
        using var manager = Manager(wire);
        var failures = new ConcurrentQueue<string>();
        var ends = 0;
        manager.ProgressReportingFailed += failures.Enqueue;
        manager.SessionEnded += (_, _) => Interlocked.Increment(ref ends);
        await manager.StartSessionAsync(42, 0, forceStartPosition: true, audioTrackIndex: 1, subtitleTrackIndex: 1);
        wire.Expire("session-1");

        await WaitUntil(() => !failures.IsEmpty, TimeSpan.FromSeconds(40));
        await Task.Delay(300);
        Assert.Single(failures);
        Assert.Equal(0, Volatile.Read(ref ends));
        Assert.Null(Field(manager, "_progressTimer"));
        Assert.Equal(3, wire.ProgressStatuses("session-1").Count(status => status == 404));
        Assert.Empty(wire.ReplanBodies("session-1"));
        Assert.Single(wire.StartBodies);

        // The player's reconnect is the one replacement start, at its position with the same tracks.
        var replacement = await ReplaceLikeThePlayerAsync(manager, 40);
        await AssertOneReplacementAsync(wire, manager, replacement, 40, audio: 1, subtitle: 1);
    }

    // ---- Media first ----

    [Theory]
    [InlineData(200)]
    [InlineData(404)]
    [InlineData(410)]
    public async Task PreparedDirectRecoveryChecksTheAttemptWithoutProgressOrAControlSocket(int status)
    {
        var wire = new ExpiryWire();
        using var manager = Manager(wire);
        var ends = new ConcurrentQueue<PlaybackSessionEndReason>();
        manager.SessionEnded += (_, reason) => ends.Enqueue(reason);
        var session = await manager.StartSessionAsync(42, 12, forceStartPosition: true,
            watchPartyPreparation: new("room", "transition"));
        await manager.ReportProgressNowAsync(12, isPaused: true);
        Assert.Same(session, await manager.RecoverPlaybackFailureAsync(12, "playback_interrupted", "end-file"));
        if (status == 410)
        {
            wire.End(session.SessionId, Ended);
            await Assert.ThrowsAsync<PlaybackSessionEndedException>(() => manager.ConfirmSessionAsync());
            await Assert.ThrowsAsync<PlaybackSessionEndedException>(() => manager.ConfirmSessionAsync());
            Assert.Equal(PlaybackSessionEndReason.Ended, Assert.Single(ends));
        }
        else if (status == 404)
        {
            wire.Expire(session.SessionId);
            await Assert.ThrowsAsync<PlaybackSessionMissingException>(() => manager.ConfirmSessionAsync());
            Assert.True(manager.CurrentSessionMissing);
            Assert.Empty(ends);
        }
        else
        {
            var grant = await manager.ConfirmSessionAsync();
            Assert.NotNull(grant);
            Assert.NotEqual(session.PlanId, grant.PlanId);
            Assert.Same(manager.CurrentSession, grant);
            Assert.True(manager.RoomPreparationPending);
        }
        Assert.Single(wire.StartBodies);
        Assert.Equal("seek_reanchor", Assert.Single(wire.ReplanBodies(session.SessionId)).GetProperty("operation").GetString());
        Assert.Empty(wire.ProgressStatuses(session.SessionId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedDirectCheckBoundsTransientFailuresWithoutRetiringPlayback(bool stall)
    {
        var wire = new ExpiryWire();
        using var manager = Manager(wire);
        var session = await manager.StartSessionAsync(42, 12, forceStartPosition: true,
            watchPartyPreparation: new("room", "transition"));
        Assert.Same(session, await manager.RecoverPlaybackFailureAsync(12, "playback_interrupted", "end-file"));
        if (stall) wire.HoldReplan(session.SessionId);
        else wire.QueueReplanAnswers(session.SessionId, 503, 503, 503);
        Assert.Null(await manager.ConfirmSessionAsync().WaitAsync(TimeSpan.FromSeconds(9)));
        Assert.Same(session, manager.CurrentSession);
        Assert.True(manager.RoomPreparationPending);
        Assert.Empty(wire.ProgressStatuses(session.SessionId));
        Assert.NotEmpty(wire.ReplanBodies(session.SessionId));
    }

    [Fact]
    public async Task DirectMediaFirstExpiryFindsTheAttemptGoneBeforeAReopenAndStartsOneReplacement()
    {
        var wire = new ExpiryWire();
        using var manager = Manager(wire);
        var original = await manager.StartSessionAsync(42, 0, forceStartPosition: true, audioTrackIndex: 1, subtitleTrackIndex: 1);
        manager.UpdatePosition(61, isPaused: false);
        wire.Expire("session-1");

        // The failed byte stream (an origin 404 or a proxy's generic 410) only offers the same direct plan back...
        Assert.Same(original, await manager.RecoverPlaybackFailureAsync(59, "playback_interrupted", "direct-transport-error"));
        Assert.Empty(wire.ReplanBodies("session-1"));
        // ...and the owned check before that reopen learns the attempt is gone.
        var missing = await Assert.ThrowsAsync<PlaybackSessionMissingException>(() => manager.ConfirmSessionAsync());
        Assert.Equal("session-1", missing.SessionId);
        Assert.True(manager.CurrentSessionMissing);
        Assert.False(manager.CurrentSessionEnded);
        Assert.Equal(404, wire.ProgressStatuses("session-1")[^1]);

        // Nothing hands the dead attempt back for another reopen or a replan.
        await Assert.ThrowsAsync<PlaybackSessionMissingException>(() =>
            manager.RecoverPlaybackFailureAsync(59, "playback_interrupted", "direct-transport-error"));
        Assert.Empty(wire.ReplanBodies("session-1"));
        Assert.Single(wire.StartBodies);

        var replacement = await ReplaceLikeThePlayerAsync(manager, 59);
        await AssertOneReplacementAsync(wire, manager, replacement, 59, audio: 1, subtitle: 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HlsMediaFirstExpiryRecoveryReplanReportsTheAttemptGoneInsteadOfAnError(bool legacyBody)
    {
        var wire = new ExpiryWire { Delivery = _ => Hls, LegacyNotFound = legacyBody };
        using var manager = Manager(wire);
        var ends = 0;
        manager.SessionEnded += (_, _) => Interlocked.Increment(ref ends);
        await manager.StartSessionAsync(42, 0, forceStartPosition: true, audioTrackIndex: 1, subtitleTrackIndex: 1);
        wire.Expire("session-1");

        var missing = await Assert.ThrowsAsync<PlaybackSessionMissingException>(() =>
            manager.RecoverPlaybackFailureAsync(59, "decoder_or_transport_error", "playback-error"));
        Assert.Equal("session-1", missing.SessionId);
        Assert.True(manager.CurrentSessionMissing);
        Assert.Equal(0, Volatile.Read(ref ends));
        // A 404 is a definite answer: asked once, never retried, and the manager starts nothing by itself.
        Assert.Equal("failure_recovery", Assert.Single(wire.ReplanBodies("session-1")).GetProperty("operation").GetString());
        Assert.Single(wire.StartBodies);

        var replacement = await ReplaceLikeThePlayerAsync(manager, 59);
        await AssertOneReplacementAsync(wire, manager, replacement, 59, audio: 1, subtitle: 1);
    }

    // ---- Final 410 ----

    [Theory]
    [InlineData(Ended, PlaybackSessionEndReason.Ended, false)]
    [InlineData(PausedTimeout, PlaybackSessionEndReason.PausedTimeout, false)]
    [InlineData(Ended, PlaybackSessionEndReason.Ended, true)]
    [InlineData(PausedTimeout, PlaybackSessionEndReason.PausedTimeout, true)]
    public async Task ATypedFinal410OnEitherCheckEndsTheSessionAndStartsNothing(string code, PlaybackSessionEndReason reason, bool hls)
    {
        var wire = new ExpiryWire { Delivery = _ => hls ? Hls : Direct };
        using var manager = Manager(wire);
        var ends = new ConcurrentQueue<(string, PlaybackSessionEndReason)>();
        manager.SessionEnded += (session, ended) => ends.Enqueue((session, ended));
        var original = await manager.StartSessionAsync(42, 0, forceStartPosition: true);
        wire.End("session-1", code);

        if (hls)
        {
            await Assert.ThrowsAsync<PlaybackSessionEndedException>(() =>
                manager.RecoverPlaybackFailureAsync(59, "decoder_or_transport_error", "playback-error"));
            Assert.Single(wire.ReplanBodies("session-1"));
        }
        else
        {
            Assert.Same(original, await manager.RecoverPlaybackFailureAsync(59, "playback_interrupted", "direct-transport-error"));
            await Assert.ThrowsAsync<PlaybackSessionEndedException>(() => manager.ConfirmSessionAsync());
            Assert.Empty(wire.ReplanBodies("session-1"));
        }
        Assert.Equal(("session-1", reason), Assert.Single(ends));
        Assert.True(manager.CurrentSessionEnded);
        Assert.False(manager.CurrentSessionMissing);
        Assert.Single(wire.StartBodies);
        Assert.Null(Field(manager, "_progressTimer"));
    }

    // ---- 503 before a definite answer ----

    [Fact]
    public async Task A503OnTheCheckBeforeAReopenKeepsTheSameAttemptUntilTheDefiniteAnswer()
    {
        var wire = new ExpiryWire();
        using var manager = Manager(wire);
        var original = await manager.StartSessionAsync(42, 0, forceStartPosition: true, audioTrackIndex: 1, subtitleTrackIndex: 1);
        manager.UpdatePosition(61, isPaused: false);
        wire.Unavailable("session-1");

        // The store is down: no answer yet, so the same attempt is reopened, within the existing three-reopen budget.
        Assert.Same(original, await manager.RecoverPlaybackFailureAsync(59, "playback_interrupted", "direct-transport-error"));
        await manager.ConfirmSessionAsync();
        Assert.False(manager.CurrentSessionMissing);
        Assert.Same(original, await manager.RecoverPlaybackFailureAsync(59, "playback_interrupted", "direct-transport-error"));

        wire.Expire("session-1");
        await Assert.ThrowsAsync<PlaybackSessionMissingException>(() => manager.ConfirmSessionAsync());
        var statuses = wire.ProgressStatuses("session-1");
        Assert.Contains(503, statuses);
        Assert.True(Array.IndexOf(statuses, 404) > Array.IndexOf(statuses, 503));
        Assert.Single(wire.StartBodies);

        var replacement = await ReplaceLikeThePlayerAsync(manager, 59);
        await AssertOneReplacementAsync(wire, manager, replacement, 59, audio: 1, subtitle: 1);
    }

    [Fact]
    public async Task A503OnTheRecoveryReplanRetriesTheSameAttemptBeforeItsDefiniteAnswer()
    {
        var wire = new ExpiryWire { Delivery = _ => Hls };
        using var manager = Manager(wire);
        var original = await manager.StartSessionAsync(42, 0, forceStartPosition: true, audioTrackIndex: 1, subtitleTrackIndex: 1);
        wire.QueueReplanAnswers("session-1", 503, 404);

        await Assert.ThrowsAsync<PlaybackSessionMissingException>(() =>
            manager.RecoverPlaybackFailureAsync(59, "decoder_or_transport_error", "playback-error"));
        var replans = wire.ReplanBodies("session-1");
        Assert.Equal(2, replans.Length);
        Assert.All(replans, body =>
        {
            Assert.Equal(original.PlaybackAttemptId, body.GetProperty("playback_attempt_id").GetString());
            Assert.Equal(original.PlanId, body.GetProperty("failed_plan_id").GetString());
            Assert.Equal("failure_recovery", body.GetProperty("operation").GetString());
        });
        Assert.True(manager.CurrentSessionMissing);
        Assert.Single(wire.StartBodies);

        var replacement = await ReplaceLikeThePlayerAsync(manager, 59);
        await AssertOneReplacementAsync(wire, manager, replacement, 59, audio: 1, subtitle: 1);
    }

    [Fact]
    public async Task A503ThenAPlanRecoversTheSameAttemptWithoutAReplacement()
    {
        var wire = new ExpiryWire { Delivery = _ => Hls };
        using var manager = Manager(wire);
        await manager.StartSessionAsync(42, 0, forceStartPosition: true);
        wire.QueueReplanAnswers("session-1", 503);

        var recovered = await manager.RecoverPlaybackFailureAsync(59, "decoder_or_transport_error", "playback-error");
        Assert.Equal("session-1", recovered.SessionId);
        Assert.Same(recovered, manager.CurrentSession);
        Assert.Equal(2, wire.ReplanBodies("session-1").Length);
        Assert.False(manager.CurrentSessionMissing);
        Assert.Single(wire.StartBodies);
    }

    [Fact]
    public async Task AQueuedSeekCannotReplaceTheFailedPlanBetweenRecoveryRetries()
    {
        var wire = new ExpiryWire { Delivery = _ => Hls };
        using var manager = Manager(wire);
        var original = await manager.StartSessionAsync(42, 0, forceStartPosition: true);
        wire.QueueReplanAnswers("session-1", 503);
        var release = wire.HoldReplan("session-1");

        var recovery = manager.RecoverPlaybackFailureAsync(59, "decoder_or_transport_error", "playback-error");
        await wire.ReplanHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var seek = manager.ReplanSeekAsync(120);
        release.TrySetResult();

        var recovered = await recovery.WaitAsync(TimeSpan.FromSeconds(10));
        var sought = await seek.WaitAsync(TimeSpan.FromSeconds(10));
        var replans = wire.ReplanBodies("session-1");
        Assert.Equal(3, replans.Length);
        Assert.Equal("failure_recovery", replans[0].GetProperty("operation").GetString());
        Assert.Equal(original.PlanId, replans[0].GetProperty("failed_plan_id").GetString());
        Assert.Equal(replans[0].GetRawText(), replans[1].GetRawText());
        Assert.Equal("seek_reanchor", replans[2].GetProperty("operation").GetString());
        Assert.Equal(recovered.PlanId, replans[2].GetProperty("failed_plan_id").GetString());
        Assert.Same(sought, manager.CurrentSession);
    }

    [Fact]
    public async Task ARecoveryReplanThatKeepsAnswering503StopsAfterABoundedRetryAndStartsNothing()
    {
        var wire = new ExpiryWire { Delivery = _ => Hls };
        using var manager = Manager(wire);
        await manager.StartSessionAsync(42, 0, forceStartPosition: true);
        wire.QueueReplanAnswers("session-1", 503, 503, 503, 503);

        var error = await Assert.ThrowsAsync<ApiException>(() =>
            manager.RecoverPlaybackFailureAsync(59, "decoder_or_transport_error", "playback-error"));
        Assert.Equal(503, error.StatusCode);
        Assert.Equal(3, wire.ReplanBodies("session-1").Length);
        Assert.False(manager.CurrentSessionMissing);
        Assert.False(manager.CurrentSessionEnded);
        Assert.Single(wire.StartBodies);
        Assert.Equal("session-1", manager.SessionId);
    }

    [Fact]
    public async Task StartReplayRequiresAFreshAttemptWithoutStoppingAnUnadoptedSession()
    {
        var wire = new ExpiryWire();
        wire.StartAnswers.Enqueue(-1); // The server accepted the write, but the response was lost.
        wire.StartAnswers.Enqueue(201);
        using var manager = Manager(wire);

        var accepted = await manager.StartSessionAsync(42, 19, forceStartPosition: true, audioTrackIndex: 1);

        var attempts = wire.StartAttemptIds.ToArray();
        Assert.Equal(3, attempts.Length);
        Assert.Equal(attempts[0], attempts[1]);
        Assert.NotEqual(attempts[1], attempts[2]);
        Assert.Equal(attempts[2], accepted.PlaybackAttemptId);
        Assert.Same(accepted, manager.CurrentSession);
        Assert.Empty(wire.Deletes);
        using var body = JsonDocument.Parse(wire.StartBodies.Last());
        Assert.Equal(19, body.RootElement.GetProperty("start_position").GetDouble());
        Assert.Equal(1, body.RootElement.GetProperty("audio_track_index").GetInt32());
    }

    [Fact]
    public async Task ReplanReplayRetiresItsSessionBeforeStartingAndPublishesTheNewAttempt()
    {
        var wire = new ExpiryWire { Delivery = number => number == 1 ? Hls : Direct };
        using var manager = Manager(wire);
        var original = await manager.StartSessionAsync(42, disableProgressPersistence: true,
            audioTrackIndex: 1, subtitleTrackIndex: 1);
        wire.QueueReplanAnswers(original.SessionId, -1, 200);

        var accepted = await manager.ReplanQualityAsync("720p", 37);

        var replans = wire.ReplanBodies(original.SessionId);
        Assert.Equal(2, replans.Length);
        Assert.Equal(replans[0].GetRawText(), replans[1].GetRawText());
        Assert.Equal(new[] { "start", "stop:session-1", "start" }, wire.StartAndStop.ToArray());
        Assert.NotEqual(original.PlaybackAttemptId, accepted.PlaybackAttemptId);
        Assert.NotEqual(original.SessionId, accepted.SessionId);
        Assert.Same(accepted, manager.CurrentSession);
        Assert.False(manager.SessionRetirementPending);
        using var body = JsonDocument.Parse(wire.StartBodies.Last());
        Assert.Equal("720p", body.RootElement.GetProperty("quality_preference").GetString());
        Assert.Equal("client", body.RootElement.GetProperty("progress_persistence").GetString());
        Assert.Equal(37, body.RootElement.GetProperty("start_position").GetDouble());
        Assert.Equal(1, body.RootElement.GetProperty("audio_track_index").GetInt32());
        Assert.Equal(1, body.RootElement.GetProperty("subtitle_track_index").GetInt32());

        await manager.ReplanSeekAsync(77);
        Assert.Equal(accepted.PlaybackAttemptId, Assert.Single(wire.ReplanBodies(accepted.SessionId))
            .GetProperty("playback_attempt_id").GetString());
    }

    [Fact]
    public async Task ReplanReplayStopFailureLeavesTheOldAttemptUnavailableForReuse()
    {
        var wire = new ExpiryWire { StopStatus = HttpStatusCode.ServiceUnavailable };
        using var manager = Manager(wire);
        var failures = new List<string>();
        manager.ProgressReportingFailed += failures.Add;
        var original = await manager.StartSessionAsync(42);
        wire.QueueReplanAnswers(original.SessionId, 200);

        var error = await Assert.ThrowsAsync<ApiException>(() => manager.ReplanSeekAsync(37));

        Assert.Equal(503, error.StatusCode);
        Assert.Single(wire.StartBodies);
        Assert.Equal(original.SessionId, Assert.Single(wire.Deletes));
        Assert.Single(failures); // Recovery does not have to wait for mpv to report a broken stream.
        await AssertReplayAttemptCannotBeReusedAsync(wire, manager, original);
    }

    [Fact]
    public async Task ReplanReplayStartFailureLeavesTheOldAttemptUnavailableForReuse()
    {
        var wire = new ExpiryWire();
        using var manager = Manager(wire);
        var original = await manager.StartSessionAsync(42);
        wire.QueueReplanAnswers(original.SessionId, 200);
        wire.StartAnswers.Enqueue(422); // Final: a 5xx is asked again.

        var error = await Assert.ThrowsAsync<ApiException>(() => manager.ReplanSeekAsync(37));

        Assert.Equal(422, error.StatusCode);
        Assert.Equal(new[] { "start", "stop:session-1", "start" }, wire.StartAndStop.ToArray());
        await AssertReplayAttemptCannotBeReusedAsync(wire, manager, original);
        var recovered = await ReplaceLikeThePlayerAsync(manager, 41);
        Assert.NotEqual(original.SessionId, recovered.SessionId);
        Assert.Same(recovered, manager.CurrentSession);
        Assert.False(manager.CurrentSessionMissing);
        Assert.NotNull(Field(manager, "_progressTimer"));
    }

    [Fact]
    public async Task ReplanReplayStartSurvivesAServerErrorWithTheSameAttempt()
    {
        var wire = new ExpiryWire();
        using var manager = Manager(wire);
        var original = await manager.StartSessionAsync(42);
        wire.QueueReplanAnswers(original.SessionId, 200);
        wire.StartAnswers.Enqueue(500);

        var accepted = await manager.ReplanSeekAsync(37);

        Assert.Equal(new[] { "start", "stop:session-1", "start", "start" }, wire.StartAndStop.ToArray());
        Assert.Equal(2, wire.StartBodies.Distinct().Count());
        Assert.Equal(wire.StartBodies.ElementAt(1), wire.StartBodies.ElementAt(2));
        Assert.Same(accepted, manager.CurrentSession);
        Assert.False(manager.CurrentSessionMissing);
    }

    [Fact]
    public async Task ReplanReplayStopsAskingForAStartOnceTheViewerLeaves()
    {
        using var viewer = new CancellationTokenSource();
        var wire = new ExpiryWire();
        using var manager = Manager(wire);
        var original = await manager.StartSessionAsync(42);
        wire.QueueReplanAnswers(original.SessionId, 200);
        for (var i = 0; i < 6; i++) wire.StartAnswers.Enqueue(500);

        var seek = manager.ReplanSeekAsync(37, viewer.Token);
        await WaitUntil(() => wire.StartBodies.Count == 2, TimeSpan.FromSeconds(10));
        viewer.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => seek.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.InRange(wire.StartBodies.Count, 2, 3); // At most the request already leaving when the viewer left.
    }

    [Fact]
    public async Task ReplanReplayCanceledAfterLostCapabilitiesNeverStarts()
    {
        using var viewer = new CancellationTokenSource();
        var clock = new PlaybackStartRetryTests.StartClock { OnWait = viewer.Cancel };
        var wire = new ExpiryWire();
        using var manager = Manager(wire, clock);
        var original = await manager.StartSessionAsync(42);
        wire.QueueReplanAnswers(original.SessionId, 200);
        var reads = 0;
        wire.BeforeCapabilitiesResponse = () =>
        {
            if (++reads == 1) throw new IOException("Lost capabilities.");
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.ReplanSeekAsync(37, viewer.Token));

        Assert.Equal(1, reads);
        Assert.Equal(new[] { "start", "stop:session-1" }, wire.StartAndStop.ToArray());
    }

    [Fact]
    public async Task ReplanReplayDefiniteFailuresDoNotSpendLostStartCleanupRepeats()
    {
        using var viewer = new CancellationTokenSource();
        var clock = new PlaybackStartRetryTests.StartClock();
        var wire = new ExpiryWire();
        using var manager = Manager(wire, clock);
        var original = await manager.StartSessionAsync(42);
        wire.QueueReplanAnswers(original.SessionId, 200);
        wire.StartAnswers.Enqueue(500);
        wire.StartAnswers.Enqueue(500);
        wire.LoseCommittedReplies = 2;
        clock.OnWait = () => { if (clock.WaitSeconds.Length == 3) viewer.Cancel(); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.ReplanSeekAsync(37, viewer.Token));

        Assert.Equal(new double[] { 0.5, 1, 2, 4 }, clock.WaitSeconds);
        Assert.Single(wire.StartBodies.Skip(1).Distinct());
        Assert.Equal(new[] { "session-1", "session-2" }, wire.Deletes.ToArray());
        Assert.Same(original, manager.CurrentSession);
    }

    [Fact]
    public async Task ReplanReplayCanceledDuringStopFinishesTheStopButDoesNotStart()
    {
        using var seek = new CancellationTokenSource();
        var wire = new ExpiryWire { BeforeStopResponse = ct => { seek.Cancel(); ct.ThrowIfCancellationRequested(); } };
        using var manager = Manager(wire);
        var original = await manager.StartSessionAsync(42);
        wire.QueueReplanAnswers(original.SessionId, 200);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.ReplanSeekAsync(37, seek.Token));

        Assert.Equal(new[] { "start", "stop:session-1" }, wire.StartAndStop.ToArray());
        await AssertReplayAttemptCannotBeReusedAsync(wire, manager, original);
    }

    [Fact]
    public async Task ReplanReplayCanceledDuringStartRetiresTheUnadoptedAttempt()
    {
        using var seek = new CancellationTokenSource();
        var wire = new ExpiryWire
        {
            BeforeStartResponse = (number, ct) =>
            {
                if (number == 2) seek.Cancel();
                ct.ThrowIfCancellationRequested();
            },
        };
        using var manager = Manager(wire);
        var original = await manager.StartSessionAsync(42);
        wire.QueueReplanAnswers(original.SessionId, 200);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.ReplanSeekAsync(37, seek.Token));

        Assert.Equal(new[] { "start", "stop:session-1", "start", "stop:session-2" }, wire.StartAndStop.ToArray());
        await AssertReplayAttemptCannotBeReusedAsync(wire, manager, original);
    }

    [Fact]
    public async Task ReplanReplayRejectedByTheOwnerRetiresTheUnadoptedAttempt()
    {
        var wire = new ExpiryWire();
        using var manager = Manager(wire);
        var original = await manager.StartSessionAsync(42);
        wire.QueueReplanAnswers(original.SessionId, 200);
        manager.RecordLocalSubtitleSelection(null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.ReplanCurrentSubtitleForOwnerAsync(37,
            session => ReferenceEquals(session, original), (_, _) => false));

        Assert.Equal(new[] { "session-1", "session-2" }, wire.Deletes.ToArray());
        await AssertReplayAttemptCannotBeReusedAsync(wire, manager, original);
    }

    [Fact]
    public async Task ReplanReplayReconcilesExplicitOffBeforeTheOwnerAdoptsTheReplacement()
    {
        var wire = new ExpiryWire { StartAutoSubtitle = 1 };
        using var manager = Manager(wire);
        var original = await manager.StartSessionAsync(42);
        Assert.Equal(1, original.SelectedSubtitleTrackIndex);
        wire.QueueReplanAnswers(original.SessionId, -1, 200);
        manager.RecordLocalSubtitleSelection(null);
        var adoptions = new List<PlaybackStartResponse>();

        var accepted = Assert.IsType<PlaybackStartResponse>(await manager.ReplanCurrentSubtitleForOwnerAsync(37,
            session => ReferenceEquals(session, original), (_, candidate) => { adoptions.Add(candidate); return true; }));

        Assert.Same(accepted, Assert.Single(adoptions));
        Assert.Same(accepted, manager.CurrentSession);
        Assert.NotEqual(original.SessionId, accepted.SessionId);
        Assert.Equal("off", accepted.SubtitleMode);
        Assert.Null(accepted.SelectedSubtitleTrackIndex);
        using var body = JsonDocument.Parse(wire.StartBodies.Last());
        Assert.False(body.RootElement.TryGetProperty("subtitle_track_id", out _));
        Assert.False(body.RootElement.TryGetProperty("subtitle_track_index", out _));
        var replan = Assert.Single(wire.ReplanBodies(accepted.SessionId));
        Assert.Equal("track_change", replan.GetProperty("operation").GetString());
        Assert.Equal(accepted.PlaybackAttemptId, replan.GetProperty("playback_attempt_id").GetString());
        Assert.False(replan.GetProperty("selected_tracks").TryGetProperty("subtitle", out _));
    }

    [Fact]
    public async Task ReplanReplayKeepsTheGrantedSubtitleByIdWhenItsOrdinalWasNotPublished()
    {
        var wire = new ExpiryWire { UnresolvedInitialSubtitle = true };
        using var manager = Manager(wire);
        var original = await manager.StartSessionAsync(42, subtitleTrackIndex: 1);
        Assert.Null(original.SelectedSubtitleTrackIndex);
        Assert.Equal("file:42:subtitle:1", original.SelectedSubtitleTrackId);
        wire.QueueReplanAnswers(original.SessionId, 200);

        var accepted = await manager.ReplanQualityAsync("720p", 37);

        using var body = JsonDocument.Parse(wire.StartBodies.Last());
        Assert.False(body.RootElement.TryGetProperty("subtitle_track_index", out _));
        Assert.Equal(original.SelectedSubtitleTrackId, body.RootElement.GetProperty("subtitle_track_id").GetString());
        Assert.Equal(original.SelectedSubtitleTrackId, accepted.SelectedSubtitleTrackId);
        Assert.Equal(1, accepted.SelectedSubtitleTrackIndex);
    }

    private static async Task AssertReplayAttemptCannotBeReusedAsync(ExpiryWire wire, PlaybackManager manager, PlaybackStartResponse original)
    {
        Assert.Same(original, manager.CurrentSession); // Retain the media/track context for recovery, not the URL.
        Assert.True(manager.CurrentSessionMissing);
        Assert.False(manager.CurrentSessionEnded);
        Assert.False(manager.SessionRetirementPending);
        Assert.Null(manager.StreamUrl);
        Assert.Null(Field(manager, "_progressTimer"));
        var progress = wire.ProgressStatuses(original.SessionId);
        await Assert.ThrowsAsync<PlaybackSessionMissingException>(() => manager.ConfirmSessionAsync());
        await Assert.ThrowsAsync<PlaybackSessionMissingException>(() => manager.ReplanSeekAsync(41));
        Assert.Equal(progress, wire.ProgressStatuses(original.SessionId));
        Assert.Single(wire.ReplanBodies(original.SessionId));
    }

    [Fact]
    public async Task ReplayDependencyUnavailableRetriesTheSameStartAfterRetryAfter()
    {
        var wire = new ExpiryWire();
        wire.StartAnswers.Enqueue(-1);
        wire.StartAnswers.Enqueue(503);
        using var manager = Manager(wire);

        await manager.StartSessionAsync(42);

        Assert.Equal(3, wire.StartBodies.Count);
        Assert.Single(wire.StartBodies.Distinct());
        Assert.True(wire.StartTimes.Last() - wire.StartTimes.ElementAt(1) >= TimeSpan.FromMilliseconds(900));
        Assert.Empty(wire.Deletes);
    }

    // ---- Stale and concurrent answers ----

    [Fact]
    public async Task ALateMissingAnswerOnTheCheckForAReplacedSessionNeverMarksTheReplacement()
    {
        var wire = new ExpiryWire();
        using var manager = Manager(wire);
        await manager.StartSessionAsync(42, 0, forceStartPosition: true);
        var release = wire.HoldProgress("session-1");
        var check = manager.ConfirmSessionAsync();
        await wire.ProgressHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Another operation (a version switch, the viewer's Retry) replaced the attempt meanwhile.
        var other = await manager.StartReplacementSessionAsync(42, 30);
        wire.Expire("session-1");
        release.TrySetResult();
        await check;

        Assert.Equal("session-2", other.SessionId);
        Assert.Equal("session-2", manager.SessionId);
        Assert.False(manager.CurrentSessionMissing);
        Assert.Equal(2, wire.StartBodies.Count);
    }

    [Fact]
    public async Task ALateMissingAnswerOnTheRecoveryReplanForAReplacedSessionIsTypedButNeverMarksTheReplacement()
    {
        var wire = new ExpiryWire { Delivery = _ => Hls };
        using var manager = Manager(wire);
        await manager.StartSessionAsync(42, 0, forceStartPosition: true);
        var release = wire.HoldReplan("session-1");
        var recovery = manager.RecoverPlaybackFailureAsync(59, "decoder_or_transport_error", "playback-error");
        await wire.ReplanHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var other = await manager.StartReplacementSessionAsync(42, 30);
        wire.Expire("session-1");
        release.TrySetResult();

        // The player compares the answer's session with its own before it starts anything (AcceptMissingSession).
        var missing = await Assert.ThrowsAsync<PlaybackSessionMissingException>(() => recovery);
        Assert.Equal("session-1", missing.SessionId);
        Assert.Equal("session-2", other.SessionId);
        Assert.Equal("session-2", manager.SessionId);
        Assert.False(manager.CurrentSessionMissing);
        Assert.Equal(2, wire.StartBodies.Count);
    }

    [Fact]
    public async Task ACheckCarriedByAConcurrentReportStillLearnsTheAttemptIsGone()
    {
        var wire = new ExpiryWire();
        using var manager = Manager(wire);
        await manager.StartSessionAsync(42, 0, forceStartPosition: true);
        wire.Expire("session-1");
        var release = wire.HoldProgress("session-1");
        var flush = manager.ReportProgressNowAsync(61, isPaused: false);
        await wire.ProgressHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The check and a second flush queue behind the first; either may send the one remaining report.
        var check = manager.ConfirmSessionAsync();
        var second = manager.ReportProgressNowAsync(61, isPaused: false);
        release.TrySetResult();

        Assert.Equal(404, Assert.IsType<ApiException>(await Record.ExceptionAsync(() => flush)).StatusCode);
        var missing = await Assert.ThrowsAsync<PlaybackSessionMissingException>(() => check);
        Assert.Equal("session-1", missing.SessionId);
        await Record.ExceptionAsync(() => second);
        Assert.True(manager.CurrentSessionMissing);
        Assert.Single(wire.StartBodies);
    }

    // ---- The player's wiring (WinUI, read from source; behavior: native expired-session-resume) ----

    [Fact]
    public void BothOwnedChecksLeadIntoTheOneReplacementStartAndALateKeepaliveFailureDefersToIt()
    {
        var player = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var recovery = player[player.IndexOf("private async Task RecoverInterruptedStreamCoreAsync(", StringComparison.Ordinal)..];
        recovery = recovery[..recovery.IndexOf("private void EnterPlaybackTerminalState(", StringComparison.Ordinal)];
        Assert.Equal(2, recovery.Split("catch (PlaybackSessionMissingException missing)").Length - 1);
        Assert.Equal(2, recovery.Split("if (!AcceptMissingSession(manager, missing)) return;").Length - 1);
        Assert.Contains("owner.CurrentSessionMissing && ReferenceEquals(owner.CurrentSession, session)", recovery);
        Assert.Contains("if (replannedSession != null && !sessionMissing)", recovery);
        Assert.Contains("if (!sessionMissing && manager.CurrentSession != null && !manager.SessionRetirementPending &&", recovery);
        Assert.Single(recovery.Split("manager.StartReplacementSessionAsync(").Skip(1));
        var keepalive = player[player.IndexOf("private void OnProgressReportingFailed", StringComparison.Ordinal)..];
        keepalive = keepalive[..keepalive.IndexOf("private void StartPlaybackStallWatchdog", StringComparison.Ordinal)];
        Assert.Contains("var failedSessionId = _playbackManager?.SessionId;", keepalive);
        Assert.Contains("!string.Equals(_playbackManager.SessionId, failedSessionId, StringComparison.Ordinal)", keepalive);
    }

    // ---- Fixture ----

    /// <summary>The replacement start the player makes (PlayerService.RecoverInterruptedStreamCoreAsync).</summary>
    private static Task<PlaybackStartResponse> ReplaceLikeThePlayerAsync(PlaybackManager manager, double position)
    {
        var session = manager.CurrentSession!;
        return manager.StartReplacementSessionAsync(session.MediaFileId, position, forceStartPosition: true,
            audioTrackIndex: session.AudioTrackIndex >= 0 ? session.AudioTrackIndex : null,
            forceDirectAudioSelection: session.Delivery == Direct, previousFinalPosition: position,
            qualityPreference: manager.QualityPreference);
    }

    private static async Task AssertOneReplacementAsync(ExpiryWire wire, PlaybackManager manager, PlaybackStartResponse replacement,
        double position, int audio, int subtitle)
    {
        Assert.Equal(2, wire.StartBodies.Count);
        using var start = JsonDocument.Parse(wire.StartBodies.ToArray()[1]);
        var body = start.RootElement;
        Assert.Equal("42", body.GetProperty("file_id").GetString());
        Assert.Equal(position, body.GetProperty("start_position").GetDouble());
        Assert.Equal(audio, body.GetProperty("audio_track_index").GetInt32());
        Assert.False(body.TryGetProperty("subtitle_track_index", out _));
        Assert.NotEqual(wire.StartAttemptIds.First(), body.GetProperty("playback_attempt_id").GetString());
        Assert.Equal("session-2", replacement.SessionId);
        Assert.Equal("session-2", manager.SessionId);
        Assert.False(manager.CurrentSessionMissing);
        // The subtitle the expired attempt showed is reconciled onto the replacement by identity (a track_change).
        var reconcile = Assert.Single(wire.ReplanBodies("session-2"));
        Assert.Equal("track_change", reconcile.GetProperty("operation").GetString());
        Assert.Equal(subtitle, reconcile.GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
        Assert.Equal(subtitle, manager.CurrentSession!.SelectedSubtitleTrackIndex);
        Assert.Equal(audio, manager.CurrentSession.AudioTrackIndex);
        // The expired attempt is retired after the handoff and never replanned again.
        var replansBefore = wire.ReplanBodies("session-1").Length;
        await WaitUntil(() => wire.Deletes.Contains("session-1"), TimeSpan.FromSeconds(10));
        Assert.Equal(replansBefore, wire.ReplanBodies("session-1").Length);
        Assert.Equal(2, wire.StartBodies.Count);
    }

    private static object? Field(PlaybackManager manager, string name) =>
        typeof(PlaybackManager).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager);

    private static async Task WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The condition was not reached in time.");
            await Task.Delay(25);
        }
    }

    private static PlaybackManager Manager(ExpiryWire wire, TimeProvider? startClock = null)
    {
        var api = new SiloApiClient(new HttpClient(wire));
        api.SetBaseUrl("https://example.test");
        var playback = new PlaybackApi(api) { StartRetryClock = startClock ?? TimeProvider.System };
        var manager = new PlaybackManager(playback, new CatalogApi(api), new AuthService(api, new AuthApi(api)), api);
        manager.UseWatchDetail(new()
        {
            ContentId = "fixture-episode",
            Type = "episode",
            Versions = [new() { FileId = 42, Duration = 3600, AudioTracks = [new() { Language = "eng", Default = true }, new() { Language = "fra" }] }],
        });
        return manager;
    }

    /// <summary>
    /// A synthetic protocol-v3 server: each start opens session-N, progress and replan answer per session (live, 404
    /// missing, 503, typed 410), and every plan offers two text subtitles and grants the tracks its request named.
    /// </summary>
    private sealed class ExpiryWire : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, string> _state = new();
        private readonly ConcurrentDictionary<string, ConcurrentQueue<int>> _replanAnswers = new();
        private readonly ConcurrentDictionary<string, ConcurrentQueue<int>> _progressStatuses = new();
        private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _replans = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _progressHolds = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _replanHolds = new();
        private int _starts, _plans;
        public Func<int, string> Delivery { get; init; } = _ => Direct;
        public int? StartAutoSubtitle { get; init; }
        public bool UnresolvedInitialSubtitle { get; init; }
        public HttpStatusCode? StopStatus { get; init; }
        public Action<CancellationToken>? BeforeStopResponse { get; init; }
        public Action<int, CancellationToken>? BeforeStartResponse { get; init; }
        public Action? BeforeCapabilitiesResponse { get; set; }
        public int LoseCommittedReplies;
        private (string Body, string Decision)? _committedStart;
        private readonly ConcurrentDictionary<string, string> _delivery = new();
        public bool LegacyNotFound { get; init; }
        public ConcurrentQueue<string> StartBodies { get; } = new();
        public ConcurrentQueue<string> StartAttemptIds { get; } = new();
        public ConcurrentQueue<string> Deletes { get; } = new();
        public ConcurrentQueue<string> StartAndStop { get; } = new();
        public ConcurrentQueue<int> StartAnswers { get; } = new();
        public ConcurrentQueue<TimeSpan> StartTimes { get; } = new();
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        public TaskCompletionSource ProgressHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReplanHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Expire(string session) => _state[session] = "missing";
        public void Unavailable(string session) => _state[session] = "unavailable";
        public void End(string session, string code) => _state[session] = code;
        public void QueueReplanAnswers(string session, params int[] statuses)
        {
            var queue = _replanAnswers.GetOrAdd(session, _ => new());
            foreach (var status in statuses) queue.Enqueue(status);
        }
        public TaskCompletionSource HoldProgress(string session) => _progressHolds[session] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource HoldReplan(string session) => _replanHolds[session] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int[] ProgressStatuses(string session) => _progressStatuses.TryGetValue(session, out var statuses) ? statuses.ToArray() : [];
        public JsonElement[] ReplanBodies(string session) => _replans.TryGetValue(session, out var bodies)
            ? bodies.Select(body => JsonDocument.Parse(body).RootElement.Clone()).ToArray() : [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path == "/api/v2/playback/capabilities")
            {
                BeforeCapabilitiesResponse?.Invoke();
                return PlaybackSessionEndTests.Json("{\"allowed\":true,\"state\":\"available\",\"installation_id\":\"11111111-1111-4111-8111-111111111111\",\"protocol_versions\":[3],\"features\":[\"fixed_media_file_v1\",\"paused_timeout_v1\"]}");
            }
            if (request.Method == HttpMethod.Post && path == "/api/v2/playback/start")
            {
                StartAndStop.Enqueue("start");
                StartTimes.Enqueue(_clock.Elapsed);
                var text = await request.Content!.ReadAsStringAsync(ct);
                StartBodies.Enqueue(text);
                using var body = JsonDocument.Parse(text);
                StartAttemptIds.Enqueue(body.RootElement.GetProperty("playback_attempt_id").GetString()!);
                if (StartAnswers.TryDequeue(out var status))
                {
                    if (status == -1) throw new IOException("Lost start response.");
                    if (status == 201) return Replacement(HttpStatusCode.Created);
                    if (status == 500) return PlaybackSessionEndTests.Problem(HttpStatusCode.InternalServerError, "internal_error");
                    if (status == 422) return PlaybackSessionEndTests.Problem(HttpStatusCode.UnprocessableEntity, "validation_failed");
                    var unavailable = PlaybackSessionEndTests.Problem(HttpStatusCode.ServiceUnavailable, "dependency_unavailable");
                    unavailable.Headers.RetryAfter = new(TimeSpan.FromSeconds(1));
                    return unavailable;
                }
                if (_committedStart is { } committed && committed.Body == text)
                {
                    if (LoseCommittedReplies > 0) { LoseCommittedReplies--; throw new IOException("Lost replay response."); }
                    return PlaybackSessionEndTests.Json(committed.Decision);
                }
                var number = Interlocked.Increment(ref _starts);
                BeforeStartResponse?.Invoke(number, ct);
                var session = "session-" + number;
                var subtitle = Index(body.RootElement, "subtitle_track_index") ??
                    (body.RootElement.TryGetProperty("subtitle_track_id", out var idField) && idField.GetString() == "file:42:subtitle:1"
                        ? 1 : StartAutoSubtitle);
                var decision = Decision(session, _delivery[session] = Delivery(number),
                    Index(body.RootElement, "audio_track_index") ?? 0, subtitle, number == 1 && UnresolvedInitialSubtitle);
                if (LoseCommittedReplies > 0)
                {
                    _committedStart = (text, decision);
                    LoseCommittedReplies--;
                    throw new IOException("Lost committed START response.");
                }
                return PlaybackSessionEndTests.Json(decision);
            }
            if (path == "/api/v2/playback/route-events") return new HttpResponseMessage(HttpStatusCode.Accepted);
            var parts = path.Split('/');
            var id = parts.Length > 4 ? parts[4] : "";
            if (request.Method == HttpMethod.Post && path.EndsWith("/progress", StringComparison.Ordinal))
            {
                if (_progressHolds.TryGetValue(id, out var hold)) { ProgressHeld.TrySetResult(); await hold.Task.WaitAsync(ct); }
                var answer = Answer(id, _state.GetValueOrDefault(id));
                _progressStatuses.GetOrAdd(id, _ => new()).Enqueue((int)(answer?.StatusCode ?? HttpStatusCode.OK));
                return answer ?? PlaybackSessionEndTests.Json("{\"outcome\":\"applied\"}");
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/replan", StringComparison.Ordinal))
            {
                var text = await request.Content!.ReadAsStringAsync(ct);
                _replans.GetOrAdd(id, _ => new()).Enqueue(text);
                if (_replanHolds.TryGetValue(id, out var hold)) { ReplanHeld.TrySetResult(); await hold.Task.WaitAsync(ct); }
                if (_replanAnswers.TryGetValue(id, out var queued) && queued.TryDequeue(out var status))
                {
                    if (status == -1) throw new IOException("Lost replan response.");
                    if (status == 200) return Replacement(HttpStatusCode.OK);
                    return Answer(id, status == 404 ? "missing" : status == 503 ? "unavailable" : null) ?? Replanned(id, text);
                }
                return Answer(id, _state.GetValueOrDefault(id)) ?? Replanned(id, text);
            }
            if (request.Method == HttpMethod.Delete)
            {
                StartAndStop.Enqueue("stop:" + id);
                Deletes.Enqueue(id);
                BeforeStopResponse?.Invoke(ct);
                if (StopStatus is { } status) return PlaybackSessionEndTests.Problem(status, "dependency_unavailable");
                return PlaybackSessionEndTests.Json("{\"outcome\":\"stopped\"}");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Replacement(HttpStatusCode status)
        {
            var response = PlaybackSessionEndTests.Json("""
                {"protocol_version":3,"outcome":"adaptation_unavailable","terminal":
                    {"reason":"replacement_required","retryable":true,"message":"Fixture diagnostic."}}
                """);
            response.StatusCode = status;
            return response;
        }

        private HttpResponseMessage? Answer(string session, string? state) => state switch
        {
            null => null,
            "missing" => LegacyNotFound
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"error\":\"playback_session_not_found\",\"message\":\"Playback session not found\"}",
                        System.Text.Encoding.UTF8, "application/json"),
                }
                : PlaybackSessionEndTests.Problem(HttpStatusCode.NotFound, "not_found"),
            "unavailable" => PlaybackSessionEndTests.Problem(HttpStatusCode.ServiceUnavailable, "dependency_unavailable"),
            var code => PlaybackSessionEndTests.Problem(HttpStatusCode.Gone, code),
        };

        private HttpResponseMessage Replanned(string session, string text)
        {
            using var body = JsonDocument.Parse(text);
            var selected = body.RootElement.GetProperty("selected_tracks");
            int? Selected(string kind) => selected.TryGetProperty(kind, out var track) && track.ValueKind == JsonValueKind.Object &&
                track.TryGetProperty("index", out var index) ? index.GetInt32() : null;
            var delivery = _delivery.GetValueOrDefault(session, Direct);
            return PlaybackSessionEndTests.Json(Decision(session, delivery, Selected("audio") ?? 0, Selected("subtitle")));
        }

        private static int? Index(JsonElement body, string name) =>
            body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;

        private string Decision(string sessionId, string delivery, int audio, int? subtitle, bool unresolvedSubtitle = false)
        {
            var plan = Interlocked.Increment(ref _plans);
            var hls = delivery == Hls;
            var url = hls ? $"/stream/transcode/{sessionId}/master.m3u8" : $"/stream/direct/{sessionId}";
            var protocol = hls ? "hls" : "http_progressive";
            var grant = !unresolvedSubtitle && subtitle is int index
                ? ", \"subtitle\": { \"id\": \"file:42:subtitle:" + index + "\", \"index\": " + index + " }" : "";
            var mode = subtitle == null ? "off" : "render";
            var trackId = subtitle is int granted ? "\"track_id\": \"file:42:subtitle:" + granted + "\"," : "";
            var inventory = unresolvedSubtitle ? "[]" : """
                [
                  { "track_id": "file:42:subtitle:0", "combined_index": 0, "language": "eng", "codec": "subrip", "label": "English", "source": "embedded", "delivery": "native" },
                  { "track_id": "file:42:subtitle:1", "combined_index": 1, "language": "fra", "codec": "subrip", "label": "French", "source": "embedded", "delivery": "native" }
                ]
                """;
            return $$"""
                {
                  "protocol_version": 3,
                  "server_features": ["playback_plan_v3", "plan_source_duration_v1"],
                  "outcome": "playable",
                  "session_id": "{{sessionId}}",
                  "playback_plan": {
                    "protocol_version": 3,
                    "plan_id": "plan:{{plan}}",
                    "plan_attempt_key": "v3:{{plan}}",
                    "session_id": "{{sessionId}}",
                    "delivery": "{{delivery}}",
                    "stream": { "url": "{{url}}", "protocol": "{{protocol}}", "headers": {} },
                    "timeline": { "source_start_seconds": 0, "stream_origin_seconds": 0, "player_start_seconds": 0, "timeline_offset_seconds": 0, "can_seek_anywhere": true },
                    "selected_tracks": { "audio": { "id": "file:42:audio:{{audio}}", "index": {{audio}} }{{grant}} },
                    "effective_recipe": { "video_codec": "h264", "audio_codec": "aac" },
                    "subtitle": {
                      "mode": "{{mode}}",
                      {{trackId}}
                      "inventory": {{inventory}}
                    },
                    "available_qualities": [{ "label": "original", "preserves_source": true }],
                    "degradation_warnings": [],
                    "requested_media_file_id": 42,
                    "effective_media_file_id": 42,
                    "source": { "media_file_id": 42, "duration_seconds": 3600 }
                  }
                }
                """;
        }
    }
}
