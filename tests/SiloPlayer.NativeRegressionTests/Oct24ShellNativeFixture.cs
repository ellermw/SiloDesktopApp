using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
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
                await WaitForPaneAsync(nav, state.BrowsingOpen ? NavigationViewPaneDisplayMode.Left : NavigationViewPaneDisplayMode.LeftCompact,
                    state.BrowsingOpen, "Restore the saved desktop pane after navigation and resize");
            }
            Program.Log("PASS: direct PaneOpening callback defers mode mutation; authenticated shell navigation and repeated compact/expanded/responsive pane transitions.");
            await EpisodeQuickPlayNativeFixture.VerifyDesktopSidebarToggleAsync(window, nav, presentation);
            var frame = navigation.Frame!;
            Check(frame.ContentTransitions.Count == 0, "Shell retained its implicit navigation transition.");
            var inner = new Frame();
            navigation.Guard(inner);
            Check(inner.ContentTransitions.Count == 0, "Nested frame retained its implicit navigation transition.");
            // Let the explicit user toggle finish, then sample every rendered frame.
            await Task.Delay(450);
            double Left(FrameworkElement element) => element.TransformToVisual(root).TransformPoint(new(0, 0)).X;
            var start = Left(frame);
            var offsets = new List<double>();
            void Observe(object? sender, object args)
            {
                if (frame.Content is FrameworkElement { IsLoaded: true } page)
                    offsets.Add(Left(page));
            }
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += Observe;
            try
            {
                Check(navigation.Navigate<SettingsPage>(), "The Settings route was rejected.");
                await Task.Delay(500);
                Check(frame.Content is SettingsPage && !nav.IsPaneOpen && !presentation.BrowsingOpen && nav.IsPaneToggleButtonVisible,
                    $"Compact Settings lost the toggle or changed the rail. Page={frame.Content?.GetType().Name}, open={nav.IsPaneOpen}, saved={presentation.BrowsingOpen}, toggle={nav.IsPaneToggleButtonVisible}.");
                var directory = (SettingsPage)frame.Content;
                // A measured desktop goes straight to Playback. Before measurement
                // the responsive page can still be on the overview.
                if (directory.FindName("SettingsOverviewPanel") is FrameworkElement { Visibility: Visibility.Visible } overview)
                {
                    Check(overview.ActualWidth > 0, "The Settings overview had no usable width.");
                    directory.SelectSettingsSection("Playback");
                }
                Check(directory.FindName("SettingsLayoutGrid") is FrameworkElement { Visibility: Visibility.Visible },
                    "The Settings section was not displayed.");
                await Task.Delay(160);
                Check(directory.FindName("SettingsNavigationScroller") is FrameworkElement { Visibility: Visibility.Visible, ActualWidth: > 0 },
                    "Compact Settings section lost its directory.");
                CheckDirectory(directory, primary: true);
                var rebuild = typeof(SettingsPage).GetMethod("BuildSettingsOverview", instance)!;
                var profile = auth.SelectedProfile!;
                profile.IsPrimary = false;
                rebuild.Invoke(directory, null);
                CheckDirectory(directory, primary: false);
                profile.IsPrimary = true;
                rebuild.Invoke(directory, null);
                CheckDirectory(directory, primary: true);

                typeof(SettingsPage).GetMethod("ShowSettingsOverview", instance)!.Invoke(directory, null);
                var search = (TextBox)directory.FindName("SettingsSearchBox");
                search.Text = "bitrate";
                await Task.Delay(100);
                var cards = ((StackPanel)directory.FindName("SettingsOverviewGroups")).Children.OfType<StackPanel>()
                    .SelectMany(group => group.Children.OfType<Grid>()).SelectMany(grid => grid.Children.OfType<Button>());
                var playback = cards.Single(button => Equals(button.Tag, "Playback"));
                Check(playback.Visibility == Visibility.Visible && cards.Any(button => button.Visibility == Visibility.Collapsed),
                    "Overview search did not filter the cards.");
                Invoke(playback);
                await Task.Delay(160);
                Check(directory.ActiveSettingsSection == "Playback" && search.Text.Length == 0, "Opening a result retained the overview query.");
                CheckDirectory(directory, primary: true);
                navigation.GoBackImmediately();
                await Task.Delay(400);
                Check(frame.Content is not SettingsPage, "Back did not leave Settings.");
                navigation.GoForwardImmediately();
                await Task.Delay(400);
                Check(frame.Content is SettingsPage, "Forward did not restore Settings.");
                Check(ReferenceEquals(frame.Content, directory), "Forward did not exercise the cached Settings page.");
                CheckDirectory(directory, primary: true);
                search.Text = "bitrate";
                await Task.Delay(100);
                var clear = (Button)directory.FindName("ClearSettingsSearchButton");
                Check(clear.Visibility == Visibility.Visible && clear.ActualWidth > 0 && search.ActualWidth > 0 &&
                    directory.FindName("LibrariesTab") is Button { Visibility: Visibility.Collapsed }, "Directory search has no visible reset or did not filter.");
                Invoke(clear);
                await Task.Delay(100);
                CheckDirectory(directory, primary: true);
                Check(navigation.Navigate<Page>(), "The return to browsing was rejected.");
                await Task.Delay(400);
            }
            finally { Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Observe; }
            Check(offsets.Count > 0 && offsets.All(x => Math.Abs(x - start) < 1),
                $"Page moved from {start} across {offsets.Count} frames (first offsets {string.Join(",", offsets.Take(8))}).");
            await WaitForPaneAsync(nav, NavigationViewPaneDisplayMode.LeftCompact, false, "Keep the compact pane after Settings");
            Program.Log($"PASS: Settings, Back, Forward and browsing stay at x={start} across {offsets.Count} rendered frames.");

            window.AppWindow.ResizeClient(new(600, 1080));
            await WaitForPaneAsync(nav, NavigationViewPaneDisplayMode.LeftMinimal, false, "Open narrow Settings");
            navigation.GoBackImmediately();
            await Task.Delay(400);
            var settings = (SettingsPage)frame.Content;
            Check(settings.FindName("SettingsOverviewPanel") is FrameworkElement { Visibility: Visibility.Visible },
                "Narrow Settings did not open the overview.");
            ((TextBox)settings.FindName("SettingsSearchBox")).Text = "bitrate";
            await Task.Delay(100);
            settings.SelectSettingsSection("Playback");
            window.AppWindow.ResizeClient(new(1920, 1080));
            await WaitForPaneAsync(nav, NavigationViewPaneDisplayMode.LeftCompact, false, "Restore the compact Settings directory");
            CheckDirectory(settings, primary: true);
            Invoke((Button)settings.FindName("ImportTab"));
            await Task.Delay(100);
            Check(settings.ActiveSettingsSection == "HistoryImport" && settings.FindName("ImportPanel") is FrameworkElement { Visibility: Visibility.Visible },
                "The compact History Import tab did not publish its sidebar section.");
            presentation.BrowsingOpen = true;
            window.RestoreMainPane();
            await WaitForPaneAsync(nav, NavigationViewPaneDisplayMode.Left, true, "Expand before switching shells");
            await Task.Delay(400);
            Check(nav.SelectedItem is NavigationViewItem selected && AutomationProperties.GetName(selected) ==
                settings.SidebarEntries.Single(entry => entry.Section == "HistoryImport").Label, "Expanded Settings lost the History Import selection.");
            Check(navigation.Navigate<Page>(), "Could not leave expanded Settings.");
            await Task.Delay(400);
            var expanded = Left(frame);
            offsets.Clear();
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += Observe;
            try
            {
                // Admin and profile selection both use this shell hide/restore path.
                window.HideMainNavigation();
                await Task.Delay(400);
                var hidden = Left(frame);
                Check(hidden < expanded && offsets.Count > 0 &&
                    offsets.All(x => Math.Abs(x - expanded) < 1 || Math.Abs(x - hidden) < 1),
                    $"Shell slid when hidden between {expanded} and {hidden}: {string.Join(",", offsets.Take(12))}.");
                offsets.Clear();
                window.ShowMainNavigation();
                await Task.Delay(450);
                Check(Math.Abs(Left(frame) - expanded) < 1 && offsets.Count > 0 &&
                    offsets.All(x => Math.Abs(x - expanded) < 1 || Math.Abs(x - hidden) < 1),
                    $"Shell slid on restore: {string.Join(",", offsets.Take(12))}.");
                Program.Log($"PASS: shell switches directly between x={hidden} and {expanded}.");
            }
            finally { Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Observe; }
        }
        finally
        {
            if (window != null) { window.Close(); await Task.Delay(120); }
            mainProperty.SetValue(null, previousMain);
            servicesField.SetValue(null, previous);
        }
    }

    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();

    private static void CheckDirectory(SettingsPage page, bool primary)
    {
        var visible = ((StackPanel)page.FindName("SettingsNavigationGroups")).Children.OfType<StackPanel>()
            .Where(group => group.Visibility == Visibility.Visible).SelectMany(group => group.Children.OfType<Button>())
            .Where(button => button.Visibility == Visibility.Visible).Select(button => (string)button.Tag).ToArray();
        Check(visible.Contains("Sessions") == primary && visible.SequenceEqual(page.SidebarEntries.Select(entry => entry.Section)),
            $"Compact Settings differs from authorized sidebar entries (primary={primary}): {string.Join(",", visible)}");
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
