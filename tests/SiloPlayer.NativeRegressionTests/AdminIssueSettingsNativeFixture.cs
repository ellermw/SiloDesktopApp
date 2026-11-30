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

/// <summary>Production Issues settings registration and views with a synthetic HTTP server.</summary>
internal static partial class AdminIssueSettingsNativeFixture
{
    private const string Settings = "/api/v2/admin/issue-settings";
    private const string Trackers = "/api/v2/admin/issue-trackers";
    private const string Counts = "/api/v2/admin/issues/counts";
    private const string ViewerStatus = "/api/v2/issues/status";
    private static readonly int[] Widths = [1440, 800, 560];
    private static readonly List<string> Failures = [];

    private sealed partial class Server : HttpMessageHandler
    {
        public TaskCompletionSource? LoadGate;
        public TaskCompletionSource? KindsGate;
        public TaskCompletionSource? SaveGate;
        public TaskCompletionSource? TestGate;
        public int SettingsReadStatus = 200, TrackersReadStatus = 200, KindsReadStatus = 200, SaveStatus = 200, TestMode;
        public bool Enabled = true, HasRows = true, HasPlugin = true, HasPrimary = true, HasSecondary = true, Tested;
        public string Destination = "primary", PrimaryTag = "\"primary-listed\"";
        private const string SecondaryTag = "\"secondary-listed\"";
        public int Revision = 1;
        public string? SaveTag, DeleteTag, SaveBody;
        public readonly ConcurrentQueue<string> Requests = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue($"{request.Method} {path}");
            if (await TrackerEditorResponseAsync(request, path, ct) is { } editorResponse) return editorResponse;
            if (request.Method == HttpMethod.Get && (path == Settings || path == Trackers || path == Trackers + "/available") && LoadGate is { } gate)
                await gate.Task.WaitAsync(ct);

            if (path == Settings)
            {
                if (request.Method == HttpMethod.Get)
                    return SettingsReadStatus == 200 ? SettingsAnswer() : Problem(SettingsReadStatus, "Settings read refused");
                SaveTag = request.Headers.IfMatch.Single().ToString();
                SaveBody = await request.Content!.ReadAsStringAsync(ct);
                if (SaveGate is { } save) await save.Task.WaitAsync(ct);
                if (SaveStatus != 200) return Problem(SaveStatus, "Settings change refused");
                using var body = JsonDocument.Parse(SaveBody);
                Enabled = body.RootElement.GetProperty("enabled").GetBoolean();
                Destination = body.RootElement.GetProperty("active_tracker_connection_id").GetString()!;
                Revision++;
                return SettingsAnswer();
            }
            if (path == Trackers + "/available")
            {
                if (KindsGate is { } kinds) await kinds.Task.WaitAsync(ct);
                return KindsReadStatus != 200 ? Problem(KindsReadStatus, "Tracker kinds read refused")
                    : Json(HasPlugin ? TrackerKinds : """{"items":[]}""");
            }
            if (path == Trackers)
            {
                if (TrackersReadStatus != 200) return Problem(TrackersReadStatus, "Tracker read refused");
                var rows = new List<object>();
                if (HasRows && HasPrimary) rows.Add(Connection("primary", "Home Tracker", "tracker-plugin", true, !Tested || TestMode == 0, PrimaryTag, PrimaryOptionalSecret));
                if (HasRows && HasSecondary) rows.Add(Connection("secondary", "Backup Tracker", "removed-plugin", false, false, SecondaryTag));
                if (Created) rows.Add(Connection("created", "New Tracker", "tracker-plugin", true, true));
                return Json(JsonSerializer.Serialize(new { items = rows }));
            }
            if (path == Trackers + "/primary/test")
            {
                Tested = true;
                if (TestGate is { } test) await test.Task.WaitAsync(ct);
                return TestMode switch
                {
                    0 => Json("""{"ok":true}"""),
                    1 => Json("""{"ok":false,"message":"Tracker is offline."}"""),
                    2 => Json("""{"ok":false}"""),
                    _ => Problem(503, "Tracker test refused."),
                };
            }
            if (request.Method == HttpMethod.Delete && (path == Trackers + "/primary" || path == Trackers + "/secondary"))
            {
                var primary = path == Trackers + "/primary";
                DeleteTag = request.Headers.IfMatch.Single().ToString();
                if (!HasRows || !(primary ? HasPrimary : HasSecondary)) return Problem(404, "Tracker not found.");
                if (DeleteTag != (primary ? PrimaryTag : SecondaryTag)) return Problem(412, "Tracker changed.");
                if (primary) HasPrimary = false;
                else HasSecondary = false;
                if (Destination == (primary ? "primary" : "secondary")) { Destination = ""; Revision++; }
                return new(HttpStatusCode.NoContent);
            }
            if (path == Counts) return Json("""{"open":3,"resolved":1,"dismissed":0,"enabled":true}""");
            if (path == ViewerStatus) return Enabled ? Json("""{"state":"available","allowed":true}""") : Json("""{"state":"disabled","allowed":false}""");
            return Json("{}");
        }

