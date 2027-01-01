using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views.Admin;
using Windows.Graphics.Imaging;
using Windows.Storage;

/// <summary>
/// Every admin page in the production shell, with synthetic data only: each page header ends clear of the floating
/// activity button (official <c>clear-activity-button</c>), the narrow headers keep their own sizes, and the activity
/// popover stays inside the window, also while the window is resized under it. Most reads are refused, so pages draw their headers over error states.
/// </summary>
internal static class AdminHeaderClearanceNativeFixture
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly List<string> Failures = [];
    private static readonly AdminRoute[] NoHeaderWhileRefused =
    [
        AdminRoute.Collections, AdminRoute.RequestQueue, AdminRoute.RequestDiscover, AdminRoute.RequestSettings,
        AdminRoute.Users, AdminRoute.AccessGroups, AdminRoute.Devices, AdminRoute.HistoryImport,
    ];

    // The width each page gives its header. Every route not listed uses the full 1560px column.
    private static readonly AdminRoute[] SettingsColumn =
    [
        AdminRoute.LoggingSettings, AdminRoute.LibrarySettings, AdminRoute.AutoscanSettings, AdminRoute.DownloadSettings, AdminRoute.GeneralSettings,
        AdminRoute.AppearanceSettings, AdminRoute.StorageSettings, AdminRoute.SearchSettings, AdminRoute.NetworkAccessSettings, AdminRoute.Backups,
        AdminRoute.SignInSettings, AdminRoute.SecuritySettings, AdminRoute.ProviderSettings, AdminRoute.EmailSettings, AdminRoute.NotificationSettings,
        AdminRoute.IssueSettings, AdminRoute.LiveTvSettings,
    ];
    private static readonly AdminRoute[] Integrations = [AdminRoute.AiSettings, AdminRoute.Recommendations, AdminRoute.CompatibilitySettings];

    private static void Check(bool condition, string label)
    {
        Program.Log((condition ? "PASS: " : "FAIL: ") + label);
        if (!condition) Failures.Add(label);
    }

    private static async Task Until(Func<bool> condition, string label, int milliseconds = 8000)
    {
        for (var elapsed = 0; elapsed < milliseconds && !condition(); elapsed += 25) await Task.Delay(25);
        if (!condition()) throw new InvalidOperationException("Timed out: " + label);
    }

    private sealed class Realtime : IAdminRealtimeChannel
    {
        public WebSocketState CurrentState => WebSocketState.Open;
        public event Action<string, JsonElement>? SnapshotReceived { add { } remove { } }
        public event Action<string, string, JsonElement>? EventReceived { add { } remove { } }
        public event Action<WebSocketState>? StateChanged { add { } remove { } }
        public IDisposable Subscribe(params string[] channels) => new Lease();
        public bool TryGetLatestSnapshot(string channel, out JsonElement snapshot) { snapshot = default; return false; }
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }

    private sealed class Server : HttpMessageHandler
    {
        public bool ServeCollections { get; set; }
        public bool ServeNodes { get; set; }
        public bool ServeTextReplacements { get; set; }
        /// <summary>Home Sections answers with this many rows when above zero; `HoldSections` keeps that answer back.</summary>
        public int Sections { get; set; }
        public TaskCompletionSource? HoldSections { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (ServeTextReplacements)
            {
                if (path == "/api/v2/admin/logs/app") return Json("""{"items":[],"page":{"has_more":false}}""");
                if (path == "/api/v2/admin/devices/capabilities") return Json("""{"available":true,"accounts":true,"client_version":true}""");
                // The accounts read is refused like other reads below, so Devices falls back to the grouped fleet.
                if (path == "/api/v2/admin/devices") return Json("""
                    {"items":[
                        {"user_id":"1","username":"Owner","device_id":"a","device_name":"Desk A","device_platform":"Windows","profiles":[],"override_count":0},
                        {"user_id":"1","username":"Owner","device_id":"b","device_name":"Desk B","device_platform":"Windows","profiles":[],"override_count":0}
                    ],"page":{"has_more":false}}
                    """);
            }
            if (ServeNodes && path == "/api/v2/admin/nodes") return Json("""
                {"items":[
                    {"id":"1","type":"proxy","name":"East","group":"east","url":"https://east.invalid","enabled":true,"healthy":true},
                    {"id":"2","type":"proxy","name":"West","group":"west","url":"https://west.invalid","enabled":true,"healthy":true}
                ],"page":{"has_more":false}}
                """);
            if (Sections > 0)
            {
                if (path == "/api/v2/admin/sections/capabilities") return Json("""{"available":true,"preview":true,"reset_profiles":true,"web_only":true}""");
                if (path == "/api/v2/libraries") return Json("""{"items":[],"page":{"has_more":false}}""");
                if (path == "/api/v2/admin/settings/effective") return Settings();
                if (path == "/api/v2/admin/sections") return Rows(cancellationToken);
                if (path == "/api/v2/admin/sections/order") return Order();
            }
            if (ServeCollections)
            {
                if (path == "/api/v2/admin/collections/capabilities") return Json("""{"groups":true,"imports":false,"import_sources":[],"template_summaries":true}""");
                if (path == "/api/v2/libraries") return Json("""{"items":[],"page":{"has_more":false}}""");
                if (path == "/api/v2/admin/collections") return Json("""{"items":[],"groups":[],"page":{"has_more":false}}""");
            }
            // Fourteen running tasks make the popover's list taller than a short window.
            if (path == "/api/v2/admin/tasks")
                return Json("{\"items\":[" + string.Join(',', Enumerable.Range(1, 14).Select(index =>
                    $"{{\"key\":\"task{index}\",\"name\":\"Synthetic task {index}\",\"description\":\"\",\"category\":\"library\",\"state\":\"running\",\"progress\":{index * 6}}}"))
                    + "],\"page\":{\"has_more\":false}}");
            if (path == "/api/v2/admin/server/status") return Json("""{"restart_required":false,"restart_mark_count":0,"restart_requested":false}""");
            return Json("""{"type":"https://fixture.invalid/problems/unavailable","title":"Unavailable","status":503}""", HttpStatusCode.ServiceUnavailable);
        }

        private static async Task<HttpResponseMessage> Settings()
        {
            var response = await Json("""{"defaults.ui.next_up_mode":"\"combined\"","defaults.ui.next_up_new_releases_first":"false"}""");
            response.Headers.ETag = new("\"settings-1\"");
            return response;
        }

        private async Task<HttpResponseMessage> Order()
        {
            var response = await Json("{\"scope\":\"home\",\"library_id\":null,\"ordered_ids\":[" + string.Join(',', Enumerable.Range(1, Sections).Select(index => $"\"row{index}\"")) + "]}");
            response.Headers.ETag = new("\"order-1\"");
            return response;
        }

        private async Task<HttpResponseMessage> Rows(CancellationToken ct)
        {
            if (HoldSections is { } hold) await hold.Task.WaitAsync(ct);
            var response = await Json("{\"items\":[" + string.Join(',', Enumerable.Range(1, Sections).Select(index =>
                $"{{\"id\":\"row{index}\",\"scope\":\"home\",\"library_id\":null,\"position\":{index - 1},\"section_type\":\"recently_added\",\"title\":\"Synthetic row {index:000}\",\"enabled\":true,\"featured\":false,\"item_limit\":20,\"web_only\":false,\"config\":{{}}}}"))
                + "]}");
            response.Headers.ETag = new("\"order-1\"");
            return response;
        }

        private static Task<HttpResponseMessage> Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    /// <param name="textSizeNavigation">Walk the pages at the app's largest text size instead of checking the header clearance.</param>
    internal static async Task RunAsync(Window window, bool textSizeNavigation = false)
    {
        var server = new Server();
        using var http = new HttpClient(server);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth);
        var api = new AdminMonitorApi(client);
        using var store = new ServerActivityStore(api, authority, new Realtime());
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "header-images"));
        var navigation = new NavigationService();
        var collection = new ServiceCollection()
            .AddSingleton(http).AddSingleton(client).AddSingleton(auth).AddSingleton(authority).AddSingleton(api).AddSingleton(store)
            .AddSingleton(navigation).AddSingleton(images).AddSingleton(new ToastService()).AddSingleton(new SettingsService(Program.ResultDirectory))
            .AddSingleton(new AuthApi(client)).AddSingleton(new SettingsApi(client)).AddSingleton<TimeProvider>(TimeProvider.System)
            .AddSingleton(new CatalogApi(client)).AddSingleton(new IssuesApi(client)).AddSingleton(new RequestsApi(client, auth))
            .AddSingleton(new IssueStatusStore(new IssuesApi(client), client, auth)).AddSingleton<CardOverlayService>()
            .AddSingleton(new ItemDetailPrefetchCache(new CatalogApi(client), auth))
            .AddSingleton<EventChannelClient>().AddSingleton<LogsStreamClient>()
            .AddSingleton<ThemeService>().AddSingleton<AccessibilityService>()
            .AddSingleton<AdminInsightsApi>().AddSingleton<AdminInsightsRefreshGate>().AddSingleton<AdminPluginAppsApi>()
            .AddSingleton<IDashboardLayoutCache, DashboardMemoryLayoutCache>()
            // What the main (viewer) shell adds, for its narrow title bar.
            .AddSingleton<CredentialStore>().AddSingleton<NotificationsApi>().AddSingleton<PlaybackApi>().AddSingleton<HistoryImportApi>()
            .AddSingleton<WatchProvidersApi>().AddSingleton<RecommendationsApi>().AddSingleton<CollectionsApi>()
            .AddSingleton<MainViewModel>().AddSingleton<SettingsViewModel>().AddSingleton<UICustomizationService>()
            .AddSingleton<EpisodeSpoilerPreferences>().AddSingleton<PlayerService>()
            .AddSingleton<SiloPlayer.Services.SiloCast.SiloCastReceiverService>();
        // The same registrations App uses, never test-only pages.
        var app = typeof(SiloPlayer.App).Assembly;
        app.GetType("SiloPlayer.Services.AdminConfigureServices")!.GetMethod("Add", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(null, [collection]);
        foreach (var method in app.GetTypes().Where(type => type.IsAbstract && type.IsSealed)
                     .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                     .Where(method => method.Name.StartsWith("AddAdmin", StringComparison.Ordinal) && method.GetParameters().Length == 1
                         && method.GetParameters()[0].ParameterType == typeof(IServiceCollection)))
            method.Invoke(null, [collection]);
        await using var services = collection.BuildServiceProvider();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = field.GetValue(null);
        var previousContent = window.Content;
        var marker = (DependencyProperty)app.GetType("SiloPlayer.Controls.AdminSettingsUi")!
            .GetField("ClearsActivityButtonProperty", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var outer = new Frame { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        try
        {
            field.SetValue(null, services);
            // The text size walk adds its own moving things beside Admin, so it is mounted in a host of its own.
            window.Content = textSizeNavigation ? new Grid { Children = { outer } } : outer;
            navigation.Frame = outer;
            Check(outer.Navigate(typeof(AdminShellPage), new AdminRouteRequest(AdminRoute.Maintenance)), "the Admin shell opens");
            var shell = (AdminShellPage)outer.Content;
            var inner = (Frame)typeof(AdminShellPage).GetField("_frame", Private)!.GetValue(shell)!;
            var column = (FrameworkElement)typeof(AdminShellPage).GetField("_contentColumn", Private)!.GetValue(shell)!;
            var desktop = (ServerActivityButton)typeof(AdminShellPage).GetField("_desktopActivity", Private)!.GetValue(shell)!;
            var narrow = (ServerActivityButton)typeof(AdminShellPage).GetField("_narrowActivity", Private)!.GetValue(shell)!;
            await Until(() => shell.IsLoaded && shell.XamlRoot != null, "shell loaded");
            async Task Resize(double width, double height)
            {
                var scale = shell.XamlRoot.RasterizationScale;
                window.AppWindow.ResizeClient(new((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
                await Until(() => Math.Abs(shell.ActualWidth - width) < 2, $"window {width}x{height}");
                await Task.Delay(300);
            }
            await Resize(1440, 900);
            await Until(() => desktop.IsTriggerShown, "activity button shown");

            List<FrameworkElement> Headers() => inner.Content is DependencyObject page
                ? Descendants(page).OfType<FrameworkElement>().Where(element => element.GetValue(marker) is true && IsShown(element)).ToList()
                : [];
            async Task Open(AdminRoute route)
            {
                var type = shell.PageType(new AdminRouteRequest(route))!;
                shell.Navigate(new AdminRouteRequest(route));
                await Until(() => inner.Content is Page page && page.GetType() == type && page.IsLoaded && shell.CurrentRoute == route, route + " loaded");
                await Task.Delay(350);
                // A page whose header arrives with its first read gets a moment; a missing one is reported by the check.
                for (var waited = 0; waited < 3000 && Headers().Count == 0; waited += 50) await Task.Delay(50);
            }

            if (textSizeNavigation)
            {
                await TextSizeNavigationAsync(window, services, server, outer, shell, inner, Open, Headers);
                if (Failures.Count > 0) throw new InvalidOperationException("Admin text size navigation fixture failed: " + string.Join("; ", Failures));
                return;
            }

            // Measure the header itself: a correct shell margin can still be doubled up by a page's own inset.
            await Resize(1280, 900);
            AdminRoute[] headerRoutes = [AdminRoute.Dashboard, .. Integrations, AdminRoute.Collections];
            foreach (var route in headerRoutes)
            {
                server.ServeCollections = route == AdminRoute.Collections;
                await Open(route);
                var scroll = Descendants((DependencyObject)inner.Content).OfType<ScrollViewer>().First();
                Check(scroll.VerticalOffset == 0, $"1280px {route}: the page opens at scroll origin");
                var top = Headers().First().TransformToVisual(shell).TransformPoint(default).Y;
                Check(Math.Abs(top - 56) <= 1, $"1280px {route}: the first header starts at 56 DIP (got {top:0.#})");
            }
            server.ServeCollections = false; // Keep the refused-read checks below.

            // The legacy Activity location redirects to another page, so it is not a page of its own.
            var routes = Enum.GetValues<AdminRoute>().Where(route => shell.PageType(new AdminRouteRequest(route)) != null
                && AdminRouteCatalog.RedirectLegacyActivity(new AdminRouteRequest(route)).Route == route).ToArray();
            Program.Log("TRACE routes: " + string.Join(", ", routes));
            Check(routes.Length >= 38, $"every registered admin route is visited ({routes.Length})");
            var captured = new HashSet<AdminRoute> { AdminRoute.Maintenance, AdminRoute.Backups, AdminRoute.DownloadSettings, AdminRoute.Insights, AdminRoute.GeneralSettings, AdminRoute.ServerLog };
            foreach (var width in new[] { 1100d, 1440d, 1920d })
            {
                await Resize(width, 900);
                var gutter = width >= 1280 ? 40d : 32d;
                var area = width - 240;
                double Padding(AdminRoute route)
                {
                    // Home Sections is left-aligned, so it starts at the gutter; the others are centred once the area outgrows 1560px.
                    var start = route == AdminRoute.HomeSections ? gutter : Math.Max(gutter, (area - 1560) / 2);
                    var full = Math.Min(1560, area - 2 * Math.Max(gutter, (area - 1560) / 2));
                    // Integrations pads its own 960px-less column by 32px on each side.
                    if (Integrations.Contains(route)) return Math.Max(0, 74 - (area - start - 32 - (full - 64)));
                    var width = SettingsColumn.Contains(route) ? 1120 : route == AdminRoute.ScheduledTasks ? 1280 : 1560;
                    return Math.Max(0, 74 - (area - start - Math.Min(width, full)));
                }
                Check(column.Margin.Top == 56, $"{width}px: the content starts 56px down");
                foreach (var route in routes)
                {
                    await Open(route);
                    var headers = Headers();
                    if (headers.Count == 0 && NoHeaderWhileRefused.Contains(route))
                    {
                        // These draw their header only from data this fixture refuses; their own fixtures cover them.
                        var titles = Descendants((DependencyObject)inner.Content).OfType<TextBlock>().Where(text => IsShown(text) && text.FontSize >= 26).Select(text => text.Text).ToArray();
                        Check(titles.Length == 0, $"{width}px {route}: no title is drawn without room for the button (" + string.Join(", ", titles) + ")");
                        continue;
                    }
                    Check(headers.Count > 0, $"{width}px {route}: the page header leaves room for the activity button");
                    foreach (var header in headers)
                    {
                        var origin = header.TransformToVisual(shell).TransformPoint(default);
                        // Live TV uses the same 1120 DIP settings column. At desktop width
                        // check that constraint separately from the activity button clearance.
                        if (route == AdminRoute.LiveTvSettings && width == 1920)
                            Check(Math.Abs(header.ActualWidth - 1120) <= 1, "Live TV header fills its 1120 DIP settings column");
                        var end = origin.X + header.ActualWidth;
                        var clear = end <= shell.ActualWidth - 74 + 1;
                        var expected = Padding(route);
                        var exact = Math.Abs(header.Margin.Right - expected) <= 1;
                        if (!clear || !exact)
                            Program.Log($"TRACE header {width} {route}: {header.GetType().Name} x={origin.X} w={header.ActualWidth} margin={header.Margin.Right} expected={expected}");
                        Check(clear, $"{width}px {route}: the header ends clear of the button (gap {shell.ActualWidth - end:0.#})");
                        Check(exact, $"{width}px {route}: the end inset is {expected:0.#} ({header.Margin.Right:0.#})");
                    }
                    if (captured.Contains(route) && width != 1920) await CaptureAsync(outer, $"header-{route}-{width}.png");
                }
                if (width == 1920) await CaptureAsync(outer, "header-wide-1920.png");
            }

            await Resize(800, 900);
            foreach (var route in routes)
            {
                await Open(route);
                Check(Headers().All(header => header.Margin.Right == 0), $"800px {route}: no inset below the desktop layout");
                if (captured.Contains(route)) await CaptureAsync(outer, $"header-{route}-800.png");
            }
            Check(column.Margin.Top == 16, "800px: the narrow content top is unchanged");
            var search = Descendants(shell).OfType<Button>().First(button => IsShown(button)
                && Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button) == AdminText.T("web.admin.shell.search.label") && button.Width == 44);
            Check(search.Content is FrameworkElement { Width: 20, Height: 20 }, "800px: the search glyph is 20px");
            var badge = (Border)typeof(ServerActivityButton).GetField("_badge", Private)!.GetValue(narrow)!;
            var glyph = (FrameworkElement)typeof(ServerActivityButton).GetField("_activeIcon", Private)!.GetValue(narrow)!;
            await Until(() => narrow.IsTriggerShown && badge.Visibility == Visibility.Visible, "narrow badge");
            Check(glyph.Width == 20 && glyph.Height == 20, "800px: the activity glyph is 20px");
            Check(badge.Margin == new Thickness(0) && ((Border)badge.Child).ActualHeight == 16, "800px: the count badge sits 2px inside the corner, 16px high");
            await CaptureAsync(narrow, "header-narrow-activity.png");
            var wideBadge = (Border)typeof(ServerActivityButton).GetField("_badge", Private)!.GetValue(desktop)!;
            var wideGlyph = (FrameworkElement)typeof(ServerActivityButton).GetField("_activeIcon", Private)!.GetValue(desktop)!;
            Check(wideGlyph.Width == 18 && wideBadge.Margin == new Thickness(0, -4, -4, 0) && ((Border)wideBadge.Child).ActualHeight == 18, "the desktop button keeps its sizes");
            // Windows text size at 200%, simulated by doubling the count's font: the pill grows with it.
            var countText = (TextBlock)typeof(ServerActivityButton).GetField("_badgeText", Private)!.GetValue(narrow)!;
            countText.FontSize = 20; narrow.UpdateLayout(); await Task.Delay(200);
            var pill = (Border)badge.Child;
            Check(countText.ActualHeight > 16 && pill.ActualHeight >= countText.ActualHeight - .5 && badge.ActualHeight >= pill.ActualHeight + 3.5,
                $"at 200% text the count is not clipped (text {countText.ActualHeight:0.#}, pill {pill.ActualHeight:0.#})");
            await CaptureAsync(narrow, "header-narrow-activity-200-text.png");
            countText.FontSize = 10;

            // A header filled after its page showed it gets no Loaded event any more, and is fitted all the same.
            await Resize(1440, 900);
            await Open(AdminRoute.Maintenance);
            var fit = app.GetType("SiloPlayer.Controls.AdminSettingsUi")!.GetMethod("ClearActivityButton", BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(typeof(StackPanel));
            var late = new StackPanel { Height = 4 };
            var sections = (StackPanel)typeof(AdminMaintenancePage).GetField("_body", Private)!.GetValue(inner.Content)!;
            var events = new List<string>();
            late.Loaded += (_, _) => events.Add("loaded " + late.IsLoaded);
            late.Unloaded += (_, _) => events.Add("unloaded " + late.IsLoaded);
            sections.Children.Add(late);
            await Until(() => late.IsLoaded, "late header loaded");
            fit.Invoke(null, [late]);
            for (var waited = 0; waited < 2000 && late.Margin.Right == 0; waited += 50) await Task.Delay(50);
            Program.Log($"TRACE late header: margin {late.Margin.Right}, loaded {late.IsLoaded}, events " + string.Join(", ", events));
            Check(Math.Abs(late.Margin.Right - 34) <= 1, $"a header wired after it loaded gets its inset ({late.Margin.Right:0.#})");
            sections.Children.Remove(late);

            // A header that is not in the column on show (its page is leaving) is left alone, and nothing throws.
            var gone = Headers()[0];
            var padding = typeof(AdminShellPage).GetMethod("ActivityHeaderPadding", Private)!;
            Check(padding.Invoke(shell, [gone, 0d, 1000d]) != null, "the header on show has a padding");
            await Open(AdminRoute.GeneralSettings);
            Check(padding.Invoke(shell, [gone, 0d, 1000d]) == null && padding.Invoke(shell, [new StackPanel(), 0d, 1000d]) == null,
                "a header of the page that left, or one in no tree, is left alone");

            foreach (var height in new[] { 900d, 420d })
            {
                await Resize(1440, height);
                await Open(AdminRoute.Maintenance);
                var trigger = (Button)typeof(ServerActivityButton).GetField("_trigger", Private)!.GetValue(desktop)!;
                var popover = (StackPanel)typeof(ServerActivityButton).GetField("_popover", Private)!.GetValue(desktop)!;
                ((IInvokeProvider)new ButtonAutomationPeer(trigger).GetPattern(PatternInterface.Invoke)).Invoke();
                await Until(() => popover.IsLoaded && popover.Children.OfType<ScrollViewer>().Any(), "popover open");
                await Task.Delay(400);
                var list = popover.Children.OfType<ScrollViewer>().Single();
                var bottom = popover.TransformToVisual(null).TransformPoint(new(0, popover.ActualHeight)).Y;
                var top = popover.TransformToVisual(null).TransformPoint(default).Y;
                Program.Log($"TRACE popover {height}: window={shell.XamlRoot.Size.Height}, top={top}, bottom={bottom}, listMax={list.MaxHeight}, list={list.ActualHeight}, extent={list.ExtentHeight}");
                Check(height == 900 ? list.MaxHeight == 400 : list.MaxHeight < 400 && list.MaxHeight > 100, $"{height}px: the list is capped to the window ({list.MaxHeight:0.#})");
                Check(bottom <= shell.XamlRoot.Size.Height - 11 && top > 0, $"{height}px: the popover stays inside the window");
                Check(list.ScrollableHeight > 0, $"{height}px: the list scrolls");
                var presenter = Presenter(popover);
                Check(Math.Abs(presenter.ActualWidth - 320) <= .5 && popover.ActualWidth >= 316, $"{height}px: the popover is the official 320px wide ({presenter.ActualWidth:0.#})");
                await CaptureAsync(popover, $"header-popover-{height}.png");
                desktop.ClosePopover();
                await Task.Delay(300);
            }

            // Resizing the window closes an open popover (WinUI light dismiss), so it never keeps a height cap from the old window.
            async Task<StackPanel> OpenPopover(ServerActivityButton button)
            {
                var trigger = (Button)typeof(ServerActivityButton).GetField("_trigger", Private)!.GetValue(button)!;
                var popover = (StackPanel)typeof(ServerActivityButton).GetField("_popover", Private)!.GetValue(button)!;
                ((IInvokeProvider)new ButtonAutomationPeer(trigger).GetPattern(PatternInterface.Invoke)).Invoke();
                await Until(() => popover.IsLoaded && popover.Children.OfType<ScrollViewer>().Any(), "popover open");
                await Task.Delay(400);
                return popover;
            }
            await Resize(1440, 900);
            await Open(AdminRoute.Maintenance);
            var tall = await OpenPopover(desktop);
            await Resize(1440, 420);
            Check(!tall.IsLoaded, "resizing the window closes the open popover");
            var reopened = await OpenPopover(desktop);
            var cap = reopened.Children.OfType<ScrollViewer>().Single().MaxHeight;
            Check(cap < 400 && cap > 100, $"reopened after the resize it is capped to the new height ({cap:0.#})");
            desktop.ClosePopover();
            await Task.Delay(300);

            await Resize(330, 700);
            await Open(AdminRoute.Maintenance);
            await Until(() => narrow.IsTriggerShown, "narrow activity button");
            var small = await OpenPopover(narrow);
            var frame = Presenter(small);
            var left = frame.TransformToVisual(null).TransformPoint(default).X;
            Program.Log($"TRACE popover at 330px: presenter={frame.ActualWidth}, x={left}, content={small.ActualWidth}");
            Check(Math.Abs(frame.ActualWidth - 306) <= .5 && Math.Abs(left - 12) <= .5,
                $"330px window: the popover is the window less 24px, 12px from each side ({frame.ActualWidth:0.#} at {left:0.#})");
            await CaptureAsync(small, "header-popover-330.png");
            narrow.ClosePopover();
            await Task.Delay(300);
            var again = Presenter(await OpenPopover(narrow));
            Check(Math.Abs(again.TransformToVisual(null).TransformPoint(default).X - 12) <= .5, "opened a second time it keeps the same gap");
            narrow.ClosePopover();
            await Task.Delay(300);
            await Resize(700, 700);
            var wider = Presenter(await OpenPopover(narrow));
            var widerLeft = wider.TransformToVisual(null).TransformPoint(default).X;
            Check(Math.Abs(wider.ActualWidth - 320) <= .5 && widerLeft >= 11.5 && widerLeft + wider.ActualWidth <= 688.5,
                $"in a wider window it opens at 320px again, inside the gaps ({wider.ActualWidth:0.#} at {widerLeft:0.#})");
            narrow.ClosePopover();
            await Task.Delay(300);

            // The main (viewer) shell's narrow title bar, with the 40px trigger beside Search and the profile.
            await ViewerShellAsync(services);
        }
        finally
        {
            var shell = outer.Content as FrameworkElement;
            var unloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (shell is { IsLoaded: true }) shell.Unloaded += (_, _) => unloaded.TrySetResult(); else unloaded.TrySetResult();
            outer.BackStack.Clear(); outer.ForwardStack.Clear(); outer.Content = null;
            await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(6));
            window.Content = previousContent;
            field.SetValue(null, previous);
        }
        if (Failures.Count > 0) throw new InvalidOperationException("Header clearance fixture failures: " + string.Join("; ", Failures));
    }

    private static FlyoutPresenter Presenter(DependencyObject content)
    {
        for (var node = content; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is FlyoutPresenter presenter) return presenter;
        throw new InvalidOperationException("The popover has no presenter.");
    }

    private static async Task ViewerShellAsync(IServiceProvider services)
    {
        var local = services.GetRequiredService<SettingsService>();
        var prefs = local.Load(); prefs.SiloCastEnabled = false; local.Save(prefs);
        var mainProperty = typeof(SiloPlayer.App).GetProperty(nameof(SiloPlayer.App.MainWindowInstance))!;
        var previousMain = mainProperty.GetValue(null);
        SiloPlayer.MainWindow? main = null;
        try
        {
            main = new SiloPlayer.MainWindow();
            mainProperty.SetValue(null, main);
            var root = (FrameworkElement)main.Content;
            var nav = (NavigationView)root.FindName("NavView");
            var loaded = (RoutedEventHandler)typeof(SiloPlayer.MainWindow).GetMethod("NavView_Loaded", Private)!.CreateDelegate(typeof(RoutedEventHandler), main);
            nav.Loaded -= loaded; // never the installed account's startup path
            main.Activate();
            await Until(() => root.IsLoaded && root.XamlRoot != null, "viewer shell loaded");
            async Task Resize(double width)
            {
                var scale = root.XamlRoot.RasterizationScale;
                main.AppWindow.ResizeClient(new((int)Math.Round(width * scale), (int)Math.Round(800 * scale)));
                await Until(() => Math.Abs(root.ActualWidth - width) < 2, $"viewer window {width}");
                await Task.Delay(400);
            }
            await Resize(600);
            main.ShowMainNavigation();
            services.GetRequiredService<NavigationService>().Navigate(typeof(Page));
            await Task.Delay(300);
            typeof(SiloPlayer.MainWindow).GetField("_criticalContentLoaded", Private)!.SetValue(main, true);
            typeof(SiloPlayer.MainWindow).GetMethod("UpdateAdminChrome", Private)!.Invoke(main, null);
            var button = (ServerActivityButton)root.FindName("MobileServerActivityButton");
            var bar = (FrameworkElement)root.FindName("MobileShellHeader");
            await Until(() => button.IsTriggerShown && IsShown(bar), "viewer narrow activity button");
            foreach (var width in new[] { 600d, 390d })
            {
                await Resize(width);
                var items = Descendants(bar).OfType<Button>().Where(IsShown)
                    .Select(item => (item.ActualWidth, item.ActualHeight, At: item.TransformToVisual(bar).TransformPoint(default)))
                    .OrderBy(item => item.At.X).ToArray();
                Program.Log($"TRACE viewer title bar {width}: bar {bar.ActualWidth:0}x{bar.ActualHeight:0}, "
                    + string.Join(", ", items.Select(item => $"x={item.At.X:0} {item.ActualWidth:0}x{item.ActualHeight:0}")));
                var trigger = (Button)typeof(ServerActivityButton).GetField("_trigger", Private)!.GetValue(button)!;
                Check(trigger.ActualWidth == 40 && trigger.ActualHeight == 40, $"{width}px viewer title bar: the activity trigger is 40px");
                Check(items.Length >= 4 && items.Zip(items.Skip(1)).All(pair => pair.First.At.X + pair.First.ActualWidth <= pair.Second.At.X + .5)
                        && items[0].At.X >= 0 && items[^1].At.X + items[^1].ActualWidth <= bar.ActualWidth + .5,
                    $"{width}px viewer title bar: nothing overlaps or leaves the bar");
                await CaptureAsync(bar, $"header-viewer-titlebar-{width}.png");
            }
        }
        finally
        {
            if (main != null) { main.Close(); await Task.Delay(200); }
            mainProperty.SetValue(null, previousMain);
        }
    }

    /// <summary>
    /// Pages reached from one another inside Admin at the app's largest text size: each page's title and body text take it, exactly once,
    /// whether the page is new or visited again, and nothing is walked while the text is at its default.
    /// </summary>
    private static async Task TextSizeNavigationAsync(Window window, IServiceProvider services, Server server, Frame outer, AdminShellPage shell,
        Frame inner, Func<AdminRoute, Task> open, Func<List<FrameworkElement>> headers)
    {
        var settings = services.GetRequiredService<SettingsService>();
        var accessibility = services.GetRequiredService<AccessibilityService>();
        var walked = (DependencyProperty)typeof(AccessibilityService).GetField("BaselineProperty", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        AdminRoute[] routes =
        [
            AdminRoute.Dashboard, AdminRoute.ServerLog, AdminRoute.Libraries, AdminRoute.HomeSections, AdminRoute.Nodes,
            AdminRoute.PlaybackSettings, AdminRoute.GeneralSettings, AdminRoute.Maintenance, AdminRoute.Insights,
        ];
        int Walks() => (int)typeof(AdminShellPage).GetProperty("TextSizeWalks", Private)!.GetValue(shell)!;
        long Visits() => (long)typeof(AdminShellPage).GetProperty("TextSizeVisits", Private)!.GetValue(shell)!;
        bool Watching() => typeof(AdminShellPage).GetProperty("TextSizeWatching", Private)!.GetValue(shell) is true;
        void Scale(string value) { var preferences = settings.Load(); preferences.UiTextScale = value; settings.Save(preferences); }
        TextBlock[] Shown(DependencyObject root) => Descendants(root).OfType<TextBlock>().Where(text => IsShown(text) && text.Text.Length > 0).ToArray();
        (TextBlock Title, TextBlock Body) Measured()
        {
            // A header with no second line: the title and the longest other text of the page.
            var texts = headers().SelectMany(Shown).ToArray();
            if (texts.Length < 2) texts = Shown((DependencyObject)inner.Content);
            var title = texts.OrderByDescending(text => text.FontSize).First();
            return (title, texts.Where(text => text != title).OrderByDescending(text => text.Text.Length).First());
        }
        Dictionary<string, double> Sizes() => Shown((DependencyObject)inner.Content).GroupBy(text => text.Text).ToDictionary(group => group.Key, group => group.Max(text => text.FontSize));
        async Task Visit(AdminRoute route) { await open(route); await Task.Delay(600); }

        Scale("default");
        var design = new Dictionary<AdminRoute, (string Title, double TitleSize, string Body, double BodySize, Dictionary<string, double> All)>();
        foreach (var route in routes)
        {
            await Visit(route);
            var (title, body) = Measured();
            design[route] = (title.Text, title.FontSize, body.Text, body.FontSize, Sizes());
            Check(Shown((DependencyObject)inner.Content).All(text => text.GetValue(walked) == null), $"{route}: at the default size nothing is walked");
        }
        Check(Walks() == 0, $"at the default size the shell never walks a page ({Walks()})");

        try
        {
            // The outer frame's navigation walks the window once, as MainWindow does on entering Admin.
            await Visit(AdminRoute.Dashboard);
            Scale("x-large");
            accessibility.ApplySaved(outer.Content as DependencyObject);
            await Task.Delay(400);
            var late = new List<string>();
            async Task Measure(AdminRoute route, string how)
            {
                var (title, body) = Measured();
                var expected = design[route];
                Check(title.Text == expected.Title && Math.Abs(title.FontSize - expected.TitleSize * 1.25) < .01,
                    $"{route} ({how}): the title takes the largest text ({title.FontSize:0.##} of {expected.TitleSize:0.##})");
                Check(body.Text == expected.Body && Math.Abs(body.FontSize - expected.BodySize * 1.25) < .01,
                    $"{route} ({how}): the body text takes the largest text ({body.FontSize:0.##} of {expected.BodySize:0.##})");
                var ratios = Sizes().Where(pair => expected.All.ContainsKey(pair.Key)).Select(pair => (pair.Key, Ratio: pair.Value / expected.All[pair.Key])).ToArray();
                var doubled = ratios.Where(text => text.Ratio > 1.2501).Select(text => $"'{text.Key}' x{text.Ratio:0.##}").ToArray();
                Check(doubled.Length == 0, $"{route} ({how}): no text is enlarged twice {string.Join("; ", doubled.Take(5))}");
                var plain = ratios.Where(text => text.Ratio < 1.2499).Select(text => text.Key).ToArray();
                if (plain.Length > 0) late.Add($"{route}: {plain.Length} of {ratios.Length} ({string.Join(" | ", plain.Take(4))})");
                Program.Log($"TRACE text size {route} ({how}): {ratios.Length - plain.Length - doubled.Length} of {ratios.Length} texts at x1.25");
                if (route is AdminRoute.Dashboard or AdminRoute.Nodes or AdminRoute.GeneralSettings)
                    await CaptureAsync(outer, $"admin-text-size-x-large-{route}-{how}.png");
            }
            foreach (var route in routes.Skip(1))
            {
                await Visit(route);
                await Measure(route, "from another page");
            }
            await Visit(AdminRoute.Dashboard);
            await Measure(AdminRoute.Dashboard, "visited again");
            await Visit(AdminRoute.Nodes);
            await Measure(AdminRoute.Nodes, "visited again");
            inner.GoBack();
            await Until(() => shell.CurrentRoute == AdminRoute.Dashboard && inner.Content is Page { IsLoaded: true }, "back to the Dashboard");
            await Task.Delay(600);
            await Measure(AdminRoute.Dashboard, "back");
            Program.Log("TRACE text drawn after the page was walked: " + (late.Count == 0 ? "none" : string.Join("; ", late)));
            Check(late.Count == 0, "every text of every visited page takes the largest size, what its first reads bring included");

            // A size the page changes after it was walked stays: only what is new on a page is ever sized again.
            await Visit(AdminRoute.GeneralSettings);
            var resized = Measured().Body;
            var chosen = resized.FontSize + 7;
            var before = Walks();
            resized.FontSize = chosen;
            await Task.Delay(700);
            Check(Math.Abs(resized.FontSize - chosen) < .01, $"a size the page changes afterwards is not put back ({resized.FontSize:0.##} of {chosen:0.##})");
            Check(before > 0 && Walks() == before, $"and no page is walked again for it ({before} then {Walks()})");

            Scale("default");
            await Visit(AdminRoute.GeneralSettings);
            var (restoredTitle, restoredBody) = Measured();
            Check(Math.Abs(restoredTitle.FontSize - design[AdminRoute.GeneralSettings].TitleSize) < .01 && Math.Abs(restoredBody.FontSize - design[AdminRoute.GeneralSettings].BodySize) < .01,
                "back at the default, a page reached from another has its own sizes again");

            Scale("x-large");
            await Visit(AdminRoute.ServerLog);
            await CheckLogReplacementsAsync((AdminLogsPage)inner.Content, accessibility);
            server.ServeNodes = true;
            await Visit(AdminRoute.Nodes);
            await CheckGroupReplacementAsync((AdminNodesPage)inner.Content, strongOnly: false);
            server.ServeTextReplacements = true;
            Scale("large");
            await Visit(AdminRoute.ServerLog);
            await CheckHistoryReplacementAsync((AdminLogsPage)inner.Content);
            Scale("default");
            var prefs = settings.Load();
            var weight = prefs.UiTextWeight;
            try
            {
                prefs.UiTextWeight = "strong"; settings.Save(prefs);
                await Visit(AdminRoute.Maintenance);
                await Visit(AdminRoute.Nodes);
                await CheckGroupReplacementAsync((AdminNodesPage)inner.Content, strongOnly: true);
                await Visit(AdminRoute.Devices);
                await CheckDeviceReplacementAsync((AdminDevicesPage)inner.Content);
            }
            finally { prefs = settings.Load(); prefs.UiTextWeight = weight; settings.Save(prefs); server.ServeNodes = server.ServeTextReplacements = false; }

            await LateRowsAsync(window, server, outer, inner, open, Walks, Visits, Watching, Scale);
        }
        finally { Scale("default"); }
    }

    private static async Task CheckDeviceReplacementAsync(AdminDevicesPage page)
    {
        var list = (StackPanel)typeof(AdminDevicesPage).GetField("_list", Private)!.GetValue(page)!;
        bool Bolder()
        {
            var names = Descendants(list).OfType<TextBlock>().Where(text => text.Text is "Desk A" or "Desk B").ToArray();
            return names.Length == 2 && names.All(text => text.FontSize == 13 && text.FontWeight.Weight == 520);
        }
        await Until(() => list.ActualHeight > 0 && Bolder(), "initial Bolder device names");
        var height = list.ActualHeight;
        for (var index = 0; index < 2; index++)
        {
            var device = list.Children.OfType<Button>().ElementAt(index);
            ((IInvokeProvider)new ButtonAutomationPeer(device).GetPattern(PatternInterface.Invoke)).Invoke();
            await Until(() => !list.Children.Contains(device) && Bolder(), $"Bolder device names after opening device {index + 1}");
            Check(list.ActualHeight == height, "switching devices in the same group preserves the list height");
        }
    }

    private static async Task CheckHistoryReplacementAsync(AdminLogsPage page)
    {
        var history = (Panel)typeof(AdminLogsPage).GetField("_history", Private)!.GetValue(page)!;
        Button[] Buttons() => history.Children.OfType<Button>().ToArray();
        await Until(() => history.ActualHeight > 0 && Buttons() is [{ FontSize: 15.75 }], "Large browse-history button");
        var height = history.ActualHeight;
        ((IInvokeProvider)new ButtonAutomationPeer(Buttons().Single()).GetPattern(PatternInterface.Invoke)).Invoke();
        await Until(() => page.Controller?.State is { History: true, Loading: false, Error: null } &&
            Buttons().Length == 3 && Buttons().All(button => button.FontSize == 15.75), "Large return, newer and older buttons");
        Check(history.ActualHeight == height, "browsing Server Log history replaces the controls without resizing");
    }

    private static async Task CheckGroupReplacementAsync(AdminNodesPage page, bool strongOnly)
    {
        var panel = (Panel)typeof(AdminNodesPage).GetField("_groups", Private)!.GetValue(page)!;
        Button[] Buttons() => panel.Children.OfType<Button>().ToArray();
        bool Sized() => Buttons().Length == 3 && Buttons().All(button =>
            ((StackPanel)button.Content).Children.OfType<TextBlock>().ToArray() is [var label, var count] &&
            (strongOnly ? label.FontWeight.Weight > 500 && label.FontSize == 12 : label.FontSize == 15 && count.FontSize == 12.5));
        await Until(() => panel.ActualHeight > 0 && Sized(), "initial Nodes filter typography");
        var height = panel.ActualHeight;
        var group = Buttons()[1];
        ((IInvokeProvider)new ButtonAutomationPeer(group).GetPattern(PatternInterface.Invoke)).Invoke();
        await Until(() => !panel.Children.Contains(group) && Sized(), $"rebuilt Nodes filter typography (Bolder only: {strongOnly})");
        Check(panel.ActualHeight == height, "the stretched Nodes filter replaced its buttons without resizing");
    }

    private static async Task CheckLogReplacementsAsync(AdminLogsPage page, AccessibilityService accessibility)
    {
        var sheet = typeof(AdminLogsPage).GetField("_sheet", Private)!.GetValue(page)!;
        var loading = new TextBlock { Text = "Loading", FontSize = 12 };
        sheet.GetType().GetMethod("Show", Private)!.Invoke(sheet, ["Report", "Details", loading, null, null, null, null, null]);
        await Until(() => loading.IsLoaded && loading.FontSize == 15, "loading sheet takes the largest text");
        var detail = new TextBlock { Text = "Loaded", FontSize = 12 };
        sheet.GetType().GetMethod("Update", Private)!.Invoke(sheet, ["Report", "Details", detail, null, null, null, null, null, false]);
        await Until(() => detail.IsLoaded && detail.FontSize == 15, "replacement sheet body takes the largest text");
        sheet.GetType().GetMethod("Close", Private)!.Invoke(sheet, [false]);

        var render = typeof(AdminLogsPage).GetMethod("RenderSummary", Private)!;
        void Refresh(string? node)
        {
            var state = new LogsPageSnapshot { AppRows = [new() { PlaybackSessionId = "test", NodeId = node, Timestamp = DateTimeOffset.UtcNow }] };
            render.Invoke(page, [state, "test"]);
        }
        Refresh("east");
        var metrics = (Dictionary<string, StackPanel>)typeof(AdminLogsPage).GetField("_summaryMetrics", Private)!.GetValue(page)!;
        var value = (TextBlock)metrics["nodesSeen"].Children[1];
        accessibility.ApplySaved(value);
        foreach (var node in new string?[] { "east", "west", null, null, "east" })
        {
            Refresh(node);
            Check(value.FontSize == (node == null ? 17.5 : 15) && value.LineHeight == (node == null ? 25 : 20),
                $"Nodes seen keeps its scaled size and line height on refresh ({node ?? "none"})");
        }
    }

    /// <summary>
    /// Rows that answer after the page was walked, in a list long enough to scroll, while a loading indicator and a bar beside Admin keep
    /// the window busy; what the walks cost there; and leaving Admin while the page is still being looked at.
    /// </summary>
    private static async Task LateRowsAsync(Window window, Server server, Frame outer, Frame inner, Func<AdminRoute, Task> open,
        Func<int> walks, Func<long> visits, Func<bool> watching, Action<string> scale)
    {
        const int count = 150;
        var busy = new Border { Width = 10, Height = 2, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
        var spinner = new ProgressRing { IsActive = true, Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
        var host = (Grid)window.Content;
        host.Children.Add(busy);
        host.Children.Add(spinner);
        var ticker = busy.DispatcherQueue.CreateTimer();
        ticker.Interval = TimeSpan.FromMilliseconds(50);
        ticker.Tick += (_, _) => busy.Width = busy.Width > 30 ? 10 : busy.Width + 1;
        ticker.Start();
        TextBlock[] RowTitles() => inner.Content is DependencyObject page
            ? Descendants(page).OfType<TextBlock>().Where(text => text.Text.StartsWith("Synthetic row ", StringComparison.Ordinal)).ToArray() : [];
        async Task<bool> Settles(Func<bool> condition, int milliseconds)
        {
            for (var waited = 0; waited < milliseconds && !condition(); waited += 50) await Task.Delay(50);
            return condition();
        }
        try
        {
            server.Sections = count;
            scale("default");
            await open(AdminRoute.Maintenance);
            await open(AdminRoute.HomeSections);
            var drawn = await Settles(() => RowTitles().Length > 0, 8000);
            Check(drawn, "the synthetic home rows are drawn");
            if (!drawn) return;
            var design = RowTitles()[0].FontSize;
            bool AllSized() => RowTitles().Length > 0 && RowTitles().All(text => Math.Abs(text.FontSize - design * 1.25) < .01);
            string Sizes() => $"{RowTitles().Length} rows at " + string.Join("/", RowTitles().Select(text => text.FontSize.ToString("0.##")).Distinct()) + $" of {design:0.##}";

            // What walking costs on a long list under layout changes that have nothing to do with it.
            await open(AdminRoute.Maintenance);
            scale("x-large");
            var before = walks();
            var visited = visits();
            await open(AdminRoute.HomeSections);
            await Task.Delay(11000);
            var elements = Descendants((DependencyObject)inner.Content).Count();
            Program.Log($"TRACE text size cost, home rows: {walks() - before} walk(s), {visits() - visited} element visits, page of {elements} elements");
            Check(walks() - before == 1 && visits() - visited < elements * 4,
                $"a long list under unrelated layout changes is walked once ({walks() - before} walks, {visits() - visited} visits for {elements} elements)");

            // The answer arrives after the page was walked.
            await open(AdminRoute.Maintenance);
            var held = server.HoldSections = new TaskCompletionSource();
            await open(AdminRoute.HomeSections);
            await Task.Delay(2000);
            Check(RowTitles().Length == 0, "the rows are still on their way after the page was walked");
            held.SetResult();
            server.HoldSections = null;
            var arrived = System.Diagnostics.Stopwatch.StartNew();
            var sized = await Settles(AllSized, 6000);
            Program.Log($"TRACE text size late rows: sized after {arrived.ElapsedMilliseconds} ms, {Sizes()}");
            Check(sized && arrived.ElapsedMilliseconds < 3500, $"rows that answer late take the largest text ({Sizes()}, after {arrived.ElapsedMilliseconds} ms)");
            await CaptureAsync(outer, "admin-text-size-x-large-HomeSections-late-rows.png");

            // Content built into the page long afterwards, by paging or a filter, is sized where it lands, a control shown later included.
            await Task.Delay(10000);
            var column = Descendants((DependencyObject)inner.Content).OfType<StackPanel>().First(panel => panel.ActualHeight > 0 && panel.ActualWidth > 200);
            var added = new TextBlock { Text = "Synthetic addition", FontSize = 12 };
            var later = new Button { Content = "Synthetic later control", FontSize = 12, Visibility = Visibility.Collapsed };
            column.Children.Add(added);
            column.Children.Add(later);
            await Task.Delay(500);
            later.Visibility = Visibility.Visible;
            await Task.Delay(500);
            var laterText = Descendants(later).OfType<TextBlock>().SingleOrDefault();
            Check(Math.Abs(added.FontSize - 15) < .01 && Math.Abs(later.FontSize - 15) < .01 && laterText is { } inside && Math.Abs(inside.FontSize - 15) < .01,
                $"text built into a page afterwards takes the largest size once ({added.FontSize:0.##}, {later.FontSize:0.##}, {laterText?.FontSize:0.##} of 12)");
            column.Children.Remove(added);
            column.Children.Remove(later);

            // Rows the list realizes as it scrolls take it as the list prepares them.
            var list = Descendants((DependencyObject)inner.Content).OfType<ListView>().Single();
            var realized = list.ItemsPanelRoot?.Children.Count ?? 0;
            var containers = list.ItemsPanelRoot?.Children.ToArray() ?? [];
            list.ScrollIntoView(list.Items[count - 1]);
            var bottom = await Settles(() => RowTitles().Any(text => text.Text == $"Synthetic row {count:000}" && text.ActualHeight > 0), 4000);
            await Task.Delay(600);
            var reused = list.ItemsPanelRoot?.Children.Count(containers.Contains) ?? 0;
            Program.Log($"TRACE text size virtualized rows: {realized} containers at first, {reused} of them still there at the end of {count} rows");
            Check(bottom && AllSized(), $"rows realized by scrolling take the largest text ({Sizes()})");
            list.ScrollIntoView(list.Items[0]);
            await Task.Delay(800);
            Check(AllSized(), $"and so do the rows scrolled back to ({Sizes()})");

            // Leaving Admin while a page is still being looked at.
            await open(AdminRoute.Maintenance);
            await open(AdminRoute.HomeSections);
            Check(watching(), "the page is watched before Admin is left");
            outer.Navigate(typeof(Page));
            var left = walks();
            Check(!watching(), "leaving Admin ends the watch at once");
            await Task.Delay(1500);
            Check(walks() == left, $"and nothing is walked afterwards ({walks() - left} walks)");
        }
        finally
        {
            ticker.Stop();
            host.Children.Remove(busy);
            host.Children.Remove(spinner);
            server.HoldSections?.TrySetResult();
            server.HoldSections = null;
            server.Sections = 0;
        }
    }

    private static async Task CaptureAsync(FrameworkElement element, string name)
    {
        element.UpdateLayout();
        await Task.Delay(150);
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        Check(bitmap.PixelWidth > 0, name + " rendered");
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, (await bitmap.GetPixelsAsync()).ToArray());
        await encoder.FlushAsync();
    }

    private static bool IsShown(FrameworkElement element)
    {
        for (DependencyObject? current = element; current is UIElement ui; current = VisualTreeHelper.GetParent(current))
            if (ui.Visibility != Visibility.Visible) return false;
        return element.IsLoaded && element.ActualWidth > 0;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, index))) yield return child;
    }
}
