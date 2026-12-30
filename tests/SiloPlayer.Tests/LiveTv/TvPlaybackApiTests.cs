using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>What goes over the wire: every body is read back.</summary>
public sealed class TvPlaybackApiTests
{
    private const string Ready = """
        {"id":"s-1","channel_id":"ch/1","mode":"live","state":"ready","expires_at":"2026-01-02T09:00:45.000Z","heartbeat_interval_seconds":15,
         "master_url":"/api/v2/tv/live/s/THE-GRANT/master.m3u8","timeshift_window_seconds":1800,"live_offset_seconds":12,
         "inventory":{"captions":["CC1"]},"playback":{"method":"copy","video":{"codec":"hevc"}},"window_start":"2026-01-02T08:30:00.000Z","a_new_member":{"x":1}}
        """;

    private sealed class Server : HttpMessageHandler
    {
        public List<(string Method, string Path, JsonElement? Body, string? Profile)> Requests { get; } = [];
        public Func<string, (int Status, string? Body)> Answer { get; set; } = _ => (200, Ready);
        public SiloApiClient Client { get; }
        public TvPlaybackApi Api { get; }
        public ApiIdentityContext Owner { get; }

        public Server()
        {
            Client = new(new HttpClient(this));
            Client.SetBaseUrl("https://fixture.invalid");
            Client.SetProfile("profile-1");
            Api = new(Client);
            Owner = Client.CaptureIdentityContext();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
            var path = request.RequestUri!.PathAndQuery;
            Requests.Add((request.Method.Method, path, string.IsNullOrEmpty(body) ? null : JsonDocument.Parse(body).RootElement,
                request.Headers.TryGetValues("X-Profile-Id", out var profile) ? profile.Single() : null));
            var (status, text) = Answer(path);
            return new((HttpStatusCode)status) { Content = new StringContent(text ?? "", Encoding.UTF8, status >= 400 ? "application/problem+json" : "application/json") };
        }

        public string Sent => Requests[^1].Body!.Value.GetRawText();
    }

    [Fact]
    public async Task AStartSaysOnlyWhatEveryServerTakes()
    {
        var server = new Server();
        var session = await server.Api.StartSessionAsync(server.Owner, "ch/1", new("install", "player", "attempt", new Dictionary<string, object?>(), MaxTimeshiftWindowSeconds: 0));
        Assert.Equal(("POST", "/api/v2/tv/channels/ch%2F1/session", "profile-1"), (server.Requests[0].Method, server.Requests[0].Path, server.Requests[0].Profile));
        Assert.Equal("""{"installation_id":"install","player_instance_id":"player","attempt_id":"attempt","client_capabilities":{},"max_timeshift_window_seconds":0}""", server.Sent);
        Assert.Equal(("s-1", "ready", 15.0, 1800.0, 12.0), (session.Id, session.State, session.HeartbeatIntervalSeconds, session.TimeshiftWindowSeconds, session.LiveOffsetSeconds ?? 0));
        Assert.Equal(["CC1"], session.Inventory!.Captions!);
        Assert.True(session.IsHevc);

        await server.Api.StartSessionAsync(server.Owner, "ch-2", new("install", "player", "attempt-2",
            new Dictionary<string, object?> { ["video_codecs"] = new[] { "hevc" }, ["max_width"] = 3840 }, "s-1"));
        Assert.Equal("""{"installation_id":"install","player_instance_id":"player","attempt_id":"attempt-2","client_capabilities":{"video_codecs":["hevc"],"max_width":3840},"replace_session_id":"s-1"}""", server.Sent);
    }

