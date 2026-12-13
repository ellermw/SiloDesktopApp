using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class PlaybackConnectionTests
{
    [Theory]
    [InlineData(null,null,false,false,false,false)] [InlineData(42,null,false,false,false,true)]
    [InlineData(42,false,false,false,false,false)] [InlineData(42,true,false,false,false,true)]
    [InlineData(42,false,true,false,false,true)] [InlineData(42,false,false,true,false,true)] [InlineData(42,false,false,false,true,true)]
    public void SourcePinHonorsExplicitViewerIntentAndSharedPlayback(int? fileId,bool? explicitPin,bool audio,bool room,bool receiver,bool expected)
        => Assert.Equal(expected,PlaybackSourceVersionPolicy.IsPinned(fileId,explicitPin,audio,room,receiver));
    [Fact] public void OfficialProbeVectorsReplayUnchanged()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Find("BufferingQualityV1", "official-vectors.json")));
        foreach (var vector in json.RootElement.GetProperty("probe_cases").EnumerateArray())
        {
            var meter = new ConnectionProbeMeter(vector.GetProperty("mode").GetString() == "accurate", vector.TryGetProperty("target_kbps", out var target) ? target.GetInt32() : null);
            foreach (var chunk in vector.GetProperty("chunks").EnumerateArray())
            { if (meter.Add(chunk[0].GetDouble(), chunk[1].GetInt32())) break; }
            var result = meter.Finish(vector.TryGetProperty("end", out var end) ? end.GetDouble() : meter.MaximumMs, vector.TryGetProperty("end", out _));
            var expected = vector.GetProperty("expect");
            if (expected.ValueKind == JsonValueKind.Null || !expected.TryGetProperty("kbps", out var rate)) { Assert.Null(result); continue; }
            Assert.True(result != null, vector.GetProperty("name").GetString());
            Assert.Equal(rate.GetInt32(), result!.Kbps);
            Assert.Equal(expected.GetProperty("bytes").GetInt64(), result.Bytes);
            Assert.Equal(expected.GetProperty("duration_ms").GetInt32(), result.DurationMs);
            Assert.Equal(expected.GetProperty("lower_bound").GetBoolean(), result.LowerBound);
        }
    }
    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task WireNegotiatesOptionalFieldsAndProtectsOldServers(bool current)
    {
        using var wire = new Wire { Current = current };
        var client = Client(wire); var api = new PlaybackApi(client);
        var started = await api.StartPlaybackV3Async(new() { FileId = 42,
            ClientFeatures = ["playback_plan_v3", "buffering_quality_v1", "connection_speed_v1", "playback_plan_summary_v1"],
            BandwidthEstimateKbps = 5600, BandwidthEstimateSource = "observed_rebuffer", ObservedThroughputKbps = 3000, LearnedLimit = "clear" });
        var body = wire.Requests.Single(r => r.Path.EndsWith("/start")).Body;
        Assert.Equal(current, body.TryGetProperty("observed_throughput_kbps", out _));
        Assert.Equal(current, body.GetProperty("client_features").EnumerateArray().Any(v => v.GetString() == "buffering_quality_v1"));
        var session = new PlaybackStartResponse
        {
            SessionId = started.SessionId!, PlaybackAttemptId = body.GetProperty("playback_attempt_id").GetString(),
            PlanId = started.PlaybackPlan!.PlanId, PlanAttemptKey = started.PlaybackPlan.PlanAttemptKey,
        };
        await api.ReportRouteEventAsync(session, "plan_summary");
        await api.ReportRouteEventAsync(session, "plan_failed", failure: PlaybackRouteFailure.MediaLoad);
        var events = wire.Requests.Where(r => r.Path.EndsWith("/route-events")).Select(r => r.Body).ToArray();
        Assert.Equal(current ? 1 : 0, events.Count(e => e.GetProperty("event").GetString() == "plan_summary"));
        var failed = Assert.Single(events, e => e.GetProperty("event").GetString() == "plan_failed");
        Assert.Equal(session.SessionId, failed.GetProperty("session_id").GetString());
        Assert.Equal(session.PlaybackAttemptId, failed.GetProperty("playback_attempt_id").GetString());
        Assert.Equal(session.PlanId, failed.GetProperty("plan_id").GetString());
        Assert.Equal(session.PlanAttemptKey, failed.GetProperty("plan_attempt_key").GetString());
        Assert.Equal("file_load_error", failed.GetProperty("failure_classification").GetString());
    }

    [Theory]
    [InlineData(PlaybackRouteFailure.StartupTimeout, "startup_timeout")]
    [InlineData(PlaybackRouteFailure.MediaLoad, "file_load_error")]
    [InlineData(PlaybackRouteFailure.DirectTransport, "direct_transport_error")]
    [InlineData(PlaybackRouteFailure.Decoder, "decoder_error")]
    public async Task PlanFailureSendsAClassifiedEventOncePerPlan(PlaybackRouteFailure failure, string classification)
    {
        using var wire = new Wire { Current = true };
        var api = new PlaybackApi(Client(wire));
        var started = await api.StartPlaybackV3Async(new() { FileId = 42, ClientFeatures = ["playback_plan_summary_v1"] });
        PlaybackStartResponse Plan(string id) => new()
        {
            SessionId = started.SessionId!, PlanId = id, PlanAttemptKey = "same-key", PlaybackAttemptId = "fixture-attempt",
            ProtocolVersion = 3,
        };
        await api.ReportRouteEventAsync(Plan("plan-a"), "plan_failed", failure: failure);
        await api.ReportRouteEventAsync(Plan("plan-a"), "plan_failed", failure: PlaybackRouteFailure.Decoder);
        await api.ReportRouteEventAsync(Plan("plan-b"), "plan_failed", failure: failure);

        var events = wire.Requests.Where(r => r.Path.EndsWith("/route-events")).Select(r => r.Body).ToArray();
        Assert.Equal(["plan-a", "plan-b"], events.Select(body => body.GetProperty("plan_id").GetString()).ToArray());
        Assert.NotEqual(events[0].GetProperty("event_id").GetString(), events[1].GetProperty("event_id").GetString());
        Assert.All(events, body =>
        {
            Assert.True(Guid.TryParseExact(body.GetProperty("event_id").GetString(), "D", out _));
            Assert.Equal("11111111-1111-4111-8111-111111111111", body.GetProperty("installation_id").GetString());
            Assert.Equal(started.SessionId, body.GetProperty("session_id").GetString());
            Assert.Equal("fixture-attempt", body.GetProperty("playback_attempt_id").GetString());
            Assert.Equal("same-key", body.GetProperty("plan_attempt_key").GetString());
            Assert.Equal("plan_failed", body.GetProperty("event").GetString());
            Assert.Equal(classification, body.GetProperty("failure_classification").GetString());
            Assert.Empty(body.GetProperty("diagnostics").EnumerateObject().ToArray());
        });
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task OnlyDecoderFailuresRemainReportableAfterAPlanProducesOutput(bool current)
    {
        using var wire = new Wire { Current = current };
        var api = new PlaybackApi(Client(wire));
        var started = await api.StartPlaybackV3Async(new() { FileId = 42, ClientFeatures = ["playback_plan_summary_v1"] });
        var session = new PlaybackStartResponse { SessionId = started.SessionId!, PlanId = "plan", PlaybackAttemptId = "fixture-attempt" };

        await api.ReportRouteEventAsync(session, "first_frame");
        await api.ReportRouteEventAsync(session, "plan_failed", failure: PlaybackRouteFailure.StartupTimeout);
        await api.ReportRouteEventAsync(session, "plan_failed", failure: PlaybackRouteFailure.MediaLoad);
        await api.ReportRouteEventAsync(session, "plan_failed", failure: PlaybackRouteFailure.DirectTransport);
        await api.ReportRouteEventAsync(session, "plan_failed", failure: PlaybackRouteFailure.Decoder);

        var events = wire.Requests.Where(r => r.Path.EndsWith("/route-events")).Select(r => r.Body).ToArray();
        Assert.Equal(2, events.Length);
        Assert.Equal("first_frame", events[0].GetProperty("event").GetString());
        Assert.False(events[0].TryGetProperty("failure_classification", out _));
        Assert.Equal("decoder_error", events[1].GetProperty("failure_classification").GetString());
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task LocalOutputWithoutAFirstFrameEventSuppressesLaterStartupFailures(bool current)
    {
        using var wire = new Wire { Current = current };
        var api = new PlaybackApi(Client(wire));
        var started = await api.StartPlaybackV3Async(new() { FileId = 42, ClientFeatures = ["playback_plan_summary_v1"] });
        var session = new PlaybackStartResponse { SessionId = started.SessionId!, PlanId = "audiobook-part", PlaybackAttemptId = "fixture-attempt" };
        api.MarkRoutePlanFramed(session);

        await api.ReportRouteEventAsync(session, "plan_failed", failure: PlaybackRouteFailure.DirectTransport);
        Assert.DoesNotContain(wire.Requests, r => r.Path.EndsWith("/route-events"));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SummaryBodySendsRecoveryFieldsOnlyWhenAdvertised(bool supportsRecovery)
    {
        using var wire = new Wire { Current = true, SupportsRecovery = supportsRecovery };
        var api = new PlaybackApi(Client(wire));
        var session = await api.StartPlaybackV3Async(new() { FileId = 42, ClientFeatures = ["playback_plan_summary_v1"] });
        await api.ReportRouteEventAsync(new() { SessionId = session.SessionId!, PlanId = "plan" }, "plan_summary",
            diagnostics: new Dictionary<string, string>
            {
                ["played_ms"] = "125000", ["throughput_kbps"] = "11000",
                ["clean_played_ms"] = "120000", ["headroom_kbps"] = "10000",
            });
        var sent = wire.Requests.Single(r => r.Path.EndsWith("/route-events")).Body.GetProperty("diagnostics");
        Assert.Equal(supportsRecovery
            ? """{"played_ms":"125000","throughput_kbps":"11000","clean_played_ms":"120000","headroom_kbps":"10000"}"""
            : """{"played_ms":"125000","throughput_kbps":"11000"}""", sent.GetRawText());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoPendingSummaryUsesNoTimer(bool supportsSummary)
    {
        var clock = new DashboardManualTime();
        using var wire = new Wire { Current = supportsSummary };
        var api = new PlaybackApi(Client(wire)) { PlanSummaryWaitClock = clock };
        var started = await api.StartPlaybackV3Async(new() { FileId = 42, ClientFeatures = ["playback_plan_summary_v1"] });
        if (!supportsSummary)
            await api.ReportRouteEventAsync(new() { SessionId = started.SessionId!, PlanId = "plan" }, "plan_summary");
        await api.GetConnectionAsync(api.CaptureConnectionOwner());
        clock.Advance(TimeSpan.FromMilliseconds(1_000));
        Assert.Equal(0, clock.TimerCallbacks);
        Assert.DoesNotContain(wire.Requests, r => r.Path.EndsWith("/route-events"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuccessorStartAndRecoveryReadWaitForEndingSummary(bool start)
    {
        var clock = new DashboardManualTime();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wire = new Wire { Current = true, SummaryResponse = release.Task };
        var api = new PlaybackApi(Client(wire)) { PlanSummaryWaitClock = clock };
        var session = await api.StartPlaybackV3Async(new() { FileId = 42, ClientFeatures = ["playback_plan_summary_v1"] });
        var summary = api.ReportRouteEventAsync(new() { SessionId = session.SessionId!, PlanId = "plan", PlaybackAttemptId = "attempt" }, "plan_summary");
        await wire.SummaryStarted.Task;
        Assert.Contains(wire.Requests, r => r.Path.EndsWith("/route-events"));
        Task next = start ? api.StartPlaybackV3Async(new() { FileId = 43 })
            : PlaybackConnectionService.For(api).PlaybackEndedAsync("fixture", true, "wifi", true);
        Assert.False(next.IsCompleted);
        Assert.Single(wire.Requests.Where(r => r.Path.EndsWith("/start")));
        Assert.DoesNotContain(wire.Requests, r => r.Path.EndsWith("/connection"));
        release.SetResult();
        await Task.WhenAll(summary, next);
        clock.Advance(TimeSpan.FromMilliseconds(1_000));
        Assert.Equal(0, clock.TimerCallbacks);
        Assert.Equal(start ? 2 : 1, wire.Requests.Count(r => r.Path.EndsWith("/start")));
        Assert.Equal(start ? 0 : 1, wire.Requests.Count(r => r.Path.EndsWith("/connection")));
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingSummariesShareOneSecondDeadline(bool start)
    {
        var clock = new DashboardManualTime();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wire = new Wire { Current = true, SummaryResponse = release.Task };
        var api = new PlaybackApi(Client(wire)) { PlanSummaryWaitClock = clock };
        var session = await api.StartPlaybackV3Async(new() { FileId = 42, ClientFeatures = ["playback_plan_summary_v1"] });
        var first = api.ReportRouteEventAsync(new() { SessionId = session.SessionId!, PlanId = "first" }, "plan_summary");
        var second = api.ReportRouteEventAsync(new() { SessionId = session.SessionId!, PlanId = "second" }, "plan_summary");
        await wire.SummaryStarted.Task;
        Task next = start ? api.StartPlaybackV3Async(new() { FileId = 43 })
            : api.GetConnectionAsync(api.CaptureConnectionOwner());
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(next.IsCompleted);
        try
        {
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.Equal(1, clock.TimerCallbacks);
            await next;
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(first, second);
    }

    [Fact]
    public async Task FailedSummaryUnblocksAConnectionRead()
    {
        var clock = new DashboardManualTime();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wire = new Wire { Current = true, SummaryResponse = release.Task };
        var api = new PlaybackApi(Client(wire)) { PlanSummaryWaitClock = clock };
        var session = await api.StartPlaybackV3Async(new() { FileId = 42, ClientFeatures = ["playback_plan_summary_v1"] });
        var summary = api.ReportRouteEventAsync(new() { SessionId = session.SessionId!, PlanId = "plan" }, "plan_summary");
        await wire.SummaryStarted.Task;
        var read = api.GetConnectionAsync(api.CaptureConnectionOwner());
        Assert.False(read.IsCompleted);
        release.SetException(new HttpRequestException("Simulated route event failure"));
        await Assert.ThrowsAsync<HttpRequestException>(() => summary);
        await read;
        Assert.Equal(0, clock.TimerCallbacks);
    }

    [Theory]
    [InlineData("viewer")]
    [InlineData("signout")]
    [InlineData("server")]
    public async Task WaitingStartStopsWhenItsOwnerLeaves(string reason)
    {
        var clock = new DashboardManualTime();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wire = new Wire { Current = true, SummaryResponse = release.Task };
        var client = Client(wire);
        var api = new PlaybackApi(client) { PlanSummaryWaitClock = clock };
        var session = await api.StartPlaybackV3Async(new() { FileId = 42, ClientFeatures = ["playback_plan_summary_v1"] });
        var summary = api.ReportRouteEventAsync(new() { SessionId = session.SessionId!, PlanId = "plan" }, "plan_summary");
        await wire.SummaryStarted.Task;
        using var viewer = new CancellationTokenSource();
        var next = api.StartPlaybackV3Async(new() { FileId = 43 }, viewer.Token);
        Assert.False(next.IsCompleted);
        if (reason == "signout") client.ClearAuth();
        else if (reason == "server") client.SetBaseUrl("https://next-connection-fixture.invalid");
        else viewer.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
            Assert.Single(wire.Requests.Where(r => r.Path.EndsWith("/start")));
            if (reason == "server")
            {
                await api.GetConnectionAsync(api.CaptureConnectionOwner());
                Assert.False(summary.IsCompleted);
            }
            Assert.Equal(0, clock.TimerCallbacks);
        }
        finally { release.TrySetResult(); }
        if (reason == "viewer") await summary;
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => summary);
    }

    [Fact]
    public async Task NewProfileWaitsForPreviousProfilesSummaryWithoutRelabelingIt()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wire = new Wire { Current = true, SummaryResponse = release.Task };
        var client = Client(wire);
        var api = new PlaybackApi(client);
        var session = await api.StartPlaybackV3Async(new() { FileId = 42, ClientFeatures = ["playback_plan_summary_v1"] });
        var summary = api.ReportRouteEventAsync(new() { SessionId = session.SessionId!, PlanId = "plan", PlaybackAttemptId = "attempt" }, "plan_summary");
        await wire.SummaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        client.SetProfile("replacement");
        var read = api.GetConnectionAsync(api.CaptureConnectionOwner());
        Assert.False(read.IsCompleted);
        Assert.DoesNotContain(wire.Requests, r => r.Path.EndsWith("/connection"));
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => summary.WaitAsync(TimeSpan.FromSeconds(5)));
        await read.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("profile", wire.Requests.Single(r => r.Path.EndsWith("/route-events")).Profile);
        Assert.Equal("replacement", wire.Requests.Single(r => r.Path.EndsWith("/connection")).Profile);
    }
    [Fact] public async Task AmbiguousReplanRetriesTheExactBodyAndRequestId()
    {
        using var wire = new Wire { Current = true, InterruptReplan = true };
        var api = new PlaybackApi(Client(wire));
        var started = await api.StartPlaybackV3Async(new() { FileId = 42 });
        await api.ReplanPlaybackV3Async(started.SessionId!, new() { Operation = "quality_change", BandwidthEstimateKbps = 5600,
            BandwidthEstimateSource = "observed_rebuffer", ClientFeatures = ["playback_plan_v3", "buffering_quality_v1"] });
        var sent = wire.Requests.Where(r => r.Path.EndsWith("/replan")).ToArray();
        Assert.Equal(2, sent.Length); Assert.Equal(sent[0].Body.GetRawText(), sent[1].Body.GetRawText());
    }
    [Fact] public async Task ConnectionReadsReportsAndResetRetainCapturedOwner()
    {
        using var wire = new Wire { Current = true }; var client = Client(wire); var api = new PlaybackApi(client);
        var owner = api.CaptureConnectionOwner();
        var state = await api.GetConnectionAsync(owner);
        Assert.Equal(5600, state.LearnedLimit!.Kbps);
        Assert.Equal(TimeSpan.FromHours(24), state.LearnedLimit.ExpiresAt - state.LearnedLimit.ObservedAt);
        Assert.Null(state.RetestAfter);
        await api.ReportConnectionProbeAsync(owner, new() { Kbps = 16000, Bytes = 1000000, DurationMs = 500, Manual = true, Transport = "ethernet" });
        await api.ResetLearnedConnectionLimitAsync(owner);
        Assert.True(wire.Requests.Single(r => r.Path.EndsWith("/results")).Body.GetProperty("manual").GetBoolean());
        client.SetProfile("retired");
        var count = wire.Requests.Count;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.ResetLearnedConnectionLimitAsync(owner));
        Assert.Equal(count, wire.Requests.Count);
    }
    [Fact] public async Task MeteredOrBusyPlaybackCannotStartManualProbe()
    {
        using var wire = new Wire(); var service = PlaybackConnectionService.For(new PlaybackApi(Client(wire)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.TestAsync("n", true, "wifi"));
        service.SetMediaActive(true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.TestAsync("n", false, "ethernet"));
        Assert.Empty(wire.Requests);
    }
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task LimitedPlaybackReadsConnectionOnEndOnlyWithAcceptedServerRecovery(bool recovery, bool replace)
    {
        using var wire = new Wire { Current = true, LimitedStart = !replace, SupportsRecovery = replace ? !recovery : recovery };
        var client = Client(wire); var api = new PlaybackApi(client);
        using var auth = new AuthService(client, new AuthApi(client));
        using var manager = new PlaybackManager(api, new CatalogApi(client), auth, client);
        var observer = PlaybackConnectionService.For(api);
        observer.SetMediaActive(true);
        await manager.StartSessionAsync(42, preferences: new PlaybackQualityPreferences(client.CaptureContext(), "auto", null)
            { BufferingQualityMode = "always" });
        if (replace)
        {
            Assert.Equal(!recovery, manager.SupportsConnectionRecovery);
            wire.SupportsRecovery = recovery;
            wire.ReplaceOnReplan = wire.LimitedStart = true;
            await manager.ReplanQualityAsync("auto", 8);
        }
        Assert.Null(observer.State);
        Assert.NotNull(manager.ConnectionPlan!.BandwidthLimit);
        Assert.Equal(recovery, manager.SupportsConnectionRecovery);
        foreach (var start in wire.Requests.Where(r => r.Path.EndsWith("/start")))
            Assert.DoesNotContain(start.Body.GetProperty("client_features").EnumerateArray(), f => f.GetString() == "connection_recovery_v1");

        var planLimited = manager is { SupportsConnectionRecovery: true, ConnectionPlan.BandwidthLimit: not null };
        await manager.StopSessionAsync();
        observer.SetMediaActive(false);
        await observer.PlaybackEndedAsync("fixture", true, "wifi", planLimited);
        Assert.Equal(recovery ? 1 : 0, wire.Requests.Count(r => r.Path == "/api/v2/playback/connection"));
    }
    [Theory]
    [InlineData("always", "replan")]
    [InlineData("ask", "prompt")]
    public async Task RefusedVersionSwitchLeavesOriginalPlanProtectedWithoutDuplicateSummary(string mode, string action)
    {
        using var wire = new Wire { Current = true, SupportsRecovery = true };
        var client = Client(wire); var api = new PlaybackApi(client);
        using var auth = new AuthService(client, new AuthApi(client));
        using var manager = new PlaybackManager(api, new CatalogApi(client), auth, client);
        var original = await manager.StartSessionAsync(42, preferences: new PlaybackQualityPreferences(client.CaptureContext(), "auto", null)
            { BufferingQualityMode = mode });
        var c = new BufferingQualityController(mode);
        c.Adopt(new(original.PlanId!, "first", "auto", "1080p", 8_000,
            [new() { Label = "720p", BitrateKbps = 4_000 }]), 0);
        c.Observe(new(0, false, false, false, false, false, 0, null));
        c.Observe(new(11_000, true, false, false, false, false, 0, 3_000));
        c.Observe(new(12_500, false, false, false, false, false, 0, 3_000));
        manager.FlushPlanSummaryBeforeStart = outgoing =>
        {
            Assert.Same(original, outgoing);
            if (c.EndSummary(13_000) is { } summary)
                _ = api.ReportRouteEventAsync(outgoing, "plan_summary", diagnostics: summary.Diagnostics(8_000, true));
        };
        wire.RefuseStart = true;
        await Assert.ThrowsAsync<PlaybackPlanTerminalException>(() =>
            manager.StartOwnedReplacementSessionAsync(43, 13, _ => throw new InvalidOperationException(), forceStartPosition: true));
        Assert.Same(original, manager.CurrentSession);
        Assert.False(manager.SessionRetirementPending);
        c.Observe(new(14_000, true, false, false, false, false, 0, 3_000));
        Assert.Equal(action, c.Observe(new(15_500, false, false, false, false, false, 0, 3_000))?.Kind);
        Assert.Null(c.EndSummary(16_000));
        Assert.Single(wire.Requests.Where(r => r.Path.EndsWith("/route-events") && r.Body.GetProperty("event").GetString() == "plan_summary"));
    }

    [Fact] public async Task BufferingActionCannotReplanAfterAnotherQualityPlanWasAccepted()
    {
        using var wire = new Wire { Current = true }; var client = Client(wire); var api = new PlaybackApi(client);
        using var auth = new AuthService(client, new AuthApi(client));
        using var manager = new PlaybackManager(api, new CatalogApi(client), auth, client);
        await manager.StartSessionAsync(42, preferences: new PlaybackQualityPreferences(client.CaptureContext(), "auto", null));
        var observedPlan = manager.CurrentSession;
        await manager.ReplanQualityAsync("720p", 0);
        var count = wire.Requests.Count(r => r.Path.EndsWith("/replan"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.ReplanBufferingQualityAsync(
            new("auto", 5600, "observed_rebuffer", 3000), 0, CancellationToken.None, observedPlan));
        Assert.Equal(count, wire.Requests.Count(r => r.Path.EndsWith("/replan")));
        Assert.Equal("720p", manager.QualityPreference);
    }
    [Theory]
    [InlineData("never", false, false)]
    [InlineData("never", true, false)]
    [InlineData("never", false, true)]
    [InlineData("never", true, true)]
    [InlineData("always", false, false)]
    [InlineData("always", true, false)]
    [InlineData("always", false, true)]
    [InlineData("always", true, true)]
    public async Task SubtitleInventoryRefreshHonorsLearnedLimitOptOutWithoutSendingEstimates(string mode, bool unresolvedGrant, bool ignoreMeasurements)
    {
        using var wire = new Wire { Current = true }; var client = Client(wire); var api = new PlaybackApi(client);
        using var auth = new AuthService(client, new AuthApi(client));
        using var manager = new PlaybackManager(api, new CatalogApi(client), auth, client);
        var session = await manager.StartSessionAsync(42,
            preferences: new PlaybackQualityPreferences(client.CaptureContext(), "auto", null) { BufferingQualityMode = mode });
        session.SelectedSubtitleTrackId = unresolvedGrant ? "grant-without-an-ordinal" : session.SubtitleUrls[0].TrackId;
        Assert.Null(session.SelectedSubtitleTrackIndex);
        manager.ConnectionPlan!.Subtitle.TrackId = session.SelectedSubtitleTrackId;
        manager.IgnoreConnectionMeasurements = ignoreMeasurements;
        manager.KeptBufferingEstimateKbps = 5600;

        var replacement = await manager.RefreshSubtitleInventoryForOwnerAsync(8,
            candidate => ReferenceEquals(candidate, session), (_, _) => true);

        Assert.NotNull(replacement);
        Assert.Same(replacement, manager.CurrentSession);
        var body = Assert.Single(wire.Requests.Where(r => r.Path.EndsWith("/replan"))).Body;
        Assert.Equal(unresolvedGrant ? "quality_change" : "track_change", body.GetProperty("operation").GetString());
        Assert.Equal("auto", body.GetProperty("quality_preference").GetString());
        if (mode == "never" || ignoreMeasurements) Assert.Equal("ignore", body.GetProperty("learned_limit").GetString());
        else Assert.False(body.TryGetProperty("learned_limit", out _));
        foreach (var field in new[] { "bandwidth_estimate_kbps", "bandwidth_estimate_source", "observed_throughput_kbps" })
            Assert.False(body.TryGetProperty(field, out _), field + " must not re-tier an inventory refresh.");
        Assert.Equal(5600, manager.KeptBufferingEstimateKbps);

        // Real quality changes still use the existing connection policy.
        await manager.ReplanQualityAsync("auto", 8);
        var quality = wire.Requests.Last(r => r.Path.EndsWith("/replan")).Body;
        Assert.Equal("quality_change", quality.GetProperty("operation").GetString());
        if (ignoreMeasurements) Assert.False(quality.TryGetProperty("bandwidth_estimate_kbps", out _));
        else Assert.Equal(5600, quality.GetProperty("bandwidth_estimate_kbps").GetInt32());
        if (mode == "never" || ignoreMeasurements) Assert.Equal("ignore", quality.GetProperty("learned_limit").GetString());
        else Assert.False(quality.TryGetProperty("learned_limit", out _));
    }
    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task StartReusesOneCapabilitySnapshotAndOneScopedPreferenceBatch(bool current)
    {
        using var wire=new Wire { Current=current }; var client=Client(wire); var api=new PlaybackApi(client);
        using var auth=new AuthService(client,new AuthApi(client)); using var manager=new PlaybackManager(api,new CatalogApi(client),auth,client);
        var prefs=await manager.ResolveQualityPreferencesAsync();
        await manager.StartSessionAsync(42,preferences:prefs);
        Assert.Single(wire.Requests.Where(r=>r.Path.EndsWith("/capabilities")));
        Assert.Single(wire.Requests.Where(r=>r.Path.EndsWith("/effective")));
        Assert.Equal(current,wire.Queries.Single(q=>q.Path.EndsWith("/effective")).Query.Contains("playback.buffering_quality_mode"));
    }
    [Fact] public async Task MissingOptionalPreferencePreservesFixedQualityAndCapWithoutBlockingStart()
    {
        using var wire=new Wire { Current=true, MissingBufferingPreference=true }; var client=Client(wire); var api=new PlaybackApi(client);
        using var auth=new AuthService(client,new AuthApi(client)); using var manager=new PlaybackManager(api,new CatalogApi(client),auth,client);
        var prefs=await manager.ResolveQualityPreferencesAsync(); await manager.StartSessionAsync(42,preferences:prefs);
        var body=wire.Requests.Single(r=>r.Path.EndsWith("/start")).Body;
        Assert.Equal("720p",body.GetProperty("quality_preference").GetString());
        Assert.Equal(4000,body.GetProperty("bandwidth_cap_kbps").GetInt32());
        Assert.Equal("ignore",body.GetProperty("learned_limit").GetString());
        Assert.Equal("never",manager.BufferingQualityMode);
    }
    [Fact] public void ReadingFreshnessAndLowerBoundTargetControlAutomaticTesting()
    {
        var now = DateTimeOffset.UtcNow;
        var cap = new PlaybackCapabilityV3 { BandwidthProbeTargetKbps = 16000, BandwidthProbeMaxAgeSeconds = 60 };
        var state = new PlaybackConnectionState { Probe = new() { Kbps = 8000, LowerBound = true, MeasuredAt = now } };
        Assert.False(PlaybackConnectionService.ProvesConnection(state, cap, now));
        state.Probe.LowerBound = false;
        Assert.True(PlaybackConnectionService.ProvesConnection(state, cap, now));
        Assert.False(PlaybackConnectionService.ProvesConnection(state, cap, now.AddSeconds(61)));
        state.PlaybackSample = new() { Kbps = 20000, MeasuredAt = now };
        Assert.True(PlaybackConnectionService.ProvesConnection(state, cap, now));
    }

    [Theory]
    [InlineData(8_000, 10_000, 180_000, 5, false, "wifi", true)]
    [InlineData(8_000, 9_999, 180_000, 5, false, "wifi", false)]
    [InlineData(16_000, 30_000, 180_000, 5, false, "wifi", false)]
    [InlineData(8_000, 30_000, 180_000, 2, false, "wifi", false)]
    [InlineData(8_000, 30_000, 119_999, 5, false, "wifi", false)]
    [InlineData(8_000, 30_000, 180_000, 5, true, "wifi", false)]
    [InlineData(8_000, 30_000, 180_000, 5, false, "ethernet", false)]
    public async Task KeptProbeIsReplacedOnlyWhenTheCurrentCleanWindowOutgrowsIt(
        int kbps, int headroom, long cleanMs, int ageMinutes, bool lowerBound, string network, bool replaced)
    {
        var clock = new DashboardManualTime();
        var now = clock.GetUtcNow();
        var state = new PlaybackConnectionState
        {
            Probe = new() { Kbps = kbps, MeasuredAt = now.AddMinutes(-ageMinutes), LowerBound = lowerBound, Transport = "wifi" },
            PlaybackSample = new() { Kbps = 19_000, MeasuredAt = now.AddMinutes(-1) },
        };
        using var wire = new Wire
        {
            Current = true, SupportsRecovery = true, ProbeTargetKbps = 16_000,
            ConnectionJson = JsonSerializer.Serialize(state, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }),
        };
        var api = new PlaybackApi(Client(wire));
        var service = new PlaybackConnectionService(api, clock);
        await service.RefreshAsync("wifi", false, "wifi", false);

        service.NotePlaybackRecovery(api.CaptureConnectionOwner(), network, cleanMs, headroom);
        var probe = Assert.IsType<PlaybackConnectionProbe>(service.State?.Probe);
        Assert.Equal(replaced ? headroom : kbps, probe.Kbps);
        Assert.Equal(replaced || lowerBound, probe.LowerBound);
        Assert.Equal(replaced ? now : now.AddMinutes(-ageMinutes), probe.MeasuredAt);
        Assert.Equal("wifi", probe.Transport);
        Assert.Equal(19_000, service.State!.PlaybackSample!.Kbps);

        await service.RefreshAsync("wifi", false, "wifi", false);
        Assert.Equal(kbps, service.State!.Probe!.Kbps);
        Assert.Equal(lowerBound, service.State.Probe.LowerBound);
    }
    internal static string Find(params string[] path)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        { var file = Path.Combine(new[] { dir.FullName, "tests", "SiloPlayer.Tests", "Fixtures" }.Concat(path).ToArray()); if (File.Exists(file)) return file; }
        throw new FileNotFoundException();
    }
    private static SiloApiClient Client(Wire wire) { var c = new SiloApiClient(new HttpClient(wire)); c.SetBaseUrl("https://connection-fixture.invalid"); c.SetProfile("profile"); return c; }
    private sealed class Wire : HttpMessageHandler
    {
        public bool Current, InterruptReplan, MissingBufferingPreference;
        public bool SupportsRecovery, LimitedStart, ReplaceOnReplan, RefuseStart;
        public string? ConnectionJson { get; init; }
        public int? ProbeTargetKbps { get; init; }
        public Task? SummaryResponse { get; init; }
        public TaskCompletionSource SummaryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<(string Path, JsonElement Body, string? Profile)> Requests { get; } = [];
        public List<(string Path,string Query)> Queries { get; }=[];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Queries.Add((path,request.RequestUri.Query));
            Requests.Add((path, JsonDocument.Parse(request.Content == null ? "{}" : await request.Content.ReadAsStringAsync(ct)).RootElement.Clone(),
                request.Headers.TryGetValues("X-Profile-Id", out var profiles) ? profiles.Single() : null));
            if (path.EndsWith("/route-events") && SummaryResponse != null)
            {
                SummaryStarted.TrySetResult();
                await SummaryResponse.WaitAsync(ct);
            }
            if (path.EndsWith("/replan") && InterruptReplan && Requests.Count(r => r.Path.EndsWith("/replan")) == 1) throw new HttpRequestException("Ambiguous response loss");
            var payload = path switch
            {
                "/api/v2/playback/capabilities" => "{\"allowed\":true,\"state\":\"available\",\"installation_id\":\"11111111-1111-4111-8111-111111111111\",\"protocol_versions\":[3],\"features\":" + (Current ? "[\"buffering_quality_v1\",\"connection_speed_v1\",\"playback_plan_summary_v1\"]" : "[]") + "}",
                "/api/v2/playback/start" when RefuseStart => """{"outcome":"adaptation_unavailable","terminal":{"reason":"source_unreadable","retryable":false}}""",
                "/api/v2/playback/start" => File.ReadAllText(Find("PlaybackV2", "playback_start_opaque_ids.json")),
                _ when path.EndsWith("/replan") && ReplaceOnReplan => """{"outcome":"adaptation_unavailable","terminal":{"reason":"replacement_required","retryable":true}}""",
                _ when path.EndsWith("/replan") => File.ReadAllText(Find("PlaybackV2", "playback_replan_reanchored.json")),
                _ when path.EndsWith("/progress") => """{"outcome":"applied"}""",
                _ when request.Method == HttpMethod.Delete => """{"outcome":"stopped"}""",
                "/api/v2/playback/connection" => ConnectionJson ?? """{"connection":"local","learned_limit":{"kbps":5600,"observed_at":"2026-10-24T00:00:00Z","expires_at":"2026-10-25T00:00:00Z"}}""",
                "/api/v2/settings/values/effective" => MissingBufferingPreference
                    ? """{"items":[{"key":"playback.preferred_quality","value":"720p"},{"key":"playback.max_bitrate_kbps","value":4000}]}"""
                    : """{"items":[{"key":"playback.buffering_quality_mode","value":"always","source":"default"}]}""",
                _ => "{}",
            };
            if (SupportsRecovery && path.EndsWith("/capabilities"))
            {
                var capability = JsonNode.Parse(payload)!;
                capability["features"]!.AsArray().Add("connection_recovery_v1");
                if (ProbeTargetKbps is int target) capability["bandwidth_probe_target_kbps"] = target;
                payload = capability.ToJsonString();
            }
            if (LimitedStart && path.EndsWith("/start"))
            {
                var decision = JsonNode.Parse(payload)!;
                decision["playback_plan"]!["bandwidth_limit"] = JsonNode.Parse(
                    """{"kbps":5600,"source":"observed_rebuffer","expires_at":"2030-01-01T00:00:00Z"}""");
                payload = decision.ToJsonString();
                if (ReplaceOnReplan) payload = payload.Replace("11111111-1111-4111-8111-111111111111", "22222222-2222-4222-8222-222222222222");
            }
            return new(path.EndsWith("/results") || path.EndsWith("/learned-limit") ? HttpStatusCode.NoContent : HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        }
    }
}
