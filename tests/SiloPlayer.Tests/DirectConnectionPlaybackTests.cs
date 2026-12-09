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
        public bool ReplaceFirstStart;
        private int _starts;
        public List<(string Path, JsonElement Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var text = request.Content == null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            lock (Requests) Requests.Add((path, JsonDocument.Parse(text.Length == 0 ? "{}" : text).RootElement.Clone()));
            if (ReplaceFirstStart && path.EndsWith("/api/v2/playback/start") && Interlocked.Increment(ref _starts) == 1)
                return new(HttpStatusCode.Created)
                {
                    Content = new StringContent("""
                        {"protocol_version":3,"outcome":"adaptation_unavailable","terminal":
                            {"reason":"replacement_required","retryable":true,"message":"Fixture diagnostic."}}
                        """, Encoding.UTF8, "application/json"),
                };
            var payload =
                path.EndsWith("/api/v2/playback/capabilities") ? "{\"allowed\":true,\"state\":\"available\",\"installation_id\":\"11111111-1111-4111-8111-111111111111\",\"protocol_versions\":[3],\"features\":[\"buffering_quality_v1\",\"connection_speed_v1\",\"playback_plan_summary_v1\"]}"
                : path.EndsWith("/api/v2/playback/start") ? Answer(File.ReadAllText(PlaybackConnectionTests.Find("PlaybackV2", "playback_start_opaque_ids.json")), StartAnswer)
                : path.EndsWith("/replan") ? Answer(File.ReadAllText(PlaybackConnectionTests.Find("PlaybackV2", "playback_replan_reanchored.json")), ReplanAnswer)
                : path.EndsWith("/api/v2/playback/connection") ? """{"connection":"local","learned_limit":{"kbps":5600,"observed_at":"2026-10-24T00:00:00Z","expires_at":"2026-10-25T00:00:00Z"}}"""
                : path.EndsWith("/api/v2/settings/values/effective") ? """{"items":[{"key":"playback.buffering_quality_mode","value":"always","source":"default"}]}"""
                : "{}";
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

        public Playback(DirectMediaRouting? routing)
        {
            Client = DirectConnectionPlaybackTests.Client(Wire);
            Auth = new AuthService(Client, new AuthApi(Client));
            Manager = new PlaybackManager(new PlaybackApi(Client), new CatalogApi(Client), Auth, Client) { DirectMedia = routing };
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