    [Fact]
    public async Task SendsExactlyTheDeclaredDirectFormatsAndKeepsTheStreamAddressOutOfDiagnostics()
    {
        var server = new Server { Answer = path => path.EndsWith("/capabilities")
            ? (200, """{"state":"available","allowed":true,"supported_modes":["live"],"live_direct":true,"live_quick_start":true}""")
            : (200, """{"id":"s","state":"ready","delivery":"direct","stream_url":"/api/v2/tv/live/s/THE-GRANT/stream.ts","master_url":""}""") };
        var gate = new TvPlaybackGate(server.Client, server.Api);
        var forms = new LiveHevcCapabilities(async () => (await gate.ReadAsync())?.LiveHevc == true, () => Task.FromResult<int?>(null), gate: gate);
        var session = await server.Api.StartSessionAsync(server.Owner, "a", new("i", "p", "a", await forms.ForStartAsync("a")));
        Assert.Equal("""{"max_width":3840,"max_height":2160,"direct":{"video_codecs":["h264","hevc","mpeg2video"],"audio_codecs":["aac","aac_latm","ac3","eac3","mp2"],"dynamic_ranges":["hdr10","hlg"],"interlaced":true}}""",
            server.Requests[^1].Body!.Value.GetProperty("client_capabilities").GetRawText());
        Assert.True(session.IsDirect);
        Assert.Equal("/api/v2/tv/live/s/THE-GRANT/stream.ts", session.MediaUrl);
        Assert.DoesNotContain("THE-GRANT", new LivePlaying("a", session, "s:1").ToString());
    }

    [Fact]
    public async Task ARefusedReleaseStillStopsAndOnlyAHeldReadAddsAQuery()
    {
        var server = new Server();
        server.Answer = path => path.Contains("release=true")
            ? (422, """{"status":422,"type":"https://siloserver.org/docs/api/v2/problems/validation_failed","title":"Validation failed"}""")
            : server.Requests[^1].Method == "DELETE" ? (204, null) : (200, Ready);
        var deps = LiveSessionDeps.For(server.Api, server.Owner, () => false);
        await deps.Read("s/1", 10, default);
        await deps.Read("s/1", null, default);
        await deps.Stop("s/1", true);
        Assert.Equal([
            "GET /api/v2/tv/sessions/s%2F1?wait_seconds=10", "GET /api/v2/tv/sessions/s%2F1",
            "DELETE /api/v2/tv/sessions/s%2F1?release=true", "DELETE /api/v2/tv/sessions/s%2F1",
        ], server.Requests.Select(request => $"{request.Method} {request.Path}"));
        Assert.All(server.Requests, request => Assert.Null(request.Body));
    }

    [Fact]
    public async Task AHeartbeatCarriesStallsOnlyForAServerThatTakesThem()
    {
        var server = new Server();
        await server.Api.HeartbeatAsync(server.Owner, "s-1", true, null);
        Assert.Equal("""{"is_paused":true}""", server.Sent);
        await server.Api.HeartbeatAsync(server.Owner, "s-1", false, new(2, 9_000));
        Assert.Equal("""{"is_paused":false,"stall_count":2,"stalled_ms":9000}""", server.Sent);
        Assert.Equal("/api/v2/tv/sessions/s-1/heartbeat", server.Requests[^1].Path);
    }

    [Fact]
    public async Task EachReadAndWriteGoesToItsRoute()
    {
        var server = new Server { Answer = path => path.Contains("favorites") || path.EndsWith("/s-1") ? (204, null) : (200, "{}") };
        await server.Api.ChannelsAsync(server.Owner, new(11) { Around = "a b", Mode = "live" });
        await server.Api.ChannelsAsync(server.Owner, new(1) { Offset = 0 });
        await server.Api.ChannelsAsync(server.Owner, new(1) { Cursor = "x=&y" });
        await server.Api.ChannelAsync(server.Owner, "ch-1");
        await server.Api.OnNowAsync(server.Owner, "ch-1");
        await server.Api.TuneAsync(server.Owner, "ch-1");
        await server.Api.CapabilitiesAsync(server.Owner);
        await server.Api.SetFavoriteAsync(server.Owner, "ch-1", true);
        await server.Api.SetFavoriteAsync(server.Owner, "ch-1", false);
        await server.Api.StopSessionAsync(server.Owner, "s-1");
        Assert.Equal([
            "GET /api/v2/tv/channels?around=a%20b&limit=11&mode=live", "GET /api/v2/tv/channels?limit=1&offset=0", "GET /api/v2/tv/channels?limit=1&cursor=x%3D%26y",
            "GET /api/v2/tv/channels/ch-1", "GET /api/v2/tv/on-now?channel_id=ch-1&upcoming=5&limit=1", "POST /api/v2/tv/channels/ch-1/tune",
            "GET /api/v2/tv/capabilities", "PUT /api/v2/tv/favorites/ch-1", "DELETE /api/v2/tv/favorites/ch-1", "DELETE /api/v2/tv/sessions/s-1",
        ], server.Requests.Select(request => $"{request.Method} {request.Path}"));
        Assert.All(server.Requests, request => Assert.Null(request.Body));
    }

