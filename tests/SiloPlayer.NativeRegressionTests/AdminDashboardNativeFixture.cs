using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using Windows.Graphics.Imaging;
using Windows.Storage;

/// <summary>
/// Admin Monitor Dashboard native state fixture. Synthetic admin, data and
/// layout only: no live server, account, user data or app-data cache (the
/// layout cache is in memory). Covers the default 15, all 34 widgets with
/// data, idle collapse, breakpoints with PNG captures at 1440x900, 1280x800,
/// 1024x768, 1023x768 and 800x900, customize chrome, the debounced
/// If-Match layout save, a 412 save-blocked banner, reset, and role-loss
/// retirement. Program.cs dispatch is lead-owned:
///   if (SILO_NATIVE_TEST_ONLY == "admin-dashboard") await AdminDashboardNativeFixture.RunAsync(_window);
/// Synthetic captures are not live visual parity evidence.
/// </summary>
internal static partial class AdminDashboardNativeFixture
{
    private static readonly List<string> Failures = [];
    private static readonly DateTimeOffset CaptureNow = DateTimeOffset.Parse("2026-11-14T12:00:00Z");
    private sealed class CaptureClock : TimeProvider
    {
        public DateTimeOffset Now = CaptureNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static void Check(bool condition, string label)
    {
        Program.Log((condition ? "PASS: " : "FAIL: ") + "dashboard " + label);
        if (!condition) Failures.Add(label);
    }

    private static async Task Until(Func<bool> condition, int milliseconds = 5000)
    {
        for (var waited = 0; waited < milliseconds && !condition(); waited += 25) await Task.Delay(25);
    }

    private sealed class Realtime : IAdminRealtimeChannel
    {
        public int Active;
        public WebSocketState CurrentState => WebSocketState.Open;
        public event Action<string, JsonElement>? SnapshotReceived;
        public event Action<string, string, JsonElement>? EventReceived;
        public event Action<WebSocketState>? StateChanged;
        public IDisposable Subscribe(params string[] channels)
        {
            Active += channels.Length;
            return new Release(() => Active -= channels.Length);
        }
        public bool TryGetLatestSnapshot(string channel, out JsonElement snapshot)
        {
            snapshot = JsonDocument.Parse(channel == "scans"
                ? """[{"id":"scan-1","library_id":1,"mode":"library","status":"running","result":{"total_files":400,"files_processed":120}}]"""
                : "[]").RootElement.Clone();
            return channel == "scans";
        }
        public void PublishScans(JsonElement scans) => SnapshotReceived?.Invoke("scans", scans);
        public void Raise() { SnapshotReceived?.Invoke("noop", default); EventReceived?.Invoke("noop", "noop", default); StateChanged?.Invoke(WebSocketState.Open); }
        private sealed class Release(Action action) : IDisposable
        {
            private Action? _action = action;
            public void Dispose() { _action?.Invoke(); _action = null; }
        }
    }

    private sealed class Server : HttpMessageHandler
    {
        public int Sessions;
        public bool RestartRequired;
        public bool DirtyBuild;
        public const string DefaultHealth = """{"postgres":{"configured":true,"ok":true,"latency_ms":0.42},"redis":{"configured":false},"errors_24h":2,"warnings_24h":5}""";
        public string HealthJson = DefaultHealth;
        public TaskCompletionSource? HoldStatus;
        public bool FailStatus;
        public bool IncludeMethodSplit;
        /// <summary>The capability read's <c>streams_by_method</c>; follows <see cref="IncludeMethodSplit"/> unless set, so a case can advertise the split while the points carry none.</summary>
        public bool? AdvertiseMethodSplit;
        public string VisualPreset = "populated";
        public bool RejectSaves;
        public readonly List<string> Writes = [];
        public readonly List<string> Reads = [];
        public string LayoutETag = "\"L1\"";
        // Current-UI hooks (off by default so the original cases keep their null server layout):
        // a stored layout the GET returns and PUT/DELETE update, the PUT documents, and explicit session rows.
        public bool PersistLayout;
        public string? StoredLayout;
        public readonly List<string> LayoutBodies = [];
        public string[]? SessionRows;
        public TaskCompletionSource? HoldWidgetReads;
        public TaskCompletionSource? HoldAppKeyRead;
        public int AppKeyReads;
        public int LogVersion;
        /// <summary>A server older than Insights: every Insights read answers 404.</summary>
        public bool InsightsUnsupported;
        public bool LegacyTopActivityAvailable;
        public string? ReplayMessageDelivery;
        public readonly List<(string? Id, long Sequence)> MessageAttempts = [];
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> ArtworkReads = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v2/auth/keys/capability")
            {
                Interlocked.Increment(ref AppKeyReads);
                if (HoldAppKeyRead is { } probe) await probe.Task.WaitAsync(cancellationToken);
                return Json("""{"state":"available","app_codes":false}""");
            }
            if (path.StartsWith("/api/v2/artwork/synthetic-", StringComparison.Ordinal))
            {
                ArtworkReads.AddOrUpdate(path, 1, (_, count) => count + 1);
                var index = int.Parse(path[(path.LastIndexOf('-') + 1)..]);
                if (index == 99 && request.RequestUri.Query == "?sig=first")
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                var artwork = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(SyntheticPoster(index)) };
                artwork.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/bmp");
                return artwork;
            }
            if (request.Method != HttpMethod.Get)
            {
                lock (Writes) Writes.Add($"{request.Method} {path} If-Match={string.Join(",", request.Headers.IfMatch)}");
                if (request.Method == HttpMethod.Delete && path.Contains("/login-sessions/"))
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                if (path.EndsWith("/message", StringComparison.Ordinal) && ReplayMessageDelivery is { } delivery)
                {
                    using var command = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                    var id = command.RootElement.GetProperty("command_id").GetString();
                    var sequence = command.RootElement.GetProperty("sequence").GetInt64();
                    MessageAttempts.Add((id, sequence));
                    return MessageAttempts.Count == 1
                        ? Json("""{"title":"Unknown outcome","status":503}""", HttpStatusCode.ServiceUnavailable)
                        : Json(JsonSerializer.Serialize(new { command_id = id, sequence, outcome = "replayed", delivery }));
                }
                if (PersistLayout && path == "/api/v2/admin/dashboard/layout")
                {
                    if (request.Method == HttpMethod.Delete) StoredLayout = null;
                    else if (request.Method == HttpMethod.Put && !RejectSaves && request.Content != null)
                    {
                        using var put = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
                        StoredLayout = put.RootElement.GetProperty("layout").GetRawText();
                        lock (Writes) LayoutBodies.Add(StoredLayout);
                    }
                }
                if (path == "/api/v2/admin/dashboard/layout" && request.Method == HttpMethod.Put)
                {
                    if (RejectSaves) return Json("""{"title":"Stale","status":412}""", HttpStatusCode.PreconditionFailed);
                    LayoutETag = "\"L" + (Writes.Count + 1) + "\"";
                    var saved = new HttpResponseMessage(HttpStatusCode.NoContent);
                    saved.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(LayoutETag);
                    return saved;
                }
                return new HttpResponseMessage(path.EndsWith("/layout") ? HttpStatusCode.NoContent : HttpStatusCode.OK)
                    { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            }
            Reads.Add(request.RequestUri!.PathAndQuery);
            if (InsightsUnsupported && path.StartsWith("/api/v2/admin/insights/", StringComparison.Ordinal))
                return Json("""{"type":"https://siloserver.org/docs/api/v2/problems/not_found","title":"Not Found","status":404}""", HttpStatusCode.NotFound);
            if (path == "/api/v2/admin/stats/top-activity" && !LegacyTopActivityAvailable)
                return Json("""{"title":"Not Found","status":404}""", HttpStatusCode.NotFound);
            var widgetQuery = path.StartsWith("/api/v2/admin/stats", StringComparison.Ordinal) || path.StartsWith("/api/v2/admin/insights/", StringComparison.Ordinal)
                || path is "/api/v2/admin/nodes" or "/api/v2/libraries" or "/api/v2/admin/users"
                    or "/api/v2/admin/system/resources" or "/api/v2/admin/autoscan/status" or "/api/v2/admin/autoscan/scans" or "/api/v2/admin/logs/app";
            if (widgetQuery && HoldWidgetReads is { } hold) await hold.Task.WaitAsync(cancellationToken);
            if (widgetQuery && VisualPreset == "loading") await Task.Delay(Timeout.Infinite, cancellationToken);
            if (widgetQuery && VisualPreset == "error") return Json("{\"title\":\"Synthetic read failed\",\"status\":500}", HttpStatusCode.InternalServerError);
            if (path == "/api/v2/admin/server/status")
            {
                if (HoldStatus is { } statusHold) await statusHold.Task.WaitAsync(cancellationToken);
                if (FailStatus) return Json("{\"title\":\"Synthetic read failed\",\"status\":500}", HttpStatusCode.InternalServerError);
            }
            var body = Body(path, request.RequestUri.Query);
            if (path == "/api/v2/admin/stats/timeseries" && IncludeMethodSplit)
            {
                var json = System.Text.Json.Nodes.JsonNode.Parse(body)!;
                foreach (var point in json["points"]!.AsArray())
                {
                    var total = point!["streams"]!.GetValue<int>();
                    point["streams_by_method"] = new System.Text.Json.Nodes.JsonObject { ["direct"] = Math.Max(0, total - 1), ["remux"] = 0, ["transcode"] = total > 0 ? 1 : 0 };
                }
                body = json.ToJsonString();
            }
            if (widgetQuery && VisualPreset == "zero") body = ZeroBody(body);
            var response = Json(body);
            if (path is "/api/v2/admin/dashboard/layout" or "/api/v2/admin/settings/effective")
                response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(path.EndsWith("layout") ? LayoutETag : "\"S1\"");
            return response;
        }