        private HttpResponseMessage SettingsAnswer() => Json(JsonSerializer.Serialize(new
        {
            enabled = Enabled, active_tracker_connection_id = Destination, etag = $"\"settings-{Revision}\"",
        }));

        private static object Connection(string id, string name, string plugin, bool enabled, bool ok, string etag = "\"created-listed\"", bool optionalSecret = true) => new
        {
            id, name, plugin_id = plugin, capability_id = "issue-tracker", enabled,
            base_url = $"https://{id}.fixture.invalid", match_by_email = false, api_key_set = id == "primary",
            secret_config_set = id == "primary" ? optionalSecret ? new[] { "required_secret", "optional_secret" } : new[] { "required_secret" } : Array.Empty<string>(),
            config = id == "primary" ? new Dictionary<string, string> { ["project"] = "Current" } : new Dictionary<string, string>(),
            @namespace = "synthetic",
            last_check_at = DateTimeOffset.UtcNow.AddMinutes(-4), last_check_ok = ok,
            last_check_message = ok ? "" : "Tracker is offline.", created_at = DateTimeOffset.UtcNow.AddDays(-1),
            etag,
        };

        private static HttpResponseMessage Problem(int code, string detail)
        {
            var response = Json(JsonSerializer.Serialize(new { type = code == 412 ? "precondition_failed" : "conflict", detail }), (HttpStatusCode)code);
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/problem+json");
            return response;
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    internal static async Task RunAsync(Window window)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var kindsGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new Server { LoadGate = gate, KindsGate = kindsGate, KindsReadStatus = 503 };
        using var http = new HttpClient(server);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth);
        var navigation = new NavigationService();
        var toast = new ToastService();
        var settings = new SettingsService(Program.ResultDirectory);
        var theme = new ThemeService(settings, new SettingsApi(client));
        var accessibility = new AccessibilityService(settings, theme);
        var collection = new ServiceCollection().AddSingleton(client).AddSingleton(authority).AddSingleton(new AdminMonitorApi(client))
            .AddSingleton(_ => new IssueStatusStore(new IssuesApi(client), client, auth))
            .AddSingleton(navigation).AddSingleton(toast).AddSingleton(settings).AddSingleton(accessibility).AddAdminIssues().AddAdminPlugins();
        await using var services = collection.BuildServiceProvider();
        var servicesField = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = servicesField.GetValue(null);
        var previousContent = window.Content;
        var previousName = DocumentTitle.AppName;
        theme.ApplyTheme("midnight-cinema");
        var outer = new Frame();
        var toasts = new ToastContainer();
        var host = new Grid { Children = { outer, toasts } };
        var request = new AdminRouteRequest(AdminRoute.IssueSettings);
        try
        {
            servicesField.SetValue(null, services);
            window.AppWindow.ResizeClient(new(1440, 900));
            window.Content = host;
            navigation.Frame = outer;
            toast.Register(toasts, host.DispatcherQueue);
            Program.Log("TRACE: opening /admin/settings/issues through the production shell.");
            Check(AdminShellPage.TryOpenHref("/admin/settings?tab=issues")?.Kind == AdminRouteResolutionKind.Route,
                "Issues opens through the Settings redirect and production registration");
            await Until(() => outer.Content is AdminShellPage, "Admin shell");
            var shell = (AdminShellPage)outer.Content;
            var inner = (Frame)typeof(AdminShellPage).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell)!;
            AdminIssueSettingsPage Page() => (AdminIssueSettingsPage)inner.Content;
            await Until(() => inner.Content is AdminIssueSettingsPage && Shown(Page(), "IssuesSettingsLoading") && Shown(Page(), "IssuesTrackersLoading"),
                "both loading placeholders");
            Check(!AdminShellPage.CreateRegistry().IsVisible(request.Route), "unchecked support is absent from navigation");
            await CaptureWidthsAsync(window, host, Page(), "loading");
            server.LoadGate = null;
            gate.SetResult();
            await Until(() => Shown(Page(), "IssuesEnabled") && Find<Button>(Page(), "IssuesTest_primary")?.IsEnabled == true,
                "settings and tracker rows while kinds load");
            Check(Find<Button>(Page(), "IssuesEdit_primary") is { IsEnabled: false }, "Edit waits for the tracker kinds");
            server.KindsGate = null;
            kindsGate.SetResult();
            await Until(() => Shown(Page(), "IssuesRetryTrackerKinds"), "tracker kinds read error with a retry");
            Check(Find<Button>(Page(), "IssuesEdit_primary") is { IsEnabled: false } &&
                !HasText(Page(), "Tracker plugin unavailable", startsWith: true), "a failed kinds read blocks editing without implying a missing plugin");
            server.KindsReadStatus = 200;
            Click(Page(), "IssuesRetryTrackerKinds");
            await Until(() => !Shown(Page(), "IssuesRetryTrackerKinds") && Find<Button>(Page(), "IssuesEdit_primary")?.IsEnabled == true,
                "kinds retry restores editing without reopening the page");

