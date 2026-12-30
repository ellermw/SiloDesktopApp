using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;

/// <summary>
/// People watching live channels, through the production registration and the real Admin shell: Activity with library sessions and live viewers, live
/// viewers alone, a read that failed, the details panel, the Live filter, changes in place, the sidebar count, the Dashboard's Now Playing and two
/// tiles, and a server without live channels. Synthetic data only. Dispatch SILO_NATIVE_TEST_ONLY=admin-live-monitoring.
/// </summary>
internal static class AdminLiveMonitoringNativeFixture
{
    private const string Settings = "/api/v2/admin/tv/settings", Streams = "/api/v2/admin/tv/streams";
    private const string LogoPath = "/api/v2/tv/channel-logos/c-live-2/ab";
    private static readonly List<string> Failures = [];

    private sealed class Realtime : IAdminRealtimeChannel
    {
        public WebSocketState CurrentState => WebSocketState.Open;
        public event Action<string, JsonElement>? SnapshotReceived { add { } remove { } }
        public event Action<string, string, JsonElement>? EventReceived { add { } remove { } }
        public event Action<WebSocketState>? StateChanged { add { } remove { } }
        public IDisposable Subscribe(params string[] channels) => new Nothing();
        public bool TryGetLatestSnapshot(string channel, out JsonElement snapshot)
        {
            snapshot = JsonDocument.Parse("[]").RootElement.Clone();
            return channel == "scans";
        }
        private sealed class Nothing : IDisposable { public void Dispose() { } }
    }

