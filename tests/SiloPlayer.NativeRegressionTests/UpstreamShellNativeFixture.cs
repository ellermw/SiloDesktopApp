using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static class UpstreamShellNativeFixture
{
    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    internal static async Task RunAsync()
    {
        const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
        var servicesField = typeof(App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var mainProperty = typeof(App).GetProperty(nameof(App.MainWindowInstance))!;
        var previous = servicesField.GetValue(null);
        var previousMain = mainProperty.GetValue(null);
        var wire = new Wire();
        using var http = new HttpClient(wire);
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
            .AddTransient<NotificationsViewModel>()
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
            // A resize can land while NavigationView is still settling a pane change. The shell then
            // retries its pane layout 120 ms later, and WinUI refuses tree reads until it settles, so a
            // fixed 140 ms wait raced it (PR 145). Poll the same check instead; it still fails if never true.
            async Task Settled(Func<bool> ready, string failure)
            {
                for (var i = 0; i < 160; i++)
                {
                    try { if (ready()) return; }
                    catch (System.Runtime.InteropServices.COMException) { }
                    await Task.Delay(25);
                }
                Check(ready(), failure);
            }
            var nav = Named<NavigationView>("NavView");
            var loaded = (RoutedEventHandler)typeof(MainWindow).GetMethod("NavView_Loaded", instance)!.CreateDelegate(typeof(RoutedEventHandler), window);
            nav.Loaded -= loaded; // Never run the installed-account startup path in this fixture.
            nav.IsPaneVisible = true; // The fixture identity is already authenticated.
            window.AppWindow.Move(new(-20000, -20000));
            window.AppWindow.ResizeClient(new(1920, 1080)); window.AppWindow.Show(false);
            await Task.Delay(180);
            var navigation = provider.GetRequiredService<NavigationService>();
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "notification-read-all")
            {
                // Attach the authenticated shell subscription without starting the installed-account startup path.
                var key = (string)typeof(MainWindow).GetMethod("GetAuthenticatedShellKey", instance)!.Invoke(window, null)!;
                typeof(MainWindow).GetField("_hydratedShellKey", instance)!.SetValue(window, key);
                typeof(MainWindow).GetMethod("EnsureNotificationSubscription", instance)!.Invoke(window, [key]);
                navigation.Navigate<NotificationsPage>();
                var inbox = (NotificationsPage)navigation.Frame!.Content;
                var badge = Named<InfoBadge>("NotificationUnreadBadge");
                var markAll = (Button)inbox.FindName("MarkAllButton");
                var snapshot = JsonSerializer.SerializeToElement(new[] { new { }, new { }, new { } });
                typeof(MainWindow).GetMethod("OnShellEventSnapshot", instance)!.Invoke(window, ["notifications", snapshot]);
                await Settled(() => badge.Value == 3 && markAll.IsEnabled && inbox.ViewModel.Notifications.Count == 3,
                    "Three unread notifications should enable Mark all read and show a sidebar count of three.");

                var scale = root.XamlRoot.RasterizationScale;
                window.AppWindow.ResizeClient(new((int)Math.Round(1200 * scale), (int)Math.Round(720 * scale)));
                await Settled(() => Math.Abs(root.ActualWidth - 1200) <= 1, "Desktop inbox viewport did not settle.");
                await CheckHeaderActivityAsync(root, inbox, Settled);

                // The first two deliveries were marked on another device. The third is past its cutoff.
                wire.UnreadCount = 1;
                var cutoff = JsonSerializer.SerializeToElement(new { profile_id = "fixture", through_created_at = "2026-12-01T12:00:00Z", through_id = "episode-1" });
                var events = provider.GetRequiredService<EventChannelClient>();
                var received = (Action<string, string, JsonElement>)typeof(EventChannelClient)
                    .GetField("EventReceived", instance)!.GetValue(events)!;
                received("notifications", "notification.read", cutoff);
                await Settled(() => badge.Value == 1 && inbox.ViewModel.UnreadCount == 1,
                    "The sidebar and inbox should both show the one notification beyond the cutoff.");
                Check(NotificationFixtureUi.Row(inbox, "episode-2").Background != null,
                    "The group with the surviving unread episode should still be highlighted.");

                var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(markAll);
                ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
                await Settled(() => wire.UnreadCount == 0 && badge.Visibility == Visibility.Collapsed &&
                    inbox.ViewModel.Notifications.All(item => !item.IsUnread) && markAll.Visibility == Visibility.Collapsed,
                    "Local Mark all read should clear both surfaces without a realtime echo.");
                inbox.UpdateLayout();
                var group = NotificationFixtureUi.Row(inbox, "episode-2");
                var header = NotificationFixtureUi.Named<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(group, "ExpanderHeader");
                Check(group.Background == null && header.Background is Microsoft.UI.Xaml.Media.SolidColorBrush { Color.A: 0 },
                    "A fully read episode group still paints a highlighted row or expander header.");
                Program.Log("PASS: cutoff retains the later arrival, local Mark all read hides the sidebar badge without an echo, and the read group has a transparent header.");

                // Close the inbox so its separate count request cannot consume the injected failure.
                navigation.Navigate(typeof(Page));
                wire.UnreadCount = 3;
                typeof(MainWindow).GetMethod("OnShellEventSnapshot", instance)!.Invoke(window, ["notifications", snapshot]);
                await Settled(() => badge.Value == 3 && badge.Visibility == Visibility.Visible,
                    "The sidebar should show the unread count before testing the retry.");
                var notifications = provider.GetRequiredService<NotificationsApi>();
                await notifications.GetNotificationsAsync();
                wire.FailNextUnreadCount = true;
                await notifications.MarkAllReadAsync();
                await Settled(() => !wire.FailNextUnreadCount && badge.Visibility == Visibility.Collapsed,
                    "The sidebar should recover when its first unread-count request fails after Mark all read.");
                Program.Log("PASS: the sidebar retries a failed unread-count request after Mark all read.");
                return;
            }
            navigation.Navigate(typeof(Page));
            var originalRows = nav.MenuItems.ToArray();
            navigation.Navigate<SettingsPage>(); await Task.Delay(300);
            var page = (SettingsPage)navigation.Frame!.Content;
            // Page changes swap in place: no rise or slide, with or without Windows animation effects.
            var pageTransition = PageTransitionHelper.ForPageChange().GetType();
            Check(pageTransition == typeof(Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo),
                $"Page change transition {pageTransition.Name} moves the incoming page");
            var backStack = navigation.Frame.BackStack;
            Check(backStack.Count > 0 && backStack[backStack.Count - 1].NavigationTransitionInfo?.GetType() == pageTransition,
                $"Page change did not use the shared {pageTransition.Name}");
            Program.Log($"PASS: shell page changes use {pageTransition.Name}.");
            if (Environment.GetEnvironmentVariable("SILO_SHELL_NAVIGATION_ONLY") == "1")
            {
                page.NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
                page.Tag = "retained-navigation-marker";
                var observed = new List<Microsoft.UI.Xaml.Navigation.NavigationEventArgs>();
                navigation.Frame.Navigated += (_, args) => observed.Add(args);
                for (var round = 0; round < 3; round++)
                {
                    navigation.Navigate(typeof(Page));
                    await Task.Delay(60);
                    navigation.GoBack();
                    await Task.Delay(60);
                    Check(ReferenceEquals(navigation.Frame.Content, page), "Back replaced the retained Settings page");
                    Check(Equals(page.Tag, "retained-navigation-marker"), "Back lost retained page state");
                }
                navigation.Navigate(typeof(Page));
                await Task.Delay(60);
                var historyCount = navigation.Frame.BackStack.Count;
                Check(navigation.RefreshCurrentEntry(), "Current-entry refresh was rejected");
                await Task.Delay(60);
                Check(navigation.Frame.BackStack.Count == historyCount, "Refresh added a history entry");
                Check(observed.Count >= 8, "Rapid navigation did not commit the expected routes");
                Check(observed.All(args => args.NavigationTransitionInfo is Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo),
                    "Navigation, Back or refresh used a positional transition");
                var current = (FrameworkElement)navigation.Frame.Content;
                var origin = current.RenderTransform?.TransformPoint(new(0, 0)) ?? new Windows.Foundation.Point(0, 0);
                var unit = current.RenderTransform?.TransformPoint(new(1, 1)) ?? new Windows.Foundation.Point(1, 1);
                Check(origin.X == 0 && origin.Y == 0 && unit.X == 1 && unit.Y == 1 && current.Opacity == 1,
                    $"Incoming page has offset ({origin.X},{origin.Y}), unit ({unit.X},{unit.Y}), opacity {current.Opacity}");
                Program.Log("PASS: rapid navigation, retained-page Back and current-entry refresh stay in place.");
                return;
            }
            Check(Named<FrameworkElement>("SettingsSidebarHeader").Visibility == Visibility.Visible, "Wide Settings did not replace app sidebar");
            Check(page.ActiveSettingsSection == "Playback", "Wide Settings did not default to Playback");
            var search = Named<TextBox>("SettingsSidebarSearch");
            var searchRight = search.TransformToVisual(root).TransformPoint(new(search.ActualWidth, 0)).X;
            Check(searchRight <= nav.OpenPaneLength - 12, "Settings search box extends into the clipped pane edge");
            Check(!nav.MenuItems.Contains(originalRows[0]), "App rows remained beside Settings navigation");
            page.SelectSettingsSection("TitlePages");
            Check(page.ActiveSettingsSection == "TitlePages", "Settings selection did not open Title Pages");
            await MediaParityNativeFixture.CaptureAsync(root, "shell-title-pages-1920.png");
            Named<TextBox>("SettingsSidebarSearch").Text = "metadata language";
            Check(nav.MenuItems.OfType<NavigationViewItem>().Any(item =>
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(item) == "Language & Subtitles"),
                "Settings search lost control keywords");
            Check(window.FocusSettingsSidebarSearch(), "Ctrl K could not target hosted search");
            Named<TextBox>("SettingsSidebarSearch").Text = "";
            window.AppWindow.ResizeClient(new(1080, 1080));
            await Settled(() => Named<FrameworkElement>("SettingsSidebarHeader").Visibility == Visibility.Visible, "1080 viewport incorrectly used narrow Settings");
            await MediaParityNativeFixture.CaptureAsync(root, "shell-title-pages-1080.png");
            window.AppWindow.ResizeClient(new(600, 900));
            await Settled(() => Named<FrameworkElement>("SettingsSidebarHeader").Visibility == Visibility.Collapsed, "Narrow Settings did not restore app sidebar");
            Check(nav.MenuItems.Contains(originalRows[0]), "Original app navigation row identity was lost");
            await MediaParityNativeFixture.CaptureAsync(root, "shell-settings-600.png");
            window.AppWindow.ResizeClient(new(1920, 1080)); await Task.Delay(140);
            navigation.GoBack(); await Task.Delay(100);
            Check(Named<FrameworkElement>("SettingsSidebarHeader").Visibility == Visibility.Collapsed && nav.MenuItems.Contains(originalRows[0]), "Back stranded Settings navigation");

            var player = provider.GetRequiredService<PlayerService>();
            var spoilerPreferences = provider.GetRequiredService<EpisodeSpoilerPreferences>();
            await spoilerPreferences.EnsureLoadedAsync();
            await Task.Delay(80); // Flush preference-change presentation callbacks before opening post-roll.
            Check(spoilerPreferences.HideOverviews, "Fixture did not resolve protected overviews");
            var episode = (EpisodeNavigationState)typeof(PlayerService).GetField("_episodeNavigation", instance)!.GetValue(player)!;
            episode.PrepareFor("current");
            player.SetNextEpisodeHint("current", "next", "Next", "Series", null, "Secret description", played: false);
            Named<FrameworkElement>("PlayingNextOverlay").Visibility = Visibility.Visible;
            typeof(MainWindow).GetField("_playingNextPresentationGeneration", instance)!.SetValue(window, 7L);
            await (Task)typeof(MainWindow).GetMethod("UpdatePlayingNextOverviewAsync", instance)!.Invoke(window, [7L])!;
            Check(Named<TextBlock>("PlayingNextOverviewText").Visibility == Visibility.Collapsed, "Playing Next disclosed protected description");
            player.SetNextEpisodeHint("current", "next", "Next", "Series", null, "Secret description", played: true);
            await (Task)typeof(MainWindow).GetMethod("UpdatePlayingNextOverviewAsync", instance)!.Invoke(window, [7L])!;
            Check(Named<TextBlock>("PlayingNextOverviewText").Text == "Secret description", "Playing Next kept a watched description hidden");
            Named<FrameworkElement>("PlayingNextOverlay").Visibility = Visibility.Collapsed;

            // Playing Next artwork: the hero has its final size before any picture, the picture is fetched while
            // the episode plays, and the poster and its backdrop arrive with the overlay, together.
            player.SetNextEpisodeHint("current", "next", "Next", "Series", "https://shell-fixture.invalid/art/next.png",
                "Secret description", played: true);
            typeof(MainWindow).GetMethod("UpdatePlayingNextLayout", instance)!.Invoke(window, [1920d, 1080d]);
            var hero = Named<FrameworkElement>("PlayingNextHero");
            // Beside the finishing video the next column, and so its hero, is capped at 544 (PlayingNextScreen.tsx).
            Check(hero.Width == 544, $"Playing Next hero had no fixed width before its picture (width {hero.Width})");
            var prepare = (Task)typeof(MainWindow).GetMethod("PreparePlayingNextArtAsync", instance)!.Invoke(window, null)!;
            await prepare;
            Check(prepare.GetType().GetProperty("Result")!.GetValue(prepare) is not null, "Next episode artwork was not prepared during playback");
            var poster = Named<Image>("PlayingNextPoster"); var backdrop = Named<Image>("PlayingNextBackdrop");
            Named<FrameworkElement>("PlayingNextOverlay").Visibility = Visibility.Visible;
            typeof(MainWindow).GetMethod("BeginPlayingNextArt", instance)!.Invoke(window, [true]);
            Check(poster.Source is not null && ReferenceEquals(poster.Source, backdrop.Source),
                "Prepared Playing Next artwork was not placed in the same frame as the overlay");
            for (var i = 0; i < 150 && poster.Opacity < 1; i++) await Task.Delay(20);
            Check(poster.Opacity == 1 && backdrop.Opacity > 0.2 && backdrop.Opacity < 0.25,
                $"Playing Next poster and backdrop did not appear together (poster {poster.Opacity}, backdrop {backdrop.Opacity}, " +
                $"pixels {(poster.Source as Microsoft.UI.Xaml.Media.Imaging.BitmapImage)?.PixelWidth}, hero {hero.ActualWidth}x{hero.ActualHeight}, " +
                $"overlay {Named<FrameworkElement>("PlayingNextOverlay").ActualWidth})");
            Check(ReferenceEquals(poster.OpacityTransition, backdrop.OpacityTransition) || (poster.OpacityTransition is null) == (backdrop.OpacityTransition is null),
                "Playing Next poster and backdrop used different reveals");
            Program.Log($"PASS: Playing Next hero is sized before its art; prepared art shows with the overlay ({(poster.OpacityTransition is null ? "at once" : "faded")}).");
            typeof(MainWindow).GetMethod("ClearPlayingNextArt", instance)!.Invoke(window, null);
            Named<FrameworkElement>("PlayingNextOverlay").Visibility = Visibility.Collapsed;

            // Finished series: On Deck artwork binds inside the ItemsRepeater, and the screen closes by itself
            // as Back does unless the viewer engages with it.
            var overlay = Named<FrameworkElement>("PlayingNextOverlay");
            overlay.Visibility = Visibility.Visible;
            Named<FrameworkElement>("PlayingNextOnDeckSection").Visibility = Visibility.Visible;
            var art = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(2, 2);
            Named<ItemsRepeater>("PlayingNextOnDeckRepeater").ItemsSource = new[]
            {
                new PlayingNextOnDeckItem { ContentId = "deck-1", Title = "Deck", ThumbnailSource = art },
            };
            Named<FrameworkElement>("PlayingNextOnDeckRepeater").UpdateLayout(); await Task.Delay(80);
            var deckImage = FindDescendant<Image>(Named<ItemsRepeater>("PlayingNextOnDeckRepeater"));
            Check(deckImage is not null && ReferenceEquals(deckImage.Source, art), "On Deck card left its artwork unbound");
            var countdown = Named<TextBlock>("PlayingNextFinishedCountdownText");
            var startClose = typeof(MainWindow).GetMethod("StartFinishedAutoClose", instance)!;
            var tick = typeof(MainWindow).GetMethod("PlayingNextTimer_Tick", instance)!;
            var engaged = typeof(MainWindow).GetField("_playingNextEngaged", instance)!;
            var timer = typeof(MainWindow).GetField("_playingNextTimer", instance)!;
            // Only the countdown's own timer may tick it; a retired or foreign sender is ignored.
            void Tick() => tick.Invoke(window, [timer.GetValue(window), null]);
            engaged.SetValue(window, false);
            startClose.Invoke(window, null);
            Check(countdown.Visibility == Visibility.Visible && countdown.Text == "Closing in 10s", "Finished screen did not show its close countdown");
            typeof(MainWindow).GetMethod("CancelFinishedAutoClose", instance)!.Invoke(window, null);
            Check(countdown.Visibility == Visibility.Collapsed && overlay.Visibility == Visibility.Visible, "Engaging did not keep the finished screen open");
            startClose.Invoke(window, null);
            Check(countdown.Visibility == Visibility.Collapsed, "A later end-of-file restarted the countdown after the viewer engaged");
            engaged.SetValue(window, false);
            startClose.Invoke(window, null);
            for (var i = 0; i < 9; i++) Tick();
            Check(overlay.Visibility == Visibility.Visible && countdown.Text == "Closing in 1s", "Finished countdown did not count down");
            Tick();
            Check(overlay.Visibility == Visibility.Collapsed && countdown.Visibility == Visibility.Collapsed, "Finished screen did not close when its countdown ended");
            Program.Log("PASS: finished-series screen binds On Deck artwork, counts down, stays open on engagement and closes as Back.");
            Program.Log("PASS: actual MainWindow Settings sidebar/default/keywords/1080/narrow/Back row preservation and Playing Next spoiler/watched visibility.");
            navigation.Frame.Content = null;
            await Task.Delay(120);
        }
        finally
        {
            if (window != null) { window.Close(); await Task.Delay(120); }
            mainProperty.SetValue(null, previousMain);
            servicesField.SetValue(null, previous);
        }
    }

    private static async Task CheckHeaderActivityAsync(FrameworkElement root, NotificationsPage inbox, Func<Func<bool>, string, Task> settled)
    {
        // Feed the real shell overlay one active task without opening an admin connection.
        var activity = (ServerActivityButton)root.FindName("MainServerActivityButton");
        var active = ServerActivitySnapshot.Empty with { IsActingAdmin = true, Tasks = [new() { Key = "scan", Name = "Scan", State = "running" }] };
        typeof(ServerActivityButton).GetMethod("Render", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(activity, [active]);
        activity.Eligible = true;
        activity.Suppressed = false;
        var preferences = (Button)inbox.FindName("PreferencesButton");
        var title = (TextBlock)inbox.FindName("InboxTitleText");
        var list = (ListView)inbox.FindName("NotificationsList");
        var scroll = FindDescendant<ScrollViewer>(list)!;
        list.Height = 240; // Make the three fixture notifications scroll.
        root.UpdateLayout();
        await settled(() => activity.ActualWidth > 0 && scroll.ScrollableHeight >= 32, "The activity trigger or scrollable inbox did not appear.");
        var trigger = FindDescendant<Button>(activity)!;
        Check(Math.Abs(title.TransformToVisual(inbox).TransformPoint(default).X - 40) <= 1, "Activity moved the inbox title gutter.");
        Button? Hit(double x, double y) => VisualTreeHelper.FindElementsInHostCoordinates(new Windows.Foundation.Point(x, y), root).OfType<Button>().FirstOrDefault();
        foreach (var offset in new[] { 0, 32 })
        {
            scroll.ChangeView(null, offset, null, true);
            await settled(() => Math.Abs(scroll.VerticalOffset - offset) <= 1, $"Inbox did not scroll to {offset}.");
            root.UpdateLayout();
            var action = ScrollbarGutterProbe.Bounds(preferences, root);
            var button = ScrollbarGutterProbe.Bounds(trigger, root);
            Check(activity.IsTriggerShown && activity.CurrentView.TotalActive == 1 && button.Width > 0 && action.Right <= button.Left,
                $"Preferences overlaps Server Activity at scroll {offset}.");
            Check(offset == 0 || action.Top < button.Bottom && action.Bottom > button.Top,
                "The scrolled action must pass alongside the floating trigger.");
            Check(Hit(action.Right - 6, action.Top + action.Height / 2) == preferences && Hit(button.Left + 6, button.Top + button.Height / 2) == trigger,
                $"Header and activity button hit targets must remain separate at scroll {offset}.");
        }
        // A title that would fit only without the reserved corner must push actions to the next row.
        var header = (FrameworkElement)inbox.FindName("HeaderGrid");
        var actions = (FrameworkElement)inbox.FindName("HeaderActions");
        title.MinWidth = header.ActualWidth - actions.ActualWidth - 24;
        root.UpdateLayout();
        var wrapped = ScrollbarGutterProbe.Bounds(preferences, root);
        Check(wrapped.Top >= ScrollbarGutterProbe.Bounds(title, root).Bottom && wrapped.Right <= ScrollbarGutterProbe.Bounds(trigger, root).Left,
            "Wrapped inbox actions must still clear Server Activity.");
        title.MinWidth = 0;
        scroll.ChangeView(null, 0, null, true);
        list.Height = double.NaN;
        activity.Eligible = false;
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class Wire : HttpMessageHandler
    {
        internal int UnreadCount = 3;
        internal bool FailNextUnreadCount;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/api/v2/notifications/read-all")
            {
                UnreadCount = 0;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            if (path == "/api/v2/notifications/unread-count" && FailNextUnreadCount)
            {
                FailNextUnreadCount = false;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            if (path == "/art/next.png")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==")) });
            object body = path switch
            {
                "/api/v2/notifications/unread-count" => new { count = UnreadCount },
                "/api/v2/notifications" => new { read_cutoff = "fixture-cutoff", items = Enumerable.Range(0, 3).Select(i => new {
                    id = $"episode-{i}", type = "episode.available", series_id = i > 0 ? "group" : "other",
                    series_title = i > 0 ? "Grouped series" : "Other series", created_at = $"2026-12-01T12:0{i}:00Z",
                    read_at = i < 3 - UnreadCount ? "2026-12-01T13:00:00Z" : null
                }) },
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