            await ResizeAsync(window, host, 1440);
            await Until(() => SidebarHasIssues(shell), "visible Issues sidebar topic");
            Check(AdminShellPage.CreateRegistry().IsVisible(request.Route), "the supported Issues Settings leaf is visible");
            var matches = AdminNavigation.SearchGroups("send issues to", AdminShellPage.CreateRegistry().IsVisible);
            Check(matches.SelectMany(group => group.Pages).Any(hit => hit.Route == request.Route), "Issues settings is searchable by the destination label");
            Check(Find<Button>(Page(), "IssuesOpenQueue")?.IsEnabled == true, "Open queue is enabled with the queue page registration");
            Check(Find<Button>(Page(), "IssuesAddTracker")?.IsEnabled == true && Find<Button>(Page(), "IssuesEdit_primary")?.IsEnabled == true,
                "tracker add and edit actions are available with a kind installed");
            Check(HasText(Find<FrameworkElement>(Page(), "IssuesTracker_primary")!, "Active") &&
                HasText(Page(), "Ticket Server · https://primary.fixture.invalid") &&
                HasText(Page(), "Connected ", startsWith: true), "the saved destination, kind, URL, and passing test render");
            Check(HasText(Find<FrameworkElement>(Page(), "IssuesTracker_secondary")!, "Disabled") &&
                HasText(Page(), "Tracker plugin unavailable · https://secondary.fixture.invalid") &&
                HasText(Page(), "Connection failed ", startsWith: true), "disabled tracker, unavailable plugin and failed test render");
            var picker = Find<ComboBox>(Page(), "IssuesDestination")!;
            Check(picker.Items.Cast<ComboBoxItem>().Select(item => item.Content?.ToString()).SequenceEqual(["Silo only", "Home Tracker", "Backup Tracker (disabled)"]),
                "destination choices include Silo only and disabled trackers by name");
            await CaptureWidthsAsync(window, host, Page(), "populated");
            await RunTrackerEditorAsync(window, host, Page(), toasts, server, accessibility);