    private sealed class Server : HttpMessageHandler
    {
        public int Sessions = 3, SessionsStatus = 200, SettingsStatus = 200, StreamsStatus = 200;
        public TaskCompletionSource? Gate;
        public JsonArray Viewers = [];
        public JsonArray Ingests = [];
        public readonly ConcurrentQueue<string> Reads = new();
        public int Count(string path) => Reads.Count(read => read == path);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Yield();
            var path = request.RequestUri!.AbsolutePath;
            Reads.Enqueue(path);
            if (path == LogoPath)
            {
                var picture = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Logo()) };
                picture.Content.Headers.ContentType = new("image/bmp");
                return picture;
            }
            if (path == Settings) return SettingsStatus == 200 ? Json("""{"enabled":true,"live_enabled":true}""") : Problem(SettingsStatus);
            if (path == Streams)
            {
                if (Gate is { } gate) await gate.Task.WaitAsync(ct);
                return StreamsStatus == 200
                    ? Json(new JsonObject { ["ingests"] = Ingests.DeepClone(), ["viewers"] = Viewers.DeepClone(), ["resting"] = new JsonArray(), ["first_to_stop"] = new JsonArray(), ["scratch_bytes"] = 0, ["scratch_budget_bytes"] = 0 }.ToJsonString())
                    : Problem(StreamsStatus);
            }
            if (path == "/api/v2/admin/sessions" && SessionsStatus != 200) return Problem(SessionsStatus);
            var layout = path == "/api/v2/admin/dashboard/layout";
            var response = Json(path switch
            {
                "/api/v2/admin/sessions" => "{\"items\":[" + string.Join(",", Enumerable.Range(0, Sessions).Select(Session)) + "],\"page\":{\"has_more\":false}}",
                "/api/v2/admin/users" => """{"items":[{"id":"1","username":"synthetic-admin"},{"id":"21","username":"robin"},{"id":"22","username":"a-viewer-with-a-rather-long-account-name"},{"id":"23","username":"sasha"}],"page":{"has_more":false}}""",
                "/api/v2/admin/dashboard/capabilities" => """{"allowed":true,"state":"available"}""",
                "/api/v2/admin/dashboard/layout" => """{"layout":{"version":1,"entries":[{"id":"stat-active-streams","span":3,"rows":1},{"id":"stat-transcode-share","span":3,"rows":1},{"id":"now-playing","span":12,"rows":8}]},"updated_at":"2026-12-26T11:00:00Z"}""",
                "/api/v2/admin/settings/effective" or "/api/v2/admin/system/build" or "/api/v2/admin/server/status" or "/api/v2/theme/branding" => "{}",
                _ => """{"items":[],"page":{"has_more":false}}""",
            });
            if (layout) response.Headers.TryAddWithoutValidation("ETag", "\"L1\"");
            return response;
        }

        private static string Session(int i) => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["session_id"] = "library-" + i, ["user_id"] = (7 + i).ToString(), ["username"] = "viewer" + i, ["profile_id"] = "p" + i, ["profile_name"] = "Profile " + i,
            ["media_file_id"] = (40 + i).ToString(), ["requested_media_file_id"] = (40 + i).ToString(), ["media_title"] = "Synthetic Movie " + (i + 1), ["media_type"] = "movie",
            ["play_method"] = i == 1 ? "transcode" : "direct", ["video_decision"] = i == 1 ? "transcode" : "direct", ["audio_decision"] = "direct", ["reporting_node"] = "local",
            ["file_duration"] = 7200, ["started_at"] = DateTimeOffset.UtcNow.AddMinutes(-20 - i).ToString("O"), ["updated_at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["position_seconds"] = 1200 + i, ["is_paused"] = i == 2, ["has_playback_control"] = true, ["stream_location"] = "local", ["audio_track_index"] = 0, ["transcode_audio"] = false,
            ["stream_bitrate_kbps"] = 9000, ["source_bitrate_kbps"] = 16000, ["source_audio_channels"] = 6, ["source_container"] = "mkv", ["source_video_codec"] = "hevc",
            ["source_video_resolution"] = "2160p", ["target_video_codec"] = "h264", ["target_resolution"] = "1080p", ["source_audio_codec"] = "aac", ["client_label"] = "Synthetic Client",
            ["routing_workload"] = "video_transcode", ["routing_execution"] = "api", ["routing_egress"] = "api", ["routing_network_provider"] = "",
        });

        public static JsonObject Viewer(string id, string user, string? ingest, string? number, string? channel, string? program, string? color = null, string? logo = null, bool paused = false,
            string? profile = null, double watched = 754) => new()
        {
            ["session_id"] = id, ["user_id"] = user, ["profile_id"] = "p", ["profile_name"] = profile, ["channel_id"] = "c-" + id, ["channel_number"] = number, ["channel_name"] = channel,
            ["channel_color"] = color, ["channel_logo_url"] = logo, ["program_title"] = program, ["client_name"] = "Silo for Android TV", ["client_version"] = "1.3.0",
            ["device_platform"] = "Android TV", ["ingest_id"] = ingest, ["state"] = "ready", ["paused"] = paused, ["started_at"] = DateTimeOffset.UtcNow.AddMinutes(-14).ToString("O"),
            ["watched_seconds"] = watched, ["timeshift_window_seconds"] = 1800, ["buffer_seconds"] = 0, ["stall_count"] = 0, ["stalled_ms"] = 0,
        };

        public static JsonNode Ingest(string id, string playback) => JsonNode.Parse($$"""{"id":"{{id}}","state":"ready","playback":{{playback}}}""")!;

        private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        private static HttpResponseMessage Problem(int code) => Json($$"""{"type":"refused","title":"Refused","status":{{code}}}""", (HttpStatusCode)code);

        private static byte[] Logo()
        {
            const int size = 64, pixels = size * size * 3;
            using var stream = new MemoryStream(pixels + 54);
            using var bmp = new BinaryWriter(stream);
            bmp.Write((ushort)0x4D42);
            bmp.Write(pixels + 54); bmp.Write(0); bmp.Write(54);
            bmp.Write(40); bmp.Write(size); bmp.Write(size); bmp.Write((ushort)1); bmp.Write((ushort)24);
            bmp.Write(0); bmp.Write(pixels); bmp.Write(0); bmp.Write(0); bmp.Write(0); bmp.Write(0);
            for (var y = 0; y < size; y++)
                for (var x = 0; x < size; x++)
                {
                    var ring = Math.Abs(Math.Sqrt((x - 31.5) * (x - 31.5) + (y - 31.5) * (y - 31.5)) - 20) < 6;
                    bmp.Write(ring ? [0x20, 0xA0, 0xF0] : new byte[] { 0x50, 0x20, 0x10 });
                }
            return stream.ToArray();
        }
    }

    private const string Copy = """{"method":"copy","source":{"video_codec":"h264","width":1920,"height":1080,"frame_rate":29.97,"interlaced":true,"audio_codec":"aac","audio_channels":2,"audio_sample_rate":48000,"bitrate_kbps":8000,"input":"hls"},"video":{"action":"copy","codec":"h264","deinterlaced":false,"scaled":false},"audio":{"action":"copy"},"reasons":[],"health":{"epochs":1,"redials":0,"output_bitrate_kbps":8100,"speed":1.01}}""";
    private const string Passed = """{"method":"copy","source":{"video_codec":"hevc","width":3840,"height":2160,"frame_rate":50,"interlaced":false,"audio_codec":"eac3","audio_channels":6,"audio_sample_rate":48000,"bitrate_kbps":15400,"input":"ts","dynamic_range":"hlg","bit_depth":10},"video":{"action":"copy","codec":"hevc","deinterlaced":false,"scaled":false},"audio":{"action":"copy"},"reasons":[],"health":{"epochs":0,"redials":0}}""";
    private const string Converted = """{"method":"transcode","source":{"video_codec":"mpeg2video","video_profile":"main","width":1920,"height":1080,"frame_rate":29.97,"interlaced":true,"audio_codec":"ac3","audio_channels":6,"audio_sample_rate":48000,"bitrate_kbps":14200,"input":"ts"},"video":{"action":"transcode","codec":"h264","width":1280,"height":720,"deinterlaced":true,"scaled":true},"audio":{"action":"transcode","codec":"aac","channels":2},"reasons":[{"code":"video_codec_not_h264","value":"mpeg2video"},{"code":"interlaced"},{"code":"audio_codec","value":"ac3"}],"health":{"epochs":2,"redials":1,"output_bitrate_kbps":5800,"speed":1.02},"replanned":{"from":"copy","reason":"copy_unsafe","at":"2026-12-26T11:05:00.000Z"}}""";
    private const string AudioOnly = """{"method":"direct_stream","source":{"video_codec":"h264","height":720,"interlaced":false,"audio_codec":"eac3","audio_channels":6,"bitrate_kbps":6100},"video":{"action":"copy","codec":"h264"},"audio":{"action":"transcode","codec":"aac","channels":2},"reasons":[{"code":"audio_codec","value":"eac3"}],"health":{"epochs":1,"redials":0,"output_bitrate_kbps":5900}}""";

    private static void FourViewers(Server server)
    {
        server.Ingests = [Server.Ingest("in-1", Copy), Server.Ingest("in-2", Converted), Server.Ingest("in-3", AudioOnly)];
        server.Viewers =
        [
            Server.Viewer("live-1", "21", "in-1", "4.1", "Harbour News", "Evening Report", color: "blue", profile: "Kids"),
            Server.Viewer("live-2", "22", "in-2", "12", "Lakeside Movies Around The Clock With A Very Long Channel Name", "A Feature Film With An Equally Long Title That Ends In An Ellipsis", logo: LogoPath + "?exp=1&sig=a", paused: true, profile: "A profile with a long name"),
            Server.Viewer("live-3", "23", "in-3", "31", "Meadow Kids", null),
            // Starting: nothing is known of its stream yet, and its account is not in the list.
            Server.Viewer("live-4", "99", null, null, null, null, watched: 3),
        ];
    }

    internal static async Task RunAsync(Window window)
    {
        var server = new Server();
        FourViewers(server);
        using var http = new HttpClient(server);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        var settings = new SettingsService(Program.ResultDirectory);
        var theme = new ThemeService(settings, new SettingsApi(client));
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "live-monitoring-images"));

        ServiceProvider Build()
        {
            var services = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(new AdminMonitorAuthority(client, auth)).AddSingleton(new AdminMonitorApi(client))
                .AddSingleton<IAdminRealtimeChannel>(new Realtime())
                .AddSingleton(provider => new ServerActivityStore(provider.GetRequiredService<AdminMonitorApi>(), provider.GetRequiredService<AdminMonitorAuthority>(), provider.GetRequiredService<IAdminRealtimeChannel>()))
                .AddSingleton(http).AddSingleton(images).AddSingleton(new NavigationService()).AddSingleton(new ToastService()).AddSingleton(settings).AddSingleton(theme)
                .AddSingleton(new AccessibilityService(settings, theme)).AddSingleton(new SettingsApi(client)).AddSingleton(new AdminUsersApi(client)).AddSingleton(new AdminLibrariesApi(client))
                .AddSingleton(new AdminPlaybackHistoryApi(client)).AddSingleton(new AdminInsightsApi(client)).AddSingleton<AdminInsightsRefreshGate>()
                .AddSingleton<IDashboardLayoutCache, DashboardMemoryLayoutCache>()
                .AddSingleton(new AdminInsightsProblemsPreferences(Path.Combine(Program.ResultDirectory, "live-monitoring-view")))
                .AddAdminInsights().AddAdminLiveViewers();
            // The account page belongs to another part of the app: here it is blank.
            services.AddSingleton(new AdminPageRegistration(AdminRoute.Users, typeof(Page)));
            return services.BuildServiceProvider();
        }

        await using var services = Build();
        await using var failedSessions = Build();
        await using var older = Build();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = field.GetValue(null);
        var previousContent = window.Content;
        theme.ApplyTheme("midnight-cinema");
        var host = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        var outer = new Frame();
        host.Children.Add(outer);
        AdminShellPage shell = null!;
        Frame inner = null!;

        async Task EnterAsync(ServiceProvider provider, AdminRoute route)
        {
            if (outer.Content != null)
            {
                outer.Navigate(typeof(Page));
                await Task.Delay(150);
            }
            field.SetValue(null, provider);
            outer = new Frame();
            host.Children[0] = outer;
            outer.Navigate(typeof(AdminShellPage), new AdminRouteRequest(route));
            shell = (AdminShellPage)outer.Content;
            inner = (Frame)Field(shell, "_frame")!;
        }
        AdminActivityPage Activity() => (AdminActivityPage)typeof(AdminInsightsPage).GetProperty("Activity", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(inner.Content)!;
        AdminLiveViewersStore Store() => services.GetRequiredService<AdminLiveViewersStore>();

        try
        {
            window.AppWindow.ResizeClient(new(1440, 900));
            window.Content = host;

            // The library's list waits for the live viewers, so they are never put in above it.
            server.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await EnterAsync(services, AdminRoute.Insights);
            var page = Activity();
            typeof(AdminActivityPage).GetMethod("ChooseLayout", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [AdminActivityLayout.Table]);
            var activity = services.GetRequiredService<ServerActivityStore>();
            await Until(() => activity.Current.SessionsLoaded && Store().Current.On, "the sessions while the streams are still asked for");
            await Task.Delay(100);
            Check(page.RenderedSessionIds.Count == 0 && AllText(page).Contains("Loading"), "the library's list waits while the live viewers are read");
            server.Gate.SetResult();
            server.Gate = null;
            await Until(() => page.RenderedSessionIds.Count > 0, "the first list");
            Check(page.RenderedLiveIds.SequenceEqual(["live-1", "live-2", "live-3", "live-4"]), "both come with the first render: " + string.Join(",", page.RenderedLiveIds));

            await Until(() => Find<Grid>(page, "AdminActivityLiveCard:live-4")?.ActualHeight > 0, "the live cards");
            await Task.Delay(700); // The logo's fade.
            foreach (var width in new[] { 1440, 1024, 560 })
            {
                await ResizeAsync(window, host, width);
                var cards = Cards(page);
                Check(cards.Length == 4 && cards.All(card => card.ActualWidth >= Math.Min(336, page.ActualWidth) - 1), $"{width}: four cards, each at least 336 wide or the page's width: {string.Join(" ", cards.Select(card => Math.Round(card.ActualWidth)))}");
                var rows = cards.GroupBy(card => Grid.GetRow(card)).ToArray();
                Check(rows.All(row => row.Select(card => Math.Round(card.ActualHeight)).Distinct().Count() == 1), $"{width}: the cards of a row are as high as each other");
                var live = Bounds((FrameworkElement)Field(page, "_liveHost")!, page);
                var table = Bounds((FrameworkElement)Field(page, "_tableHost")!, page);
                Check(live.Bottom < table.Top && live.Width <= page.ActualWidth + 1, $"{width}: Live stands above the library's list");
                foreach (var text in cards.SelectMany(card => Visuals(card).OfType<TextBlock>()).Where(text => text.ActualWidth > 0 && Visible(text)))
                    if (text.ActualHeight + .1 < text.FontSize) Check(false, $"{width}: \"{text.Text}\" has its full line height");
                await CaptureAsync(host, $"live-activity-both-{width}.png");
            }
            await ResizeAsync(window, host, 1440);
            Check(Field(shell, "_sessionCount") is 7, "the sidebar counts library sessions and live viewers together: " + Field(shell, "_sessionCount"));
            Check(AllText((FrameworkElement)Field(shell, "_desktopSidebarHost")!).Contains(AdminText.T("web.admin.shell.sidebar.liveSessions", AdminText.Count(7))), "the sidebar says 7");
            var first = AllText(Card(page, "live-1"));
            Check(Has(first, "4.1 Harbour News", "Evening Report", "robin", "Kids", "Silo for Android TV 1.3.0 Android TV", "Direct Play", "1080i H.264", "AAC stereo", "8.1 Mbps") && !first.Contains("Source") && !first.Contains('→'),
                "an untouched channel says its source once and one bitrate: " + first.Replace('\n', '|'));
            var second = AllText(Card(page, "live-2"));
            Check(Has(second, "Transcode", "Non-H.264 video: MPEG-2", "+2", "1080i MPEG-2 → 720p H.264", "AC-3 5.1 → AAC stereo", "5.8 Mbps", "14.2 Mbps", "Paused"), "a converted channel says why, what became of it and both bitrates: " + second.Replace('\n', '|'));
            var fourth = AllText(Card(page, "live-4"));
            Check(Has(fourth, "Deleted channel", "Unknown viewer") && !Visible((FrameworkElement)Card(page, "live-4").Children[1]), "a viewer whose stream is not known yet has no playback rows: " + fourth.Replace('\n', '|'));
            Check(!Visuals(Card(page, "live-1")).OfType<Button>().Any(button => button.Flyout != null), "a live card has no menu");
            var summary = AllText((FrameworkElement)Field(page, "_summaryHost")!);
            Check(summary.StartsWith("Library playback · ", StringComparison.Ordinal), "the summary says it is the library's: " + summary);
            var segments = Segments(page);
            Check(segments.Contains("Live") && segments.Any(name => name.StartsWith("Direct Play", StringComparison.Ordinal) && name.Contains('3')), "the filters have Live, and the counts include the live viewers: " + string.Join("; ", segments));

            // Times run without a read, and a read changes the cards where they are.
            var elapsed = AllText(Card(page, "live-1"));
            await Task.Delay(1500);
            Check(AllText(Card(page, "live-1")) != elapsed, "the watched and elapsed times run");
            var before = Cards(page);
            var places = before.Select(card => Bounds(card, page)).ToArray();
            var list = ((StackPanel)Field(page, "_tableHost")!).Children[0];
            var filters = ((Panel)Field(page, "_filterRow")!).Children.ToArray();
            var opener = Find<Button>(page, "AdminActivityLiveOpen:live-2")!;
            opener.Focus(FocusState.Keyboard);
            server.Viewers[0]!["program_title"] = "Late Report";
            server.Ingests[1]!["playback"]!["health"]!["output_bitrate_kbps"] = 6300;
            await Store().RefreshAsync();
            await Until(() => AllText(Card(page, "live-1")).Contains("Late Report"), "the new program");
            Check(before.SequenceEqual(Cards(page)) && AllText(Card(page, "live-2")).Contains("6.3 Mbps"), "a read changes the cards in place");
            host.UpdateLayout();
            Check(places.Zip(Cards(page).Select(card => Bounds(card, page))).All(pair => Same(pair.First, pair.Second)), "no card moves when the numbers change");
            Check(ReferenceEquals(list, ((StackPanel)Field(page, "_tableHost")!).Children[0]) && filters.SequenceEqual(((Panel)Field(page, "_filterRow")!).Children), "the library's list and the filters are not drawn again for it");
            Check(ReferenceEquals(FocusManager.GetFocusedElement(host.XamlRoot), opener), "the keyboard stays where it was");

            // The details.
            Invoke(opener);
            var sheet = (Grid)Field(page, "_detailsSheet")!;
            await Until(() => sheet.Visibility == Visibility.Visible && sheet.ActualWidth > 0, "the details");
            await Task.Delay(250);
            var details = AllText(sheet);
            Check(Has(details, "12 Lakeside Movies", "Transcode", "Non-H.264 video", "MPEG-2", "Interlaced", "Changed while playing", "Was Direct Play", "1920×1080i MPEG-2 Main", "1280×720 H.264", "deinterlaced", "scaled down",
                "Transport stream", "HLS", "6.3 Mbps", "14.2 Mbps", "Silo for Android TV 1.3.0", "Watched", "Stream restarts", "Source reconnects", "Packager speed", "1.02×", "live-2"), "the details say all of it: " + details.Replace('\n', '|'));
            await CaptureAsync(host, "live-details-1440.png");
            var body = ((ScrollViewer)Field(sheet, "_scroll")!).Content;
            server.Ingests[1]!["playback"]!["health"]!["output_bitrate_kbps"] = 7100;
            await Store().RefreshAsync();
            await Until(() => AllText(sheet).Contains("7.1 Mbps"), "the new bitrate in the details");
            Check(ReferenceEquals(body, ((ScrollViewer)Field(sheet, "_scroll")!).Content), "a read changes the details in place");
            await ResizeAsync(window, host, 560);
            await Store().RefreshAsync();
            await Task.Delay(300);
            await CaptureAsync(host, "live-details-560.png");

            // The HEVC label stays the same, but its explanation changes while the panel is open.
            var playback = server.Ingests[1]!["playback"]!;
            playback["source"]!["video_codec"] = "hevc";
            var reason = playback["reasons"]![0]!;
            reason["code"] = "hevc_not_given";
            foreach (var value in new[] { "too_large", "too_fast" })
            {
                reason["value"] = value;
                await Store().RefreshAsync();
                var sentence = AdminLiveActivityPresentation.Parts(new() { Code = "hevc_not_given", Value = value }).Sentence;
                await Until(() => Visuals(sheet).OfType<TextBlock>().Select(line => ToolTipService.GetToolTip(line))
                    .Any(tip => Equals(tip is ToolTip toolTip ? toolTip.Content : tip, sentence)), "the HEVC reason tooltip for " + value);
            }

            await ResizeAsync(window, host, 1440);
            server.Viewers.RemoveAt(1);
            await Store().RefreshAsync();
            await Until(() => page.RenderedLiveIds.Count == 3, "the viewer who left");
            Check(sheet.Visibility == Visibility.Collapsed, "the details close when the session ends");
            Check(ReferenceEquals(before[0], Card(page, "live-1")) && ReferenceEquals(before[2], Card(page, "live-3")), "the others keep their cards");
            FourViewers(server);
            await Store().RefreshAsync();
            await Until(() => page.RenderedLiveIds.Count == 4, "four again");

            // Official #7174: a viewer who is passed the channel's own stream, on a channel another is given as a playlist.
            var passed = server.Viewers[0]!;
            (passed["delivery"], passed["startup_ms"], passed["start_buffer_ms"], passed["stall_count"], passed["stalled_ms"]) = ("direct", 1400, 8000, 2, 3500);
            passed["playback"] = JsonNode.Parse(Passed);
            await Store().RefreshAsync();
            await Until(() => AllText(Card(page, "live-1")).Contains("15.4 Mbps"), "the rate of the viewer's own stream on the card");
            Invoke(Find<Button>(page, "AdminActivityLiveOpen:live-1")!);
            await Until(() => sheet.Visibility == Visibility.Visible && AllText(sheet).Contains("live-1"), "the details of the stream passed on");
            await Task.Delay(250);
            details = AllText(sheet);
            Check(Has(details, "HLG", "10-bit", "Transport stream", "Time to start", "1.4 s", "Buffer at start", "8.0 s", "Playback stalls", "2 times (3.5 s)") && !details.Contains("HLS") && !details.Contains("Stream restarts"),
                "the details say what this viewer is given and how it started: " + details.Replace('\n', '|'));
            await CaptureAsync(host, "live-details-direct-1440.png");
            passed["stall_count"] = 3;
            await Store().RefreshAsync();
            await Until(() => AllText(sheet).Contains("3 times"), "another stall, in place");
            server.Viewers.RemoveAt(0);
            await Store().RefreshAsync();
            await Until(() => sheet.Visibility == Visibility.Collapsed, "the details close with the session");
            FourViewers(server);
            await Store().RefreshAsync();
            await Until(() => page.RenderedLiveIds.Count == 4, "and four again");

            // The Live filter.
            ClickSegment(page, "Live");
            await Until(() => page.RenderedSessionIds.Count == 0, "the Live filter");
            Check(page.RenderedLiveIds.Count == 4 && AllText((FrameworkElement)Field(page, "_summaryHost")!).Contains(AdminActivityListState.ShowingText(4, 7)) && !AllText(page).Contains(AdminText.T("web.admin.activity.empty.noMatches")),
                "Live keeps the live viewers and counts them of all: " + AllText((FrameworkElement)Field(page, "_summaryHost")!));
            await CaptureAsync(host, "live-activity-filter-1440.png");
            ClickSegment(page, "Movies");
            await Until(() => page.RenderedSessionIds.Count == 3, "the Movies filter");
            Check(page.RenderedLiveIds.Count == 0 && !Visible((FrameworkElement)Field(page, "_liveHost")!), "Movies hides them");
            ClickSegment(page, "Movies");

            // A read that failed.
            server.StreamsStatus = 502;
            await Store().RefreshAsync();
            await Until(() => Visible((FrameworkElement)Field(page, "_liveFailure")!), "the failure");
            await Task.Delay(150);
            Check(AllText(page).Contains("Could not load active streams.") && page.RenderedLiveIds.Count == 4 && page.RenderedSessionIds.Count == 3, "a failed read says so and keeps what was read, and the library's list");
            await CaptureAsync(host, "live-activity-failed-1440.png");
            await ResizeAsync(window, host, 560);
            await CaptureAsync(host, "live-activity-failed-560.png");
            await ResizeAsync(window, host, 1440);
            server.StreamsStatus = 200;
            Invoke(Find<Button>(page, "AdminActivityLiveRetry")!);
            await Until(() => !Visible((FrameworkElement)Field(page, "_liveFailure")!), "Retry");
            Check(Store().Current.Complete, "Retry reads them again");

            // Live viewers alone, then nobody.
            server.Sessions = 0;
            await activity.RefreshSessionsAsync();
            await Until(() => page.RenderedSessionIds.Count == 0, "no library session");
            await Task.Delay(150);
            var tableText = AdminText.T("web.admin.activity.view.table");
            Check(!AllText(page).Contains(AdminText.T("web.admin.activity.page.noStreams")) && !Segments(page).Contains(tableText), "with live viewers alone nothing says there are no streams, and there is no choice of layout");
            foreach (var width in new[] { 1440, 560 })
            {
                await ResizeAsync(window, host, width);
                await CaptureAsync(host, $"live-activity-only-{width}.png");
            }
            await ResizeAsync(window, host, 1440);

            // The Dashboard.
            shell.Navigate(new AdminRouteRequest(AdminRoute.Dashboard));
            await Until(() => inner.Content is AdminDashboardPage { LayoutSync.IsLoaded: true, Store.HasDashboardData: true } && Find<Border>(shell, "DashboardLiveCard:live-1")?.ActualHeight > 0, "the Dashboard's live cards");
            await Task.Delay(500);
            await CaptureAsync(host, "live-dashboard-only-1440.png");
            var dashboard = (AdminDashboardPage)inner.Content;
            var refresh = (Button)Field(dashboard, "_refreshButton")!;
            async Task RefreshDashboard()
            {
                var reads = server.Count(Streams);
                Invoke(refresh);
                await Until(() => server.Count(Streams) > reads && refresh.IsEnabled, "Dashboard Refresh including live viewers");
            }
            async Task CheckPartial(AdminDashboardPage target, string when)
            {
                const string warning = "Library playback · Unavailable";
                await Until(() => Find<Border>(target, "DashboardLiveCard:live-1")?.ActualHeight > 0 &&
                    Tile(target, "now-playing").Contains(warning) && Tile(target, "stat-active-streams").Contains(warning) &&
                    Tile(target, "stat-transcode-share").Contains(warning), when);
                var cards = Tile(target, "now-playing");
                Check(Has(cards, "View all 4 streams", "Harbour News") && !cards.Contains("Synthetic Movie"), when + ": only live cards count");
                Check(Tile(target, "stat-active-streams").Contains("\n4\n") && Tile(target, "stat-transcode-share").Contains("25%"), when + ": partial totals");
            }
            var liveHeight = Find<Border>(shell, "DashboardLiveCard:live-1")!.ActualHeight;
            Check(Tile(dashboard, "stat-active-streams").StartsWith("Active Streams\n4\n", StringComparison.Ordinal), "Active Streams counts live viewers: " + Tile(dashboard, "stat-active-streams").Replace('\n', '|'));
            Check(Tile(dashboard, "stat-transcode-share").Contains("25%"), "Transcode share counts them too: " + Tile(dashboard, "stat-transcode-share").Replace('\n', '|'));
            server.Sessions = 3;
            await dashboard.Store!.RefreshDashboardAsync(manual: true);
            await Until(() => Tile(dashboard, "now-playing").Contains("Synthetic Movie 1"), "library sessions on the Dashboard");
            foreach (var width in new[] { 1440, 560 })
            {
                await ResizeAsync(window, host, width);
                await Task.Delay(500);
                await CaptureAsync(host, $"live-dashboard-both-{width}.png");
            }
            await ResizeAsync(window, host, 1440);
            await Task.Delay(500);
            var playing = Tile(dashboard, "now-playing");
            Check(playing.Contains("View all 7 streams") && playing.IndexOf("Synthetic Movie 3", StringComparison.Ordinal) < playing.IndexOf("4.1 Harbour News", StringComparison.Ordinal), "library sessions come first, and View all counts both");
            var libraryCard = Ancestor(Visuals(WidgetFrame(dashboard, "now-playing")).OfType<TextBlock>().First(text => text.Text == "Synthetic Movie 1"));
            Check(Math.Abs(libraryCard.ActualHeight - liveHeight) < 1.5 && Math.Abs(Find<Border>(shell, "DashboardLiveCard:live-1")!.ActualHeight - liveHeight) < 1.5,
                $"a live card is as high as a library card: {liveHeight:0.0}, {libraryCard.ActualHeight:0.0}");
            var liveCard = Find<Border>(shell, "DashboardLiveCard:live-1")!;
            server.Viewers[0]!["program_title"] = "Night Report";
            server.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var updating = RefreshDashboard();
            await Until(() => !refresh.IsEnabled, "Dashboard Refresh starts");
            await Task.Delay(1200); // Longer than the minimum spinner duration.
            Check(!refresh.IsEnabled && dashboard.Store!.ManualRefreshPending, "Refresh waits for the live response");
            server.Gate.SetResult();
            server.Gate = null;
            await updating;
            await Until(() => AllText(liveCard).Contains("Night Report"), "the new program on the Dashboard");
            Check(ReferenceEquals(liveCard, Find<Border>(shell, "DashboardLiveCard:live-1")), "a read changes a live card in place");
            server.SessionsStatus = 502;
            await RefreshDashboard();
            await CheckPartial(dashboard, "failed library refetch");
            server.SessionsStatus = 200;
            server.StreamsStatus = 502;
            await RefreshDashboard();
            await Until(() => Tile(dashboard, "stat-active-streams").Contains("Couldn’t load live viewers"), "the tile's second line");
            await Task.Delay(400);
            Check(Tile(dashboard, "now-playing").Contains("Couldn’t load live viewers") && Tile(dashboard, "stat-transcode-share").Contains("Couldn’t load live viewers"), "a failed read is said on both tiles and in Now Playing");
            await CaptureAsync(host, "live-dashboard-failed-1440.png");
            server.StreamsStatus = 200;
            server.Viewers = [];
            server.Sessions = 0;
            await RefreshDashboard();
            await Until(() => Tile(dashboard, "now-playing").Contains("Nothing playing right now"), "the idle strip");
            Check(!Tile(dashboard, "stat-active-streams").Contains("Couldn’t"), "with both empty and nothing failed the widget is idle");
            Check(Field(shell, "_sessionCount") is 0, "Dashboard Refresh clears the recovered sidebar count");

            server.SessionsStatus = 502;
            FourViewers(server);
            await EnterAsync(failedSessions, AdminRoute.Dashboard);
            await Until(() => inner.Content is AdminDashboardPage { LayoutSync.IsLoaded: true }, "Dashboard with no library response");
            await CheckPartial((AdminDashboardPage)inner.Content, "initial library failure");
            server.SessionsStatus = 200;

            // A server without live channels: as before, and asked for nothing more.
            server.SettingsStatus = 404;
            server.Sessions = 3;
            FourViewers(server);
            var asked = (Settings: server.Count(Settings), Streams: server.Count(Streams));
            await EnterAsync(older, AdminRoute.Insights);
            page = Activity();
            await Until(() => page.RenderedSessionIds.Count == 3, "the older server's list");
            await Task.Delay(300);
            Check(server.Count(Streams) == asked.Streams && server.Count(Settings) == asked.Settings + 1, $"an older server is asked once and never for its streams: {server.Count(Settings) - asked.Settings}, {server.Count(Streams) - asked.Streams}");
            Check(page.RenderedLiveIds.Count == 0 && !Segments(page).Contains("Live") && Segments(page).Contains(tableText) && !AllText((FrameworkElement)Field(page, "_summaryHost")!).Contains("Library playback") && Field(shell, "_sessionCount") is 3,
                "and Activity and the sidebar are as they were");
            await CaptureAsync(host, "live-activity-older-server-1440.png");
        }
        finally
        {
            if (outer.Content != null) outer.Navigate(typeof(Page));
            await Task.Delay(200);
            window.Content = previousContent;
            field.SetValue(null, previous);
            foreach (var provider in new[] { services, failedSessions, older }) provider.GetRequiredService<AdminMonitorAuthority>().Dispose();
        }
        if (Failures.Count > 0) throw new InvalidOperationException("Live monitoring fixture failed: " + string.Join("; ", Failures));
    }

    private static object? Field(object target, string name)
    {
        for (var type = target.GetType(); type != null; type = type.BaseType)
            if (type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is { } field) return field.GetValue(target);
        throw new InvalidOperationException(name + " missing");
    }

    private static Grid Card(DependencyObject page, string id) => Find<Grid>(page, "AdminActivityLiveCard:" + id) ?? throw new InvalidOperationException("no card " + id);

    private static Grid[] Cards(AdminActivityPage page) => ((Grid)Field(page, "_liveGrid")!).Children.OfType<Grid>().ToArray();

    private static string[] Segments(AdminActivityPage page) => Visuals((FrameworkElement)Field(page, "_filterHost")!).OfType<Button>().Select(AutomationProperties.GetName).ToArray();

    private static void ClickSegment(AdminActivityPage page, string name) =>
        Invoke(Visuals((FrameworkElement)Field(page, "_filterHost")!).OfType<Button>().First(button => AutomationProperties.GetName(button) == name));

    private static FrameworkElement WidgetFrame(DependencyObject page, string id) => Visuals(page).OfType<FrameworkElement>().First(element => element.GetType().Name == "DashboardWidgetFrame"
        && (string)element.GetType().GetProperty("Id")!.GetValue(element)! == id);

    private static string Tile(DependencyObject page, string id) => AllText(WidgetFrame(page, id));

    /// <summary>The card a text of a library session stands in.</summary>
    private static FrameworkElement Ancestor(DependencyObject element)
    {
        var current = VisualTreeHelper.GetParent(element);
        while (current is not Border { Padding.Left: 14 }) current = VisualTreeHelper.GetParent(current!);
        return (FrameworkElement)current;
    }

    private static bool Has(string text, params string[] parts) => parts.All(part => text.Contains(part, StringComparison.Ordinal));

    private static Rect Bounds(FrameworkElement element, UIElement root) => element.TransformToVisual(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static bool Same(Rect a, Rect b) => Math.Abs(a.X - b.X) < 1.5 && Math.Abs(a.Y - b.Y) < 1.5 && Math.Abs(a.Width - b.Width) < 1.5 && Math.Abs(a.Height - b.Height) < 1.5;

    private static async Task ResizeAsync(Window window, Grid host, int width)
    {
        var scale = host.XamlRoot?.RasterizationScale ?? 1;
        window.AppWindow.ResizeClient(new((int)Math.Round(width * scale), (int)Math.Round(900 * scale)));
        await Task.Delay(350);
        host.UpdateLayout();
    }

    private static bool Visible(DependencyObject element)
    {
        for (DependencyObject? current = element; current != null; current = VisualTreeHelper.GetParent(current))
            if (current is UIElement { Visibility: Visibility.Collapsed } or UIElement { Opacity: 0 }) return false;
        return true;
    }

    private static string AllText(DependencyObject root) => string.Join("\n", Visuals(root).OfType<TextBlock>().Where(Visible)
        .Select(text => text.Inlines.Count == 0 ? text.Text : string.Concat(text.Inlines.Select(inline => inline is Run run ? run.Text : " "))));

    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private static T? Find<T>(DependencyObject root, string id) where T : FrameworkElement =>
        Visuals(root).OfType<T>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id);

    private static IEnumerable<DependencyObject> Visuals(DependencyObject? root)
    {
        if (root == null) yield break;
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Visuals(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static async Task Until(Func<bool> ready, string description)
    {
        for (var elapsed = 0; elapsed < 8000 && !ready(); elapsed += 20) await Task.Delay(20);
        if (!ready()) throw new InvalidOperationException("Live monitoring fixture timed out waiting for " + description);
    }

    private static async Task CaptureAsync(FrameworkElement root, string name)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(root);
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, name + " rendered");
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight,
            96, 96, (await bitmap.GetPixelsAsync()).ToArray());
        await encoder.FlushAsync();
    }

    private static void Check(bool condition, string label)
    {
        Program.Log((condition ? "PASS: " : "FAIL: ") + label);
        if (!condition) Failures.Add(label);
    }
}
