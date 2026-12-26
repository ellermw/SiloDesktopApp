using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.DirectConnections;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.DirectConnections;
using static SiloPlayer.Tests.DirectConnectionSamples;

namespace SiloPlayer.Tests;

/// <summary><c>media_transport</c> in the real start and replan bodies, and the session transport each answer binds.</summary>
public sealed class DirectConnectionPlaybackTests
{
    private sealed class Wire : HttpMessageHandler
    {
        public string? StartAnswer, ReplanAnswer;
        public bool ReplaceFirstStart, Multipart, ReplaceReplan;
        public Func<Task>? BeforeReplacementRequired;
        public int UnreachableReplans;
        public Action? OnUnreachableReplan;
        private int _starts;
        public List<(string Path, JsonElement Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var text = request.Content == null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            lock (Requests) Requests.Add((path, JsonDocument.Parse(text.Length == 0 ? "{}" : text).RootElement.Clone()));
            if (path.EndsWith("/replan") && UnreachableReplans > 0)
            {
                OnUnreachableReplan?.Invoke();
                UnreachableReplans--;
                throw new HttpRequestException("Network unavailable");
            }
            if (path.EndsWith("/progress") && UnreachableReplans > 0)
                throw new HttpRequestException("Network unavailable");
            if (ReplaceFirstStart && path.EndsWith("/api/v2/playback/start") && Interlocked.Increment(ref _starts) == 1)
            {
                if (BeforeReplacementRequired != null) await BeforeReplacementRequired();
                return new(HttpStatusCode.Created)
                {
                    Content = new StringContent("""
                        {"protocol_version":3,"outcome":"adaptation_unavailable","terminal":
                            {"reason":"replacement_required","retryable":true,"message":"Fixture diagnostic."}}
                        """, Encoding.UTF8, "application/json"),
                };
            }
            if (ReplaceReplan && path.EndsWith("/replan"))
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"outcome":"adaptation_unavailable","terminal":{"reason":"replacement_required","retryable":true}}""",
                        Encoding.UTF8, "application/json"),
                };
            if (request.Method == HttpMethod.Delete)
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(File.ReadAllText(PlaybackConnectionTests.Find("PlaybackV2", "playback_stop_completed.json")),
                        Encoding.UTF8, "application/json"),
                };
            var payload =
                path.EndsWith("/api/v2/playback/capabilities") ? "{\"allowed\":true,\"state\":\"available\",\"installation_id\":\"11111111-1111-4111-8111-111111111111\",\"protocol_versions\":[3],\"features\":[\"buffering_quality_v1\",\"connection_speed_v1\",\"playback_plan_summary_v1\"]}"
                : path.EndsWith("/api/v2/playback/start") ? Answer(File.ReadAllText(PlaybackConnectionTests.Find("PlaybackV2", "playback_start_opaque_ids.json")), StartAnswer)
                : path.EndsWith("/replan") ? Answer(File.ReadAllText(PlaybackConnectionTests.Find("PlaybackV2", "playback_replan_reanchored.json")), ReplanAnswer)
                : path.EndsWith("/progress") ? File.ReadAllText(PlaybackConnectionTests.Find("PlaybackV2", "playback_progress_applied.json"))
                : path.EndsWith("/api/v2/playback/connection") ? """{"connection":"local","learned_limit":{"kbps":5600,"observed_at":"2026-10-24T00:00:00Z","expires_at":"2026-10-25T00:00:00Z"}}"""
                : path.EndsWith("/api/v2/settings/values/effective") ? """{"items":[{"key":"playback.buffering_quality_mode","value":"always","source":"default"}]}"""
                : "{}";
            if (Multipart)
            {
                if (path.EndsWith("/api/v2/playback/capabilities"))
                    payload = payload.Replace("\"playback_plan_summary_v1\"", "\"playback_plan_summary_v1\",\"multipart_item_timeline_v1\"");
                // Every part and every replacement is a session of its own.
                if (path.EndsWith("/api/v2/playback/start"))
                    payload = payload.Replace("11111111-1111-4111-8111-111111111111", $"11111111-1111-4111-8111-{Bodies("/api/v2/playback/start").Count:D12}");
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        }

        public List<JsonElement> Bodies(string suffix) { lock (Requests) return Requests.Where(r => r.Path.EndsWith(suffix)).Select(r => r.Body).ToList(); }

        private static string Answer(string fixture, string? transport)
        {
            if (transport == null) return fixture;
            const string anchor = "\"delivery\": \"original_http\",";
            var at = fixture.IndexOf(anchor, StringComparison.Ordinal);
            Assert.True(at >= 0, "fixture anchor");
            return fixture.Insert(at + anchor.Length, " \"media_transport\": \"" + transport + "\",");
        }
    }

    private static SiloApiClient Client(Wire wire)
    {
        var client = new SiloApiClient(new HttpClient(wire));
        client.SetBaseUrl(ServerUrl);
        client.SetProfile("profile");
        return client;
    }

    private sealed class Playback : IDisposable
    {
        public Wire Wire { get; } = new();
        public SiloApiClient Client { get; }
        public AuthService Auth { get; }
        public PlaybackManager Manager { get; }

        public Playback(DirectMediaRouting? routing, TimeProvider? progressClock = null)
        {
            Client = DirectConnectionPlaybackTests.Client(Wire);
            Auth = new AuthService(Client, new AuthApi(Client));
            Manager = new PlaybackManager(new PlaybackApi(Client), new CatalogApi(Client), Auth, Client)
                { DirectMedia = routing, ProgressTimerClock = progressClock ?? TimeProvider.System };
        }

        public Task<PlaybackStartResponse> StartAsync()
            => Manager.StartSessionAsync(42, preferences: new PlaybackQualityPreferences(Client.CaptureContext(), "auto", null));

        public void Dispose()
        {
            Manager.Dispose();
            Auth.Dispose();
        }
    }

    [Fact]
    public async Task DirectConnectionStartWithoutRoutingSendsNoField()
    {
        using var playback = new Playback(null);
        var session = await playback.StartAsync();
        Assert.False(Assert.Single(playback.Wire.Bodies("/api/v2/playback/start")).TryGetProperty("media_transport", out _));
        Assert.Equal(DirectMediaTransportValues.Regular, session.MediaTransport);
        Assert.Null(session.DirectTransport);
    }

    [Fact]
    public async Task DirectConnectionServerWithoutTheFeatureNeverSeesTheField()
    {
        await using var rig = new DirectConnectionRoutingRig();
        rig.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Unsupported, Status: 404);
        await rig.SignInAsync();
        using var playback = new Playback(rig.Routing);
        await playback.StartAsync();
        await playback.Manager.ReplanQualityAsync("720p", 0);
        Assert.False(Assert.Single(playback.Wire.Bodies("/api/v2/playback/start")).TryGetProperty("media_transport", out _));
        Assert.False(Assert.Single(playback.Wire.Bodies("/replan")).TryGetProperty("media_transport", out _));
    }

    [Fact]
    public async Task DirectConnectionStartAsksForRegularBeforeTheHelperRuns()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.SignInAsync();
        using var playback = new Playback(rig.Routing);
        var session = await playback.StartAsync();
        Assert.Equal("regular", Assert.Single(playback.Wire.Bodies("/api/v2/playback/start")).GetProperty("media_transport").GetString());
        Assert.Null(session.DirectTransport);
    }

    [Fact]
    public async Task DirectConnectionStartAsksForDirectAndBindsTheAnsweredTransport()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        using var playback = new Playback(rig.Routing);
        playback.Wire.StartAnswer = "direct";
        var session = await playback.StartAsync();
        Assert.Equal("direct", Assert.Single(playback.Wire.Bodies("/api/v2/playback/start")).GetProperty("media_transport").GetString());
        Assert.Equal(DirectMediaTransportValues.Direct, session.MediaTransport);
        Assert.NotNull(session.DirectTransport);
        Assert.False(session.DirectTransport!.IsUnavailable);
        Assert.Equal(rig.Service.Status.GatewayGeneration, session.DirectTransport.GatewayGeneration);
    }

    [Fact]
    public async Task DirectConnectionRegularAnswerToADirectRequestPlaysRegular()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        using var playback = new Playback(rig.Routing);
        var session = await playback.StartAsync();
        Assert.Equal(DirectMediaTransportValues.Regular, session.MediaTransport);
        Assert.Null(session.DirectTransport);
    }

    [Fact]
    public async Task DirectConnectionReplanKeepsTheSessionsTransport()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        using var playback = new Playback(rig.Routing);
        playback.Wire.StartAnswer = playback.Wire.ReplanAnswer = "direct";
        var first = await playback.StartAsync();
        var replanned = await playback.Manager.ReplanQualityAsync("720p", 0);
        Assert.Equal("direct", Assert.Single(playback.Wire.Bodies("/replan")).GetProperty("media_transport").GetString());
        Assert.Same(first.DirectTransport, replanned.DirectTransport);
        Assert.Same(replanned, playback.Manager.CurrentSession);
    }

    [Fact]
    public async Task DirectConnectionLostPathReplansOnceWithRegular()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        using var playback = new Playback(rig.Routing);
        playback.Wire.StartAnswer = "direct";
        var session = await playback.StartAsync();
        var lost = session.DirectTransport!;
        lost.MarkUnavailable(DirectMediaPathClassifier.PathNotReady);

        var replanned = await playback.Manager.ReplanRegularAfterDirectLossAsync(30, session);

        var body = Assert.Single(playback.Wire.Bodies("/replan"));
        Assert.Equal("regular", body.GetProperty("media_transport").GetString());
        Assert.Equal("failure_recovery", body.GetProperty("operation").GetString());
        Assert.Equal(PlaybackManager.DirectPathUnavailableClassification, body.GetProperty("failure").GetProperty("classification").GetString());
        Assert.Equal(0, body.GetProperty("attempted_plan_keys").GetArrayLength());
        foreach (var field in new[] { "bandwidth_estimate_kbps", "bandwidth_estimate_source", "observed_throughput_kbps" })
            Assert.False(body.TryGetProperty(field, out _), field + " must not be learned from a lost path.");
        Assert.Equal(DirectMediaTransportValues.Regular, replanned.MediaTransport);
        Assert.Null(replanned.DirectTransport);
        Assert.Same(replanned, playback.Manager.CurrentSession);
    }

    [Fact]
    public async Task DirectLossRetriesTheSameRegularReplanWhenHttpsIsAlsoDown()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        var clock = new DirectConnectionTestClock();
        using var playback = new Playback(rig.Routing, clock);
        var failures = 0;
        playback.Manager.ProgressReportingFailed += _ => failures++;
        playback.Wire.StartAnswer = "direct";
        var session = await playback.StartAsync();
        session.DirectTransport!.MarkUnavailable(DirectMediaPathClassifier.PathNotReady);
        playback.Wire.UnreachableReplans = 3; // Initial delivery and both fast retries.
        playback.Wire.OnUnreachableReplan = () => clock.Advance(TimeSpan.FromSeconds(7));

        var regular = await playback.Manager.ReplanRegularAfterDirectLossAsync(30, session);
        var requests = playback.Wire.Bodies("/replan");
        Assert.Equal(4, requests.Count);
        Assert.Equal("regular", requests[0].GetProperty("media_transport").GetString());
        Assert.All(requests, body => Assert.Equal(requests[0].GetRawText(), body.GetRawText()));
        Assert.Same(regular, playback.Manager.CurrentSession);
        Assert.Null(regular.DirectTransport);
        Assert.Equal(session.SessionId, regular.SessionId);
        Assert.Equal(1, failures);
        var progress = $"/{session.SessionId}/progress";
        Assert.Equal(3, playback.Wire.Bodies(progress).Count);
        playback.Manager.UpdatePosition(37, isPaused: false);
        clock.Advance(TimeSpan.FromSeconds(7));
        var posts = playback.Wire.Bodies(progress);
        Assert.Equal(4, posts.Count);
        Assert.Equal(37d, posts[^1].GetProperty("position").GetDouble());
    }

    [Fact]
    public async Task DirectLossKeepsPriorRecipeFailuresWithoutConsumingAnotherAttempt()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        using var playback = new Playback(rig.Routing);
        playback.Wire.StartAnswer = playback.Wire.ReplanAnswer = "direct";
        var first = await playback.StartAsync();
        const string failedKey = "v3:0000000000000001";
        first.ProtocolPlan!.PlanAttemptKey = failedKey;
        var second = await playback.Manager.RecoverPlaybackFailureAsync(20, "decoder_or_transport_error");
        second.DirectTransport!.MarkUnavailable(DirectMediaPathClassifier.PathNotReady);
        playback.Wire.ReplanAnswer = "regular";
        var regular = await playback.Manager.ReplanRegularAfterDirectLossAsync(30, second);
        await playback.Manager.RecoverPlaybackFailureAsync(40, "decoder_or_transport_error");

        var requests = playback.Wire.Bodies("/replan");
        Assert.Equal(3, requests.Count);
        Assert.Equal(2, requests[1].GetProperty("attempt_count").GetInt32());
        Assert.Equal(failedKey, Assert.Single(requests[1].GetProperty("attempted_plan_keys").EnumerateArray()).GetString());
        Assert.Equal(2, requests[2].GetProperty("attempt_count").GetInt32());
        Assert.Equal(new[] { failedKey, regular.PlanAttemptKey },
            requests[2].GetProperty("attempted_plan_keys").EnumerateArray().Select(key => key.GetString()));
    }

    [Fact]
    public async Task DirectConnectionEveryPartOfAMultipartItemTakesTheDirectPath()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        using var playback = new Playback(rig.Routing);
        playback.Wire.Multipart = playback.Wire.ReplaceReplan = true;
        playback.Wire.StartAnswer = "direct";
        var first = new FileVersion { FileId = 41, Duration = 300 };
        var second = new FileVersion { FileId = 42, Duration = 180 };
        playback.Manager.UseWatchDetail(new()
        {
            Type = "movie", Versions = [first, second], UserData = new() { PositionSeconds = 12.5 },
            PlaybackVariants = [new() { Parts =
                [new() { PartIndex = 1, Versions = [first] }, new() { PartIndex = 2, Versions = [second] }] }],
        });

        var start = await playback.Manager.StartSessionAsync(first.FileId, 12.5,
            preferences: new PlaybackQualityPreferences(playback.Client.CaptureContext(), "auto", null), videoStartIntent: VideoStartIntent.Resume);
        Assert.True(playback.Manager.UsesMultipartTimeline);
        // A seek the server answers with a replacement, then the next part: two more sessions.
        var replaced = await playback.Manager.ReplanSeekAsync(21);
        var next = await playback.Manager.StartReplacementSessionAsync(second.FileId, 0);

        Assert.Equal("direct", Assert.Single(playback.Wire.Bodies("/replan")).GetProperty("media_transport").GetString());
        var starts = playback.Wire.Bodies("/api/v2/playback/start");
        Assert.Equal(3, starts.Count);
        Assert.All(starts, body => Assert.Equal("direct", body.GetProperty("media_transport").GetString()));
        Assert.Equal("41", starts[0].GetProperty("file_id").GetString());
        Assert.False(starts[0].TryGetProperty("start_position", out _));
        Assert.Equal("42", starts[2].GetProperty("file_id").GetString());
        foreach (var session in new[] { start, replaced, next })
        {
            Assert.NotNull(session.DirectTransport);
            Assert.Equal(rig.Service.Status.GatewayGeneration, session.DirectTransport!.GatewayGeneration);
        }
        Assert.Equal(3, new[] { start, replaced, next }.Select(session => session.SessionId).Distinct().Count());
        await playback.Manager.StopSessionAsync();
    }

    [Fact]
    public async Task DirectConnectionViewersChangeMovesARegularSessionOntoTheDirectPath()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.SignInAsync();
        using var playback = new Playback(rig.Routing);
        await playback.StartAsync();
        await rig.StartHelperAsync();
        await rig.PathAsync();
        playback.Wire.ReplanAnswer = "direct";

        var session = await playback.Manager.ReplanQualityAsync("720p", 0);

        Assert.Equal("direct", Assert.Single(playback.Wire.Bodies("/replan")).GetProperty("media_transport").GetString());
        Assert.NotNull(session.DirectTransport);
        Assert.False(session.DirectTransport!.IsUnavailable);
    }

    [Fact]
    public async Task DirectConnectionSeekInventoryAndRecoveryKeepARegularSessionsPath()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.SignInAsync();
        using var playback = new Playback(rig.Routing);
        await playback.StartAsync();
        await rig.StartHelperAsync();
        await rig.PathAsync();

        await playback.Manager.ReplanSeekAsync(20);
        await playback.Manager.RefreshSubtitleInventoryForOwnerAsync(20, _ => true, (_, _) => true);
        await playback.Manager.RecoverPlaybackFailureAsync(20, "decoder_or_transport_error");

        var replans = playback.Wire.Bodies("/replan");
        Assert.Equal(3, replans.Count);
        Assert.All(replans, body => Assert.Equal("regular", body.GetProperty("media_transport").GetString()));
    }

    [Fact]
    public async Task DirectConnectionAttemptThatLostItsPathStaysRegular()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        await rig.PathAsync();
        using var playback = new Playback(rig.Routing);
        playback.Wire.StartAnswer = "direct";
        var session = await playback.StartAsync();
        session.DirectTransport!.MarkUnavailable(DirectMediaPathClassifier.Misdirected);
        await playback.Manager.ReplanRegularAfterDirectLossAsync(30, session);
        await playback.Manager.ReplanQualityAsync("720p", 30);
        Assert.All(playback.Wire.Bodies("/replan"), body => Assert.Equal("regular", body.GetProperty("media_transport").GetString()));

        // The next attempt asks again.
        await playback.Manager.StartReplacementSessionAsync(42, 30);
        Assert.Equal("direct", playback.Wire.Bodies("/api/v2/playback/start")[^1].GetProperty("media_transport").GetString());
    }

    [Fact]
    public async Task DirectConnectionLostPathTeachesNoLimitAndKeepsAnEarlierStepDown()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        using var playback = new Playback(rig.Routing);
        playback.Wire.StartAnswer = "direct";
        var session = await playback.StartAsync();
        session.DirectTransport!.MarkUnavailable(DirectMediaPathClassifier.PathNotReady);

        // A lowering that was already on its way when the path went away reports nothing the server would record.
        await playback.Manager.ReplanBufferingQualityAsync(new("auto", 4000, "observed_rebuffer", 3000), 30, default, session);
        var lowering = playback.Wire.Bodies("/replan")[^1];
        Assert.Equal("regular", lowering.GetProperty("media_transport").GetString());
        foreach (var field in new[] { "bandwidth_estimate_kbps", "bandwidth_estimate_source", "observed_throughput_kbps" })
            Assert.False(lowering.TryGetProperty(field, out _), field);

        // An estimate kept from an earlier lowering is repeated without a source, as on every later replan.
        playback.Wire.ReplanAnswer = null;
        var second = await playback.StartAsync();
        second.DirectTransport!.MarkUnavailable(DirectMediaPathClassifier.PathNotReady);
        playback.Manager.KeptBufferingEstimateKbps = 5600;
        await playback.Manager.ReplanRegularAfterDirectLossAsync(30, second);
        var recovery = playback.Wire.Bodies("/replan")[^1];
        Assert.Equal(5600, recovery.GetProperty("bandwidth_estimate_kbps").GetInt32());
        Assert.False(recovery.TryGetProperty("bandwidth_estimate_source", out _));
    }

    [Fact]
    public async Task DirectConnectionDirectOnlyRecoveryOfARegularSessionAsksForDirect()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.SignInAsync();
        using var playback = new Playback(rig.Routing);
        await playback.StartAsync();
        await rig.StartHelperAsync();
        await rig.PathAsync();
        // The viewer chose Direct only while a regular plan was playing: its recovery has no regular path to stay on.
        rig.Routing.SetConnectionPath(DirectConnectionValues.PathDirectOnly);
        await rig.Service.SettleAsync();
        playback.Wire.ReplanAnswer = "direct";
        var session = await playback.Manager.RecoverPlaybackFailureAsync(20, "decoder_or_transport_error");
        Assert.Equal("direct", Assert.Single(playback.Wire.Bodies("/replan")).GetProperty("media_transport").GetString());
        Assert.NotNull(session.DirectTransport);
    }

    [Fact]
    public async Task DirectConnectionDirectOnlyColdStartWaitsForItsFirstPath()
    {
        await using var rig = new DirectConnectionRoutingRig(DirectConnectionValues.PathDirectOnly);
        rig.Routing.FirstPathWait = TimeSpan.FromMinutes(5);
        await rig.SignInAsync();
        using var playback = new Playback(rig.Routing);
        playback.Wire.StartAnswer = "direct";
        var starting = playback.StartAsync();
        await rig.StartHelperAsync();
        Assert.False(starting.IsCompleted);
        Assert.Empty(playback.Wire.Bodies("/api/v2/playback/start"));
        await rig.PathAsync();
        var session = await starting.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("direct", Assert.Single(playback.Wire.Bodies("/api/v2/playback/start")).GetProperty("media_transport").GetString());
        Assert.NotNull(session.DirectTransport);
        Assert.Empty(rig.Stops);
    }

    [Fact]
    public async Task DirectConnectionDirectOnlyStartWithoutAPathStopsBeforeTheServer()
    {
        await using var rig = new DirectConnectionRoutingRig(DirectConnectionValues.PathDirectOnly);
        await rig.SignInAsync();
        using var playback = new Playback(rig.Routing);
        var terminal = await Assert.ThrowsAsync<PlaybackPlanTerminalException>(() => playback.StartAsync());
        Assert.Equal(DirectMediaRouting.DirectOnlyUnavailableReason, terminal.Reason);
        Assert.Empty(playback.Wire.Bodies("/api/v2/playback/start"));
        Assert.Equal("start_without_direct_path", Assert.Single(rig.Stops).Reason);
    }

    [Fact]
    public async Task DirectConnectionDirectOnlyRefusesARegularPlan()
    {
        await using var rig = new DirectConnectionRoutingRig(DirectConnectionValues.PathDirectOnly);
        await rig.EnrolledAsync();
        using var playback = new Playback(rig.Routing);
        var terminal = await Assert.ThrowsAsync<PlaybackPlanTerminalException>(() => playback.StartAsync());
        Assert.Equal(DirectMediaRouting.DirectOnlyUnavailableReason, terminal.Reason);
        Assert.Equal("direct", Assert.Single(playback.Wire.Bodies("/api/v2/playback/start")).GetProperty("media_transport").GetString());
        Assert.Null(playback.Manager.CurrentSession);
    }

    [Fact]
    public async Task DirectConnectionDirectOnlyNeverFallsBackToRegular()
    {
        await using var rig = new DirectConnectionRoutingRig(DirectConnectionValues.PathDirectOnly);
        await rig.EnrolledAsync();
        using var playback = new Playback(rig.Routing);
        playback.Wire.StartAnswer = "direct";
        var session = await playback.StartAsync();
        session.DirectTransport!.MarkUnavailable(DirectMediaPathClassifier.Stopping);

        var terminal = await Assert.ThrowsAsync<PlaybackPlanTerminalException>(
            () => playback.Manager.ReplanRegularAfterDirectLossAsync(30, session));
        Assert.Equal(DirectMediaRouting.DirectOnlyUnavailableReason, terminal.Reason);
        Assert.Empty(playback.Wire.Bodies("/replan"));
        Assert.Same(session, playback.Manager.CurrentSession);
    }

    [Fact]
    public async Task DirectConnectionDirectOnlyReplanOfALostPathIsRefused()
    {
        await using var rig = new DirectConnectionRoutingRig(DirectConnectionValues.PathDirectOnly);
        await rig.EnrolledAsync();
        using var playback = new Playback(rig.Routing);
        playback.Wire.StartAnswer = "direct";
        var session = await playback.StartAsync();
        session.DirectTransport!.MarkUnavailable(DirectMediaPathClassifier.PathNotReady);
        // A quality change on a lost direct path would have to ask for regular: refused, never sent.
        await Assert.ThrowsAsync<PlaybackPlanTerminalException>(() => playback.Manager.ReplanQualityAsync("720p", 0));
        Assert.Empty(playback.Wire.Bodies("/replan"));
    }

    [Fact]
    public async Task StartReplayReplacementRechecksTransportAfterEnrollment()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.SignInAsync();
        using var playback = new Playback(rig.Routing);
        playback.Wire.ReplaceFirstStart = true;
        playback.Wire.BeforeReplacementRequired = async () =>
        {
            rig.Routing.SetConnectionPath(DirectConnectionValues.PathDirectOnly);
            await rig.StartHelperAsync();
            await rig.PathAsync();
        };
        playback.Wire.StartAnswer = "direct";
        var session = await playback.StartAsync();
        var starts = playback.Wire.Bodies("/api/v2/playback/start");
        Assert.Equal(2, starts.Count);
        Assert.Equal("regular", starts[0].GetProperty("media_transport").GetString());
        Assert.Equal("direct", starts[1].GetProperty("media_transport").GetString());
        Assert.NotNull(session.DirectTransport);
    }

    [Fact]
    public async Task DirectConnectionStartReplayReplacementAsksForTheSameTransport()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        using var playback = new Playback(rig.Routing);
        playback.Wire.ReplaceFirstStart = true;
        playback.Wire.StartAnswer = "direct";
        var session = await playback.StartAsync();
        var starts = playback.Wire.Bodies("/api/v2/playback/start");
        Assert.Equal(2, starts.Count);
        Assert.All(starts, body => Assert.Equal("direct", body.GetProperty("media_transport").GetString()));
        Assert.NotEqual(starts[0].GetProperty("playback_attempt_id").GetString(), starts[1].GetProperty("playback_attempt_id").GetString());
        Assert.NotNull(session.DirectTransport);
    }
}