            var viewerStatus = services.GetRequiredService<IssueStatusStore>();
            Check((await viewerStatus.GetAsync()).CanReport, "viewer reporting is allowed before the settings save");
            Find<ToggleSwitch>(Page(), "IssuesEnabled")!.IsOn = false;
            picker.SelectedIndex = 0;
            await Until(() => Shown(Page(), "IssuesSave") && Page().Controller?.State.Changes == 2, "two staged changes");
            Check(HasText(Page(), "2 unsaved changes"), "the save bar counts both staged edits");
            server.SaveStatus = 412;
            Click(Page(), "IssuesSave");
            await Until(() => Shown(Page(), "IssuesConflict") && Find<Button>(Page(), "IssuesSave") is { IsEnabled: false }, "conflict panel");
            Check(Page().Controller!.State.Changes == 2 && HasText(Page(), "Reload latest version"), "conflict keeps both edits and offers Reload");
            await CaptureWidthsAsync(window, host, Page(), "conflict");
            server.Revision++;
            Click(Page(), "IssuesReload");
            await Until(() => Page().Controller?.State is { SettingsLoading: false, Conflict: false, Changes: 0, Settings.ETag: "\"settings-2\"" },
                "controller adopted the reloaded revision");
            await Until(() => !Shown(Page(), "IssuesSave") && !Shown(Page(), "IssuesConflict") && Find<ToggleSwitch>(Page(), "IssuesEnabled")?.IsOn == true,
                "the reloaded draft renders and the conflict and save bar close");
            Check(true, "Reload reads the latest settings and renders the reloaded draft");

            Find<ToggleSwitch>(Page(), "IssuesEnabled")!.IsOn = false;
            picker.SelectedIndex = 0;
            server.SaveStatus = 422;
            await Until(() => Page().Controller?.State.Changes == 2 && Shown(Page(), "IssuesSave"), "staged retry");
            Click(Page(), "IssuesSave");
            await Until(() => HasText(toasts, "Settings change refused"), "server refusal toast");
            Check(Page().Controller!.State.Changes == 2, "a save refusal preserves the draft");
            Check(viewerStatus.CanReport, "a refused save leaves the viewer status cached");
            server.SaveStatus = 200;
            await Until(() => Find<Button>(Page(), "IssuesSave")?.IsEnabled == true, "retry available");
            var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.SaveGate = saving;
            Click(Page(), "IssuesSave");
            await Until(() => Page().Controller?.State.Saving == true && Find<ToggleSwitch>(Page(), "IssuesEnabled")?.IsEnabled == false
                && Find<ComboBox>(Page(), "IssuesDestination")?.IsEnabled == false, "General fields disabled while saving");
            Check(Find<Button>(Page(), "IssuesSave")?.IsEnabled == false, "the pending save cannot be submitted again");
            server.SaveGate = null;
            saving.SetResult();
            await Until(() => HasText(toasts, "Settings saved") && server.Requests.Contains("GET " + Counts), "success toast and refreshed counts");
            Check(server.SaveTag == "\"settings-2\"" && server.SaveBody == """{"enabled":false,"active_tracker_connection_id":""}""",
                "saving uses the reloaded validator and both settings fields");
            Check(viewerStatus.Current == null, "the accepted save invalidates the cached viewer status");
            Check(!(await viewerStatus.GetAsync()).CanReport && server.Requests.Count(line => line == "GET " + ViewerStatus) == 2,
                "the next viewer status read sees that reporting is off");
            Check(!HasText(Find<FrameworkElement>(Page(), "IssuesTracker_primary")!, "Active"), "Silo only clears the former destination badge");
            await CaptureWidthsAsync(window, host, Page(), "saved");