        // Zero/empty fixture keeps the endpoint schema and availability flags;
        // collection rows empty, scalar counts zero. It is not a claim that
        // every widget has an empty-state branch (Health/resources do not).
        private static string ZeroBody(string body)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(body)!;
            void Clear(System.Text.Json.Nodes.JsonNode? value)
            {
                if (value is System.Text.Json.Nodes.JsonArray array) { array.Clear(); return; }
                if (value is not System.Text.Json.Nodes.JsonObject obj) return;
                foreach (var key in obj.Select(pair => pair.Key).ToArray())
                {
                    if (obj[key] is System.Text.Json.Nodes.JsonValue scalar && scalar.TryGetValue<double>(out _)) obj[key] = 0;
                    else Clear(obj[key]);
                }
            }
            Clear(node);
            return node.ToJsonString();
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        private static byte[] SyntheticPoster(int index)
        {
            const int width = 60, height = 90, pixels = width * height * 3;
            using var stream = new MemoryStream(pixels + 54);
            using var bmp = new BinaryWriter(stream);
            bmp.Write((ushort)0x4D42);
            bmp.Write(pixels + 54); bmp.Write(0); bmp.Write(54);
            bmp.Write(40); bmp.Write(width); bmp.Write(height); bmp.Write((ushort)1); bmp.Write((ushort)24);
            bmp.Write(0); bmp.Write(pixels); bmp.Write(0); bmp.Write(0); bmp.Write(0); bmp.Write(0);
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    bmp.Write((byte)(25 + (index * 31 + y * 2) % 160));
                    bmp.Write((byte)(35 + (index * 57 + x * 2) % 140));
                    bmp.Write((byte)(65 + (index * 29 + y + x) % 140));
                }
            return stream.ToArray();
        }

        private string Body(string path, string query = "")
        {
            var now = CaptureNow;
            string Iso(DateTimeOffset value) => value.ToString("O");
            string Points(int count) => string.Join(",", Enumerable.Range(0, count).Select(i =>
                $$$$"""{"t":"{{{{Iso(now.AddMinutes(i - count + 1))}}}}","streams":{{{{i % 5}}}},"direct":1,"remux":0,"transcode":{{{{i % 3}}}},"egress_kbps":{{{{12_000 + i * 300}}}},"download_egress_kbps":{{{{i % 4 * 500}}}},"egress_by_source":{"api":4000,"node:2":{{{{6000 + i * 200}}}}}}"""));
            return path switch
            {
                "/api/v2/admin/dashboard/capabilities" => """{"allowed":true,"state":"available","timeseries":true,"playback_activity":true,"top_activity":true,"health":true,"watch_providers":true,"downloads_stats":true,"egress_totals":true,"egress_by_source":true,"api_clients":true,"log_level_list":true,"streams_by_method":""" + (AdvertiseMethodSplit ?? IncludeMethodSplit ? "true" : "false") + "}",
                "/api/v2/admin/dashboard/layout" => PersistLayout && StoredLayout != null
                    ? "{\"layout\":" + StoredLayout + ",\"updated_at\":\"2026-11-14T11:00:00Z\"}"
                    : """{"layout":null,"updated_at":null}""",
                "/api/v2/admin/stats" => """{"total_items":1500,"total_files":4200,"total_users":12,"total_movies":900,"total_movie_files":950,"total_shows":120,"total_show_files":3250,"advisory_titles":700,"active_streams":3,"total_storage_bytes":5497558138880,"watch_providers":[{"provider":"trakt","display_name":"Trakt","registered":true,"connected_profiles":3,"exporting":true,"scrobbling":true,"imported_watched_24h":12,"exported_watched_24h":4,"open_scrobbles":1,"sync_errors_24h":1,"failed_exports":0,"last_sync_completed_at":"2026-11-14T11:00:00Z"}]}""",
                "/api/v2/admin/stats/timeseries" => $$$$"""{"resolution_seconds":60,"from":"{{{{Iso(now.AddMinutes(-59))}}}}","to":"{{{{Iso(now)}}}}","egress_bytes":5400000000,"download_egress_bytes":300000000,"egress_sources":[{"key":"api","kind":"api","name":"API","egress_bytes":1800000000},{"key":"node:2","kind":"node","name":"edge-2","node_id":"2","egress_bytes":3600000000}],"points":[{{{{Points(60)}}}}]}""",
                "/api/v2/admin/stats/playback-activity" => $$$$"""{"hours":24,"bucket_seconds":3600,"from":"{{{{Iso(now.AddHours(-24))}}}}","to":"{{{{Iso(now)}}}}","profiles_active_24h":5,"buckets":[{"hour":"{{{{Iso(now.AddHours(-3))}}}}","direct":4,"remux":2,"transcode":1},{"hour":"{{{{Iso(now.AddHours(-1))}}}}","direct":2,"remux":0,"transcode":3}],"reliability":{"sessions_started":12,"transcode_starts":4,"finalized_sessions":10,"completed_sessions":8,"completion_rate":0.8,"unique_profiles":5}}""",
                "/api/v2/admin/insights/activity" => InsightsFixture.Activity(now, query),
                "/api/v2/admin/insights/titles" => InsightsFixture.Titles(now, query),
                "/api/v2/admin/insights/library" => InsightsFixture.Library(now, query),
                "/api/v2/admin/insights/people" => InsightsFixture.People(now, query),
                "/api/v2/admin/stats/top-activity" => $$"""{"days":{{(query == "?days=7" ? 7 : 30)}},"titles":[{"media_item_id":"m1","title":"Legacy Movie","plays":9,"total_seconds":30000}],"profiles":[{"user_id":"7","username":"viewer","profile_id":"p1","profile_name":"Legacy Profile","plays":6,"total_seconds":12000}]}""",
                "/api/v2/admin/stats/downloads" => """{"users_with_downloads":2,"active_downloads":5,"total_bytes":8589934592,"downloads_started_24h":3,"downloads_completed_24h":2,"top_users":[{"user_id":"7","username":"viewer","downloads":4,"total_bytes":6442450944}]}""",
                "/api/v2/admin/stats/api-clients" => """{"hours":24,"total_requests":1200,"clients":[{"session_id":"login-1","user_id":"7","username":"viewer","device_name":"Synthetic TV","user_agent":"SyntheticAgent/1.0","requests":900,"refused":3,"peak_hour_requests":120,"session_active":true},{"session_id":"login-2","user_id":"8","username":"guest","device_name":"","user_agent":"curl/8","requests":300,"refused":0,"peak_hour_requests":40,"session_active":false}]}""",
                "/api/v2/admin/server/status" => $$$$"""{"started_at":"{{{{Iso(now.AddHours(-76))}}}}","restart_required":{{{{(RestartRequired ? "true" : "false")}}}},"restart_requested":false,"restart_mark_count":{{{{(RestartRequired ? 1 : 0)}}}},"health":{{{{HealthJson}}}}}""",
                "/api/v2/admin/system/build" => $$"""{"display":"v1.2.3","revision":"abc","dirty":{{(DirtyBuild ? "true" : "false")}},"build_number":4321,"available":true}""",
                "/api/v2/admin/system/resources/capabilities" => """{"state":"available","allowed":true,"instance_attribution":true,"process_resources":true}""",
                "/api/v2/admin/system/resources" => $$$$"""{"available":true,"stale":false,"sampled_at":"{{{{Iso(now)}}}}","system":{"cpu_pct":37,"cores":8,"load1":1.25,"mem_used_mb":6144,"mem_total_mb":16384,"disks":[]},"gpu":[{"device":"gpu0","source":"nvml","video_busy_pct":22,"sessions":1}],"attribution":{"instance_id":"0123456789abcdef","sample_interval_seconds":5,"cpu":{"available":true,"scope":"host"},"memory":{"available":true,"scope":"host"},"network":{"available":true},"load":{"available":true},"process":{"resident_bytes":734003200,"heap_live_bytes":104857600}}}""",
                "/api/v2/admin/nodes" => $$$$"""{"items":[{"id":"2","name":"edge-2","type":"proxy","group":"prod-east","enabled":true,"healthy":true,"active_jobs":3,"max_jobs":10,"egress_kbps":6000,"max_bandwidth_kbps":100000,"drain_requested":false,"drain_state":"none","last_health_check":"{{{{Iso(now)}}}}"},{"id":"3","name":"gpu-transcoder-3","type":"transcode","group":"prod-east","enabled":true,"healthy":false,"active_jobs":0,"egress_kbps":0,"drain_requested":false,"drain_state":"none","last_health_check":"{{{{Iso(now.AddMinutes(-3))}}}}"}],"page":{"has_more":false}}""",
                "/api/v2/libraries" => """{"items":[{"id":"1","name":"Movies","type":"movies","enabled":true,"paths":["/media/movies"],"sort_order":0},{"id":"2","name":"Shows","type":"series","enabled":false,"paths":["/a","/b"],"sort_order":1}]}""",
                "/api/v2/admin/users" => $$$$"""{"items":[{"id":"1","username":"synthetic-admin","email":"admin@example.invalid","role":"admin","is_owner":true,"enabled":true,"library_ids":null,"access_group_id":null,"permissions":[],"effective_policy":{"library_ids":[],"max_playback_quality":"","max_streams":0,"max_transcodes":0,"transcode_allowed":true,"audio_transcode_allowed":false,"download_allowed":true,"download_transcode_allowed":false,"requests_allowed":false,"permissions":[]},"last_active_at":"{{{{Iso(now.AddMinutes(-2))}}}}"},{"id":"7","username":"viewer","email":"viewer@example.invalid","role":"user","is_owner":false,"enabled":false,"library_ids":null,"access_group_id":null,"permissions":[],"effective_policy":{"library_ids":[],"max_playback_quality":"","max_streams":0,"max_transcodes":0,"transcode_allowed":true,"audio_transcode_allowed":false,"download_allowed":true,"download_transcode_allowed":false,"requests_allowed":false,"permissions":[]},"last_active_at":null}],"page":{"has_more":false}}""",
                "/api/v2/admin/autoscan/status" => $$$$"""{"enabled":true,"running_scans":1,"accepted_scans":2,"active_scans":3,"latest_event_at":"{{{{Iso(now.AddMinutes(-7))}}}}","running_polls":[{}],"sources":[]}""",
                "/api/v2/admin/autoscan/scans" => $$$$"""{"items":[{"id":"h1","library_id":"1","mode":"library","trigger":"autoscan","status":"completed","started_at":"{{{{Iso(now.AddMinutes(-62))}}}}","completed_at":"{{{{Iso(now.AddMinutes(-60))}}}}"},{"id":"h2","library_id":"2","mode":"file","trigger":"manual","status":"failed","started_at":"{{{{Iso(now.AddMinutes(-5))}}}}","completed_at":"{{{{Iso(now.AddMinutes(-4))}}}}"}],"page":{"has_more":false},"total":2}""",
                "/api/v2/admin/logs/app" when LogVersion > 0 => JsonSerializer.Serialize(new
                {
                    items = Enumerable.Range(1, 8).Select(i => new { id = i.ToString(), timestamp = Iso(now.AddMinutes(-i)),
                        level = "error", component = "scan", message = $"Synthetic error {i}, revision {LogVersion}" }),
                }),
                "/api/v2/admin/logs/app" => $$$$"""{"items":[{"id":"1","timestamp":"{{{{Iso(now.AddMinutes(-1))}}}}","level":"error","component":"scan","message":"Synthetic error line"},{"id":"2","timestamp":"{{{{Iso(now.AddMinutes(-3))}}}}","level":"warn","component":"","message":"Synthetic warning line"}],"page":{"has_more":false}}""",
                "/api/v2/admin/sessions" => "{\"items\":[" + string.Join(",", SessionRows ?? Enumerable.Range(0, Sessions).Select(Session)) + "],\"page\":{\"has_more\":false}}",
                "/api/v2/admin/settings/effective" => """{"playback.transcode_enabled":"true","email.enabled":"false","server.public_url":"","ui.dashboard.hidden_attention":"[\"public-url\"]"}""",
                "/api/v2/admin/settings/sensitive-status" => """{"configured":[]}""",
                "/api/v2/theme/branding" => """{"server_name":"Synthetic","storage_available":true}""",
                _ => "{\"items\":[],\"page\":{\"has_more\":false}}",
            };
        }