    [Fact]
    public async Task ReadsATuneAnOnNowAnswerAndAChannelList()
    {
        const string program = """{"id":"p-1","channel_id":"ch-1","start_at":"2026-01-02T18:00:00.000Z","end_at":"2026-01-02T18:30:00.000Z","title":"News","categories":[],"is_live":true,"is_new":false,"year":2025}""";
        var server = new Server { Answer = path => (200, path.EndsWith("/tune")
            ? $$"""{"status":"session_required","mode":"live","server_time":"2026-01-02T18:04:05.000Z","lineup_revision":"r","program":{{program}}}"""
            : path.Contains("on-now")
                ? $$"""{"items":[{"channel":{"id":"ch-1","name":"One","mode":"live","tags":[],"favorite":true,"listed":false},"now":{"program":{{program}}},"upcoming":[]}],"server_time":"2026-01-02T18:04:05.000Z","lineup_revision":"r","timezone":"UTC","utc_offsets":[]}"""
                : """{"items":[{"id":"ch-1","name":"One","number":"5.1","mode":"live","tags":[],"favorite":false,"listed":true,"logo_url":"/x","color":"red"}],"position":{"offset":3,"total":9,"previous_cursor":"c"},"lineup_revision":"r"}""") };
        var tune = await server.Api.TuneAsync(server.Owner, "ch-1");
        Assert.Equal(("session_required", "News", 2025), (tune.Status, tune.Program!.Title, tune.Program.Year ?? 0));
        Assert.Equal(TimeSpan.FromMinutes(30), tune.Program.EndAt - tune.Program.StartAt);
        var onNow = await server.Api.OnNowAsync(server.Owner, "ch-1");
        Assert.True(onNow.Items![0].Channel is { Favorite: true, Listed: false });
        Assert.Equal("p-1", onNow.Items[0].Now!.Program.Id);
        var list = await server.Api.ChannelsAsync(server.Owner, new(1));
        Assert.Equal(("5.1", 3, 9, "c", "r"), (list.Items![0].Number, list.Position!.Offset, list.Position.Total, list.Position.PreviousCursor, list.LineupRevision));
    }

    [Fact]
    public async Task ARefusalKeepsItsTypeFirstCodeAndWait()
    {
        var server = new Server { Answer = _ => (409, """{"type":"https://siloserver.org/docs/api/v2/problems/tv_stream_limit_reached","title":"t","status":409,"detail":"never shown","errors":[{"location":"body","code":"conversion_limit","detail":"d"}]}""") };
        var error = await Assert.ThrowsAsync<ApiException>(() => server.Api.StartSessionAsync(server.Owner, "ch-1", new("i", "p", "a", new Dictionary<string, object?>())));
        Assert.Equal(new LiveRefusal(LiveRefusalKind.StreamLimit, LiveStreamLimit.ConversionLimit), LiveSessionRules.RefusalOf(error, 0, 0));
        Assert.False(LiveSessionRules.IsUnanswered(error));
    }

