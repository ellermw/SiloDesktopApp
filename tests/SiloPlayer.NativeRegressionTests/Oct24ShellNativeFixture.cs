using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static class Oct24ShellNativeFixture
{
    internal static async Task RunAsync()
    {
        const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
        var servicesField = typeof(App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var mainProperty = typeof(App).GetProperty(nameof(App.MainWindowInstance))!;
        var previous = servicesField.GetValue(null);
        var previousMain = mainProperty.GetValue(null);
        using var http = new HttpClient(new Wire());
        var api = new SiloApiClient(http); api.SetBaseUrl("https://shell-fixture.invalid");
        using var auth = new AuthService(api, new AuthApi(api));
        auth.SetTokens("fixture-access", "fixture-refresh", 3600);
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture", Role = "user" });
        auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Fixture", IsPrimary = true });
        var local = new SettingsService(Path.Combine(Program.ResultDirectory, "shell-settings"));
        var prefs = local.Load(); prefs.SiloCastEnabled = false; local.Save(prefs);
        await using var provider = new ServiceCollection()
            .AddSingleton(api).AddSingleton(auth).AddSingleton(local).AddSingleton(http)
            .AddSingleton<CredentialStore>().AddSingleton<AuthApi>().AddSingleton<SettingsApi>().AddSingleton<CatalogApi>()
            .AddSingleton<RequestsApi>().AddSingleton<NotificationsApi>().AddSingleton<PlaybackApi>().AddSingleton<HistoryImportApi>()
            .AddSingleton<WatchProvidersApi>().AddSingleton<RecommendationsApi>().AddSingleton<CollectionsApi>()
            .AddSingleton<EventChannelClient>().AddSingleton<ThemeService>().AddSingleton<AccessibilityService>()
            .AddSingleton<NavigationService>().AddSingleton<MainViewModel>().AddSingleton<SettingsViewModel>()
            .AddSingleton<CardOverlayService>().AddSingleton<UICustomizationService>().AddSingleton<ToastService>()
            .AddSingleton<EpisodeSpoilerPreferences>().AddSingleton<PlayerService>()
            .AddSingleton<SiloPlayer.Services.SiloCast.SiloCastReceiverService>()
            .AddSingleton(new ImageService(Path.Combine(Program.ResultDirectory, "shell-images")))
            .AddSingleton<ItemDetailPrefetchCache>().BuildServiceProvider();
        servicesField.SetValue(null, provider);
        MainWindow? window = null;
        try
        {
            window = new MainWindow();
            mainProperty.SetValue(null, window);
            var root = (FrameworkElement)window.Content;
            T Named<T>(string name) => (T)root.FindName(name);
            var nav = Named<NavigationView>("NavView");
            var loaded = (RoutedEventHandler)typeof(MainWindow).GetMethod("NavView_Loaded", instance)!.CreateDelegate(typeof(RoutedEventHandler), window);
            nav.Loaded -= loaded; // Never run the installed-account startup path in this fixture.
            window.AppWindow.Move(new(-20000, -20000));
            window.AppWindow.ResizeClient(new(1920, 1080)); window.AppWindow.Show(false);
            window.ShowMainNavigation();
            var navigation = provider.GetRequiredService<NavigationService>();
            navigation.Navigate(typeof(Page));
            // Reproduce the exact callback boundary from the logged failure:
            // PaneOpening must never synchronously mutate PaneDisplayMode.
            // Deliberately mismatch the native mode and requested preference,
            // invoke that handler directly, then allow its queued repair.
            var presentation = (SidebarPresentationState)typeof(MainWindow).GetField("_sidebarPresentation", instance)!.GetValue(window)!;
            presentation.BrowsingOpen = false;
            window.RestoreMainPane();
            await WaitForPaneAsync(nav, NavigationViewPaneDisplayMode.LeftCompact, false, "Set up a compact browsing pane");
            presentation.BrowsingOpen = true;
            var beforeOpening = nav.PaneDisplayMode;
            typeof(MainWindow).GetMethod("NavView_PaneOpening", instance)!.Invoke(window, [nav, null]);
            Check(nav.PaneDisplayMode == beforeOpening, "PaneOpening synchronously mutated native pane display mode.");
            await WaitForPaneAsync(nav, NavigationViewPaneDisplayMode.Left, true, "Reconcile the queued PaneOpening request");
            for (var i = 0; i < 12; i++)
            {
                var state = (SidebarPresentationState)typeof(MainWindow).GetField("_sidebarPresentation", instance)!.GetValue(window)!;
                state.BrowsingOpen = i % 2 == 0;
                window.RestoreMainPane();
                navigation.NavigateImmediately(typeof(Page), i);
                window.AppWindow.ResizeClient(new(i % 3 == 0 ? 600 : 1920, 1080));
                if (i % 3 == 0)
                    await WaitForPaneAsync(nav, NavigationViewPaneDisplayMode.LeftMinimal, false, "Switch to the narrow pane");
                window.AppWindow.ResizeClient(new(1920, 1080));
                window.RestoreMainPane();
                await WaitForPaneAsync(nav, state.IsOpen ? NavigationViewPaneDisplayMode.Left : NavigationViewPaneDisplayMode.LeftCompact,
                    state.IsOpen, "Restore the saved desktop pane after navigation and resize");
            }
            Program.Log("PASS: direct PaneOpening callback defers mode mutation; authenticated shell navigation and repeated compact/expanded/responsive pane transitions.");
            await EpisodeQuickPlayNativeFixture.VerifyDesktopSidebarToggleAsync(window, nav, presentation);
            var frame = navigation.Frame!;
            var firstSettingsFrame = new TaskCompletionSource<(bool Open, double Offset)>(TaskCreationOptions.RunContinuationsAsynchronously);
            void ObserveSettingsFrame(object? sender, object args)
            {
                if (frame.Content is SettingsPage { IsLoaded: true })
                    firstSettingsFrame.TrySetResult((nav.IsPaneOpen && nav.PaneDisplayMode == NavigationViewPaneDisplayMode.Left,
                        frame.TransformToVisual(root).TransformPoint(new(0, 0)).X));
            }
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += ObserveSettingsFrame;
            try
            {
                Check(navigation.Navigate<SettingsPage>(), "The Settings route was rejected.");
                var (open, offset) = await firstSettingsFrame.Task.WaitAsync(TimeSpan.FromSeconds(4));
                Check(open && !presentation.BrowsingOpen,
                    $"First routed Settings frame still used the compact pane state. Offset={offset}.");
            }
            finally { Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= ObserveSettingsFrame; }
            // WinUI's existing SplitView animation interpolates the content inset
            // even when the first composition frame already has the open state.
            bool HasExpandedInset() => frame.TransformToVisual(root).TransformPoint(new(0, 0)).X >= nav.OpenPaneLength - 1;
            for (var attempt = 0; attempt < 150 && !HasExpandedInset(); attempt++) await Task.Delay(20);
            Check(HasExpandedInset(), "The routed Settings page did not settle to the full desktop sidebar width.");
            Check(navigation.Navigate<Page>(), "The return to browsing was rejected.");
            await WaitForPaneAsync(nav, NavigationViewPaneDisplayMode.LeftCompact, false, "Restore the compact browsing pane after Settings");
            Program.Log("PASS: routed Settings has the expanded pane state at its first frame, settles to the full inset, and restores compact browsing on exit.");
        }
        finally
        {
            if (window != null) { window.Close(); await Task.Delay(120); }
            mainProperty.SetValue(null, previousMain);
            servicesField.SetValue(null, previous);
        }
    }

    private static async Task WaitForPaneAsync(NavigationView nav, NavigationViewPaneDisplayMode mode, bool open, string operation)
    {
        bool Ready() => nav.IsLoaded && nav.IsPaneVisible && nav.PaneDisplayMode == mode && nav.IsPaneOpen == open;
        for (var attempt = 0; attempt < 150 && !Ready(); attempt++) await Task.Delay(20);
        Check(Ready(), $"{operation} did not finish. Expected {mode}, open={open}; saw {nav.PaneDisplayMode}, open={nav.IsPaneOpen}, visible={nav.IsPaneVisible}.");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class Wire : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            object body = path switch
            {
                "/api/v2/settings/contract/capabilities" => new { api_version = 1, manifest_revision = 17, supports_idempotent_writes = true, client_families = new[] { "desktop", "web" }, supports_batched_effective = true, supports_device_rename = true },
                "/api/v2/settings/values/effective" => new { items = new[] {
                    new { key = "catalog.hide_unwatched_episode_images", value = true, source = "profile" },
                    new { key = "catalog.hide_unwatched_episode_overviews", value = true, source = "profile" } } },
                "/api/v2/auth/me" => new { id = "fixture", username = "Fixture", role = "user" },
                _ => new { items = Array.Empty<object>(), settings = Array.Empty<object>(), profiles = Array.Empty<object>(), sections = Array.Empty<object>(), devices = Array.Empty<object>(), providers = Array.Empty<object>() },
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json") });
        }
    }
}