        internal static string Session(int i) =>
            "{\"session_id\":\"synthetic-" + i + "\",\"user_id\":\"" + (7 + i) + "\",\"username\":\"viewer" + i + "\",\"profile_id\":\"p" + i + "\",\"profile_name\":\"Profile " + i + "\"," +
            "\"media_file_id\":\"" + (40 + i) + "\",\"requested_media_file_id\":\"" + (40 + i) + "\",\"media_title\":\"Synthetic Title " + i + "\",\"media_type\":\"movie\"," +
            "\"play_method\":\"" + (i == 0 ? "direct" : "transcode") + "\",\"video_decision\":\"" + (i == 0 ? "direct" : "transcode") + "\",\"audio_decision\":\"direct\"," +
            "\"reporting_node\":\"local\",\"poster_url\":\"/api/v2/artwork/synthetic-" + i + "?sig=first\",\"file_duration\":7200,\"started_at\":\"" + CaptureNow.AddMinutes(-5 - i).ToString("O") + "\",\"updated_at\":\"2026-11-14T10:00:00Z\",\"position_seconds\":600," +
            "\"is_paused\":" + (i == 1 ? "true" : "false") + ",\"has_playback_control\":true,\"stream_location\":\"local\",\"audio_track_index\":0,\"transcode_audio\":false," +
            "\"stream_bitrate_kbps\":8000,\"target_bitrate_kbps\":null,\"source_bitrate_kbps\":null,\"source_audio_channels\":6,\"client_label\":\"Synthetic Client 1.0\"," +
            "\"routing_workload\":\"video_transcode\",\"routing_execution\":\"" + (i == 0 ? "api" : "transcode") + "\",\"routing_execution_node_name\":\"gpu-1\",\"routing_egress\":\"api\",\"routing_network_provider\":\"\"}";
    }

    internal static async Task RunAsync(Window window)
    {
        Failures.Clear();
        // `admin-dashboard-health-strip` runs only the Health Strip's width cases (WebUI #5702).
        var healthStripOnly = Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-dashboard-health-strip";
        // `admin-text-size-cost` only measures what the app's text size costs on a populated Dashboard.
        var textSizeCostOnly = Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "admin-text-size-cost";
        if (!healthStripOnly && !textSizeCostOnly) await CaptureHeatmapPaletteAsync(window);
        var server = new Server();
        using var http = new HttpClient(server);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        var realtime = new Realtime();
        using var authority = new AdminMonitorAuthority(client, auth);
        var api = new AdminMonitorApi(client);
        using var store = new ServerActivityStore(api, authority, realtime);
        var cache = new DashboardMemoryLayoutCache();
        var clock = new CaptureClock();
        await using var services = new ServiceCollection()
            .AddSingleton(client).AddSingleton(auth).AddSingleton(authority).AddSingleton(api).AddSingleton(store)
            .AddSingleton(new AdminInsightsApi(client)).AddSingleton(new AdminInsightsRefreshGate(clock))
            .AddSingleton<TimeProvider>(clock).AddSingleton(http)
            .AddSingleton(new ImageService(Path.Combine(Program.ResultDirectory, "dashboard-images")))
            .AddSingleton(new ToastService()).AddSingleton(new SiloPlayer.Helpers.NavigationService()).AddSingleton(new SettingsService(Program.ResultDirectory)).AddSingleton<IDashboardLayoutCache>(cache)
            .AddSingleton(provider => new AccessibilityService(provider.GetRequiredService<SettingsService>(),
                new ThemeService(provider.GetRequiredService<SettingsService>(), new SettingsApi(client))))
            .BuildServiceProvider();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = field.GetValue(null);
        field.SetValue(null, services);
        new ThemeService(new SettingsService(Program.ResultDirectory), new SettingsApi(client)).ApplyTheme("midnight-cinema");
        try
        {
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_ADMIN_CASE") == "concurrent-correction")
                await ConcurrentCorrectionAsync(window, server, authority);
            else if (healthStripOnly)
                await HealthStripAsync(window, server, cache);
            else if (textSizeCostOnly)
                await TextSizeCostAsync(window);
            else
            {
                await DashboardAsync(window, server, auth, realtime);
                await CurrentUiAsync(window, server, cache);
                await HealthStripAsync(window, server, cache);
                await ConcurrentCorrectionAsync(window, server, authority);
                await VerifyRetainedUiAsync(window, server, store, clock);
                await InsightsAsync(window, server, cache);
                await InsightsLinksAsync(window, server);
                await InsightsFailureAsync(window, server, auth);
                await InsightsAddSheetAsync(window, server);
                await DashboardRestartBannerAsync(window, server);
            }
            if (Environment.GetEnvironmentVariable("SILO_ADMIN_CAPTURE_STATES") == "1")
                await CaptureQueryStatesAsync(window, server, auth);
        }
        finally
        {
            var retired = window.Content as FrameworkElement;
            if (retired is Frame frame) frame.Navigate(typeof(Page));
            window.Content = new Grid();
            if (retired != null) await Until(() => !retired.IsLoaded);
            field.SetValue(null, previous);
        }
        if (Failures.Count > 0) throw new InvalidOperationException($"Admin Dashboard fixture failed: {string.Join("; ", Failures)}");
    }

    /// <summary>
    /// What the app's text size costs on a populated Dashboard: walks and elements visited for one navigation, while something beside
    /// Admin keeps the window laying out.
    /// </summary>
    private static async Task TextSizeCostAsync(Window window)
    {
        var settings = SiloPlayer.App.Services.GetRequiredService<SettingsService>();
        var prefs = settings.Load(); prefs.UiTextScale = "x-large"; settings.Save(prefs);
        var busy = new Border { Width = 10, Height = 2, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
        var ticker = busy.DispatcherQueue.CreateTimer();
        ticker.Interval = TimeSpan.FromMilliseconds(50);
        ticker.Tick += (_, _) => busy.Width = busy.Width > 30 ? 10 : busy.Width + 1;
        try
        {
            var (frame, page) = OpenDashboard(window);
            var shell = (AdminShellPage)frame.Content;
            var host = new Grid();
            window.Content = host;
            host.Children.Add(frame);
            host.Children.Add(busy);
            ticker.Start();
            await Until(() => page.Store?.HasDashboardData == true);
            await Task.Delay(11000);
            object Read(string name) => typeof(AdminShellPage).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell)!;
            var (walks, visits) = ((int)Read("TextSizeWalks"), (long)Read("TextSizeVisits"));
            var elements = Descendants(page).Count();
            Program.Log($"TRACE text size cost, dashboard: {walks} walk(s), {visits} element visits, page of {elements} elements");
            Check(walks == 1, $"a populated Dashboard is walked once ({walks})");
        }
        finally
        {
            ticker.Stop();
            prefs = settings.Load(); prefs.UiTextScale = "default"; settings.Save(prefs);
        }
    }

    private static async Task DashboardRestartBannerAsync(Window window, Server server)
    {
        server.RestartRequired = true;
        try
        {
            var (frame, page) = OpenDashboard(window);
            var content = (StackPanel)typeof(AdminDashboardPage).GetField("_content", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            var banner = (StackPanel)typeof(AdminShellPage).GetField("_restartBannerHost", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(frame.Content)!;
            bool BannerShown() => banner.IsLoaded && banner.Visibility == Visibility.Visible
                && content.Children.Count > 0 && ReferenceEquals(content.Children[0], banner);
            await Until(BannerShown);
            Check(BannerShown(), "server restart required shows a banner above the Dashboard header");
        }
        finally
        {
            server.RestartRequired = false;
        }
    }

    [DllImport("user32.dll")]
    private static extern nint GetFocus();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostFixtureMessage(nint window, uint message, nuint key, nint flags);

    private static async Task DashboardAsync(Window window, Server server, AuthService auth, Realtime realtime)
    {
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 900));
        var frame = new Frame();
        window.Content = frame;
        frame.Navigate(typeof(AdminShellPage), new AdminRouteRequest(AdminRoute.Dashboard));
        var innerFrame = (Frame)typeof(AdminShellPage).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(frame.Content)!;
        var page = (AdminDashboardPage)innerFrame.Content;
        page.SetHostActivity(visible: true, focused: true);
        await Until(() => page.LayoutSync?.IsLoaded == true && page.Store?.HasDashboardData == true);
        realtime.TryGetLatestSnapshot("scans", out var freshScans);
        realtime.PublishScans(freshScans);
        await Task.Delay(300);
        Check(page.LayoutSync?.IsLoaded == true, "server layout read settled");
        Check(page.PlacedWidgets().Count == 15, "default layout places the 15 default widgets");
        Check(page.GridMode == DashboardGridMode.Twelve, "1440px uses twelve columns");
        var nowPlaying = page.PlacedWidgets().Single(w => w.Id == "now-playing");
        Check(Math.Abs(nowPlaying.Height - 100) < 1, $"idle Now Playing collapses to one row (h={nowPlaying.Height:0})");
        var health = page.PlacedWidgets().Single(w => w.Id == "health-strip");
        var tile = page.PlacedWidgets().Single(w => w.Id == "stat-movies");
        Check(Math.Abs(health.Height - 100) < 1 && Math.Abs(tile.Width * 6 + 5 * 14 - health.Width) < 2, "spans and rows follow the 12-column 100px/14px grid");
        Check(page.IsAttentionShown, "setup attention notice shows unhidden items");
        await CaptureAsync(frame, "admin-dashboard-idle-1440x900.png");

        // Every Add-only widget renders with typed data, not placeholders.
        foreach (var widget in page.LayoutSync!.HiddenWidgets.ToList()) page.LayoutSync.AddWidget(widget.Id);
        server.Sessions = 3;
        await (page.Store?.RefreshDashboardAsync(manual: true) ?? Task.CompletedTask);
        await Until(() => page.Store?.Get(DashboardDataStore.Sessions).As<IReadOnlyList<SiloPlayer.Core.Models.Admin.DashboardSession>>()?.Count == 3);
        await Task.Delay(800);
        var headingTop = ((FrameworkElement)typeof(AdminDashboardPage).GetField("_header", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!).TransformToVisual(frame).TransformPoint(new Windows.Foundation.Point()).Y;
        // Official lg:pt-14 (#6752): the title starts 56px down, level with the end of the activity control.
        Check(headingTop >= 55.5 && headingTop < 92, "desktop header uses the WebUI top gutter without decorative layout space");
        Check(page.PlacedWidgets().Count == 34, "all 34 widgets can be placed");
        {
            // The header is fitted when something that moves it changes, not on every layout pass of a live page.
            var fits = typeof(AdminShellPage).Assembly.GetType("SiloPlayer.Controls.AdminSettingsUi")!.GetProperty("ActivityFitCount", BindingFlags.Static | BindingFlags.NonPublic)!;
            var first = (int)fits.GetValue(null)!; await Task.Delay(10000);
            var idle = (int)fits.GetValue(null)! - first;
            Program.Log($"FITS all widgets, three sessions: {idle} in 10 s");
            Check(idle <= 2, $"ten idle seconds on the Dashboard fit the header at most twice ({idle})");
            var shellElement = (FrameworkElement)frame.Content;
            first = (int)fits.GetValue(null)!;
            for (var pass = 0; pass < 20; pass++) { shellElement.InvalidateArrange(); shellElement.UpdateLayout(); await Task.Delay(50); }
            var unrelated = (int)fits.GetValue(null)! - first;
            Program.Log($"FITS 20 unrelated layout passes: {unrelated}");
            Check(unrelated <= 2, $"a layout pass that moves no header does not fit it ({unrelated} in 20 passes)");
        }
        foreach (var key in new[]
                 {
                     DashboardDataStore.Stats, DashboardDataStore.Timeseries(24), DashboardDataStore.Timeseries(1), DashboardDataStore.Playback(24),
                     DashboardDataStore.InsightsTitles(DashboardWidgetRange.Week), DashboardDataStore.InsightsPeople(DashboardWidgetRange.Week),
                     DashboardDataStore.InsightsActivity(DashboardWidgetRange.Month), DashboardDataStore.InsightsLibrary(DashboardWidgetRange.Month), DashboardDataStore.Downloads, DashboardDataStore.ApiClients(24), DashboardDataStore.Status,
                     DashboardDataStore.Resources, DashboardDataStore.Nodes, DashboardDataStore.Autoscan, DashboardDataStore.ScanHistory,
                     DashboardDataStore.RecentErrors, DashboardDataStore.Libraries, DashboardDataStore.Users,
                 })
            Check(page.Store?.Get(key).IsSuccess == true, $"{key} loaded for its mounted widget");
        Check(page.Store?.ActiveScans.Count == 1, "scanner/libraries read the shared scans channel");
        await VerifyNowPlayingFeedAsync(page, realtime);
        await VerifyStableInteractionsAsync(page);
        var apiView = Descendants(page).First(element => element.GetType().Name == "ApiClientsWidget");
        Button ClientButton() => Descendants(apiView).OfType<Button>().First(button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button) == "Synthetic TV");
        void Click(Button button) => ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button).GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        Click(ClientButton());
        await Until(() => server.Reads.Any(path => path.Contains("/login-1/endpoints?hours=24")));
        Check(server.Reads.Any(path => path.Contains("/login-1/endpoints?hours=24")), "opening client detail fetches endpoints");
        apiView.GetType().GetMethod("SetRange")!.Invoke(apiView, [DashboardWidgetRange.Hour]);
        await Until(() => server.Reads.Any(path => path.Contains("/login-1/endpoints?hours=1")));
        Check(server.Reads.Any(path => path.Contains("/login-1/endpoints?hours=1")), "open detail remounts endpoints at the new range");
        await Until(() => Descendants(apiView).OfType<Button>().Any(button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button) == "Synthetic TV"));
        Click(ClientButton());
        await Task.Delay(100);
        const string loginSession = "6f1c2a1e-8d3b-4f0e-9a7c-2b5d8e1f3a4c";
        Task ConfirmSignOut() => (Task)apiView.GetType().GetMethod("ConfirmSignOutAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(apiView, [new SiloPlayer.Core.Models.Admin.DashboardApiClient
                { UserId = "7", SessionId = loginSession, Username = "Fixture", DeviceName = "Synthetic TV" }])!;
        var dialogTask = ConfirmSignOut();
        var dialogs = (HashSet<ContentDialog>)typeof(AdminDashboardPage)
            .GetField("_dialogs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        bool ShowsWarning(bool pending) => dialogs.SingleOrDefault()?.Content is FrameworkElement body && body.IsLoaded &&
            AppDeviceReturnNativeFixture.PlainWarning(Descendants(body).OfType<StackPanel>()
                .FirstOrDefault(child => child.GetType().Name == "AppDeviceReturnNotice"), pending);
        await Until(() => ShowsWarning(false));
        var signOut = dialogs.Single();
        Check(ShowsWarning(false), "client sign-out warns without a dead link even when new app enrollment is disabled");
        await CaptureAsync(signOut, "dashboard-client-signout.png");
        signOut.Hide();
        await dialogTask;
        const string revoke = "DELETE /api/v2/admin/users/7/login-sessions/" + loginSession + " ";
        lock (server.Writes) Check(!server.Writes.Any(write => write.StartsWith(revoke)), "cancel sends no sign-out");
        var keyReads = server.AppKeyReads;
        var heldKeys = server.HoldAppKeyRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var pendingDialog = ConfirmSignOut();
            await Until(() => server.AppKeyReads > keyReads && ShowsWarning(true));
            Check(ShowsWarning(true), "client sign-out warns before the capability response arrives");
            var primary = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot)
                .Where(popup => popup.Child != null).SelectMany(popup => Descendants(popup.Child!))
                .OfType<Button>().Single(button => button.Name == "PrimaryButton");
            Click(primary);
            await pendingDialog.WaitAsync(TimeSpan.FromSeconds(5));
            lock (server.Writes) Check(!heldKeys.Task.IsCompleted && server.Writes.Count(write => write.StartsWith(revoke)) == 1,
                "one successful client sign-out finishes while the optional probe is held");
        }
        finally { server.HoldAppKeyRead = null; heldKeys.TrySetResult(); }
        var detailReads = server.Reads.Count(path => path.Contains("/endpoints?"));
        page.Store!.Invalidate("api-clients:");
        await Task.Delay(100);
        Check(server.Reads.Count(path => path.Contains("/endpoints?")) == detailReads, "closed client details release every endpoint mount");
        nowPlaying = page.PlacedWidgets().Single(w => w.Id == "now-playing");
        Check(nowPlaying.Height > 300, "active Now Playing returns to its placed rows");

        apiView.GetType().GetMethod("SetRange")!.Invoke(apiView, [DashboardWidgetRange.Day]);
        await Task.Delay(150);
        var resizeStep = 0;
        foreach (var (width, height) in new[] { (1440, 900), (1280, 800), (1024, 768), (1023, 768), (800, 900), (560, 900), (899, 900), (900, 900), (899, 900), (1023, 768), (800, 900), (1024, 768), (1440, 900) })
        {
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height));
            page.ViewportWidthOverride = width;
            await Task.Delay(400);
            var expected = DashboardGridPlacement.ModeFor(width);
            Check(page.GridMode == expected, $"{width}px uses {expected}");
            var heading = Descendants(frame).OfType<TextBlock>().Single(text => Microsoft.UI.Xaml.Automation.AutomationProperties.GetHeadingLevel(text) == Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
            var natural = new TextBlock { Text = heading.Text, FontFamily = heading.FontFamily, FontSize = heading.FontSize, FontWeight = heading.FontWeight, CharacterSpacing = heading.CharacterSpacing };
            natural.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            Check(heading.ActualWidth >= natural.DesiredSize.Width - 2, $"{width}px step{resizeStep} retains the full Dashboard title");
            var subtitle = Descendants(frame).OfType<TextBlock>().Single(text => text.Text == DashboardText.T("web.admin.dashboard.page.subtitle"));
            Check(subtitle.ActualWidth >= 300 && subtitle.ActualHeight <= 50, $"{width}px step{resizeStep} keeps a readable subtitle");
            // A stat tile is one grid row tall: its label, wrapped or not, stays inside it, and its value stays on one line.
            var tiles = Descendants(page).OfType<FrameworkElement>().Where(element => element.GetType().Name == "DashboardWidgetFrame")
                .Select(element => (Element: element, Id: (string)element.GetType().GetProperty("Id")!.GetValue(element)!))
                .Where(tile => tile.Id.StartsWith("stat-", StringComparison.Ordinal)).ToArray();
            var clipped = new List<string>();
            foreach (var (element, id) in tiles)
            {
                var texts = Descendants(element).OfType<TextBlock>().Where(text => text.Visibility == Visibility.Visible && text.ActualHeight > 0).ToArray();
                if (texts.Length == 0) continue;
                var label = texts[0];
                var top = label.TransformToVisual(element).TransformPoint(default).Y;
                var value = texts.FirstOrDefault(text => text.FontSize >= 27);
                if (top < -.5 || top + label.ActualHeight > element.ActualHeight + .5 || value != null && value.ActualHeight > value.FontSize * 1.5)
                    clipped.Add($"{id}: '{label.Text}' at {top:0.#}+{label.ActualHeight:0.#} in {element.ActualHeight:0.#}, value {value?.ActualHeight:0.#}");
            }
            Check(tiles.Length >= 6 && clipped.Count == 0, $"{width}px step{resizeStep} shows every stat tile label inside its tile ({tiles.Length} tiles) " + string.Join("; ", clipped));
            if (tiles.FirstOrDefault(tile => tile.Id == "stat-egress-now").Element is { } egress)
            {
                if (width == 1024) await CaptureAsync(egress, $"stat-egress-now-{width}x{height}-step{resizeStep}.png");
                // The page's 30-second clock draws this tile again, and with it another value than the one held below. It waits until that one was read.
                var clock = (Microsoft.UI.Dispatching.DispatcherQueueTimer?)typeof(AdminDashboardPage).GetField("_labelTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page);
                clock?.Stop();
                // An unusually long value shrinks only to its floor, then ends in an ellipsis inside the tile, with all of it in a tooltip.
                var value = Descendants(egress).OfType<TextBlock>().Single(text => text.FontSize >= 27);
                var kept = value.Text;
                Check(!value.IsTextTrimmed && ToolTipService.GetToolTip(value) == null, $"{width}px step{resizeStep} gives a value that fits no tooltip");
                const string longValue = "123,456,789,012,345,678,901,234,567,890,123,456,789,012,345,678,901,234,567,890.5 Mbps";
                value.Text = longValue;
                await Task.Delay(200);
                var origin = value.TransformToVisual(egress).TransformPoint(default);
                var corner = value.TransformToVisual(egress).TransformPoint(new(value.ActualWidth, value.ActualHeight));
                var scale = (corner.Y - origin.Y) / value.ActualHeight;
                Check(scale >= 16d / 28 - .01 && value.IsTextTrimmed && corner.X <= egress.ActualWidth + .5 && ToolTipService.GetToolTip(value) as string == longValue,
                    $"{width}px step{resizeStep} keeps a long stat value readable (scale {scale:0.###}, trimmed {value.IsTextTrimmed}, ends at {corner.X:0.#} of {egress.ActualWidth:0.#})");
                if (width == 1024) await CaptureAsync(egress, $"stat-long-value-{width}x{height}-step{resizeStep}.png");
                value.Text = kept;
                await Task.Delay(200);
                Check(!value.IsTextTrimmed && ToolTipService.GetToolTip(value) == null, $"{width}px step{resizeStep} drops the tooltip with the long value");
                clock?.Start();
            }
            else Check(false, $"{width}px step{resizeStep} has the Egress tile");
            // The header's actions, hidden-notices chip to Scan All Libraries, stay inside the header; its end inset is the activity button's.
            var pageHeader = (FrameworkElement)((ContentControl)typeof(AdminDashboardPage).GetField("_header", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!).Content;
            var headerActions = Descendants(pageHeader).OfType<Button>().Where(button => button.Visibility == Visibility.Visible)
                .Select(button => (button.ActualWidth, button.ActualHeight, At: button.TransformToVisual(pageHeader).TransformPoint(default))).ToArray();
            Program.Log($"header actions at {width}px: header {pageHeader.ActualWidth:0}, end inset {pageHeader.Margin.Right:0}, "
                + string.Join(", ", headerActions.Select(action => $"x={action.At.X:0}-{action.At.X + action.ActualWidth:0} y={action.At.Y:0}")));
            Check(headerActions.Length >= 3 && headerActions.All(action => action.At.X >= -.5 && action.At.X + action.ActualWidth <= pageHeader.ActualWidth + .5),
                $"{width}px step{resizeStep} keeps every header action inside the header");
            await CaptureAsync(frame, $"admin-dashboard-{width}x{height}-step{resizeStep++}.png");
            if (resizeStep <= 5 && Environment.GetEnvironmentVariable("SILO_ADMIN_CAPTURE_WIDGETS") == "1")
            {
                var widgets = Descendants(page).OfType<FrameworkElement>().Where(element => element.GetType().Name == "DashboardWidgetFrame").ToArray();
                Check(widgets.Length == 34, $"{width}px body capture includes all 34 widgets");
                foreach (var widget in widgets)
                {
                    var id = (string)widget.GetType().GetProperty("Id")!.GetValue(widget)!;
                    widget.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                    await Task.Delay(80);
                    if (id == "playback-24h")
                    {
                        var chart = Descendants(widget).Single(element => element.GetType().Name == "DashboardStackedColumnChart");
                        var bars = (Grid)chart.GetType().GetField("_bars", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(chart)!;
                        var segments = Descendants(bars).OfType<Border>().Where(border => border.Height > 10 && double.IsFinite(border.Height)).ToArray();
                        Check(segments.Length > 0 && segments.All(segment => segment.ActualWidth > 1), $"{width}px populated playback columns have visible width");
                    }
                    foreach (var path in Descendants(widget).OfType<Microsoft.UI.Xaml.Shapes.Path>())
                    {
                        if (path.Parent is not Canvas { Width: 24, Height: 24 }) continue;
                        var bounds = path.Data.Bounds;
                        Check(bounds.Left >= -0.1 && bounds.Top >= -0.1 && bounds.Right <= 24.1 && bounds.Bottom <= 24.1, $"{id} icon geometry stays inside its 24px viewport");
                    }
                    if (width == 1024 && id == "stat-storage")
                        foreach (var text in Descendants(widget).OfType<TextBlock>())
                        {
                            var origin = text.TransformToVisual(widget).TransformPoint(new Windows.Foundation.Point(0, 0));
                            Program.Log($"TRACE stat-storage text={text.Text}, bounds={origin.X},{origin.Y},{text.ActualWidth},{text.ActualHeight}, desired={text.DesiredSize}");
                        }
                    await CaptureAsync(widget, $"widget-{id}-{width}x{height}.png");
                }
                var pageScroll = (ScrollViewer)typeof(AdminDashboardPage).GetField("_scroll", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
                pageScroll.ChangeView(null, 0, null, disableAnimation: true);
                await Task.Delay(100);
            }
        }
        page.ViewportWidthOverride = 1440;
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 900));
        await Task.Delay(300);
        await VerifyStatTextSizeAsync(page);

        // Customize: chrome, keyboard-equivalent edits and a debounced guarded save.
        page.ToggleCustomize();
        Check(page.LayoutSync.IsCustomizing, "Customize enters customize mode");

        // Resize handle (official #5723): a visible edge, a 24px target around the 14px square, and the outline and size badge on keyboard focus.
        await Task.Delay(300);
        var resizeHandle = Descendants(page).Where(element => element.GetType().Name == "DashboardResizeHandle").OfType<Button>()
            .FirstOrDefault(button => button.Visibility == Visibility.Visible && button.ActualWidth > 0 && button.TransformToVisual(frame).TransformPoint(new(0, 0)).Y > 40
                && button.TransformToVisual(frame).TransformPoint(new(0, 0)).Y < 700);
        Check(resizeHandle != null, "customize mode shows a resize handle on a widget that can resize");
        if (resizeHandle != null)
        {
            var square = (Microsoft.UI.Xaml.Controls.Border)resizeHandle.Content;
            Check(resizeHandle.ActualWidth >= 24 && resizeHandle.ActualHeight >= 24 && Math.Abs(square.ActualWidth - 14) < .5 && Math.Abs(square.ActualHeight - 14) < .5,
                $"the resize handle is a 24px target around a 14px square ({resizeHandle.ActualWidth:0}x{resizeHandle.ActualHeight:0} around {square.ActualWidth:0}x{square.ActualHeight:0})");
            var edge = ((Microsoft.UI.Xaml.Media.SolidColorBrush)square.BorderBrush).Color;
            var inputEdge = (Windows.UI.Color)typeof(AdminShellPage).Assembly.GetType("SiloPlayer.Controls.Admin.DashboardUi")!.GetProperty("InputBorder", BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            Check(inputEdge != default && inputEdge != (Windows.UI.Color)typeof(AdminShellPage).Assembly.GetType("SiloPlayer.Controls.Admin.DashboardUi")!.GetProperty("BorderColor", BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!, "the form-control boundary colour is stronger than the hairline border");
            Check(edge == inputEdge, "the resize handle's edge is the form-control boundary colour");
            DependencyObject? owner = resizeHandle;
            while (owner != null && owner.GetType().Name != "DashboardWidgetFrame") owner = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(owner);
            var widgetFrame = (FrameworkElement)owner!;
            T Part<T>(string name) => (T)widgetFrame.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(widgetFrame)!;
            var badge = Part<FrameworkElement>("_sizeBadge"); var outline = Part<Microsoft.UI.Xaml.Shapes.Rectangle>("_outline");
            Check(badge.Visibility == Visibility.Collapsed && outline.StrokeDashArray is { Count: > 0 }, "at rest the widget shows the dashed outline and no size badge");
            Check(resizeHandle.Focus(FocusState.Keyboard), "the resize handle takes keyboard focus");
            await Task.Delay(250);
            var origin = badge.TransformToVisual(widgetFrame).TransformPoint(new(0, 0));
            Check(badge.Visibility == Visibility.Visible && outline.StrokeDashArray is not { Count: > 0 },
                "keyboard focus on the resize handle shows the solid outline and the size badge");
            Check(origin.X > 4 && origin.X < 24 && origin.Y + badge.ActualHeight > widgetFrame.ActualHeight - 2 && !badge.IsHitTestVisible,
                $"the size badge sits at the widget's bottom start and lets the pointer through ({origin.X:0},{origin.Y:0}, widget {widgetFrame.ActualHeight:0} tall)");
            await CaptureAsync(frame, "admin-dashboard-resize-handle-focus-1440x900.png");

            var id = (string)widgetFrame.GetType().GetProperty("Id")!.GetValue(widgetFrame)!;
            var originalSize = page.LayoutSync.Entries.Single(entry => entry.Id == id);
            var step = originalSize.Span < DashboardRegistry.Get(id).MaxSpan ? 1 : -1;
            var right = (step == 1) != (widgetFrame.FlowDirection == FlowDirection.RightToLeft);
            var key = right ? Windows.System.VirtualKey.Right : Windows.System.VirtualKey.Left;
            uint flags = right ? 0x014D0001u : 0x014B0001u; // extended arrow scan code, one press
            var target = GetFocus();
            // Post only to the owned fixture window, never through global keyboard input.
            var posted = target != 0 && GetWindowThreadProcessId(target, out var process) != 0 && process == (uint)Environment.ProcessId
                && ReferenceEquals(FocusManager.GetFocusedElement(resizeHandle.XamlRoot), resizeHandle)
                && PostFixtureMessage(target, 0x0100, (nuint)key, (nint)flags)
                && PostFixtureMessage(target, 0x0101, (nuint)key, unchecked((nint)(flags | 0xC0000000u)));
            Check(posted, "posted a resize arrow to the fixture's focused resize handle");
            if (posted)
            {
                var nextSpan = originalSize.Span + step;
                bool Resized() => page.LayoutSync.Entries.Single(entry => entry.Id == id).Span == nextSpan;
                await Until(Resized, 1500);
                Check(Resized() && ReferenceEquals(FocusManager.GetFocusedElement(resizeHandle.XamlRoot), resizeHandle)
                    && badge.Visibility == Visibility.Visible && Part<TextBlock>("_sizeText").Text == DashboardText.T(
                        "web.admin.dashboard.grid.sizeBadge", ("span", (long)nextSpan), ("rows", (long)originalSize.Rows)),
                    "an arrow-key resize updates the visible size badge without leaving the handle");
                page.LayoutSync.ResizeWidget(id, originalSize.Span, originalSize.Rows);
            }
            ((Button)widgetFrame.GetType().GetProperty("MoveButton")!.GetValue(widgetFrame)!).Focus(FocusState.Programmatic);
            await Task.Delay(250);
            Check(badge.Visibility == Visibility.Collapsed && outline.StrokeDashArray is { Count: > 0 }, "leaving the resize handle hides the size badge and restores the dashed outline");
        }
        page.OpenAddSheet();
        Check(page.IsSheetOpen, "Add widget sheet opens in customize mode");
        await CaptureAsync(frame, "admin-dashboard-customize-1440x900.png");
        page.LayoutSync.MoveWidget("users", "stat-active-streams");
        page.LayoutSync.ResizeWidget("libraries", 12, 6);
        page.LayoutSync.SetWidgetRange("egress-24h", DashboardWidgetRange.Week);
        await Task.Delay(1200);
        string[] puts;
        lock (server.Writes) puts = server.Writes.Where(w => w.StartsWith("PUT /api/v2/admin/dashboard/layout", StringComparison.Ordinal)).ToArray();
        Check(puts.Length >= 1 && puts[^1].Contains("If-Match=\"L"), "edits debounce into a validator-guarded layout save");
        Check(page.PlacedWidgets()[0].Id == "users", "move reorders without recreating widgets");

        server.RejectSaves = true;
        page.LayoutSync.RemoveWidget("api-clients");
        await Task.Delay(1200);
        Check(page.IsSaveBlockedShown, "a 412 stops server saves and shows the reload banner");
        Check(page.PlacedWidgets().All(w => w.Id != "api-clients"), "local edits are retained after a refused save");
        server.RejectSaves = false;
        await page.LayoutSync.ReloadServerLayoutAsync();
        await Task.Delay(200);
        Check(!page.IsSaveBlockedShown, "explicit reload resumes saving");
        page.LayoutSync.ResetLayout();
        await Task.Delay(300);
        Check(page.PlacedWidgets().Count == 15, "reset restores the default arrangement");
        lock (server.Writes) Check(server.Writes.Any(w => w.StartsWith("DELETE /api/v2/admin/dashboard/layout", StringComparison.Ordinal)), "reset deletes the server layout");
        page.ToggleCustomize();

        // Hold an OS add-drop read across authority loss/regain. It cannot edit the replacement layout.
        if (!page.LayoutSync.IsCustomizing) page.ToggleCustomize();
        var gridHost = page.GetType().GetField("_gridHost", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        gridHost.GetType().GetProperty("AddDragId")!.SetValue(gridHost, "api-clients");
        var dropData = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateDrop = (Task)gridHost.GetType().GetMethod("CompleteAddDropAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(gridHost, [new Func<Task<string?>>(() => dropData.Task), null])!;

        // Role loss retires everything; nothing from the old authority remains or is sent.
        int writesBefore;
        lock (server.Writes) writesBefore = server.Writes.Count;
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "user" });
        await Task.Delay(300);
        Check(page.Store == null && page.PlacedWidgets().Count == 0, "role loss clears the dashboard");
        await Task.Delay(1200);
        lock (server.Writes) Check(server.Writes.Count == writesBefore, "no write follows role loss");
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        await Until(() => page.Store?.HasDashboardData == true);
        Check(page.Store != null && page.PlacedWidgets().Count == 15, "regained admin starts a fresh authority set");
        page.ToggleCustomize();
        dropData.SetResult("api-clients");
        await lateDrop;
        Check(page.PlacedWidgets().Count == 15, "held old-authority drop cannot add to the replacement layout");
        window.Content = null;
    }


    /// <summary>The app's largest text size: navigation walks the page once, and a tile that redraws afterwards keeps the size.</summary>
    private static async Task VerifyStatTextSizeAsync(AdminDashboardPage page)
    {
        var accessibility = SiloPlayer.App.Services.GetRequiredService<AccessibilityService>();
        var settings = SiloPlayer.App.Services.GetRequiredService<SettingsService>();
        var prefs = settings.Load(); prefs.UiTextScale = "x-large"; settings.Save(prefs);
        try
        {
            accessibility.ApplySaved(page); page.UpdateLayout(); await Task.Delay(300);
            var nodes = Descendants(page).Single(element => element.GetType().Name == "TranscodeNodesWidget");
            TextBlock NodeName() => Descendants(nodes).OfType<TextBlock>().Single(text => text.Text == "gpu-transcoder-3");
            var originalName = NodeName();
            var nodeSize = originalName.FontSize;
            nodes.GetType().GetMethod("RefreshClock")!.Invoke(nodes, null);
            var refreshedName = NodeName();
            Check(!ReferenceEquals(originalName, refreshedName) && Math.Abs(nodeSize - 15) < .01 && Math.Abs(refreshedName.FontSize - nodeSize) < .01,
                $"a clock refill keeps the largest node row text ({nodeSize:0.##} -> {refreshedName.FontSize:0.##})");

            var chart = Descendants(page).First(element => element.GetType().Name == "DashboardLineChart");
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
            var plot = (Canvas)chart.GetType().GetField("_plot", instance)!.GetValue(chart)!;
            var ticks = (Canvas)chart.GetType().GetField("_ticks", instance)!.GetValue(chart)!;
            // A chart that has not been measured draws nothing, which says nothing about its text.
            for (var waited = 0; waited < 3000 && (plot.ActualWidth <= 0 || plot.ActualHeight <= 0); waited += 50) await Task.Delay(50);
            Check(plot.ActualWidth > 0 && plot.ActualHeight > 0, $"a line chart has a measured plot at the largest text size ({plot.ActualWidth:0.#}x{plot.ActualHeight:0.#})");
            chart.GetType().GetMethod("Draw", instance)!.Invoke(chart, [plot.ActualWidth, plot.ActualHeight]);
            // A label's size reads zero from the moment it joins the canvas until the next layout.
            ticks.UpdateLayout();
            var labels = ticks.Children.OfType<TextBlock>().ToArray();
            Program.Log($"TRACE dashboard chart ticks: plot {plot.ActualWidth:0.#}x{plot.ActualHeight:0.#}, axis {ticks.Width:0.#}: " +
                string.Join(", ", labels.Select(label => $"'{label.Text}' size {label.FontSize:0.##} left {Canvas.GetLeft(label):0.##} width {label.DesiredSize.Width:0.##}")));
            Check(labels.Length > 0, "a redrawn line chart draws its tick labels");
            Check(labels.All(label => Math.Abs(label.FontSize - 12.5) < .01), "a redrawn line chart's ticks take the largest text size");
            Check(labels.All(label => Math.Abs(Canvas.GetLeft(label) + label.DesiredSize.Width - ticks.Width) < .01),
                "a redrawn line chart's ticks end at the axis at the largest text size");

            var tiles = Descendants(page).OfType<FrameworkElement>().Where(element => element.GetType().Name.EndsWith("Tile", StringComparison.Ordinal)).ToArray();
            TextBlock[] Values(FrameworkElement tile) => Descendants(tile).OfType<TextBlock>().Where(text => text.FontSize >= 27).ToArray();
            var egress = tiles.Single(tile => tile.GetType().Name == "EgressNowTile");
            var before = Values(egress).Single();
            // The clock redraws this tile from the start every 30 seconds.
            egress.GetType().GetMethod("RefreshClock")!.Invoke(egress, null);
            await Task.Delay(300);
            var after = Values(egress).Single();
            Check(!ReferenceEquals(before, after) && Math.Abs(after.FontSize - 35) < .01, $"a redrawn Egress tile keeps the largest text ({after.FontSize:0.##})");
            egress.GetType().GetMethod("RefreshClock")!.Invoke(egress, null);
            await Task.Delay(300);
            Check(Math.Abs(Values(egress).Single().FontSize - 35) < .01, "a second redraw does not compound the size");
            var redraw = tiles.Select(tile => (Tile: tile, Method: tile.GetType().GetMethod("RenderNow", BindingFlags.Instance | BindingFlags.NonPublic)!)).ToArray();
            foreach (var (tile, method) in redraw) method.Invoke(tile, null);
            await Task.Delay(300);
            var sizes = tiles.SelectMany(Values).Select(text => text.FontSize).ToArray();
            Check(tiles.Length >= 6 && sizes.Length >= 6 && sizes.All(size => Math.Abs(size - 35) < .01),
                $"every redrawn stat tile keeps the largest text ({sizes.Length} values of {tiles.Length} tiles: {string.Join(", ", sizes.Select(size => size.ToString("0.##")))})");
            await CaptureAsync(egress, "stat-egress-now-x-large.png");
        }
        finally
        {
            prefs = settings.Load(); prefs.UiTextScale = "default"; settings.Save(prefs);
            accessibility.ApplySaved(page); page.UpdateLayout(); await Task.Delay(200);
        }
    }

    private static async Task VerifyStableInteractionsAsync(AdminDashboardPage page)
    {
        var header = (ContentControl)typeof(AdminDashboardPage).GetField("_header", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        var renderHeader = typeof(AdminDashboardPage).GetMethod("RenderHeader", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var storeChanged = typeof(AdminDashboardPage).GetMethod("OnStoreChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var actions = Descendants(header).OfType<Button>().Where(button => button.IsEnabled && button.Visibility == Visibility.Visible).ToArray();
        Check(actions.Length >= 3, "header exposes Refresh, Customize and Scan-all actions");
        foreach (var action in actions)
        {
            Check(action.Focus(FocusState.Keyboard), "header action accepts keyboard focus");
            storeChanged.Invoke(page, [DashboardDataStore.Sessions]);
            renderHeader.Invoke(page, null); // Same path as the 30s label tick.
            await Task.Delay(50);
            Check(Descendants(header).Contains(action) && ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), action),
                "sessions updates and label ticks retain the focused header action");
        }
        var customize = Descendants(header).OfType<Button>().Single(button => Descendants(button).OfType<TextBlock>()
            .Any(text => text.Text == DashboardText.T("web.admin.dashboard.page.customize")));
        Check(customize.Focus(FocusState.Keyboard), "Customize accepts keyboard focus before refresh");
        await page.Store!.RefreshDashboardAsync(manual: true);
        Check(ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), customize), "data refresh retains Customize focus");
        page.ToggleCustomize();
        Check(ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), customize)
            && Descendants(customize).OfType<TextBlock>().Any(text => text.Text == DashboardText.T("common.done")),
            "Customize updates to Done without replacing the focused button");
        page.ToggleCustomize();

        var chart = (FrameworkElement)Descendants(page).First(element => element.GetType().Name == "DashboardStackedColumnChart");
        chart.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        await Task.Delay(100);
        var bars = (Grid)chart.GetType().GetField("_bars", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(chart)!;
        var overlay = (Canvas)chart.GetType().GetField("_overlay", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(chart)!;
        var cells = bars.Children.OfType<ContentControl>().ToArray();
        Check(cells.Length >= 2, "stacked chart exposes keyboard-readable columns");
        int? ActiveColumn() => (int?)chart.GetType().GetField("_active", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(chart);
        foreach (var cell in cells.Take(2))
        {
            Check(cell.Focus(FocusState.Keyboard), "stacked column accepts keyboard focus");
            // The readout is drawn from the cell's GotFocus, which WinUI raises after Focus() returns: wait for this column's readout, not a fixed delay.
            await Until(() => ActiveColumn() == Grid.GetColumn(cell) && overlay.Children.Count > 0);
            Check(ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), cell)
                && bars.Children.OfType<ContentControl>().SequenceEqual(cells), "column focus does not rebuild cells or lose focus");
            Check(ActiveColumn() == Grid.GetColumn(cell) && overlay.Children.Count > 0, "focused column keeps its readout visible");
        }
        customize.Focus(FocusState.Programmatic);
        var scroll = (ScrollViewer)typeof(AdminDashboardPage).GetField("_scroll", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        scroll.ChangeView(null, 0, null, disableAnimation: true);
        await Task.Delay(100);
    }

    private static async Task VerifyNowPlayingFeedAsync(AdminDashboardPage page, Realtime realtime)
    {
        Image? Poster() => Descendants(WidgetFrame(page, DashboardRegistry.NowPlaying)).OfType<Image>().FirstOrDefault();
        var poster = Poster();
        var renders = page.WidgetRenderCount(DashboardRegistry.NowPlaying);
        for (var i = 0; i < 4; i++)
        {
            using var scans = JsonDocument.Parse($"[{{\"id\":\"scan-1\",\"library_id\":1,\"mode\":\"library\",\"status\":\"running\",\"result\":{{\"files_processed\":{121 + i}}}}}]");
            realtime.PublishScans(scans.RootElement.Clone());
            await Task.Delay(75);
        }
        var after = page.WidgetRenderCount(DashboardRegistry.NowPlaying);
        Check(after == renders, $"unchanged sessions leave the Now Playing render count unchanged ({renders} -> {after})");
        Check(poster != null && ReferenceEquals(poster, Poster()), "unchanged sessions keep the same Now Playing poster Image");
    }

    private static async Task VerifyRetainedUiAsync(Window window, Server server, ServerActivityStore activity, CaptureClock clock)
    {
        server.PersistLayout = true;
        server.StoredLayout = """{"version":1,"entries":[{"id":"now-playing","span":12,"rows":5},{"id":"recent-activity","span":6,"rows":3},{"id":"recent-errors","span":6,"rows":2},{"id":"stat-movies","span":6,"rows":1}]}""";
        server.LogVersion = 1;
        server.SessionRows =
        [
            CurrentSession(0, row => row["position_updated_at"] = clock.Now.AddSeconds(-10).ToString("O")),
            CurrentSession(1, row => row["position_updated_at"] = clock.Now.AddSeconds(-10).ToString("O")),
            Server.Session(2),
        ];
        await activity.RefreshSessionsAsync();
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 900));
        var (frame, page) = OpenDashboard(window);
        var scale = frame.XamlRoot?.RasterizationScale ?? 1;
        void Resize(int width)
        {
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(900 * scale)));
            page.ViewportWidthOverride = width;
        }
        Resize(1440);
        await Until(() => page.LayoutSync?.IsLoaded == true && page.Store?.Get(DashboardDataStore.RecentErrors).IsSuccess == true);
        await page.Store!.FetchAsync(DashboardDataStore.RecentErrors, force: true);
        var nowPlaying = WidgetFrame(page, DashboardRegistry.NowPlaying);
        FrameworkElement[] Cards(FrameworkElement widget) => Descendants(widget).OfType<Border>()
            .Where(border => border.Padding == new Thickness(14) && border.CornerRadius == new CornerRadius(20)).ToArray();
        Image Poster(FrameworkElement card) => Descendants(card).OfType<Image>().Single();
        var cards = Cards(nowPlaying);
        Check(cards.Length == 3, "three synthetic sessions have cards");
        if (cards.Length != 3) return;
        await Until(() => cards.All(card => Poster(card).Source is BitmapImage { PixelWidth: > 0 }));
        Check(cards.All(card => Poster(card).Source is BitmapImage { PixelWidth: > 0 }), "synthetic poster images decoded before capture");
        await CaptureAsync(frame, "dashboard-posters-1440.png");
        await CaptureAsync(nowPlaying, "dashboard-live-position-1440.png");
        Resize(800);
        await Task.Delay(400);
        await CaptureAsync(frame, "dashboard-posters-800.png");
        await CaptureAsync(nowPlaying, "dashboard-live-position-800.png");
        Resize(1440);
        await Task.Delay(400);

        // Official #6856 and #6691: a Silo Direct stream is marked ahead of its client, without a network badge, and the client shows its build.
        var usual = server.SessionRows[2];
        server.SessionRows[2] = CurrentSession(2, row =>
        {
            row["media_transport"] = "direct"; row["client_name"] = "Silo for Android TV"; row["client_version"] = "1.3.0"; row["client_build"] = "31";
        });
        await activity.RefreshSessionsAsync();
        await Until(() => Descendants(nowPlaying).OfType<TextBlock>().Any(text => text.Text == "Silo for Android TV 1.3.0 (31)"));
        var direct = Cards(nowPlaying).Single(card => Descendants(card).OfType<TextBlock>().Any(text => text.Text == "Silo Direct"));
        var network = DashboardText.T("web.player.routeBadge.network");
        Check(!Descendants(direct).OfType<TextBlock>().Any(text => text.Text.StartsWith(network, StringComparison.Ordinal) && text.ActualWidth > 0),
            "a Silo Direct card names no network");
        foreach (var width in new[] { 1440, 800 })
        {
            Resize(width); await Task.Delay(400);
            await CaptureAsync(nowPlaying, $"dashboard-silo-direct-{width}.png");
        }
        Resize(1440);
        server.SessionRows[2] = usual;
        await activity.RefreshSessionsAsync();
        await Task.Delay(400);

        var recent = WidgetFrame(page, DashboardRegistry.RecentActivity);
        recent.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        await Task.Delay(350);
        var action = Descendants(recent).OfType<Button>().First(button => button.Flyout is MenuFlyout);
        var menu = (MenuFlyout)action.Flyout;
        var opened = false;
        var closed = false;
        menu.Opened += (_, _) => opened = true;
        menu.Closed += (_, _) => closed = true;
        menu.ShowAt(action);
        await Until(() => opened);

        var errors = WidgetFrame(page, DashboardRegistry.RecentErrors);
        var store = page.Store!;
        var cachedErrors = store.Get(DashboardDataStore.RecentErrors).Data;
        var start = CaptureNow.AddMinutes(-6); // Session 1 is paused.
        var originalTime = clock.Now;
        var originalAge = DashboardFormat.RelativeTime(start, originalTime, floor: true)!;
        string? Name(TextBlock text) => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(text);
        var pausedTime = Descendants(cards[1]).OfType<TextBlock>()
            .FirstOrDefault(text => Name(text)?.EndsWith(" · " + originalAge, StringComparison.Ordinal) == true);
        var originalName = pausedTime == null ? null : Name(pausedTime);
        var pausedPoster = Poster(cards[1]);
        var beforeTick = page.WidgetRenderCount(DashboardRegistry.NowPlaying);
        void TickClock() => typeof(AdminDashboardPage).GetMethod("RefreshClockLabels", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null);
        TextBlock Position(FrameworkElement card) => Descendants(card).OfType<TextBlock>().Single(text => Name(text)?.Contains(" / ") == true);
        string PositionText(TextBlock text) => text.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().First().Text;
        var playingTime = Position(cards[0]);
        var legacyTime = Position(cards[2]);
        var playingWidget = Descendants(nowPlaying).Single(element => element.GetType().Name == "NowPlayingWidget");
        var positionTimer = (DispatcherTimer)playingWidget.GetType().GetField("_positionTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(playingWidget)!;
        Check(positionTimer.IsEnabled && positionTimer.Interval == TimeSpan.FromSeconds(1), "Now Playing schedules a one-second position clock");
        Check(pausedTime != null && PositionText(pausedTime) == "10:00 / 2:00:00" &&
            PositionText(playingTime) == "10:10 / 2:00:00" && PositionText(legacyTime) == "10:00 / 2:00:00",
            "Now Playing estimates an observed session and holds paused and legacy positions");
        // The 30s tick must leave the card in place: a rebuilt card drops keyboard focus from its header link.
        var errorsView = Descendants(errors).FirstOrDefault(element => element.GetType().Name == "RecentErrorsWidget");
        var errorsScroll = Descendants(errors).OfType<ScrollViewer>().FirstOrDefault();
        var errorsLink = errorsView == null ? null : Descendants(errorsView).OfType<Button>().FirstOrDefault();
        var errorsRenders = page.WidgetRenderCount(DashboardRegistry.RecentErrors);
        try
        {
            clock.Now = originalTime.AddSeconds(1);
            await Until(() => PositionText(playingTime) == "10:11 / 2:00:00");
            Check(PositionText(playingTime) == "10:11 / 2:00:00" && ReferenceEquals(Position(Cards(nowPlaying)[0]), playingTime) &&
                Name(playingTime)?.StartsWith("10:11 / 2:00:00", StringComparison.Ordinal) == true,
                "the scheduled tick updates the existing position label and accessible name");
            int SessionReads() => server.Reads.Count(path => path.StartsWith("/api/v2/admin/sessions", StringComparison.Ordinal));
            var reads = SessionReads();
            page.SetHostActivity(visible: true, focused: false);
            clock.Now = originalTime.AddSeconds(2);
            await Until(() => PositionText(playingTime) == "10:12 / 2:00:00");
            Check(positionTimer.IsEnabled && PositionText(playingTime) == "10:12 / 2:00:00" &&
                Name(playingTime)?.StartsWith("10:12 / 2:00:00", StringComparison.Ordinal) == true && SessionReads() == reads,
                "visible, unfocused Now Playing advances the label and accessible name without a session read");
            page.SetHostActivity(visible: false, focused: false);
            Check(!positionTimer.IsEnabled, "hiding the dashboard stops the position clock");
            page.SetHostActivity(visible: true, focused: true);
            clock.Now = originalTime.AddSeconds(51); // The observation was already ten seconds old.
            await Until(() => PositionText(playingTime) == "11:00 / 2:00:00");
            Check(PositionText(playingTime) == "11:00 / 2:00:00", "the position clock reaches the cap independently of the label clock");
            clock.Now = originalTime.AddMinutes(12);
            TickClock();
            Check(PositionText(playingTime) == "11:00 / 2:00:00" && PositionText(legacyTime) == "10:00 / 2:00:00",
                "Now Playing stops after 60 seconds and the legacy session remains fixed");
            var age = DashboardFormat.RelativeTime(start, clock.Now, floor: true)!;
            Check(pausedTime != null && originalName != null && Name(pausedTime) == originalName[..^originalAge.Length] + age &&
                pausedTime.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().Last().Text == " · " + age &&
                ReferenceEquals(pausedPoster, Poster(Cards(nowPlaying)[1])) &&
                page.WidgetRenderCount(DashboardRegistry.NowPlaying) == beforeTick,
                "paused session age advances without changing the position or rebuilding the card");
            Check(Descendants(recent).OfType<TextBlock>().Any(text => text.Text?.StartsWith(age + " · ", StringComparison.Ordinal) == true) &&
                opened && !closed && Descendants(recent).Contains(action), "Recent Activity age advances without closing the open session menu");
            var errorAge = DashboardFormat.RelativeTime(CaptureNow.AddMinutes(-1), clock.Now, floor: true)!;
            errors.UpdateLayout();
            Check(cachedErrors != null && ReferenceEquals(cachedErrors, store.Get(DashboardDataStore.RecentErrors).Data) &&
                Descendants(errors).OfType<TextBlock>().Any(text => text.Text == "scan · " + errorAge),
                "Recent Errors age advances without replacing the cached query data");
            Check(errorsScroll != null && ReferenceEquals(errorsScroll, Descendants(errors).OfType<ScrollViewer>().FirstOrDefault()) &&
                (errorsLink == null || Descendants(errors).Contains(errorsLink)) &&
                page.WidgetRenderCount(DashboardRegistry.RecentErrors) == errorsRenders,
                "Recent Errors age advances without rebuilding the card, its scroller or its header link");
        }
        finally
        {
            clock.Now = originalTime;
            TickClock();
        }

        var poster = Poster(cards[0]);
        var bitmap = poster.Source;
        server.SessionRows[0] = CurrentSession(0, row =>
        {
            row["position_seconds"] = 1200;
            row["poster_url"] = "/api/v2/artwork/synthetic-0?sig=renewed";
        });
        await activity.RefreshSessionsAsync();
        await Until(() => Descendants(cards[0]).OfType<TextBlock>().Any(text =>
            Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(text)?.Contains("20:00", StringComparison.Ordinal) == true));
        Check(ReferenceEquals(cards[0], Cards(nowPlaying)[0]) && ReferenceEquals(poster, Poster(cards[0])) &&
            bitmap != null && ReferenceEquals(bitmap, poster.Source) && server.ArtworkReads.GetValueOrDefault("/api/v2/artwork/synthetic-0") == 1,
            "position and renewed signature update the existing card and poster without another download");
        Check(opened && !closed && Descendants(recent).Contains(action), "the open Recent Activity session menu survives a progress update");
        menu.Hide();

        server.SessionRows[0] = CurrentSession(0, row =>
        {
            row["position_seconds"] = 595;
            row["position_updated_at"] = clock.Now.AddSeconds(-10).ToString("O");
            row["file_duration"] = 600;
            row["poster_url"] = "/api/v2/artwork/synthetic-0?sig=renewed";
        });
        await activity.RefreshSessionsAsync();
        await Until(() => PositionText(playingTime) == "10:00 / 10:00");
        Check(PositionText(playingTime) == "10:00 / 10:00", "Now Playing stops at the file duration");

        server.SessionRows = [Server.Session(1), Server.Session(2), Server.Session(99)];
        await activity.RefreshSessionsAsync();
        await Until(() => !Cards(nowPlaying).Contains(cards[0]));
        Check(!positionTimer.IsEnabled, "Now Playing stops its position clock when only paused or unobserved sessions remain");
        var updated = Cards(nowPlaying);
        Check(updated.Length == 3 && updated.Contains(cards[1]) && updated.Contains(cards[2]) &&
            !updated.Contains(cards[0]) && updated.Any(card => !cards.Contains(card)),
            "adding and removing sessions changes only their own cards");
        var replacement = updated.FirstOrDefault(card => !cards.Contains(card));
        if (replacement != null)
        {
            await Until(() => server.ArtworkReads.GetValueOrDefault("/api/v2/artwork/synthetic-99") == 1);
            var renders = page.WidgetRenderCount(DashboardRegistry.NowPlaying);
            server.SessionRows[2] = CurrentSession(99, row => row["poster_url"] = "/api/v2/artwork/synthetic-99?sig=renewed");
            await activity.RefreshSessionsAsync();
            await Until(() => Poster(replacement).Source is BitmapImage { PixelWidth: > 0 });
            Check(Poster(replacement).Source is BitmapImage { PixelWidth: > 0 } &&
                page.WidgetRenderCount(DashboardRegistry.NowPlaying) == renders,
                "renewed URL retries an expired poster without re-rendering Now Playing");
        }

        errors.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        await Task.Delay(350);
        ScrollViewer Scroller() => Descendants(errors).OfType<ScrollViewer>().First();
        var originalScroll = Scroller();
        originalScroll.ChangeView(null, 30, null, disableAnimation: true);
        await Until(() => originalScroll.VerticalOffset > 0);
        var offset = originalScroll.VerticalOffset;
        server.LogVersion++;
        await page.Store!.FetchAsync(DashboardDataStore.RecentErrors, force: true);
        await Until(() => !ReferenceEquals(originalScroll, Scroller()) && Math.Abs(Scroller().VerticalOffset - offset) < 1);
        Check(offset > 0 && !ReferenceEquals(originalScroll, Scroller()) && Math.Abs(Scroller().VerticalOffset - offset) < 1,
            $"a rebuilt Recent Errors list keeps its scroll offset ({offset:0} DIPs)");

        await Until(() => Poster(cards[1]).Source is BitmapImage { PixelWidth: > 0 });
        var pausedBitmap = Poster(cards[1]).Source;
        window.Content = null;
        await Until(() => page.Store == null);
        clock.Now += TimeSpan.FromSeconds(36);
        var hold = server.HoldWidgetReads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var (_, revisit) = OpenDashboard(window);
            await Until(() => revisit.Store?.Get(DashboardDataStore.Stats).IsFetching == true && revisit.PlacedWidgets().Count == 4);
            Check(revisit.Store is { IsWarmVisit: true } warm &&
                new[] { DashboardDataStore.Stats, DashboardDataStore.Sessions, DashboardDataStore.RecentErrors }.All(key =>
                    warm.Get(key).IsSuccess && !warm.Get(key).IsLoading) && warm.Get(DashboardDataStore.Stats).IsFetching,
                "warm revisit paints widget data with no skeletons while a stale read is pending");
            var revisitedCards = Cards(WidgetFrame(revisit, DashboardRegistry.NowPlaying));
            Check(pausedBitmap != null && revisitedCards.Any(card => ReferenceEquals(Poster(card).Source, pausedBitmap)),
                "warm revisit reuses the previously decoded paused poster immediately");
            server.HoldWidgetReads = null;
            hold.SetResult();
            await Until(() => revisit.Store?.Get(DashboardDataStore.Stats).IsFetching == false);
        }
        finally
        {
            server.HoldWidgetReads = null;
            hold.TrySetResult();
            server.SessionRows = null;
            server.LogVersion = 0;
            server.StoredLayout = null;
            server.PersistLayout = false;
            clock.Now = CaptureNow;
        }
    }

    private static async Task CaptureQueryStatesAsync(Window window, Server server, AuthService auth)
    {
        foreach (var preset in new[] { "loading", "error", "zero" })
        {
            auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "user" });
            server.VisualPreset = preset;
            server.Sessions = preset == "zero" ? 0 : 3;
            auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
            var frame = new Frame(); window.Content = frame;
            frame.Navigate(typeof(AdminShellPage), new AdminRouteRequest(AdminRoute.Dashboard));
            var inner = (Frame)typeof(AdminShellPage).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(frame.Content)!;
            var page = (AdminDashboardPage)inner.Content;
            page.SetHostActivity(visible: true, focused: true);
            await Until(() => page.LayoutSync?.IsLoaded == true);
            Check(page.LayoutSync?.IsLoaded == true, preset + " capture owns a loaded layout");
            foreach (var widget in page.LayoutSync!.HiddenWidgets.ToList()) page.LayoutSync.AddWidget(widget.Id);
            await Task.Delay(200);
            foreach (var width in new[] { 1440, 800 })
            {
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, 900));
                page.ViewportWidthOverride = width;
                await Task.Delay(200);
                var widgets = Descendants(page).Where(element => element.GetType().Name == "DashboardWidgetFrame").ToArray();
                Check(widgets.Length == 34, $"{preset} {width}px captures all 34 frames");
                foreach (var widget in widgets)
                {
                    var id = (string)widget.GetType().GetProperty("Id")!.GetValue(widget)!;
                    widget.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                    await Task.Delay(40);
                    await CaptureAsync(widget, $"state-{preset}--{id}-{width}.png");
                }
            }
            window.Content = null;
            await Task.Delay(100);
        }
        server.VisualPreset = "populated";
    }

    private static IEnumerable<FrameworkElement> Descendants(DependencyObject root)
    {
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element) yield return element;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static async Task CaptureAsync(FrameworkElement element, string name)
    {
        element.UpdateLayout();
        await Task.Delay(150);
        // Pills (the hidden-notices chip, the toggles, the grid toolbar) are pills, not ovals with pointed ends.
        var ovals = CornerShapeChecks.OvalCorners(element);
        Check(ovals.Count == 0, $"{name}: no element is drawn with oval corners" + (ovals.Count == 0 ? "" : " (" + string.Join("; ", ovals.Take(6)) + ")"));
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, $"{name} rendered");
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96,
            (await bitmap.GetPixelsAsync()).ToArray());
        await encoder.FlushAsync();
    }
}