            Find<ToggleSwitch>(Page(), "IssuesEnabled")!.IsOn = true;
            await Until(() => Shown(Page(), "IssuesDiscard"), "discard button");
            Click(Page(), "IssuesDiscard");
            await Until(() => !Shown(Page(), "IssuesSave") && Find<ToggleSwitch>(Page(), "IssuesEnabled")?.IsOn == false, "discard restores saved switch value");

            foreach (var (mode, message) in new[] { (0, "Connected"), (1, "Connection failed: Tracker is offline."), (2, "Connection failed"), (3, "Tracker test refused.") })
            {
                server.TestMode = mode;
                var before = server.Requests.Count(line => line == "GET " + Trackers);
                var testing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (mode == 0) server.TestGate = testing;
                Click(Page(), "IssuesTest_primary");
                if (mode == 0)
                {
                    await Until(() => Page().Controller?.State.Testing == true && Find<Button>(Page(), "IssuesTest_primary")?.IsEnabled == false
                        && Find<Button>(Page(), "IssuesTest_secondary")?.IsEnabled == false, "Test buttons disabled during a check");
                    Check(true, "a pending connection test disables the Test buttons");
                    server.TestGate = null;
                    testing.SetResult();
                }
                await Until(() => HasText(toasts, message) && server.Requests.Count(line => line == "GET " + Trackers) > before &&
                    Find<Button>(Page(), "IssuesTest_primary")?.IsEnabled == true, "tracker test result " + mode);
                Check(true, "tracker test displayed " + message + " and refreshed the last check");
                if (mode is 0 or 1) await CaptureWidthsAsync(window, host, Page(), mode == 0 ? "test-passed" : "test-failed");
            }

            Click(Page(), "IssuesDelete_primary");
            await Until(() => Dialog(host) is { IsLoaded: true }, "delete confirmation");
            var dialog = Dialog(host)!;
            Check(dialog.Title?.ToString() == "Delete this tracker?" && HasText(dialog, "Issues sent to Home Tracker will stop syncing with it. Existing issues stay in Silo and in the tracker."),
                "delete confirmation names the tracker and explains what stays");
            foreach (var width in Widths)
            {
                await ResizeAsync(window, host, width);
                await CaptureAsync(dialog, $"issues-delete-{width}.png");
            }
            Invoke(DialogButton(dialog, "Cancel"));
            await Until(() => Dialog(host) == null && !Page().RequiresLeaveConfirmation,
                "delete cancelled and dialog ownership released");
            Check(!server.Requests.Contains("DELETE " + Trackers + "/primary"), "Cancel sends no delete");

            Click(Page(), "IssuesDelete_primary");
            await Until(() => Dialog(host) is { IsLoaded: true }, "reopened delete confirmation");
            server.PrimaryTag = "\"primary-updated\"";
            Invoke(DialogButton(Dialog(host)!, "Delete"));
            await Until(() => HasText(toasts, "Tracker changed.") && Dialog(host) == null && !Page().RequiresLeaveConfirmation &&
                Find<Button>(Page(), "IssuesDelete_primary") is { IsEnabled: true }, "stale validator closes confirmation and refreshes the tracker");
            Check(server.DeleteTag == "\"primary-listed\"" && Shown(Page(), "IssuesTracker_primary"), "a refused delete sends the reviewed ETag and keeps the connection listed");

            picker.SelectedIndex = 1;
            await Until(() => Page().Controller?.State.Draft?.Destination == "primary", "tracker staged as destination");
            Click(Page(), "IssuesDelete_primary");
            await Until(() => Dialog(host) is { IsLoaded: true }, "confirmation for the refreshed tracker");
            Invoke(DialogButton(Dialog(host)!, "Delete"));
            await Until(() => Dialog(host) == null && !Page().RequiresLeaveConfirmation &&
                !Shown(Page(), "IssuesTracker_primary") && HasText(toasts, "Tracker deleted") && picker.SelectedIndex == 0,
                "confirmed delete refreshes the list and resets the removed draft destination to Silo only");
            Check(server.DeleteTag == server.PrimaryTag, "the new confirmation uses the refreshed row ETag");

