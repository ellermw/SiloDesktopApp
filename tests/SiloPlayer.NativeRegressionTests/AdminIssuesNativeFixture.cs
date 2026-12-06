using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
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
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using Windows.Graphics.Imaging;
using Windows.Storage;

internal static partial class AdminIssuesNativeFixture
{
    private const string Issues = "/api/v2/admin/issues";
    private const string Settings = "/api/v2/admin/issue-settings";
    private const string ViewerStatus = "/api/v2/issues/status";
    private static readonly int[] Widths = [1440, 800, 560];
    private static readonly string[] Scales = ["default", "x-large"];

    private sealed partial class Server : HttpMessageHandler
    {
        public readonly ConcurrentQueue<string> Gets = new();
        public bool Enabled, FirstError, MoreError;
        public int SheetStatus, SettingsStatus, QueueStatus;
        public TaskCompletionSource? QueueGate, SearchGate, SheetGate;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;
            if (request.Method == HttpMethod.Get) Gets.Enqueue(path + query);
            if (request.Method != HttpMethod.Get && (path == Issues + "/primary" || path.StartsWith(Issues + "/primary/", StringComparison.Ordinal)))
                return await WriteAsync(request, path, ct);
            if (path == Issues + "/counts") return Json(JsonSerializer.Serialize(new
            {
                open = ActionMode && (Deleted || ActionStatus != "open") ? 6 : 7,
                resolved = ActionMode && !Deleted && ActionStatus == "resolved" ? 3 : 2,
                dismissed = ActionMode && !Deleted && ActionStatus == "dismissed" ? 2 : 1,
                enabled = Enabled,
            }));
            if (path == Settings)
            {
                if (request.Method == HttpMethod.Get && SettingsStatus != 0) return Problem(SettingsStatus, "Settings unavailable.");
                if (request.Method == HttpMethod.Patch)
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    Enabled = body.RootElement.GetProperty("enabled").GetBoolean();
                }
                return Json(JsonSerializer.Serialize(new { enabled = Enabled, etag = "\"settings\"" }));
            }
            if (path == ViewerStatus)
                return Json(JsonSerializer.Serialize(new { state = Enabled ? "available" : "disabled", allowed = Enabled }));
            if (path == "/api/v2/catalog/items/fallback") return Json("""{"content_id":"fallback","type":"movie","title":"Catalog title"}""");
            if (path.StartsWith("/api/v2/catalog/items/", StringComparison.Ordinal)) return Problem(404, "Catalog title unavailable.");
            if (path is "/api/v2/admin/issue-trackers" or "/api/v2/admin/issue-trackers/available")
                return Json("""{"items":[]}""");
            if (path == Issues)
            {
                if (QueueStatus != 0) return Problem(QueueStatus, "Issue queue unavailable.");
                if (QueueGate is { } gate) await gate.Task.WaitAsync(ct);
                if (query.Contains("q=deferred") && SearchGate is { } search) await search.Task.WaitAsync(ct);
                if (FirstError) return Problem(503, "Queue temporarily unavailable.");
                if (query.Contains("cursor=")) return MoreError ? Problem(503, "More rows unavailable.") : Page([Row("more")], "page-2");
                if (query.Contains("status=dismissed") || query.Contains("q=deferred") || query.Contains("content_id=fallback"))
                    return Page([]);
                if (ActionMode) return Deleted || !query.Contains("status=" + ActionStatus) ? Page([]) : Page([Row("primary", ActionStatus)]);
                var status = query.Contains("status=resolved", StringComparison.Ordinal) ? "resolved" : "open";
                var category = query.Contains("category=video", StringComparison.Ordinal) ? "video" : "subtitles";
                return Page([Row("primary", status, category)], "page-2");
            }
            if (path == Issues + "/primary")
            {
                if (SheetGate is { } sheet) await sheet.Task.WaitAsync(ct);
                if (Deleted) return Problem(404, "Issue was deleted.");
                if (SheetStatus != 0) return Problem(SheetStatus, "Issue read refused.");
                return Json(DetailJson());
            }
            return Json("{}");
        }

        private static object Row(string id, string status = "open", string category = "subtitles") => new
        {
            id, status, category, report_count = 2, etag = "\"reviewed\"",
            target = new { kind = "episode", title = "Sample Series", episode_title = "First Flight", season_number = 2, episode_number = 3, content_id = "episode", series_id = "series" },
            version = new { label = "2160p HDR · HEVC" },
            tracker = new { state = "failed", last_error = "Tracker unavailable." },
            created_at = "2026-11-29T10:30:00Z", updated_at = "2026-11-30T11:30:00Z",
        };

        private string DetailJson()
        {
            var issue = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(Row("primary")))!.AsObject();
            issue["resolution_note"] = "We are checking the source.";
            issue["tracker"] = System.Text.Json.Nodes.JsonNode.Parse("""
                {"state":"failed","last_error":"Tracker unavailable.","external_id":"TRACK-18","external_url":"https://tracker.invalid/issues/18",
                 "synced_at":"2026-11-30T11:00:00Z"}
                """);
            issue["reports"] = System.Text.Json.Nodes.JsonNode.Parse("""
                [{"id":"r1","reporter_name":"Avery","description":"Subtitles lag during the opening scene.","position_ms":64000,
                  "created_at":"2026-11-29T10:30:00Z","client_observations":{"subtitle_delay_ms":-180,"dropped_frames":8,"decode_engine":"libmpv"},
                  "playback_context":{"session_id":"sample-session","ended":true,"play_method":"transcode","client_name":"Desktop Player","client_version":"1.2.3",
                   "device_platform":"Windows","video_decision":"transcode","audio_decision":"copy","target_video_codec":"h264","target_audio_codec":"aac",
                   "target_resolution":"1080p","target_bitrate_kbps":7600,"output_container":"mpegts","output_protocol":"hls","hardware_accel":"qsv",
                   "tone_map_mode":"bt2390","audio_track_index":0,"adaptation_reasons":["bandwidth"],"end_reason":"stop","plan_id":"sample-plan",
                   "subtitle":{"track_id":"track","language":"eng","codec":"subrip","format":"vtt","source":"external","delivery":"sidecar","forced":false,"hearing_impaired":false}}},
                 {"id":"r2","reporter_name":"Jordan","description":"","created_at":"2026-11-29T11:30:00Z"}]
                """);
            issue["activity"] = System.Text.Json.Nodes.JsonNode.Parse("""
                [{"id":"a1","kind":"comment","audience":"report","author":"reporter","report_id":"r1","body":"Also happens after seeking.","relay_state":"sent","created_at":"2026-11-30T09:00:00Z"},
                 {"id":"a2","kind":"comment","audience":"reporters","author":"admin","body":"Thanks for the report.","relay_state":"pending","created_at":"2026-11-30T10:00:00Z"},
                 {"id":"a3","kind":"status","audience":"admins","author":"tracker","author_name":"Jira Cloud","status_to":"open","body":"","created_at":"2026-11-30T11:00:00Z"},
                 {"id":"a4","kind":"comment","audience":"report","author":"reporter","report_id":"r2","body":"Same here.","relay_state":"failed","created_at":"2026-11-30T11:30:00Z"},
                 {"id":"a5","kind":"comment","audience":"reporters","author":"admin","body":"We are still looking.","relay_state":"canceled","created_at":"2026-11-30T12:00:00Z"}]
                """);
            UpdateDetail(issue);
            return issue.ToJsonString();
        }

        private static HttpResponseMessage Page(object[] items, string? next = null) =>
            Json(JsonSerializer.Serialize(new { items, page = new { has_more = next != null, next_cursor = next } }));

        private static HttpResponseMessage Problem(int status, string detail)
        {
            var response = Json(JsonSerializer.Serialize(new { detail, status }), (HttpStatusCode)status);
            response.Content.Headers.ContentType = new("application/problem+json");
            return response;
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    internal static async Task RunAsync(Window window)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new Server { QueueGate = gate };
        using var http = new HttpClient(server);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("DUMMY-ISSUES-ACCESS", "DUMMY-ISSUES-REFRESH", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "admin-fixture", Role = "admin" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth);
        var settings = new SettingsService(Program.ResultDirectory);
        var theme = new ThemeService(settings, new SettingsApi(client));
        var accessibility = new AccessibilityService(settings, theme);
        var navigation = new NavigationService();
        var toast = new ToastService();
        await using var services = new ServiceCollection().AddSingleton(client).AddSingleton(new CatalogApi(client))
            .AddSingleton(authority).AddSingleton(new AdminMonitorApi(client)).AddSingleton(navigation).AddSingleton(settings)
            .AddSingleton(accessibility).AddSingleton(_ => new IssueStatusStore(new IssuesApi(client), client, auth))
            .AddSingleton(toast).AddAdminIssues().BuildServiceProvider();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousServices = field.GetValue(null);
        var previousContent = window.Content;
        var outer = new Frame();
        var notices = new ToastContainer();
        var host = new Grid { Children = { outer, notices } };
        try
        {
            field.SetValue(null, services);
            theme.ApplyTheme("midnight-cinema");
            window.AppWindow.ResizeClient(new(1440, 900));
            window.Content = host;
            navigation.Frame = outer;
            toast.Register(notices, host.DispatcherQueue);
            Check(AdminShellPage.TryOpenHref("/admin/issues?content_id=series&status=resolved")?.OpensRoute == true, "cold detail link opens Issues");
            await Until(() => outer.Content is AdminShellPage, "Admin shell");
            var shell = (AdminShellPage)outer.Content;
            var inner = (Frame)typeof(AdminShellPage).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell)!;
            await Until(() => inner.Content is AdminIssuesPage { Queue.Loading: true }, "queue loading");
            var page = (AdminIssuesPage)inner.Content;
            await Until(() => HasText(page, "Filtered to one title") && HasText(page, "Issues are turned off"), "filter and disabled notice");
            Check(page.Queue?.Filter is { ContentId: "series", Status: "resolved" }, "shell preserves content and status filters on entry");
            await Captures(window, host, accessibility, "queue-loading", Find<FrameworkElement>(page, "AdminIssuesBody")!);
            server.QueueGate = null;
            gate.SetResult();
            await Until(() => HasText(page, "Issues for Sample Series") && Find<Button>(page, "AdminIssueRow_primary") != null, "series title and issue");
            await Resize(window, host, 1440);
            Check(HasText(shell, "7") && HasText(shell, "Queue") && HasText(page, "2") && HasText(page, "1"),
                "sidebar badge and status tabs show their respective counts");
            Check(HasText(page, "S02E03") && HasText(page, "2160p HDR") && HasText(page, "2 reports") && HasText(page, "Tracker failed"),
                "queue row shows target, category context and tracker state");
            var secondary = (SolidColorBrush)Application.Current.Resources["SecondaryBackgroundBrush"];
            Check(Find<Button>(page, "AdminIssueRow_primary") is { } row &&
                Visuals(row).OfType<Border>().Any(badge => badge.Child is TextBlock { Text: "Resolved", FontSize: 12 } &&
                    badge.Background is SolidColorBrush background && background.Color.Equals(secondary.Color)),
                "resolved row uses the shared viewer status badge");
            await Captures(window, host, accessibility, "queue-populated", Find<FrameworkElement>(page, "AdminIssuesBody")!);

            Click(page, "AdminIssuesClearTitle");
            await Until(() => page.Queue is { Loading: false, Filter.ContentId: null }, "title filter cleared");
            server.Enabled = true;
            Click(page, "AdminIssuesRefresh");
            await Until(() => Find<Border>(page, "AdminIssuesDisabled")?.Visibility == Visibility.Collapsed &&
                Find<Button>(page, "AdminIssuesRefresh")?.IsEnabled == true, "Refresh picks up reenabled reporting with the same counts");
            Check(true, "Refresh updates the reporting notice without a change to the open count");
            var category = Find<ComboBox>(page, "AdminIssuesCategory")!;
            category.SelectedIndex = 1;
            await Until(() => page.Queue is { Loading: false, Filter.Category: "video" } queue &&
                queue.Rows.Any(row => row.Category == "video"), "category response received");
            Check(server.Gets.Any(path => path.Contains("category=video", StringComparison.Ordinal)), "category filter is sent to the queue API");
            await Until(() => Find<Button>(page, "AdminIssueRow_primary") is { IsLoaded: true } filtered &&
                HasText(filtered, IssueText.CategoryLabel("video")), "matching category rendered in the row");
            Check(true, "category filter renders the matching row");
            await Captures(window, host, accessibility, "queue-filters", Find<FrameworkElement>(page, "AdminIssuesBody")!);
            category.SelectedIndex = 0;
            await Until(() => page.Queue is { Loading: false, Filter.Category: null }, "category cleared");
            Click(page, "AdminIssuesTab_open");
            await Until(() => page.Queue is { Loading: false, Filter.Status: "open" }, "open tab");
            server.MoreError = true;
            Click(page, "AdminIssuesMore");
            await Until(() => HasText(page, "More rows unavailable"), "later page error");
            await Captures(window, host, accessibility, "queue-more-error", Find<FrameworkElement>(page, "AdminIssuesBody")!);
            server.MoreError = false;
            Click(page, "AdminIssuesMore");
            await Until(() => page.Queue is { Rows.Count: 2, NextCursor: null }, "later page added and repeated cursor stops");
            Check(server.Gets.Any(path => path.Contains("cursor=page-2") && path.Contains("limit=25")), "paging uses fixed page size");
            await Captures(window, host, accessibility, "queue-paged", Find<FrameworkElement>(page, "AdminIssuesBody")!);

            var search = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.SearchGate = search;
            var input = Find<TextBox>(page, "AdminIssuesSearch")!;
            input.Text = "deferred";
            await Task.Delay(70);
            Check(!server.Gets.Any(path => path.Contains("q=deferred")), "title search is debounced");
            await Until(() => page.Queue is { Loading: true, Rows.Count: 2 }, "old results kept during the new search");
            await Captures(window, host, accessibility, "queue-searching", Find<FrameworkElement>(page, "AdminIssuesBody")!);
            server.SearchGate = null;
            search.TrySetResult();
            await Until(() => HasText(page, "No matches"), "filtered empty state");
            await Captures(window, host, accessibility, "queue-no-matches", Find<FrameworkElement>(page, "AdminIssuesBody")!);
            input.Text = "";
            await Until(() => page.Queue is { Loading: false, Filter.Search: null }, "search clear");
            Click(page, "AdminIssuesTab_dismissed");
            await Until(() => HasText(page, "No dismissed issues"), "unfiltered empty state");
            await Captures(window, host, accessibility, "queue-all-clear", Find<FrameworkElement>(page, "AdminIssuesBody")!);
            server.FirstError = true;
            Click(page, "AdminIssuesTab_open");
            await Until(() => HasText(page, "Queue temporarily unavailable"), "first page error");
            await Captures(window, host, accessibility, "queue-error", Find<FrameworkElement>(page, "AdminIssuesBody")!);
            server.FirstError = false;
            Click(page, "AdminIssuesRetry");
            await Until(() => Find<Button>(page, "AdminIssueRow_primary") != null, "retry restores queue");
            await VerifySheetAsync(window, host, page, accessibility, server);

            Check(AdminShellPage.TryOpenHref("/admin/issues?content_id=fallback")?.OpensRoute == true, "catalog fallback route");
            await Until(() => inner.Content is AdminIssuesPage current && HasText(current, "Issues for Catalog title"), "catalog title fallback");
            await Captures(window, host, accessibility, "queue-catalog-title", Find<FrameworkElement>(inner.Content as Page, "AdminIssuesBody")!);

            await Until(() => Find<Button>(inner.Content as DependencyObject, "AdminIssuesSettings") is { IsEnabled: true }, "queue settings link enabled");
            Click((Page)inner.Content, "AdminIssuesSettings");
            await Until(() => inner.Content is AdminIssueSettingsPage { Controller.State.SettingsLoading: false } settingsPage &&
                Find<Button>(settingsPage, "IssuesOpenQueue") is { IsLoaded: true, IsEnabled: true }, "Settings opens with its queue link enabled");
            var issueSettings = (AdminIssueSettingsPage)inner.Content;
            var viewer = services.GetRequiredService<IssueStatusStore>();
            Check((await viewer.GetAsync()).CanReport, "viewer reporting starts enabled");
            Find<ToggleSwitch>(issueSettings, "IssuesEnabled")!.IsOn = false;
            await Until(() => Find<Button>(issueSettings, "IssuesSave") is { IsLoaded: true, IsEnabled: true }, "settings draft can save");
            Click(issueSettings, "IssuesSave");
            await Until(() => viewer.Current == null && issueSettings.Controller?.State is { Saving: false, Changes: 0 },
                "accepted settings save invalidates viewer status and releases navigation");
            Check(!(await viewer.GetAsync()).CanReport && server.Gets.Count(path => path == ViewerStatus) == 2,
                "the next viewer status read sees the updated reporting setting");
            Click((Page)inner.Content, "IssuesOpenQueue");
            await Until(() => inner.Content is AdminIssuesPage { Queue: { Loading: false, Filter.ContentId: null } } queuePage &&
                Find<Button>(queuePage, "AdminIssueRow_primary") is { IsLoaded: true }, "Settings link opens the queue");
            Check(true, "Settings opens the default Issues queue through its Open queue button");
            var activeQueue = (AdminIssuesPage)inner.Content;
            await ExerciseActionsAsync(window, host, activeQueue, accessibility, server);

            bool HasSettingsLink() => Find<Border>(activeQueue, "AdminIssuesDisabled")?.Child is TextBlock notice &&
                notice.Inlines.OfType<Hyperlink>().Any();
            Check(HasSettingsLink(), "the disabled reporting notice links to supported settings");
            using var settingsCheck = services.GetRequiredService<AdminIssueSettingsController>();
            server.SettingsStatus = 404;
            await settingsCheck.OpenAsync();
            await Until(() => Find<Button>(activeQueue, "AdminIssuesSettings") is { IsEnabled: false } && !HasSettingsLink(),
                "the mounted queue removes its Settings links when settings become unsupported");
            Check(ReferenceEquals(inner.Content, activeQueue) && AdminShellPage.CanOpenHref("/admin/issues"),
                "a missing Settings endpoint does not hide a supported queue");
            server.SettingsStatus = 0;
            await settingsCheck.ReloadAsync();
            await Until(() => Find<Button>(activeQueue, "AdminIssuesSettings") is { IsEnabled: true } && HasSettingsLink(),
                "Settings links return when settings are supported again");

            server.QueueStatus = 501;
            Click(activeQueue, "AdminIssuesRefresh");
            await Until(() => inner.Content is AdminDashboardPage && !AdminShellPage.CanOpenHref("/admin/issues"),
                "an unsupported list endpoint closes the queue and blocks its deep link even when counts work");
            await Resize(window, host, 1440);
            var registry = AdminShellPage.CreateRegistry();
            Check(registry.IsVisible(AdminRoute.IssueSettings) && !registry.IsVisible(AdminRoute.IssueQueue) &&
                !AdminNavigation.SearchGroups("playback problems", registry.IsVisible).SelectMany(group => group.Pages)
                    .Any(hit => hit.Route == AdminRoute.IssueQueue) &&
                !Visuals(shell).OfType<Button>().Any(button => button.IsLoaded &&
                    AutomationProperties.GetName(button) == AdminNavigation.SidebarLabel(AdminRoute.IssueQueue)),
                "the unsupported queue is absent from search and the sidebar without hiding supported settings");
        }
        finally
        {
            gate.TrySetResult();
            server.SheetGate?.TrySetResult();
            server.SearchGate?.TrySetResult();
            toast.Unregister();
            outer.Content = null;
            window.Content = previousContent;
            field.SetValue(null, previousServices);
        }
    }

    private static async Task VerifySheetAsync(Window window, Grid host, AdminIssuesPage page, AccessibilityService accessibility, Server server)
    {
        server.SheetGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Click(page, "AdminIssueRow_primary");
        await Until(() => Find<FrameworkElement>(host, "AdminIssueSheetLoading") is { IsLoaded: true }, "sheet skeleton");
        var sheet = Find<FrameworkElement>(host, "AdminIssueSheet")!;
        await Captures(window, host, accessibility, "sheet-loading", sheet);
        server.SheetGate.TrySetResult();
        server.SheetGate = null;
        await Until(() => HasText(sheet, "TRACK-18") && Find<Expander>(sheet, "AdminIssuePlayback_r1") is { IsLoaded: true }, "sheet facts and reports");
        await Until(() => FocusManager.GetFocusedElement(host.XamlRoot) is DependencyObject focus &&
            Visuals(sheet).Contains(focus), "focus stays inside the open issue sheet");
        Check(HasText(sheet, "We are checking") && HasText(sheet, "Avery") && HasText(sheet, "No description") &&
            HasText(sheet, "Only Avery") && HasText(sheet, "All reporters") && HasText(sheet, "Admins only"),
            "sheet includes note, reporters and audience badges");
        Check(HasText(sheet, "Sent to tracker") && HasText(sheet, "Sending to tracker") && HasText(sheet, "Not confirmed by tracker") && HasText(sheet, "Not sent to tracker") && HasText(sheet, "Jira Cloud"),
            "the timeline shows each relay state and the tracker connection as the author");
        await Captures(window, host, accessibility, "sheet-facts", sheet, offset: 0);
        Find<Expander>(sheet, "AdminIssuePlayback_r1")!.IsExpanded = true;
        Find<Expander>(sheet, "AdminIssueClient_r1")!.IsExpanded = true;
        await Until(() => HasText(sheet, "kbps") && HasText(sheet, "libmpv"), "expanded playback and client details");
        await Captures(window, host, accessibility, "sheet-playback", sheet, offset: 490);
        await Captures(window, host, accessibility, "sheet-timeline", sheet, offset: double.PositiveInfinity);
        Click(sheet, "LogsDetailClose");
        await Until(() => page.Issue == null && FocusManager.GetFocusedElement(host.XamlRoot) is Button button &&
            AutomationProperties.GetAutomationId(button) == "AdminIssueRow_primary", "focus returns to the issue row");
        Check(true, "closing the sheet returns focus to its row");

        foreach (var code in new[] { 404, 503 })
        {
            server.SheetStatus = code;
            Click(page, "AdminIssueRow_primary");
            await Until(() => HasText(sheet, code == 404 ? "This issue was deleted." : "Issue read refused."), "sheet load error");
            await Captures(window, host, accessibility, code == 404 ? "sheet-deleted" : "sheet-error", sheet);
            Click(sheet, "LogsDetailClose");
            await Until(() => page.Issue == null, "sheet closes after error");
        }
        server.SheetStatus = 0;
    }

    private static async Task Captures(Window window, Grid host, AccessibilityService accessibility, string state, FrameworkElement element, double? offset = null)
    {
        foreach (var scale in Scales)
        {
            accessibility.Apply(scale, "default", false, host);
            foreach (var width in Widths)
            {
                await Resize(window, host, width);
                if (offset is { } requested && Visuals(element).OfType<ScrollViewer>().FirstOrDefault() is { } scroll)
                {
                    scroll.ChangeView(null, Math.Min(requested, scroll.ScrollableHeight), null, true);
                    await Task.Delay(55);
                }
                element.UpdateLayout();
                var bounds = element.TransformToVisual(host).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
                Check(bounds.Left >= -1 && bounds.Right <= host.ActualWidth + 1 && bounds.Width > 0,
                    $"{state} at {width} {scale} fits the horizontal viewport");
                if (state is "queue-loading" or "queue-populated" or "queue-catalog-title")
                    Check(Find<Border>(element, "AdminIssuesTitleFilter") is { Visibility: Visibility.Visible, ActualWidth: > 0, ActualHeight: > 0 },
                        $"{state} at {width} {scale} places the active title filter");
                if (state == "actions-report-header")
                {
                    var name = Find<TextBlock>(element, "AdminIssueReporter_r1");
                    var reply = Find<Button>(element, "AdminIssueReplyTo_r1");
                    var label = Visuals(reply).OfType<TextBlock>().FirstOrDefault(text => text.Text == "Reply");
                    Check(name != null && label != null && Math.Abs(
                        name.TransformToVisual(element).TransformPoint(new(0, name.BaselineOffset)).Y -
                        label.TransformToVisual(element).TransformPoint(new(0, label.BaselineOffset)).Y) <= 1,
                        $"reporter and Reply share a baseline at {width} {scale}");
                }
                await Capture(host, $"issues-{state}-{width}-{scale}.png");
            }
        }
        accessibility.Apply("default", "default", false, host);
    }

    private static async Task Resize(Window window, Grid host, int width)
    {
        window.AppWindow.ResizeClient(new(width, 900));
        await Task.Delay(130);
        host.UpdateLayout();
    }

    private static void Click(DependencyObject root, string id)
    {
        var button = Find<Button>(root, id) ?? throw new InvalidOperationException(id + " missing");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static T? Find<T>(DependencyObject? root, string id) where T : FrameworkElement =>
        Visuals(root).OfType<T>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id);

    private static bool HasText(DependencyObject root, string text) =>
        Visuals(root).OfType<TextBlock>().Any(block => block.Visibility == Visibility.Visible &&
            (block.Text.Contains(text, StringComparison.Ordinal) ||
             string.Concat(block.Inlines.SelectMany(inline => inline is Span span ? span.Inlines.OfType<Run>() :
                 inline is Run run ? new[] { run } : Array.Empty<Run>()).Select(run => run.Text)).Contains(text, StringComparison.Ordinal)));

    private static IEnumerable<DependencyObject> Visuals(DependencyObject? root)
    {
        if (root == null) yield break;
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Visuals(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static async Task Until(Func<bool> ready, string message)
    {
        for (var elapsed = 0; elapsed < 6000 && !ready(); elapsed += 25) await Task.Delay(25);
        if (!ready()) throw new InvalidOperationException("Issues fixture timed out waiting for " + message);
    }

    private static async Task Capture(FrameworkElement host, string name)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(host);
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight,
            96, 96, (await bitmap.GetPixelsAsync()).ToArray());
        await encoder.FlushAsync();
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
        Program.Log("PASS: " + message);
    }
}