    [Fact]
    public async Task NothingIsSentAsAnotherProfile()
    {
        var server = new Server();
        server.Client.SetProfile("profile-2");
        await Assert.ThrowsAsync<TvPlayOwnerChangedException>(() => server.Api.StopSessionAsync(server.Owner, "s-1"));
        await Assert.ThrowsAsync<TvPlayOwnerChangedException>(() => server.Api.ReadSessionAsync(server.Owner, "s-1"));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task ASessionNeverPrintsItsAddress()
    {
        var server = new Server();
        var session = await server.Api.ReadSessionAsync(server.Owner, "s-1");
        Assert.Contains("THE-GRANT", session.MasterUrl);
        Assert.DoesNotContain("THE-GRANT", session.ToString());
        Assert.DoesNotContain("THE-GRANT", new LivePlaying("ch-1", session, "s-1:1").ToString());
    }

    [Fact]
    public async Task TheControllersCallsAreTheServersRoutes()
    {
        var server = new Server();
        server.Answer = path => path == "/api/v2/playback/capabilities" ? (200, """{"installation_id":"the-installation"}""") : path.EndsWith("/s-1") && server.Requests[^1].Method == "DELETE" ? (204, null) : (200, Ready);
        var takesStalls = false;
        var deps = LiveSessionDeps.For(server.Api, server.Owner, () => takesStalls, maxTimeshiftSeconds: 0);
        Assert.Equal("the-installation", await deps.InstallationId());
        await deps.InstallationId();
        Assert.Single(server.Requests);
        deps.InstallationChanged!();
        await deps.InstallationId();
        Assert.Equal(2, server.Requests.Count);
        await deps.Heartbeat("s-1", false, new(1, 300), default);
        Assert.Equal("""{"is_paused":false}""", server.Sent);
        takesStalls = true;
        await deps.Heartbeat("s-1", false, new(1, 300), default);
        Assert.Contains("\"stall_count\":1", server.Sent);
        Assert.Equal(0, deps.MaxTimeshiftSeconds);
        await deps.Stop("s-1", false);
        Assert.Equal(("DELETE", "/api/v2/tv/sessions/s-1"), (server.Requests[^1].Method, server.Requests[^1].Path));
    }

    // --- whether channels can be played here

    [Theory]
    [InlineData("""{"state":"available","allowed":true,"supported_modes":["scheduled","live"],"revision":"1"}""", true)]
    [InlineData("""{"state":"available","allowed":true,"supported_modes":["scheduled"],"revision":"1"}""", true)]
    [InlineData("""{"state":"available","allowed":true,"supported_modes":["radio"],"revision":"1"}""", false)]
    [InlineData("""{"state":"available","allowed":false,"supported_modes":["live"],"revision":"1"}""", false)]
    [InlineData("""{"state":"disabled","allowed":false,"supported_modes":["live"],"revision":"1"}""", false)]
    [InlineData("{}", false)]
    public async Task LiveIsOfferedOnlyWhenTheDocumentSaysAllOfIt(string document, bool plays)
    {
        var server = new Server { Answer = _ => (200, document) };
        var gate = new TvPlaybackGate(server.Client, server.Api);
        Assert.Null(gate.Current);
        Assert.Equal(plays, await gate.ReadAsync() != null);
        Assert.Equal(plays, gate.Current != null);
        Assert.Equal(plays, await gate.ReadAsync() != null);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(501)]
    public async Task AnOlderServerIsAskedOnceForAProfileAndAgainAfterAProfileSwitch(int status)
    {
        var server = new Server { Answer = _ => (status, "{}") };
        var gate = new TvPlaybackGate(server.Client, server.Api);
        for (var i = 0; i < 3; i++) Assert.Null(await gate.ReadAsync());
        Assert.Single(server.Requests);
        server.Client.SetProfile("profile-2");
        Assert.Null(await gate.ReadAsync());
        Assert.Equal(["profile-1", "profile-2"], server.Requests.Select(request => request.Profile));
    }

    [Fact]
    public async Task AReadThatDidNotGetThroughIsAskedAgainAndInvalidatingKeepsWhatIsKnownUntilThen()
    {
        var server = new Server { Answer = _ => (503, "") };
        var gate = new TvPlaybackGate(server.Client, server.Api);
        var changes = 0;
        gate.Changed += () => changes++;
        Assert.Null(await gate.ReadAsync());
        server.Answer = _ => (200, """{"state":"available","allowed":true,"supported_modes":["live"],"live_stall_reports":true,"revision":"1"}""");
        Assert.True((await gate.ReadAsync())!.LiveStallReports);
        Assert.Equal(1, changes);
        gate.Invalidate();
        Assert.NotNull(gate.Current);
        server.Answer = _ => (200, """{"state":"disabled","allowed":false,"supported_modes":["live"],"revision":"2"}""");
        Assert.Null(await gate.ReadAsync());
        Assert.Null(gate.Current);
        Assert.Equal((2, 3), (changes, server.Requests.Count));
    }

    [Fact]
    public async Task WithoutAProfileNothingIsAsked()
    {
        var server = new Server();
        server.Client.ClearProfile();
        Assert.Null(await new TvPlaybackGate(server.Client, server.Api).ReadAsync());
        Assert.Empty(server.Requests);
    }
}