            Click(Page(), "IssuesDelete_secondary");
            await Until(() => Dialog(host) is { IsLoaded: true }, "confirmation for the second tracker");
            server.HasSecondary = false;
            Invoke(DialogButton(Dialog(host)!, "Delete"));
            await Until(() => HasText(toasts, "Tracker not found.") && Dialog(host) == null && !Page().RequiresLeaveConfirmation &&
                !Shown(Page(), "IssuesTracker_secondary"), "missing tracker closes confirmation and disappears from the list");
            Check(server.Requests.Count(line => line == "DELETE " + Trackers + "/secondary") == 1, "a missing tracker is not retried");

            async Task<AdminIssueSettingsPage> ReopenAsync()
            {
                Check(AdminShellPage.Open(new(AdminRoute.Dashboard)), "Dashboard opens before re-reading Issues");
                await Until(() => inner.Content is AdminDashboardPage, "Dashboard active");
                Check(AdminShellPage.Open(request), "Issues reopens via route");
                await Until(() => inner.Content is AdminIssueSettingsPage current && current.Controller?.State is { SettingsLoading: false, TrackersLoading: false, KindsLoading: false },
                    "fresh Issues reads");
                await Task.Delay(75);
                return Page();
            }

            server.HasRows = false;
            var empty = await ReopenAsync();
            Check(Shown(empty, "IssuesTrackersEmpty") && HasText(empty, "No trackers yet. Issues stay in Silo."), "installed plugin with no connections shows the empty state");
            await CaptureWidthsAsync(window, host, empty, "empty");

            server.HasPlugin = false;
            var noPlugin = await ReopenAsync();
            var hint = Find<TextBlock>(noPlugin, "IssuesNoPlugin");
            Check(hint?.Inlines.OfType<Hyperlink>().SingleOrDefault() is { } link && link.Inlines.OfType<Run>().Single().Text == "Plugins",
                "missing tracker plugins show a link to Plugins");
            await CaptureWidthsAsync(window, host, noPlugin, "no-plugin");

            server.SettingsReadStatus = server.TrackersReadStatus = 503;
            var failed = await ReopenAsync();
            Check(Shown(failed, "IssuesSettingsError") && Shown(failed, "IssuesTrackersError"), "settings and tracker read errors have separate messages");
            await CaptureWidthsAsync(window, host, failed, "error");
            Check(Shown(failed, "IssuesRetrySettings") && Shown(failed, "IssuesRetryTrackers"), "both errors offer Try again");
            server.SettingsReadStatus = server.TrackersReadStatus = 200;
            Click(failed, "IssuesRetrySettings");
            await Until(() => Shown(failed, "IssuesEnabled") && Shown(failed, "IssuesRetryTrackers"), "General retry settled");
            Click(failed, "IssuesRetryTrackers");
            await Until(() => Shown(failed, "IssuesEnabled") && Shown(failed, "IssuesNoPlugin"), "successful retry renders settings and trackers");
            Check(true, "Try again recovers both reads without leaving Issues");

