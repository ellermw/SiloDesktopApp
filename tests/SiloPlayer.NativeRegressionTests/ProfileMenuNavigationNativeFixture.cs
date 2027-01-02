using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using SiloPlayer.Views.Admin;

internal static class ProfileMenuNavigationNativeFixture
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    internal static async Task RunAsync()
    {
        // The app owns one global MainWindow. Run each width in a fresh host
        // rather than constructing multiple application shells in one process.
        var width = int.TryParse(Environment.GetEnvironmentVariable("SILO_PROFILE_MENU_WIDTH"), out var requested) ? requested : 1920;
        await CheckWindow(width);
    }
    private static async Task CheckWindow(int width)
    {
        var servicesField = typeof(App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var mainProperty = typeof(App).GetProperty(nameof(App.MainWindowInstance))!;
        var previous = servicesField.GetValue(null); var previousMain = mainProperty.GetValue(null);
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://profile-menu.fixture.invalid");
        // This AuthService has no credential store. It can only clear synthetic identity.
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("fixture-access", "fixture-refresh", 86400);
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture", Role = "user" });
        auth.SelectProfile("first", profile: new() { Id = "first", Name = "First", IsPrimary = true });
        var local = new SettingsService(Path.Combine(Program.ResultDirectory, "local-" + width));
        var prefs = local.Load(); prefs.SiloCastEnabled = false;
        prefs.TasteSeedDismissedProfileIds.AddRange(["first", "second"]); local.Save(prefs);
        var serviceCollection = new ServiceCollection()
            .AddSingleton(client).AddSingleton(auth).AddSingleton(local).AddSingleton(http)
            .AddSingleton<AdminMonitorAuthority>()
            .AddSingleton<CredentialStore>().AddSingleton<AuthApi>().AddSingleton<SettingsApi>().AddSingleton<CatalogApi>()
            .AddSingleton<RequestsApi>().AddSingleton<NotificationsApi>().AddSingleton<PlaybackApi>().AddSingleton<HistoryImportApi>()
            .AddSingleton<WatchProvidersApi>().AddSingleton<RecommendationsApi>().AddSingleton<CollectionsApi>()
            .AddSingleton<EventChannelClient>().AddSingleton<ThemeService>().AddSingleton<AccessibilityService>()
            .AddSingleton<NavigationService>().AddSingleton<MainViewModel>().AddSingleton<SettingsViewModel>()
            .AddSingleton<ProfileSelectViewModel>().AddSingleton<ServerSelectViewModel>()
            .AddTransient<WatchTogetherJoinViewModel>()
            .AddSingleton<HomeApi>().AddSingleton<HomeViewModel>().AddTransient<LibraryViewModel>()
            .AddSingleton<CardOverlayService>().AddSingleton<UICustomizationService>().AddSingleton<ToastService>()
            .AddSingleton<EpisodeSpoilerPreferences>().AddSingleton<PlayerService>()
            .AddSingleton<SiloPlayer.Services.SiloCast.SiloCastReceiverService>()
            .AddSingleton(new ImageService(Path.Combine(Program.ResultDirectory, "images-" + width)))
            .AddSingleton<ItemDetailPrefetchCache>()
            // Issues: the shell reads the reporting status for its sidebar entry (issues-list drives the answers).
            .AddSingleton(_ => new IssuesApi(client)).AddSingleton(sp => new IssueStatusStore(sp.GetRequiredService<IssuesApi>(), client, auth))
            .AddTransient(sp => new IssuesListViewModel(sp.GetRequiredService<IssuesApi>()))
            .AddTransient<CollectionEditorViewModel>();
        if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "profile-history")
            serviceCollection.AddSingleton<PeopleApi>().AddSingleton(new AdminPageRegistration(AdminRoute.Users, typeof(Page)));
        if (WrappedNativeFixture.ShellSelected)
            serviceCollection.AddSingleton(new SiloPlayer.Core.Services.Wrapped.WrappedInvitations(WrappedApi.For(client), () => WrappedNativeFixture.Season, () => "America/New_York"));
        if (ViewAsShellNativeFixture.Selected)
            serviceCollection.AddSingleton(new AdminPageRegistration(AdminRoute.Users, typeof(Page)));
        if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "grid-columns")
            serviceCollection.AddTransient<WatchlistViewModel>().AddTransient<FavoritesViewModel>().AddTransient<CollectionsViewModel>();
        if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_UPDATES") == "1")
            AppUpdateNativeFixture.Configure(serviceCollection);
        if (LivePageNativeFixture.Selected) LivePageNativeFixture.Configure(serviceCollection);
        await using var provider = serviceCollection.BuildServiceProvider();
        servicesField.SetValue(null, provider); MainWindow? window = null; var fixtureWindowClosed = false;
        var traced = 0;
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> layoutTrace = (_, args) =>
        {
            var stack = args.Exception.StackTrace ?? "";
            if (stack.Contains("SettingsPage.ReflowSettingsShell", StringComparison.Ordinal) && traced++ < 3)
                Program.Log("Settings layout failure: " + args.Exception.GetType().Name + "\n" + stack);
        };
        AppDomain.CurrentDomain.FirstChanceException += layoutTrace;
        try
        {
            window = new MainWindow(); mainProperty.SetValue(null, window);
            window.Closed += (_, _) => fixtureWindowClosed = true;
            var root = (FrameworkElement)window.Content;
            var nav = (NavigationView)root.FindName("NavView");
            nav.Loaded -= (RoutedEventHandler)typeof(MainWindow).GetMethod("NavView_Loaded", Instance)!.CreateDelegate(typeof(RoutedEventHandler), window);
            var navigation = provider.GetRequiredService<NavigationService>();
            var height = int.TryParse(Environment.GetEnvironmentVariable("SILO_NATIVE_PARTY_HEIGHT"), out var partyHeight) ? partyHeight : 1080;
            var x = int.TryParse(Environment.GetEnvironmentVariable("SILO_NATIVE_WINDOW_X"), out var fixtureX) ? fixtureX : -20000;
            var y = int.TryParse(Environment.GetEnvironmentVariable("SILO_NATIVE_WINDOW_Y"), out var fixtureY) ? fixtureY : -20000;
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TRANSPARENT_ON_MONITOR") == "1") TransparentFixtureWindow.Configure(window);
            window.AppWindow.Move(new(x, y)); window.AppWindow.ResizeClient(new(width, height)); window.AppWindow.Show(false);
            await Task.Delay(160); window.RestoreMainPane(); navigation.Navigate<Page>();
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "profile-history")
            {
                await HistoryAsync(window, auth, navigation, wire);
                return;
            }
            if (WrappedNativeFixture.ShellSelected)
            {
                await WrappedNativeFixture.RunShellAsync(window, provider);
                return;
            }
            if (ViewAsShellNativeFixture.Selected)
            {
                await ViewAsShellNativeFixture.RunAsync(window, provider);
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "grid-columns")
            {
                await GridColumnsNativeFixture.RunAsync(window);
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_PROFILE_MENU_CASE") == "header-picture")
            {
                await HeaderPictureAsync(window, auth, wire);
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "audiobook-mini-sidebar")
            {
                await AudiobookMiniBarNarrowNativeFixture.CaptureSidebarAsync(window, provider.GetRequiredService<PlayerService>());
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY")?.StartsWith("sidebar-review-", StringComparison.Ordinal) == true)
            {
                await SidebarReviewNativeFixture.RunAsync(window, provider);
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "sidebar-detached-publication")
            {
                await SidebarPublicationNativeFixture.RunDetachedAsync(window, provider);
                return;
            }
            if (LivePageNativeFixture.Selected)
            {
                await LivePageNativeFixture.RunAsync(window, provider);
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "issues-list")
            {
                await IssuesListNativeFixture.RunSidebarAsync(window, provider);
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "sidebar-publication")
            {
                await SidebarPublicationNativeFixture.RunAsync(window, provider);
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "sidebar-removed-rows")
            {
                await SidebarRemovedRowsNativeFixture.RunAsync(window, provider);
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "sidebar-shortcut-pins")
            {
                await SidebarShortcutPinsNativeFixture.RunAsync(window, provider);
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_UPDATES") == "1")
            {
                await AppUpdateNativeFixture.CheckAsync(window, provider);
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_VOLUME_PERSISTENCE") == "1")
            {
                await VolumePersistenceNativeFixture.RunAsync();
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_ACCESSIBILITY_NAVIGATION") == "1")
            {
                await AccessibilityNavigationNativeFixture.RunAsync(provider, navigation);
                return;
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_WATCH_PARTY_FREEZE") == "1")
            {
                await WatchPartyLayoutNativeFixture.RunAsync(window, navigation);
                return;
            }
            var footer = (Button)root.FindName("ProfileFooterButton");
            var flyout = (Flyout)root.FindName("ProfileFooterFlyout");
            async Task OpenMenu()
            {
                nav.IsPaneVisible = true; nav.IsPaneOpen = true;
                await Until(() => footer.IsLoaded && footer.XamlRoot != null);
                // Let the previous flyout close animation and deferred Hide,
                // plus sidebar reparenting, finish before opening it again.
                await Task.Delay(250); root.UpdateLayout();
                flyout.ShowAt(footer);
                await Until(() => flyout.Content is FrameworkElement { IsLoaded: true } &&
                    Descendants<Button>((DependencyObject)flyout.Content).Any(button => button.IsLoaded &&
                        Descendants<TextBlock>(button).Any(text => text.Text == "Settings")));
            }
            var shellKey = (string)typeof(MainWindow).GetMethod("GetAuthenticatedShellKey", Instance)!.Invoke(window, null)!;
            typeof(MainWindow).GetField("_hydratedShellKey", Instance)!.SetValue(window, shellKey);
            async Task Limits(int count, int? maximum, bool pin, bool expected)
            {
                wire.ProfileCount = count; wire.Maximum = maximum; wire.PrimaryPin = pin;
                await (Task)typeof(MainWindow).GetMethod("LoadProfileNameAsync", Instance)!.Invoke(window, ["first", shellKey, CancellationToken.None])!;
                await Until(() => (((Button)root.FindName("ProfileSwitchButton")).Visibility == Visibility.Visible) == expected);
                if (!((Button)root.FindName("SettingsSidebarProfile")).IsEnabled)
                    throw new InvalidOperationException("Settings sidebar must keep profile management reachable regardless of switch policy.");
            }
            await Limits(1, 1, false, false);
            // Opening the menu reads the household again; the item must not come and go under the pointer.
            var reread = (Task)typeof(MainWindow).GetMethod("LoadProfileNameAsync", Instance)!.Invoke(window, ["first", shellKey, CancellationToken.None])!;
            if (((Button)root.FindName("ProfileSwitchButton")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Reading the household again offered Switch Profile before it had an answer.");
            await reread;
            wire.FailProfiles = true;
            await (Task)typeof(MainWindow).GetMethod("LoadProfileNameAsync", Instance)!.Invoke(window, ["first", shellKey, CancellationToken.None])!;
            if (((Button)root.FindName("ProfileSwitchButton")).Visibility != Visibility.Visible || !((Button)root.FindName("SettingsSidebarProfile")).IsEnabled)
                throw new InvalidOperationException("A failed household refresh retained the previous hidden switch state.");
            wire.FailProfiles = false;
            await Limits(1, 1, false, false);
            wire.ProfileCount = 0;
            await (Task)typeof(MainWindow).GetMethod("LoadProfileNameAsync", Instance)!.Invoke(window, ["first", shellKey, CancellationToken.None])!;
            if (((Button)root.FindName("ProfileSwitchButton")).Visibility != Visibility.Visible || !((Button)root.FindName("SettingsSidebarProfile")).IsEnabled)
                throw new InvalidOperationException("An unresolved profile retained the previous household's hidden switch state.");
            await Limits(1, 1, true, true);
            await Limits(2, 2, false, true);
            await Limits(1, null, false, true);
            await Limits(2, null, false, true);
            Program.Log("PASS native shell profile switch: one-slot suppression, PIN escape, several at limit, missing limit and sidebar action.");
            // The gutter check below moves the menu's content into the window and back for its capture, after which FindName no longer
            // reaches the flyout's named buttons: the later steps use these references.
            var switchButton = (Button)root.FindName("ProfileSwitchButton"); var logoutButton = (Button)root.FindName("ProfileLogoutButton");
            // Scrollbar gutter: the profile menu's height follows the window. It fits a full-height window with no gutter and scrolls in a
            // 240px one with its rows clear of the bar, at default and Extra Large text.
            {
                var menuScroller = (ScrollViewer)root.FindName("ProfileMenuScroller");
                await OpenMenu(); await Task.Delay(250);
                ScrollbarGutterSurfaces.Fits(menuScroller, 0, $"Profile menu, {width}x{height}");
                flyout.Hide(); await Task.Delay(300);
                window.AppWindow.ResizeClient(new(width, 240)); await Task.Delay(400); root.UpdateLayout();
                await ScrollbarGutterSurfaces.FlyoutAsync(flyout, OpenMenu, (Panel)root.FindName("RootGrid"), $"Profile menu, {width}x240", "gutter-profile-menu");
                window.AppWindow.ResizeClient(new(width, height)); await Task.Delay(400); root.UpdateLayout();
                menuScroller.ChangeView(null, 0, null, true);
            }
            await OpenMenu();
            var settings = Descendants<Button>((DependencyObject)flyout.Content)
                .Single(button => Descendants<TextBlock>(button).Any(text => text.Text == "Settings"));
            Program.Log($"Before Settings click at {width}: Frame.Width={navigation.Frame!.Width}, Frame.ActualWidth={navigation.Frame.ActualWidth}.");
            Click(settings);
            await Until(() => navigation.Frame.Content is SettingsPage page && page.IsLoaded);
            var settingsPage = (SettingsPage)navigation.Frame.Content;
            var heading = Descendants<TextBlock>((DependencyObject)settingsPage.FindName("SettingsHeaderGrid")).First();
            if (!double.IsFinite(heading.FontSize)) throw new InvalidOperationException("Settings produced an invalid heading font size.");
            if (width >= 1024 && !ReferenceEquals(typeof(MainWindow).GetField("_settingsSidebarPage", Instance)!.GetValue(window), settingsPage))
                throw new InvalidOperationException("Settings failed to attach its shell sidebar.");
            // Leave Settings through real frame navigation. This detaches the page
            // during layout and exercises the second stack in the installed log.
            navigation.Navigate<LibraryPage>(new LibraryPage.NavigationArgs(new Library { Id = 901, Name = "Fixture library", Type = "movie" }, "Library"));
            await Until(() => navigation.Frame.Content is LibraryPage library && library.ViewModel.Items.Count == 1 && !library.ViewModel.IsLoading);
            navigation.Navigate<HomePage>();
            await Until(() => navigation.Frame.Content is HomePage home && home.IsLoaded && !home.ViewModel.IsLoading && home.ViewModel.Sections.Any(section => section.Items.Count > 0));
            Program.Log($"PASS: {width}px Settings opened and Library/Home loaded populated data after leaving Settings.");
            await CheckAdminPlaybackCompletion(window, navigation, auth, width, height);
            await OpenMenu(); Click(switchButton);
            await Until(() => navigation.Frame.Content is ProfileSelectPage profiles && profiles.ViewModel.Profiles.Count == 2 && !profiles.ViewModel.IsLoading);
            var profilesPage = (ProfileSelectPage)navigation.Frame.Content;
            await Until(() => profilesPage.IsLoaded && Descendants<Button>(profilesPage).Any(button => button.Tag is Profile profile && profile.Id == "second"));
            Click(Descendants<Button>(profilesPage).Single(button => button.Tag is Profile profile && profile.Id == "second"));
            await Until(() => auth.SelectedProfileId == "second" && navigation.Frame.Content is HomePage home && home.IsLoaded && !home.ViewModel.IsLoading && home.ViewModel.Sections.Any(section => section.Items.Count > 0));
            await OpenMenu(); Click(logoutButton);
            await Until(() => navigation.Frame.Content is ServerSelectPage && !auth.IsLoggedIn && wire.Logouts == 1);
            Program.Log($"PASS: {width}px actual profile popup Settings, Library and Home return, Switch Profile/reselection and Logout all reach their destinations.");
        }
        finally
        {
            if (window != null) { if (!fixtureWindowClosed) window.Close(); await Task.Delay(250); }
            AppDomain.CurrentDomain.FirstChanceException -= layoutTrace;
            mainProperty.SetValue(null, previousMain); servicesField.SetValue(null, previous);
        }
    }
    private static async Task CheckAdminPlaybackCompletion(MainWindow window, NavigationService navigation, AuthService auth, int originalWidth, int height)
    {
        var root = (FrameworkElement)window.Content;
        var nav = (NavigationView)root.FindName("NavView");
        var header = (FrameworkElement)root.FindName("MobileShellHeader");
        var footer = (Button)root.FindName("AdminFooterButton");
        var stateChanged = typeof(MainWindow).GetMethod("OnPlayerStateChanged", Instance)!;
        // Exercise the real shell callbacks with synthetic player states; no
        // decoder, live session or Admin API is needed for pane ownership.
        void State(PlayerState state) => stateChanged.Invoke(window, [state]);
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture", Role = "admin" });
        await Until(() => footer.Visibility == Visibility.Visible);
        foreach (var width in new[] { 1280, 800 })
        {
            window.AppWindow.ResizeClient(new(width, height));
            await Until(() => (bool)typeof(MainWindow).GetField("_isNarrowShell", Instance)!.GetValue(window)! == (width < 1024));
            await Task.Delay(300);
            State(PlayerState.Minimized);
            nav.IsPaneOpen = true;
            await Task.Delay(300);
            // Narrow entry closes the drawer immediately before Frame.Navigated.
            Click(footer);
            await Until(() => navigation.Frame!.Content is AdminShellPage && !nav.IsPaneVisible && !nav.IsPaneOpen);
            var reopened = false;
            var token = nav.RegisterPropertyChangedCallback(NavigationView.IsPaneVisibleProperty, (_, _) => reopened |= nav.IsPaneVisible);
            try
            {
                State(PlayerState.Idle); // mini playback stopped / reached EOF
                State(PlayerState.PictureInPicture);
                State(PlayerState.Minimized);
                State(PlayerState.Idle);
                await Task.Delay(400);
                if (reopened || nav.IsPaneVisible || header.Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException($"{width}px Admin playback completion reopened app navigation.");
            }
            finally { nav.UnregisterPropertyChangedCallback(NavigationView.IsPaneVisibleProperty, token); }
            navigation.Navigate<Page>();
            await Until(() => navigation.Frame!.Content is Page and not AdminShellPage && nav.IsPaneVisible);
            await Task.Delay(300);
            if (!nav.IsPaneVisible) throw new InvalidOperationException("An Admin hide retry hid the returned app shell.");
            Program.Log($"PASS: {width}px Admin footer entry and mini-to-idle shell callbacks keep navigation hidden without a visible-pane pulse.");
        }
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture", Role = "user" });
        window.AppWindow.ResizeClient(new(originalWidth, height));
        await Until(() => (bool)typeof(MainWindow).GetField("_isNarrowShell", Instance)!.GetValue(window)! == (originalWidth < 1024));
        await Task.Delay(300);
    }

    /// <summary>The narrow header's profile button draws the profile's picture as the wide header does, and its initial without one.</summary>
    private static async Task HeaderPictureAsync(MainWindow window, AuthService auth, Wire wire)
    {
        var root = (FrameworkElement)window.Content;
        var button = (Button)root.FindName("MobileProfileButton");
        var face = (Microsoft.UI.Xaml.Shapes.Ellipse)root.FindName("MobileProfileAvatarImage");
        var wide = (Microsoft.UI.Xaml.Shapes.Ellipse)root.FindName("ProfileAvatarImage");
        var apply = typeof(MainWindow).GetMethod("ApplyProfileAvatarAsync", Instance)!;
        ((TextBlock)root.FindName("MobileProfileInitialText")).Text = "F";
        await Task.Delay(300);
        if (button.ActualWidth <= 0) throw new InvalidOperationException("The narrow header is not shown at this width.");
        const string pictures = "https://profile-menu.fixture.invalid/fixture-pictures/";
        await (Task)apply.Invoke(window, [pictures + "first.png"])!;
        await Until(() => face.Visibility == Visibility.Visible && ProfilePictureProbe.Opened(face));
        await MediaParityNativeFixture.CaptureAsync(button, "header-profile-picture.png");
        await MediaParityNativeFixture.CaptureAsync((FrameworkElement)root.FindName("MobileShellHeader"), "header-picture.png");
        await (Task)apply.Invoke(window, [pictures + "missing.png"])!;
        await Task.Delay(400);
        if (face.Visibility != Visibility.Collapsed || wide.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("A picture that cannot be had leaves another profile's picture in the header.");
        await MediaParityNativeFixture.CaptureAsync(button, "header-profile-initial.png");
        await MediaParityNativeFixture.CaptureAsync((FrameworkElement)root.FindName("MobileShellHeader"), "header-initial.png");

        var menu = (Microsoft.UI.Xaml.Shapes.Ellipse)root.FindName("ProfileDropdownAvatarImage");
        void CheckCleared()
        {
            if (new[] { face, wide, menu }.Any(image => image.Visibility != Visibility.Collapsed || image.Fill is ImageBrush { ImageSource: not null }))
                throw new InvalidOperationException("A retired profile picture remains in the shell.");
        }
        await (Task)apply.Invoke(window, [pictures + "first.png"])!;
        await Until(() => ProfilePictureProbe.Opened(face));
        window.HideMainNavigation();
        CheckCleared();

        // Re-enter First without a household result that could replace the held picture.
        wire.ProfileCount = 0;
        window.ShowMainNavigation();
        var pending = (Task)apply.Invoke(window, [pictures + $"held-{Guid.NewGuid():N}.png"])!;
        try
        {
            await Until(() => wire.PictureStarted.Task.IsCompleted);
            window.HideMainNavigation();
            wire.FailProfiles = true;
            auth.SelectProfile("second", profile: new() { Id = "second", Name = "Second" });
            window.ShowMainNavigation();
            CheckCleared();
            if (new[] { "MobileProfileInitialText", "ProfileInitialText", "ProfileDropdownInitial" }.Any(name => ((TextBlock)root.FindName(name)).Text != "S"))
                throw new InvalidOperationException("The new shell did not immediately show Second's initial.");
            await Until(() => wire.HouseholdFailed.Task.IsCompleted);
        }
        finally { wire.ReleasePicture.TrySetResult(); }
        await pending;
        CheckCleared();
        Program.Log("PASS: the narrow header draws the profile's picture, and the initial when it cannot be had.");
    }
    private static void Click(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static async Task Until(Func<bool> ready)
    { for (var i = 0; i < 240 && !ready(); i++) await Task.Delay(25); if (!ready()) throw new InvalidOperationException("Profile menu navigation failed to reach its destination."); }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i); if (child is T match) yield return match;
            foreach (var next in Descendants<T>(child)) yield return next;
        }
    }
    /// <summary>Official #6668: Back and Forward belong to the person the pages were shown to. Drives the real
    /// shell through a same-person refresh, a profile switch, an account switch, a cleared profile and sign-out.</summary>
    private static async Task HistoryAsync(MainWindow window, AuthService auth, NavigationService navigation, Wire wire)
    {
        var frame = (Frame)((FrameworkElement)window.Content).FindName("ContentFrame");
        string Stacks() => $"back=[{string.Join(",", frame.BackStack.Select(entry => entry.SourcePageType.Name))}] forward={frame.ForwardStack.Count} on {frame.Content?.GetType().Name}";
        void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException($"Profile history: {message}; {Stacks()}");
        }
        bool ShellBack() => (bool)typeof(MainWindow).GetMethod("TryHandleShellBack", Instance)!.Invoke(window, null)!;
        async Task Enter()
        {
            Require(window.TryEnterAuthenticatedPage(typeof(HomePage), null, out var failure), "Home must open: " + failure?.Message);
            await Task.Delay(200);
        }
        async Task Visit<TPage>(object? parameter = null) where TPage : Page
        {
            Require(navigation.Navigate<TPage>(parameter), typeof(TPage).Name + " must open");
            await Task.Delay(200);
        }
        ContentDialog? OpenDialog() => VisualTreeHelper.GetOpenPopupsForXamlRoot(frame.XamlRoot)
            .SelectMany(popup => new[] { popup.Child }.Concat(Descendants<DependencyObject>(popup.Child))).OfType<ContentDialog>().FirstOrDefault();
        async Task CheckShortcut(string expected, string query)
        {
            Task Toggle() => (Task)typeof(MainWindow).GetMethod("ToggleGlobalSearchAsync", Instance)!.Invoke(window, null)!;
            var shown = Toggle();
            await Until(() => OpenDialog() is SiloPlayer.Controls.GlobalSearchDialog { IsLoaded: true });
            var palette = (SiloPlayer.Controls.GlobalSearchDialog)OpenDialog()!;
            var input = (TextBox)palette.FindName("SearchBox");
            await Until(() => input.IsLoaded && input.Text == expected);
            Require(palette.InitialQuery == expected, "Ctrl+K must restore only this person's query");
            input.Text = query;
            await Toggle();
            await shown;
        }

        await Enter();
        var firstHome = frame.Content;
        await CheckShortcut("", "private-search");
        await CheckShortcut("private-search", "private-search");
        await Visit<SettingsPage>();
        Require(navigation.CanGoBack && frame.BackStack.Count > 0, "the first profile must have history");
        var held = frame.BackStack.Count;

        // The same person again (a renewed PIN grant, a re-read account): nothing is dropped.
        auth.SelectProfile("first", profile: new() { Id = "first", Name = "First", IsPrimary = true });
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture renamed", Role = "user" });
        await Task.Delay(200);
        Require(frame.BackStack.Count == held && navigation.CanGoBack, "a refresh of the same person must keep the history");

        // The picker, then another profile, as ProfileSelectPage does it.
        await Visit<ProfileSelectPage>("switch");
        Require(navigation.CanGoBack, "opening the picker must not drop anything by itself");
        auth.SelectProfile("second", profile: new() { Id = "second", Name = "Second" });
        await Enter();
        Require(frame.BackStack.Count == 0 && frame.ForwardStack.Count == 0 && !navigation.CanGoBack && !ShellBack(),
            "Back must be empty after a profile switch");
        Require(!ReferenceEquals(frame.Content, firstHome), "the first profile's kept Home must be dropped");
        await CheckShortcut("", "");
        Program.Log("PASS: Ctrl+K remembers a query only for the profile that entered it.");
        Program.Log("PASS: a profile switch leaves nothing behind Back and no kept page of the last profile.");

        // Another account on the same page stack.
        var secondHome = frame.Content;
        await Visit<SettingsPage>();
        await Visit<HomePage>();
        Require(ReferenceEquals(frame.Content, secondHome) || navigation.CanGoBack, "the second profile has its own history");
        await Visit<SettingsPage>();
        auth.SetCurrentUser(new() { Id = "other", Username = "Other", Role = "user" });
        await Task.Delay(200);
        Require(frame.BackStack.Count == 0 && !navigation.CanGoBack, "Back must be empty after an account switch");
        await Visit<HomePage>();
        Require(!ReferenceEquals(frame.Content, secondHome), "the previous account's kept Home must be dropped");
        Program.Log("PASS: an account switch drops the history and kept pages.");

        // The profile is cleared (PIN verification required): Back waits, and the same person gets it back.
        await Visit<SettingsPage>();
        auth.ClearSelectedProfile();
        await Task.Delay(400);
        Require(!navigation.CanGoBack && !ShellBack(), "Back must wait while no profile is chosen");
        auth.SelectProfile("second", profile: new() { Id = "second", Name = "Second" });
        await Task.Delay(200);
        Require(navigation.CanGoBack && frame.BackStack.Count > 0, "the same person must get the history back");
        Program.Log("PASS: with no profile chosen Back waits, and the same person gets the history back.");

        // A caller that goes to the Frame itself is held to the same rule, Forward included.
        await Visit<SettingsPage>();
        navigation.GoBack();
        await Task.Delay(300);
        Require(frame.ForwardStack.Count > 0 && navigation.CanGoForward, "Forward must be populated");
        auth.ClearSelectedProfile();
        await Task.Delay(400);
        var shown = frame.Content;
        navigation.GoForwardImmediately();
        if (frame.CanGoForward) frame.GoForward();
        if (frame.CanGoBack) frame.GoBack();
        await Task.Delay(300);
        Require(ReferenceEquals(frame.Content, shown) && !navigation.CanGoForward, "no caller may go Back or Forward with no profile chosen");
        auth.SelectProfile("second", profile: new() { Id = "second", Name = "Second" });
        await Task.Delay(200);
        Require(navigation.CanGoForward, "the same person must get Forward back");
        Program.Log("PASS: direct Back and Forward calls are cancelled while the history is not the current person's.");

        // A cancelled navigation makes the Frame refuse stack edits; the owner then changes.
        await Enter();
        await Visit<SettingsPage>();
        Require(frame.BackStack.Count > 0, "history before the cancelled navigation");
        NavigatingCancelEventHandler cancel = (_, args) => args.Cancel = true;
        frame.Navigating += cancel;
        navigation.Navigate<HomePage>();
        frame.Navigating -= cancel;
        await Task.Delay(200);
        var pending = typeof(NavigationService).GetField("_purgePending", Instance)!;
        var onScreen = frame.Content;
        auth.SelectProfile("third", profile: new() { Id = "third", Name = "Third" });
        var refused = (bool)pending.GetValue(navigation)!;
        Program.Log($"INFO: profile history, stack edit refused after the cancelled navigation: {refused}; {Stacks()}");
        if (refused)
        {
            Require(!navigation.CanGoBack && !navigation.CanGoForward, "Back and Forward must stay closed while the purge is pending");
            navigation.GoBackImmediately();
            if (frame.CanGoBack) frame.GoBack();
            Require(ReferenceEquals(frame.Content, onScreen), "Back must not commit the previous person's page");
        }
        Require(!navigation.CanGoBack && !ShellBack(), "Back must be closed after the switch");
        await Visit<HomePage>();
        Require(frame.BackStack.Count == 0 && frame.ForwardStack.Count == 0 && !(bool)pending.GetValue(navigation)!,
            "the next navigation must clear both stacks");
        Require(refused, "the case no longer reaches the refused stack edit");
        Program.Log("PASS: a refused stack edit keeps Back closed until a navigation has cleared both stacks.");

        async Task<CollectionEditorPage> DirtyEditor()
        {
            await Visit<CollectionEditorPage>(new CollectionEditorNavigationArgs("manual"));
            var page = (CollectionEditorPage)frame.Content;
            var baseline = typeof(CollectionEditorPage).GetField("_draftBaseline", Instance)!;
            await Until(() => baseline.GetValue(page) != null);
            page.ViewModel.Name = "Private draft";
            return page;
        }
        void OpenPrivateCollection() => navigation.Navigate<CollectionBrowsePage>(new CollectionBrowsePage.NavArgs
            { CollectionId = "private", Title = "Private collection", IsUserCollection = true });
        var openedCollection = false;
        frame.Navigated += (_, args) => openedCollection |= args.Content is CollectionBrowsePage;

        // The profile expires while a dirty collection editor asks about its draft: Discard must not replay the Back.
        await Visit<SettingsPage>();
        var editor = await DirtyEditor();
        navigation.GoBack();
        await Until(() => NativeDialogs.IsRealized(OpenDialog()));
        var dialog = OpenDialog()!;
        auth.ClearSelectedProfile();
        await Task.Delay(400);
        Require(ReferenceEquals(frame.Content, editor), "the dirty editor holds the picker while its question is open");
        Require(editor.Visibility == Visibility.Collapsed, "the expired profile's draft must already be hidden");
        await Until(() => Descendants<Button>(dialog).Any(button => button.Name == "PrimaryButton"));
        ((IInvokeProvider)new ButtonAutomationPeer(Descendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"))
            .GetPattern(PatternInterface.Invoke)).Invoke();
        await Until(() => frame.Content is ProfileSelectPage);
        Require(!navigation.CanGoBack && !ShellBack(), "the picker must not lead back to the old pages");
        Program.Log("PASS: confirming a discard after the profile expired goes to the picker, not back.");
        auth.SelectProfile("third", profile: new() { Id = "third", Name = "Third" });
        await Task.Delay(200);

        await Enter();
        editor = await DirtyEditor();
        OpenPrivateCollection();
        await Until(() => NativeDialogs.IsRealized(OpenDialog()));
        dialog = OpenDialog()!;
        auth.ClearSelectedProfile();
        await Until(() => editor.Visibility == Visibility.Collapsed && Descendants<Button>(dialog).Any(b => b.Name == "PrimaryButton"));
        Click(Descendants<Button>(dialog).Single(b => b.Name == "PrimaryButton"));
        await Until(() => frame.Content is ProfileSelectPage);
        Require(!openedCollection && !navigation.CanGoBack && !ShellBack(), "Discard must not replay a private New route after expiry");
        auth.SelectProfile("third", profile: new() { Id = "third", Name = "Third" });
        await Task.Delay(200);

        // Signing out: nothing of theirs stays behind the sign-in pages.
        await Enter();
        await Visit<SettingsPage>();
        await auth.LogoutAsync();
        for (var i = 0; i < 100 && frame.Content is not ServerSelectPage; i++) await Task.Delay(30);
        await Task.Delay(200);
        Require(frame.Content is ServerSelectPage && frame.BackStack.Count == 0 && !navigation.CanGoBack && !ShellBack(),
            "Back must be empty after signing out");
        Program.Log("PASS: signing out drops the history.");

        async Task SignIn(string role = "user")
        {
            auth.SetTokens("fixture-access", "fixture-refresh", 86400);
            auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture", Role = role });
            auth.SelectProfile("first", profile: new() { Id = "first", Name = "First", IsPrimary = true });
            await Enter();
        }

        // The nested frame must not inherit either stack or the current filter, even if both users are admins.
        await SignIn("admin");
        await Visit<AdminShellPage>();
        var admin = (AdminShellPage)frame.Content;
        Frame Inner() => (Frame)typeof(AdminShellPage).GetField("_frame", Instance)!.GetValue(admin)!;
        admin.Navigate(new(AdminRoute.Users, new Dictionary<string, string> { ["q"] = "private-filter" }));
        await Until(() => admin.CurrentRoute == AdminRoute.Users);
        admin.Navigate(new(AdminRoute.Dashboard));
        await Until(() => admin.CurrentRoute == AdminRoute.Dashboard);
        Require(admin.TryGoBack(), "Admin Back must work for the original owner");
        await Until(() => admin.CurrentRequest.Get("q") == "private-filter" && Inner().CanGoBack && Inner().CanGoForward);
        auth.SetCurrentUser(new() { Id = "other", Username = "Other", Role = "admin" });
        await Until(() => admin.CurrentRoute == AdminRoute.Dashboard && Inner().Content is AdminDashboardPage);
        Require(ReferenceEquals(frame.Content, admin) && !Inner().CanGoBack && !Inner().CanGoForward && !admin.TryGoBack(),
            "the replacement admin must start at a clean Dashboard");
        await Visit<HomePage>();
        await auth.LogoutAsync();
        await Until(() => frame.Content is ServerSelectPage);

        foreach (var scenario in new[] { "dirty", "cancel", "new", "delete", "saving" })
        {
            await SignIn();
            editor = await DirtyEditor();
            Task? save = null;
            if (scenario == "saving")
            {
                editor.ViewModel.Description = "Requires a second write";
                wire.HoldCreate = true;
                save = editor.ViewModel.SaveCommand.ExecuteAsync(null);
                await Until(() => wire.CreateStarted.Task.IsCompleted);
                Require(editor.ViewModel.IsSaving, "the create request must still be in flight");
            }
            else if (scenario == "delete")
            {
                typeof(CollectionEditorPage).GetMethod("DeleteCollection_Click", Instance)!.Invoke(editor, [editor, null]);
                await Until(() => NativeDialogs.IsRealized(OpenDialog()));
            }
            else if (scenario is "cancel" or "new")
            {
                OpenPrivateCollection();
                await Until(() => OpenDialog() is { } prompt && Descendants<Button>(prompt).Any(b => b.Name == "CloseButton"));
                if (scenario == "cancel") Click(Descendants<Button>(OpenDialog()!).Single(b => b.Name == "CloseButton"));
            }
            auth.Logout();
            await Until(() => frame.Content is ServerSelectPage && OpenDialog() == null);
            Require(!openedCollection && frame.BackStack.Count == 0 && frame.ForwardStack.Count == 0 && !ShellBack(),
                $"sign-out must retire the {scenario} editor and its dialogs");
            if (save != null)
            {
                await SignIn();
                wire.ReleaseCreate.TrySetResult();
                await save;
                Require(wire.FollowUps == 0 && editor.ViewModel.CollectionId == null && frame.Content is HomePage,
                    "a retired create must not continue saving or navigating in the new session");
            }
            Program.Log($"PASS: sign-out retires the collection editor ({scenario}).");
        }
    }

    private sealed class Wire : HttpMessageHandler
    {
        internal int Logouts, ProfileCount = 2;
        internal bool HoldCreate;
        internal int FollowUps;
        internal readonly TaskCompletionSource CreateStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseCreate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private async Task<HttpResponseMessage> HoldCreateAsync()
        {
            CreateStarted.TrySetResult();
            await ReleaseCreate.Task.ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(
                """{"id":"held-create","name":"Private draft","collection_type":"manual","creator_profile_id":"first"}""",
                System.Text.Encoding.UTF8, "application/json") };
        }
        internal int? Maximum;
        internal bool PrimaryPin, FailProfiles;
        internal readonly TaskCompletionSource PictureStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleasePicture = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource HouseholdFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private async Task<HttpResponseMessage> HoldPictureAsync(HttpRequestMessage request)
        {
            PictureStarted.TrySetResult();
            await ReleasePicture.Task.ConfigureAwait(false);
            return ProfilePictureProbe.Answer(request)!;
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            ViewAsShellNativeFixture.Selected && await ViewAsShellNativeFixture.RespondAsync(request) is { } answer ? answer
                : WrappedNativeFixture.ShellSelected && await WrappedNativeFixture.ShellWire.AnswerAsync(request) is { } wrapped ? wrapped : await RespondAsync(request, ct);
        private Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.Host != "profile-menu.fixture.invalid") throw new InvalidOperationException("External network access blocked.");
            var path = request.RequestUri.AbsolutePath;
            if (HoldCreate && path == "/api/v2/collections" && request.Method == HttpMethod.Post) return HoldCreateAsync();
            if (path.StartsWith("/api/v2/collections/held-create", StringComparison.Ordinal)) Interlocked.Increment(ref FollowUps);
            if (path.StartsWith("/fixture-pictures/held-", StringComparison.Ordinal)) return HoldPictureAsync(request);
            if (LivePageNativeFixture.Selected && LivePageNativeFixture.RespondAsync(request, ct) is { } live) return live;
            if (ProfilePictureProbe.Answer(request) is { } picture) return Task.FromResult(picture);
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "grid-columns" && GridColumnsNativeFixture.RespondAsync(request) is { } grid)
                return grid;
            if (path == "/api/v2/profiles" && FailProfiles)
            {
                HouseholdFailed.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") });
            }
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "issues-list" && path.StartsWith("/api/v2/issues", StringComparison.Ordinal))
                return IssuesListNativeFixture.RespondSidebarAsync(request, ct);
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY")?.StartsWith("sidebar-review-", StringComparison.Ordinal) == true)
                return SidebarReviewNativeFixture.RespondAsync(request, ct);
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") is "sidebar-publication" or "sidebar-detached-publication")
                return SidebarPublicationNativeFixture.RespondAsync(request, ct);
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "sidebar-removed-rows")
                return SidebarRemovedRowsNativeFixture.RespondAsync(request, ct);
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "sidebar-shortcut-pins")
                return SidebarShortcutPinsNativeFixture.RespondAsync(request, ct);
            if (path == "/api/v2/auth/logout") Logouts++;
            var partyProbe = Environment.GetEnvironmentVariable("SILO_NATIVE_WATCH_PARTY_FREEZE") == "1";
            var itemCount = partyProbe ? 100 : 1;
            var items = Enumerable.Range(0, itemCount).Select(index => new
            {
                content_id = index == 0 ? "fixture-movie" : "fixture-movie-" + index, type = "movie", title = index == 0 ? "Fixture movie" : "Fixture movie " + index
            }).ToArray();
            object body = path switch
            {
                "/api/v2/auth/me" => new { id = "fixture", username = "Fixture", role = "user" },
                "/api/v2/profiles" => new { items = new object[] { new { id = "first", name = "First", is_primary = true, has_pin = PrimaryPin }, new { id = "second", name = "Second", is_primary = false, has_pin = false } }.Take(ProfileCount), max_profiles = Maximum },
                "/api/v2/settings/contract/capabilities" => new { api_version = 1, manifest_revision = 22, client_families = new[] { "desktop", "web" }, supports_batched_effective = true },
                "/api/v2/user/libraries" => new { items = new[] { new { id = "901", name = "Fixture library", type = "movie" } } },
                "/api/v2/settings/values/effective" when request.RequestUri.Query.Contains("ui.disabled_library_ids")
                    => new { items = new[] { new { key = "ui.disabled_library_ids", value = Array.Empty<int>() } } },
                "/api/v2/home/layout" => new { sections = Enumerable.Range(0, partyProbe ? 4 : 1).Select(index => new { id = index == 0 ? "menu-home" : "menu-home-" + index, title = "Fixture Home " + index, section_type = "recently_added", item_limit = partyProbe ? 100 : 20 }).ToArray() },
                "/api/v2/home/sections/menu-home/items" => new { id = "menu-home", title = "Fixture Home", section_type = "recently_added", items },
                var section when section.StartsWith("/api/v2/home/sections/") && section.EndsWith("/items") => new { id = section.Split('/')[5], title = "Fixture Home", section_type = "recently_added", items },
                "/api/v2/catalog" => new { items, total = itemCount, window_cursor = "fixture-cursor", page = new { has_more = false } },
                _ => new { items = Array.Empty<object>(), settings = Array.Empty<object>(), sections = Array.Empty<object>(), devices = Array.Empty<object>(), providers = Array.Empty<object>() },
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json") });
        }
    }
}