            server.SettingsReadStatus = 404;
            AdminShellPage.Open(new(AdminRoute.Dashboard));
            await Until(() => inner.Content is AdminDashboardPage, "dashboard before unavailable read");
            Check(AdminShellPage.Open(request), "an advertised route can recheck the endpoint");
            await Until(() => inner.Content is AdminDashboardPage && !AdminShellPage.CanOpen(request), "missing endpoint removes the page and deep link");
            var registry = AdminShellPage.CreateRegistry();
            Check(!registry.IsVisible(request.Route) && !AdminNavigation.SearchGroups("send issues to", registry.IsVisible).SelectMany(group => group.Pages).Any(),
                "missing endpoint removes navigation and search");
            foreach (var width in Widths)
            {
                await ResizeAsync(window, host, width);
                if (width < 1024)
                {
                    var label = AdminText.T("web.admin.shell.mobileHeader.openNavigation");
                    Invoke(Visuals(shell).OfType<Button>().Single(button => AutomationProperties.GetName(button) == label));
                    await Task.Delay(80);
                }
                Check(SidebarHasIssues(shell) && !Visuals(shell).OfType<Button>().Any(button => button.IsLoaded &&
                    AutomationProperties.GetName(button) == AdminNavigation.SidebarLabel(AdminRoute.IssueSettings)),
                    $"the unsupported Settings leaf is absent while Issues Queue remains at {width}");
                await CaptureAsync(host, $"issues-unavailable-{width}.png");
                if (width < 1024) shell.TryGoBack();
            }
        }
        finally
        {
            gate.TrySetResult();
            kindsGate.TrySetResult();
            toast.Unregister();
            outer.Content = null;
            window.Content = previousContent;
            servicesField.SetValue(null, previous);
            DocumentTitle.SetServerName(previousName);
        }
        if (Failures.Count > 0) throw new InvalidOperationException("Issues settings fixture failures: " + string.Join("; ", Failures));
    }

    private static async Task CaptureWidthsAsync(Window window, Grid host, AdminIssueSettingsPage page, string state)
    {
        foreach (var width in Widths)
        {
            await ResizeAsync(window, host, width);
            var body = Find<StackPanel>(page, "IssuesBody")!;
            var scrollContent = page.ScrollContent;
            var scroll = Find<ScrollViewer>(page, "IssuesScroll")!;
            var available = scroll.ActualWidth - scrollContent.Margin.Left - scrollContent.Margin.Right;
            Check(Math.Abs(body.ActualWidth - Math.Min(1120, available)) < 2,
                $"{state} at {width} uses the full gutter content width up to 1120");
            await CaptureAsync(host, $"issues-{state}-{width}.png");
        }
    }

    private static async Task ResizeAsync(Window window, Grid host, int width)
    {
        window.AppWindow.ResizeClient(new(width, 900));
        await Task.Delay(150);
        host.UpdateLayout();
    }

    private static ContentDialog? Dialog(FrameworkElement host, string id = "IssuesDeleteDialog") => host.XamlRoot == null ? null
        : VisualTreeHelper.GetOpenPopupsForXamlRoot(host.XamlRoot).SelectMany(popup => Visuals(popup.Child)).OfType<ContentDialog>()
            .FirstOrDefault(dialog => AutomationProperties.GetAutomationId(dialog) == id);

    private static Button DialogButton(ContentDialog dialog, string text) =>
        Visuals(dialog).OfType<Button>().First(button => button.Content?.ToString() == text);

    private static bool HasText(DependencyObject root, string label, bool startsWith = false) =>
        Visuals(root).OfType<TextBlock>().Any(text => text.Visibility == Visibility.Visible &&
            (startsWith ? text.Text.StartsWith(label, StringComparison.Ordinal) : text.Text == label));

    private static bool SidebarHasIssues(AdminShellPage shell) =>
        Visuals(shell).OfType<Button>().Any(button => button.IsLoaded && AutomationProperties.GetName(button) == "Issues");

    private static void Click(DependencyObject root, string id) => Invoke(Find<Button>(root, id) ?? throw new InvalidOperationException(id + " missing"));
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static bool Shown(DependencyObject root, string id)
    {
        var element = Find<FrameworkElement>(root, id);
        if (element is not { IsLoaded: true, ActualHeight: > 0 }) return false;
        for (DependencyObject? current = element; current != null; current = VisualTreeHelper.GetParent(current))
            if (current is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }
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
        for (var elapsed = 0; elapsed < 5000 && !ready(); elapsed += 25) await Task.Delay(25);
        if (!ready()) throw new InvalidOperationException("Issues fixture timed out waiting for " + description);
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
