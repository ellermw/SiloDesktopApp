using SiloPlayer.Core.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Plugins;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

namespace SiloPlayer;

public sealed class PlayingNextOnDeckItem
{
    public string ContentId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string TimeLeft { get; init; } = "";
    public string? ThumbnailUrl { get; init; }
    public Microsoft.UI.Xaml.Media.ImageSource? ThumbnailSource { get; set; }
    public bool HideThumbnail { get; init; }
    public double ProgressPercent { get; init; }
}

public sealed partial class MainWindow : Window
{
    private readonly NavigationService _navigationService;
    private readonly MainViewModel _viewModel;
    private readonly SettingsService _settingsService;
    private readonly CredentialStore _credentialStore;
    private readonly AuthService _authService;
    private readonly AuthApi _authApi;
    private readonly SiloApiClient _apiClient;
    private readonly SettingsApi _settingsApi;
    private readonly CatalogApi _catalogApi;
    private readonly RequestsApi _requestsApi;
    private readonly NotificationsApi _notificationsApi;
    // Optional: hosts that build the shell without the issues services keep the entry hidden.
    private readonly SiloPlayer.Core.Services.IssueStatusStore? _issueStatus;
    private readonly EventChannelClient _eventChannel;
    private readonly RealtimeMediaStateRefresh _realtimeMediaStateRefresh;
    private bool _windowClosed;
    private readonly PlayerService _playerService;
    private readonly PlaybackSubtitleAiDialog _subtitleAiDialog;
    private readonly ThemeService _themeService;
    private readonly UICustomizationService _uiCustomizationService;
    private readonly AsyncLoadVersionGate _brandingLoadGate = new();
    private bool _notificationsAvailable = true;
    private int _notificationUnreadCount;
    private int _notificationCountRequest;
    private int _notificationEventRevision;
    private bool _isNarrowShell;
    private readonly SidebarPresentationState _sidebarPresentation = new();
    private bool DesktopSidebarIsOpen => _sidebarPresentation.BrowsingOpen;
    private bool _synchronizingDesktopPaneState;
    private long _paneOpenPropertyCallbackToken;
    private bool _mobileHeaderHidden;
    private bool _isWindowActive;
    private double _currentWindowWidth = 1280;
    private Type? _lastShellPageType;
    private object? _lastShellParameter;
    private IDisposable? _notificationSubscription;
    private string? _notificationSubscriptionShellKey;
    private CancellationTokenSource? _shellHydrationCts;
    private readonly PendingActivations _pendingActivations = new();
    private bool _navigationHostLoaded;
    private bool _receiverShutdownStarted;
    private bool _receiverShutdownComplete;
    private Style? _profileFlyoutBaseStyle;
    private Controls.GlobalSearchDialog? _activeGlobalSearch;
    private string _globalSearchQuery = "";
    private string? _globalSearchOwner;

    public MainWindow()
    {
        this.InitializeComponent();
        // Engaging with the finished screen keeps it open: a click, wheel or key anywhere on it, even
        // one a button handled, cancels its automatic close.
        PlayingNextOverlay.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(PlayingNextFinishedEngaged), true);
        PlayingNextOverlay.AddHandler(UIElement.PointerWheelChangedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(PlayingNextFinishedEngaged), true);
        PlayingNextOverlay.AddHandler(UIElement.KeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler((_, _) => CancelFinishedAutoClose()), true);
        _profileFlyoutBaseStyle = ProfileFooterFlyout.FlyoutPresenterStyle;
        RootGrid.SizeChanged += (_, _) => { ReflowProfileFlyout(); ReportArtworkViewport(); };
        RootGrid.Loaded += (_, _) => ReportArtworkViewport();
        ContentFrame.Loaded += (_, _) => SuppressShellSlide();
        foreach (var item in new[] { RecommendationsNavItem, RequestsNavItem, CalendarNavItem, LiveNavItem, NotificationsNavItem })
            item.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => UpdateDiscoverHeader());
        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            var icon = (item.Tag as string) switch
            {
                "Home" => "house", "Search" => "search", "Recommendations" => "sparkles",
                "Requests" => "send", "Calendar" => "calendar-days", "Live" => "tv", "Notifications" => "bell",
                "Favorites" => "heart", "Watchlist" => "list", "WatchParty" => "users-round",
                "Collections" => "folder-open", "History" => "clock", "Issues" => "flag", "Downloads" => "download", _ => null,
            };
            if (icon != null) item.Icon = SiloPlayer.Controls.WebUiIcon.Navigation(icon);
        }

        // LeftCompact uses an in-app acrylic pane by default. Override the
        // NavigationView theme resource with Silo's live sidebar brush so the
        // expanded pane is opaque and continues following server theme changes.
        var sidebarBackground = Application.Current.Resources["SidebarBackgroundBrush"];
        NavView.Resources["NavigationViewDefaultPaneBackground"] = sidebarBackground;
        NavView.Resources["NavigationViewExpandedPaneBackground"] = sidebarBackground;

        // Set title bar colors
        if (AppWindow?.TitleBar != null)
        {
            AppWindow.TitleBar.ExtendsContentIntoTitleBar = false;
        }

        TaskbarIdentity.ApplyToWindow(this);

        _navigationService = App.Services.GetRequiredService<NavigationService>();
        _viewModel = App.Services.GetRequiredService<MainViewModel>();
        _settingsService = App.Services.GetRequiredService<SettingsService>();
        _sidebarPresentation.BrowsingOpen = _settingsService.Load().DesktopSidebarOpen;
        _credentialStore = App.Services.GetRequiredService<CredentialStore>();
        _authService = App.Services.GetRequiredService<AuthService>();
        _authApi = App.Services.GetRequiredService<AuthApi>();
        _apiClient = App.Services.GetRequiredService<SiloApiClient>();
        _apiClient.Artwork.CapabilitiesChanged += OnArtworkCapabilitiesChanged;
        _settingsApi = App.Services.GetRequiredService<SettingsApi>();
        _catalogApi = App.Services.GetRequiredService<CatalogApi>();
        _catalogApi.PinTitlesChanged += OnPinTitlesChanged;
        _apiClient.LocalizedReads.Invalidated += OnPinMetadataLanguageChanged;
        _requestsApi = App.Services.GetRequiredService<RequestsApi>();
        _notificationsApi = App.Services.GetRequiredService<NotificationsApi>();
        _issueStatus = App.Services.GetService<SiloPlayer.Core.Services.IssueStatusStore>();
        // The entry follows every new status answer (and a forgotten one on a viewer change) without a restart.
        if (_issueStatus != null) _issueStatus.Changed += () => DispatcherQueue.TryEnqueue(UpdateIssuesNavItem);
        InitializeLive();
        AddLiveChannelEntry();
        _eventChannel = App.Services.GetRequiredService<EventChannelClient>();
        _realtimeMediaStateRefresh = new RealtimeMediaStateRefresh(_apiClient,
            callback => DispatcherQueue.TryEnqueue(() => callback()));
        _themeService = App.Services.GetRequiredService<ThemeService>();
        _uiCustomizationService = App.Services.GetRequiredService<UICustomizationService>();
        _uiCustomizationService.Changed += OnUICustomizationChanged;
        _uiCustomizationService.ShortcutsChanged += OnShortcutPinsChanged;

        NavView.PaneOpening += NavView_PaneOpening;
        NavView.PaneOpened += NavView_PaneOpened;
        NavView.PaneClosed += NavView_PaneClosed;
        RootGrid.AddHandler(
            UIElement.KeyDownEvent,
            new Microsoft.UI.Xaml.Input.KeyEventHandler(RootGrid_KeyDown),
            handledEventsToo: true);
        NavView.AddHandler(
            UIElement.PointerPressedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(NavView_PointerPressed),
            handledEventsToo: true);
        // Preview runs before child and shell key handlers (including synchronous Back).
        RootGrid.PreviewKeyDown += static (_, e) => UiStallLog.Shared.NoteInput("key", e.OriginalSource?.GetType().Name);
        RootGrid.AddHandler(UIElement.PointerPressedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(RootGrid_PointerPressed), handledEventsToo: true);
        RootGrid.AddHandler(UIElement.PointerWheelChangedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(
            static (_, e) => NotePointerAction("wheel", e)), handledEventsToo: true);
        // Enter can raise Click before a bubbling KeyDown reaches NavigationView.
        NavView.PreviewKeyDown += NavView_PreviewKeyDown;
        _paneOpenPropertyCallbackToken = NavView.RegisterPropertyChangedCallback(
            NavigationView.IsPaneOpenProperty,
            OnNavViewIsPaneOpenChanged);
        UpdateSidebarPanePresentation(NavView.IsPaneOpen);

        _navigationService.Frame = ContentFrame;
        // Back and Forward belong to the person the pages were shown to (official #6668).
        _navigationService.CurrentPerson = () => (_authService.IsLoggedIn,
            HistoryOwner.Person(_authService.ConfiguredServerUrl, _authService.CurrentUser, _authService.SelectedProfileId));

        // F7: update window title on every navigation.
        _navigationService.Navigated += OnNavigated_UpdateWindowTitle;
        _navigationService.Navigated += OnNavigated_ConsumePendingActivation;
        _navigationService.Navigated += OnNavigated_ApplyAccessibility;
        _navigationService.Navigated += OnNavigated_SynchronizeShellChrome;
        _navigationService.CurrentRouteRequested += LeaveLiveDockGuide;
        _navigationService.Navigated += OnNavigated_AnimatePageEntrance;
        if (AppWindow != null) AppWindow.Title = DocumentTitle.AppName;

        // F2: register the toast host with the ToastService so any VM/page
        // can call App.Services.GetRequiredService<ToastService>().Success(...).
        var toastService = App.Services.GetRequiredService<ToastService>();
        toastService.Register(ToastHost, DispatcherQueue);

        // Hide the nav view initially -- it shows only after login.
        NavView.IsPaneVisible = false;

        // Listen for player state changes
        _playerService = App.Services.GetRequiredService<PlayerService>();
        _subtitleAiDialog = new PlaybackSubtitleAiDialog(_playerService, DispatcherQueue);
        _playerService.StateChanged += OnPlayerStateChanged;
        _playerService.AudiobookPresentationChanged += OnMiniPlayerAudiobookPresentationChanged;
        _authService.LoggedOut += OnAuthLoggedOut;
        InitializeViewAs();
        _authService.UserChanged += OnAccountAuthorityChanged;
        _authService.ProfileChanged += OnAccountAuthorityChanged;
        _authService.ProfileVerificationRequired += OnProfileVerificationRequired;
        _authService.CredentialStoreFailed += OnCredentialStoreFailed;
        _eventChannel.SnapshotReceived += OnShellEventSnapshot;
        _notificationsApi.MarkedAllRead += OnMarkedAllRead;
        _eventChannel.EventReceived += OnShellEvent;
        _eventChannel.AccessChanged += OnAccessChanged;
        _eventChannel.ReadCatchUpRequested += OnReadCatchUpRequested;
        _apiClient.LocalizedReads.Invalidated += OnLocalizedReadsInvalidated;
        InitializeInheritedPreferenceRefresh();
        InitializeAppLanguage();
        App.Services.GetRequiredService<EpisodeSpoilerPreferences>().Changed += OnEpisodeSpoilerPreferencesChanged;

        // Playing Next cinematic overlay — enters during the final 30 seconds
        // of a series episode and marks true EOF separately.
        _playerService.ShowPlayingNextRequested += OnShowPlayingNextRequested;
        _playerService.CreditsAutoPlayPreferenceChanged += OnCreditsAutoPlayPreferenceChanged;
        // Every way Playing Next closes retires its finishing artwork with it.
        PlayingNextOverlay.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, OnPlayingNextOverlayVisibilityChanged);
        _playerService.StillWatchingChanged += OnStillWatchingChanged;
        _playerService.LoadingBackdropChanged += OnLoadingBackdropChanged;
        _playerService.PositionChanged += OnPlaybackPositionForPlayingNext;
        _playerService.PostRollReturnRequested += OnPostRollReturnRequested;
        _playerService.ShuffleChanged += OnShuffleChanged;
        _playerService.ShuffleFailed += OnShuffleFailed;

        // Keep native video window matched to main window size
        this.SizeChanged += OnWindowSizeChanged;
        this.Activated += OnWindowActivated;

        // Hide/show player popup when main window is minimized/restored
        if (AppWindow != null)
        {
            AppWindow.Changed += OnAppWindowChanged;
        }

        // Clean up event subscriptions when window closes
        this.Closed += OnWindowClosed;
        if (AppWindow != null) AppWindow.Closing += OnWindowClosing;
        App.Services.GetRequiredService<SiloPlayer.Services.SiloCast.SiloCastReceiverService>().Initialize(DispatcherQueue);
        InitializeAppUpdates();
        InitializeAdminMonitor();
    }

    private void OnWindowSizeChanged(object sender, WindowSizeChangedEventArgs e)
    {
        _currentWindowWidth = e.Size.Width;
        QueueResponsiveShellLayout();
        var livePostRoll = PlayingNextOverlay.Visibility == Visibility.Visible;
        if (!livePostRoll) _playerService.HandleWindowResize();
        if (livePostRoll) QueuePlayingNextResize();
        else UpdatePlayingNextLayout(e.Size.Width, e.Size.Height);
    }

    private bool _responsiveShellLayoutQueued;

    // NavigationView adapts its own visual state in the same layout pass as the
    // window size change. Switching PaneDisplayMode or IsPaneOpen inside that pass
    // made WinUI refuse the switch (0x80004005) and then fail natively, closing the
    // app (native shell-navigation, PR 145). Apply the shell layout once that pass
    // completes; a burst of resizes applies once with the latest width. The
    // Settings sidebar is restored or hosted first: switching the pane mode while
    // the outgoing sidebar's rows are still in the pane was refused as well.
    private void QueueResponsiveShellLayout()
    {
        if (_responsiveShellLayoutQueued) return;
        _responsiveShellLayoutQueued = true;
        if (DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _responsiveShellLayoutQueued = false;
            if (_windowClosed) return;
            SynchronizeSettingsSidebar();
            ApplyResponsiveShellLayout();
        })) return;
        _responsiveShellLayoutQueued = false;
        SynchronizeSettingsSidebar();
        ApplyResponsiveShellLayout();
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        _isWindowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        // Direct connections read their capability again on coming to the foreground (at most once a minute).
        if (_isWindowActive) App.NotifyDirectConnectionsForeground();
        SyncHomeRealtimeActivity();
        if (_isWindowActive && CanExposeAuthenticatedNavigation && _hydratedShellKey is {} profileShellKey)
            _ = RunShellWorkAsync("profile_limits_focus", () => UpdateProfileDisplayAsync(profileShellKey, _shellHydrationCts?.Token ?? CancellationToken.None));
        if (_isWindowActive && CanExposeAuthenticatedNavigation)
            _ = RunShellWorkAsync("shared_appearance_focus", () =>
                _themeService.RefreshSharedAppearanceIfStaleAsync(
                    _shellHydrationCts?.Token ?? CancellationToken.None));
    }

    private void ApplyResponsiveShellLayout(bool duringFrameNavigation = false)
    {
        var isNarrow = _currentWindowWidth < 1024;
        var wasNarrow = _isNarrowShell;
        _isNarrowShell = isNarrow;
        if (!isNarrow)
        {
            _narrowPaneClosePending = false;
            SetMobileHeaderHidden(false);
        }

        // Layout.tsx hides the fixed desktop sidebar below Tailwind's lg
        // breakpoint and exposes navigation through a mobile menu. WinUI's
        // LeftMinimal mode is the native equivalent: content receives the
        // full window width and the pane opens as an overlay from its toggle.
        // Keep desktop display mode and pane state aligned. Left is the stable,
        // side-by-side expanded state and does not auto-dismiss after an item is
        // invoked. LeftCompact is the stable icon-rail state. Forcing a closed
        // pane while leaving it in Left mode, or an open pane in LeftCompact,
        // lets NavigationView fight the user's choice during navigation.
        var desiredPaneDisplayMode = isNarrow
            ? NavigationViewPaneDisplayMode.LeftMinimal
            : DesktopSidebarIsOpen
                ? NavigationViewPaneDisplayMode.Left
                : NavigationViewPaneDisplayMode.LeftCompact;
        // Frame.Navigated runs while ContentFrame, inside NavView, is still
        // committing. Switching the pane mode there re-templates that content and
        // WinUI fails the navigation (0x80004005, NavigationFailed). If a resize
        // also changes the desktop mode, reconcile it after the callback,
        // as PaneOpening does.
        var deferDesktopPane = duringFrameNavigation && !isNarrow && NavView.PaneDisplayMode != desiredPaneDisplayMode;
        var paneModeRefused = false;
        if (deferDesktopPane)
            ScheduleDesktopPaneSynchronization();
        else if (NavView.PaneDisplayMode != desiredPaneDisplayMode)
        {
            try
            {
                ClosePaneBeforeCompactMode(desiredPaneDisplayMode);
                NavView.PaneDisplayMode = desiredPaneDisplayMode;
                _desktopPaneSynchronizationFailures = 0;
            }
            catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == unchecked((int)0x80004005))
            {
                // A resize or shell action can land while the previous pane change
                // is still settling; WinUI then refuses the switch. These callers
                // run unguarded on the UI thread, so log it and reconcile shortly,
                // leaving IsPaneOpen to the retry as the deferred path does.
                LocalLog.AppendException("navigation_errors.txt", ex, "responsive_pane_mode");
                paneModeRefused = true;
                deferDesktopPane = !isNarrow;
                if (++_desktopPaneSynchronizationFailures <= 8)
                    _ = isNarrow ? RetryResponsiveShellLayoutAsync() : RetryDesktopPaneSynchronizationAsync();
            }
        }

        // Desktop sidebar state is controlled only by NavigationView's
        // explicit toggle. The custom mobile header owns its own menu button.
        var shouldShowDesktopToggle = !isNarrow && (!DesktopSidebarIsOpen || ContentFrame.Content is not SettingsPage);
        if (NavView.IsPaneToggleButtonVisible != shouldShowDesktopToggle)
            NavView.IsPaneToggleButtonVisible = shouldShowDesktopToggle;

        var mobileHeaderVisibility =
            isNarrow &&
            NavView.IsPaneVisible &&
            CanExposeAuthenticatedNavigation
                ? Visibility.Visible
                : Visibility.Collapsed;
        if (MobileShellHeader.Visibility != mobileHeaderVisibility)
            MobileShellHeader.Visibility = mobileHeaderVisibility;

        UpdateAdminChrome();
        if (IsAdminShellActive || !NavView.IsPaneVisible)
            return;

        if (isNarrow)
        {
            // Entering the overlay-style mobile shell closes the desktop pane
            // once, without overwriting the user's desktop preference.
            if (!wasNarrow) _narrowPaneClosePending = true;
            // While WinUI refuses the LeftMinimal switch it refuses IsPaneOpen too
            // (native shell-navigation, PR 145): the retry closes the pane after it.
            if (_narrowPaneClosePending && !paneModeRefused)
            {
                try
                {
                    if (NavView.IsPaneOpen) NavView.IsPaneOpen = false;
                    _narrowPaneClosePending = false;
                }
                catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == unchecked((int)0x80004005))
                {
                    LocalLog.AppendException("navigation_errors.txt", ex, "responsive_pane_open");
                    if (++_desktopPaneSynchronizationFailures <= 8)
                        _ = RetryResponsiveShellLayoutAsync();
                }
            }
        }
        else if (!deferDesktopPane)
        {
            // The deferred reconcile sets mode and IsPaneOpen together.
            // LeftCompact is the WinUI mode designed for a persistent icon rail.
            // Reassigning IsPaneOpen on every page load restarts NavigationView's
            // pane transition, so only change it when the real state differs.
            try
            {
                if (NavView.IsPaneOpen != DesktopSidebarIsOpen)
                    NavView.IsPaneOpen = DesktopSidebarIsOpen;
            }
            catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == unchecked((int)0x80004005))
            {
                // Settling like the mode switch above: the retry sets mode and IsPaneOpen together.
                LocalLog.AppendException("navigation_errors.txt", ex, "responsive_pane_open");
                if (++_desktopPaneSynchronizationFailures <= 8)
                    _ = RetryDesktopPaneSynchronizationAsync();
            }
        }

        UpdateSidebarPanePresentation(NavView.IsPaneOpen);
    }

    public void SetMobileHeaderHidden(bool hidden)
    {
        hidden &= _isNarrowShell;
        if (_mobileHeaderHidden == hidden)
            return;

        _mobileHeaderHidden = hidden;
        MobileShellHeader.Translation = hidden
            ? new System.Numerics.Vector3(0, -96, 0)
            : System.Numerics.Vector3.Zero;
        MobileShellHeader.Opacity = hidden ? 0 : 1;
        MobileShellHeader.IsHitTestVisible = !hidden;
    }

    private void MobileMenu_Click(object sender, RoutedEventArgs e)
    {
        if (!CanExposeAuthenticatedNavigation)
            return;

        NavView.IsPaneOpen = true;
        UpdateSidebarPanePresentation(isOpen: true);
    }

    private void MobileHome_Click(object sender, RoutedEventArgs e)
    {
        _navigationService.Navigate<HomePage>();
        CloseMobileNavigationPane();
    }

    private void MobileSearch_Click(object sender, RoutedEventArgs e)
    {
        _navigationService.Navigate<SearchPage>();
        CloseMobileNavigationPane();
    }

    private void MobileProfile_Click(object sender, RoutedEventArgs e)
    {
        // Layout.tsx links the compact-header avatar directly to playback
        // settings; the full account menu remains in the sidebar drawer.
        _navigationService.Navigate<SettingsPage>();
        CloseMobileNavigationPane();
    }

    private void CloseMobileNavigationPane()
    {
        if (!_isNarrowShell)
            return;

        NavView.IsPaneOpen = false;
        UpdateSidebarPanePresentation(isOpen: false);
    }

    // NavigationView owns a SplitView whose inline transitions translate the
    // entire content slot. This also runs on first sign-in and when Admin
    // replaces the app sidebar, independently of Frame's navigation effect.
    // Limit the change to the shell template, leaving page controls alone.
    private void SuppressShellSlide()
    {
        for (DependencyObject? node = ContentFrame; node != null && node != NavView;
             node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node))
        {
            if (node is not FrameworkElement element) continue;
            foreach (var group in VisualStateManager.GetVisualStateGroups(element))
            {
                if (group.Name != "DisplayModeStates" ||
                    !group.States.Any(state => state.Name == "OpenInlineLeft")) continue;
                group.Transitions.Clear();
                return;
            }
        }
    }

    private void NavView_PaneOpening(object sender, object e)
    {
        // PaneDisplayMode mutates WinUI's own pane state. Doing that from
        // inside PaneOpening reenters its transition (the logged0x80004005
        // navigation failure). Reconcile after the current native callback.
        ScheduleDesktopPaneSynchronization();
    }

    private void NavView_PaneOpened(object sender, object e)
    {
        if (ContentFrame.Content is SettingsPage) QueueSettingsSidebarSynchronization();
        if (!_isNarrowShell && NavView.IsPaneVisible && CanExposeAuthenticatedNavigation)
        {
            ScheduleDesktopPaneSynchronization();
        }
        else
        {
            UpdateSidebarPanePresentation(isOpen: true);
        }
    }

    private void NavView_PaneClosed(object sender, object e)
    {
        if (!_isNarrowShell && NavView.IsPaneVisible && CanExposeAuthenticatedNavigation)
        {
            ScheduleDesktopPaneSynchronization();
        }
        else
        {
            UpdateSidebarPanePresentation(isOpen: false);
        }
    }

    private void ProfileFooterFlyout_Opening(object sender, object e)
    {
        if (CanExposeAuthenticatedNavigation && _hydratedShellKey is {} profileShellKey)
            _ = RunShellWorkAsync("profile_limits_open", () => UpdateProfileDisplayAsync(profileShellKey, _shellHydrationCts?.Token ?? CancellationToken.None));
        // Keep the user's pane state unchanged while presenting the profile
        // menu beside a compact rail or above an expanded sidebar.
        ProfileFooterFlyout.Placement =
            !NavView.IsPaneOpen
                ? FlyoutPlacementMode.RightEdgeAlignedBottom
                : FlyoutPlacementMode.Top;
        ReflowProfileFlyout();
    }

    private void ReflowProfileFlyout()
    {
        if (RootGrid.XamlRoot == null) return;
        var width = Math.Min(320, Math.Max(1, RootGrid.XamlRoot.Size.Width - 24));
        var height = Math.Max(1, RootGrid.XamlRoot.Size.Height - 24);
        var style = new Style(typeof(FlyoutPresenter)) { BasedOn = _profileFlyoutBaseStyle };
        style.Setters.Add(new Setter(FrameworkElement.WidthProperty, width));
        style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, width));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0d));
        style.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, height));
        ProfileFooterFlyout.FlyoutPresenterStyle = style;
        ProfileMenuScroller.MaxHeight = Math.Max(1, height - 18);
        foreach (var button in new[] { ProfileSwitchButton, ProfileLogoutButton })
        {
            button.Background = ProfileMenuBrush("SidebarAccentBrush", .4);
            button.BorderBrush = ProfileMenuBrush("SidebarBorderBrush", .6);
            button.Resources["ButtonBackgroundPointerOver"] = Application.Current.Resources["SidebarAccentBrush"];
            button.Resources["ButtonBackgroundPressed"] = Application.Current.Resources["SidebarAccentBrush"];
            button.Resources["ButtonBorderBrushPointerOver"] = button.BorderBrush;
            button.Resources["ButtonBorderBrushPressed"] = button.BorderBrush;
        }
    }

    private static Microsoft.UI.Xaml.Media.Brush ProfileMenuBrush(string resource, double opacity)
        => Application.Current.Resources[resource] is Microsoft.UI.Xaml.Media.SolidColorBrush brush
            ? new Microsoft.UI.Xaml.Media.SolidColorBrush(brush.Color) { Opacity = opacity }
            : (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[resource];

    private bool IsShellWindowVisible => AppWindow.IsVisible &&
        AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter
            { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };

    private bool IsHomeVisible => IsShellWindowVisible &&
        _playerService.State is not (PlayerState.Expanded or PlayerState.Fullscreen);

    internal void SyncHomeRealtimeActivity()
    {
        SyncLiveActivity();
        if (ContentFrame.Content is not HomePage home) return;
        home.ViewModel.SetRealtimeFocus(_isWindowActive);
        home.ViewModel.SetRealtimeVisibility(IsHomeVisible);
    }

    private bool _playbackOwnerMinimized;

    private void OnAppWindowChanged(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
    {
        if (args.DidPresenterChange || args.DidSizeChange || args.DidPositionChange)
            TrackNormalWindowBounds();
        else if (!args.DidVisibilityChange)
            return;
        // An OverlappedPresenter can change state without changing presenter
        // identity. Handle visibility only when its minimized state changes.
        var minimized = sender.Presenter is Microsoft.UI.Windowing.OverlappedPresenter
            { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
        if (minimized != _playbackOwnerMinimized)
        {
            _playbackOwnerMinimized = minimized;
            _playerService.HandleWindowMinimized(minimized);
        }
        else if (!minimized && args.DidPositionChange && !args.DidSizeChange)
            _playerService.HandleWindowResize();

        SyncHomeRealtimeActivity();
        UpdateAdminActivityVisibility();
        ApplyPendingHomeCatchUp();
    }

    private async void OnWindowClosing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_receiverShutdownComplete) return;
        args.Cancel = true;
        await CloseWithAppUpdatesAsync();
    }

    private async Task CloseWithAppUpdatesAsync()
    {
        if (_receiverShutdownStarted) return;
        _receiverShutdownStarted = true;
        object? localFrameEnabled = null;
        // Activation and history navigation can bypass disabled controls.
        static void BlockRecoveryNavigation(object sender, Microsoft.UI.Xaml.Navigation.NavigatingCancelEventArgs e)
        {
            if (e.SourcePageType == typeof(PasswordRecoveryPage)) e.Cancel = true;
        }
        ContentFrame.Navigating += BlockRecoveryNavigation;
        try
        {
            if (ContentFrame.Content is SiloPlayer.Views.Admin.AdminShellPage admin && !await admin.CanLeaveAsync()) return;
            if (ContentFrame.Content is PasswordRecoveryPage recovery && !await recovery.CanLeaveAsync())
            {
                if (_manualUpdateRequested)
                {
                    _manualUpdateRequested = false;
                    (App.Services.GetService<IAppUpdateInstaller>() as IStagedAppUpdateInstaller)?.CancelPreparedHandoff();
                }
                return;
            }
            // Now Listening can disable the parent until playback stops during handoff.
            localFrameEnabled = ContentFrame.ReadLocalValue(Control.IsEnabledProperty);
            ContentFrame.IsEnabled = false;
            if (!await PrepareAppUpdateExitAsync()) return;
            // Closing the window bypasses OnNavigatedFrom. Retire queued Home
            // renders and section reads only once the close can no longer be vetoed.
            if (ContentFrame.Content is HomePage home) TryShellAction("home_shutdown", home.Deactivate);
            _playerService.BeginNativeShutdown();
            await DrainPlaybackForCloseAsync();
            try { await App.Services.GetRequiredService<SiloPlayer.Services.SiloCast.SiloCastReceiverService>().ShutdownAsync(); }
            catch (Exception ex) { LocalLog.AppendLine("silocast.txt", $"shutdown_failed | {ex.GetType().Name}"); }
            finally
            {
                await _playerService.ShutdownNativePlaybackAsync(TimeSpan.FromSeconds(5));
                // A completed save and an idle receiver can drain synchronously. Let
                // WinUI finish the canceled AppWindow.Closing callback before closing again.
                await Task.Yield();
                _receiverShutdownComplete = true;
                Close();
            }
        }
        catch (Exception ex) { LocalLog.AppendException("silocast.txt", ex, "window_close_failed"); }
        finally
        {
            // A cancelled or failed leave/update guard must allow another close attempt.
            if (!_receiverShutdownComplete)
            {
                ContentFrame.Navigating -= BlockRecoveryNavigation;
                if (localFrameEnabled == DependencyProperty.UnsetValue)
                    ContentFrame.ClearValue(Control.IsEnabledProperty);
                else if (localFrameEnabled is bool enabled)
                    ContentFrame.IsEnabled = enabled;
                _receiverShutdownStarted = false;
                if (_navigationHostLoaded) TryConsumePendingActivation();
            }
        }
    }

    // Only an update handoff used to stop playback before the window closed. A plain close left the
    // final position unsent and the server session open until the server expired it. The wait is
    // bounded so an unreachable server cannot hold the window open. A SiloCast session is ended by
    // the receiver shutdown that follows.
    private async Task DrainPlaybackForCloseAsync()
    {
        if (_playerService.HasRemoteAuthority) return;
        try
        {
            using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (_playerService.State != PlayerState.Idle)
                await _playerService.CloseAsync().WaitAsync(drain.Token);
            await _playerService.AllPendingProgressSaves.WaitAsync(drain.Token);
        }
        catch (Exception ex) { LocalLog.AppendLine("state_trace.txt", $"window_close_playback_drain_failed | {ex.GetType().Name}"); }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _catalogApi.PinTitlesChanged -= OnPinTitlesChanged;
        _apiClient.Artwork.CapabilitiesChanged -= OnArtworkCapabilitiesChanged;
        _apiClient.LocalizedReads.Invalidated -= OnPinMetadataLanguageChanged;
        _realtimeMediaStateRefresh.Dispose();
        RemoveLiveChannelEntry();
        DisposeAdminMonitor();
        ReleaseLive();
        _windowClosed = true;
        App.Services.GetRequiredService<ToastService>().Unregister();
        if (ContentFrame.Content is ItemDetailPage detail) detail.ViewModel.CancelPendingLoads();
        Interlocked.Exchange(ref _loadingOverlayOwner, null);
        if (!_updateSessionEnding)
            try { App.Services.GetService<IAppUpdateInstaller>()?.ConfirmNormalClose(); }
            catch (Exception ex) { LocalLog.AppendException("updates.txt", ex, "confirm_update_close"); }
        DetachAppUpdates();
        CancelShellHydration();
        ReleaseNotificationSubscription();
        _brandingLoadGate.Cancel();
        _eventChannel.SnapshotReceived -= OnShellEventSnapshot;
        _notificationsApi.MarkedAllRead -= OnMarkedAllRead;
        _eventChannel.EventReceived -= OnShellEvent;
        _eventChannel.AccessChanged -= OnAccessChanged;
        _eventChannel.ReadCatchUpRequested -= OnReadCatchUpRequested;
        _apiClient.LocalizedReads.Invalidated -= OnLocalizedReadsInvalidated;
        ReleaseInheritedPreferenceRefresh();
        ReleaseAppLanguage();
        App.Services.GetRequiredService<EpisodeSpoilerPreferences>().Changed -= OnEpisodeSpoilerPreferencesChanged;
        _localizedRefreshCts?.Cancel();
        _localizedRefreshCts?.Dispose();
        _playerService.StateChanged -= OnPlayerStateChanged;
        _playerService.AudiobookPresentationChanged -= OnMiniPlayerAudiobookPresentationChanged;
        _uiCustomizationService.Changed -= OnUICustomizationChanged;
        _uiCustomizationService.ShortcutsChanged -= OnShortcutPinsChanged;
        _authService.LoggedOut -= OnAuthLoggedOut;
        _authService.ViewAsChanged -= OnViewAsChanged;
        _authService.UserChanged -= OnAccountAuthorityChanged;
        _authService.ProfileChanged -= OnAccountAuthorityChanged;
        _authService.ProfileVerificationRequired -= OnProfileVerificationRequired;
        _authService.CredentialStoreFailed -= OnCredentialStoreFailed;
        _playerService.ShowPlayingNextRequested -= OnShowPlayingNextRequested;
        _playerService.CreditsAutoPlayPreferenceChanged -= OnCreditsAutoPlayPreferenceChanged;
        _playerService.StillWatchingChanged -= OnStillWatchingChanged;
        _playerService.LoadingBackdropChanged -= OnLoadingBackdropChanged;
        _playerService.PositionChanged -= OnPlaybackPositionForPlayingNext;
        _playerService.PostRollReturnRequested -= OnPostRollReturnRequested;
        _playerService.ShuffleChanged -= OnShuffleChanged;
        _playerService.ShuffleFailed -= OnShuffleFailed;
        this.SizeChanged -= OnWindowSizeChanged;
        this.Activated -= OnWindowActivated;
        if (AppWindow != null)
        {
            AppWindow.Changed -= OnAppWindowChanged;
            AppWindow.Closing -= OnWindowClosing;
        }
        _navigationService.Navigated -= OnNavigated_UpdateWindowTitle;
        _navigationService.Navigated -= OnNavigated_ConsumePendingActivation;
        _navigationService.Navigated -= OnNavigated_ApplyAccessibility;
        _navigationService.Navigated -= OnNavigated_SynchronizeShellChrome;
        _navigationService.CurrentRouteRequested -= LeaveLiveDockGuide;
        _navigationService.Navigated -= OnNavigated_AnimatePageEntrance;
        if (_paneOpenPropertyCallbackToken != 0)
        {
            NavView.UnregisterPropertyChangedCallback(
                NavigationView.IsPaneOpenProperty,
                _paneOpenPropertyCallbackToken);
            _paneOpenPropertyCallbackToken = 0;
        }
        StopPlayingNextCountdown();
    }

    // ─── Playing Next cinematic overlay ─────────────────────────────────

    private DispatcherTimer? _playingNextTimer;
    private int _playingNextRemaining;
    private bool _playingNextAutoPlay = true;
    private bool _playingNextAutoPlayLoaded;
    private long _playingNextPresentationGeneration;
    private long _failedShufflePresentation = -1;
    private long _playingNextAutoPlayRevision;
    private const int PlayingNextCountdownSeconds = 10;
    private string? _playingNextTimerContentId;
    private bool _playingNextFinishedCountdown;
    // The viewer engaged with this presentation (even during early post-roll, before the countdown).
    private bool _playingNextEngaged;
    private const string AutoPlayNextSettingKey = "playback.auto_play_next";

    private void OnShowPlayingNextRequested(bool videoEnded)
    {
        // mpv raises playback events off the UI thread. Remember which item
        // owned this request so a queued callback from the outgoing episode
        // cannot reopen post-roll and disable the successor episode's OSC.
        var ownerContentId = _playerService.ContentId;
        // Regular episode completion already checked the seek/load generation
        // on this dispatcher. A second queue hop could discard a committed EOF.
        if (videoEnded && DispatcherQueue.HasThreadAccess && !_playerService.IsShufflePlayback)
        {
            Present();
            return;
        }
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_playerService.IsSwitchingContent || _playerService.NextUpOff ||
                !string.Equals(ownerContentId, _playerService.ContentId, StringComparison.Ordinal))
            {
                return;
            }
            Present();
        });

        void Present()
        {
            var shouldFocusOverlay = _isWindowActive || _playerService.IsPlaybackSurfaceForeground;

            // The early post-roll surface can already be visible when true EOF
            // arrives. In that case only transition the preview/countdown state;
            // do not rebuild the artwork and On Deck data.
            if (videoEnded && (PlayingNextOverlay.Visibility == Visibility.Visible || ShuffleActionPending))
            {
                _playerService.FinishPostRollPreview();
                // Play Now can still be awaiting confirmation or /advance. Keep its
                // presentation so EOF cannot arm a second advance or lose the result.
                if (PlayingNextOverlay.Visibility != Visibility.Visible)
                {
                    PlayingNextOverlay.Visibility = Visibility.Visible;
                    UpdateShufflePostRoll();
                }
                // The hidden native preview leaves its slot to the finished title's artwork.
                ShowPlayingNextFinishingArtAtEnd();
                UpdatePlayingNextAutoPlayVisuals();
                if (_playerService.HasNextEpisodeForCurrentPlayback &&
                    PlayingNextCountdownAllowed)
                {
                    StartPlayingNextCountdown();
                }
                else if (!_playerService.HasNextEpisodeForCurrentPlayback)
                {
                    StartFinishedAutoClose();
                }
                return;
            }

            var hasNextEpisode = _playerService.HasNextEpisodeForCurrentPlayback;
            var presentationGeneration = Interlocked.Increment(ref _playingNextPresentationGeneration);
            _playingNextEngaged = false;
            _playingNextAutoPlayLoaded = false;
            var title = _playerService.NextEpisodeHeading ?? "Next episode";
            var series = _playerService.NextEpisodeSeriesTitle;
            var overview = _playerService.NextEpisodeOverview ?? "";

            EnsurePlayingNextTextKeys();
            PlayingNextLabelText.Text = PlayingNextLabel(hasNextEpisode);
            PlayingNextEpisodePanel.Visibility = hasNextEpisode ? Visibility.Visible : Visibility.Collapsed;
            PlayingNextFinishedPanel.Visibility = hasNextEpisode ? Visibility.Collapsed : Visibility.Visible;
            PlayingNextFinishedHeading.Text = PlayingNextFinishedHeadingText(_playerService.WatchDetail?.SeriesTitle);

            PlayingNextTitleText.Text = title;
            PlayingNextSeriesText.Text = series ?? "";
            PlayingNextSeriesText.Visibility = string.IsNullOrEmpty(series) ? Visibility.Collapsed : Visibility.Visible;
            PlayingNextOverviewText.Text = "";
            PlayingNextOverviewText.Visibility = Visibility.Collapsed;
            _ = UpdatePlayingNextOverviewAsync(presentationGeneration);
            PlayingNextMetaText.Text = FormatPlayingNextMeta(
                _playerService.NextEpisodeAirDateLabel is null ? _playerService.NextEpisodeAirDate : null,
                _playerService.NextEpisodeRuntime);
            PlayingNextMetaText.Visibility = string.IsNullOrEmpty(PlayingNextMetaText.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
            // Size the hero before it shows, then place the artwork prepared during playback.
            if (Content?.XamlRoot is { } root) UpdatePlayingNextLayout(root.Size.Width, root.Size.Height);
            BeginPlayingNextArt(hasNextEpisode);
            BeginPlayingNextFinishingArt();
            PlayingNextOnDeckRepeater.ItemsSource = null;
            PlayingNextOnDeckSection.Visibility = Visibility.Collapsed;
            _ = LoadPlayingNextOnDeckAsync();

            var playbackHasEnded = videoEnded || _playerService.IsPostRollVideoEnded;
            _playingNextRemaining = PlayingNextCountdownSeconds;
            PlayingNextCountdownText.Text = PlayingNextCountdown(_playingNextRemaining);
            PlayingNextCountdownRing.Value = _playingNextRemaining;
            UpdatePlayingNextAutoPlayVisuals();

            // The native mpv popup is an owned HWND above the WinUI content.
            // Move or hide it before exposing the overlay so it cannot consume
            // the first pointer interaction intended for Playing Next.
            if (playbackHasEnded)
                _playerService.FinishPostRollPreview();
            else
                _playerService.EnterPostRollPreview();

            PlayingNextOverlay.Visibility = Visibility.Visible;
            // Live: the slot under the native preview. Ended: its artwork, or no rectangle at all.
            UpdatePlayingNextFinishingArt();
            _playingNextVideoBounds = null;
            PlayingNextFinishingTitle.Text = _playerService.WatchDetail is { } finishing
                ? EpisodeLabels.DisplayTitle(finishing.Type, finishing.EpisodeNumber, finishing.Title) : "Finishing episode";
            PlayingNextComposition.UpdateLayout();
            PositionPlayingNextVideo();
            PlayingNextPlayNowButton.IsEnabled = true;
            UpdateShufflePostRoll();
            if (_playerService.IsShufflePlayback) _ = _playerService.RefreshShuffleNextAsync();

            // Match the current WebUI: entering post-roll early does not start
            // autoplay while the episode is still visibly playing.
            if (playbackHasEnded && hasNextEpisode && PlayingNextCountdownAllowed)
                StartPlayingNextCountdown();
            else if (playbackHasEnded && !hasNextEpisode)
                StartFinishedAutoClose();

            // Never request focus from the background. Windows can translate a
            // focus request on an inactive app into a flashing taskbar button,
            // which was especially visible when auto-next advanced while the
            // user was working in another application. Active playback still
            // receives the expected keyboard/controller focus.
            if (shouldFocusOverlay)
            {
                if (hasNextEpisode)
                    PlayingNextPlayNowButton.Focus(FocusState.Programmatic);
                else
                    PlayingNextCloseButton.Focus(FocusState.Programmatic);
            }

            // The effective-setting request must never hold the entire
            // post-roll surface behind network latency. Early post-roll gives
            // this refresh up to 30 seconds to finish before true EOF.
            _ = RefreshPlayingNextAutoPlayAsync(presentationGeneration);
        }
    }

    private void OnPostRollReturnRequested()
    {
        // Keep dismissal ordered with an ended presentation on the same turn.
        if (DispatcherQueue.HasThreadAccess) Dismiss();
        else DispatcherQueue.TryEnqueue(Dismiss);
        void Dismiss()
        {
            Interlocked.Increment(ref _playingNextPresentationGeneration);
            StopPlayingNextCountdown();
            PlayingNextOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void StartPlayingNextCountdown()
    {
        StopPlayingNextCountdown();
        _playingNextTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _playingNextTimerContentId = _playerService.ContentId;
        _playingNextTimer.Tick += PlayingNextTimer_Tick;
        _playingNextTimer.Start();
    }

    // Nothing plays next: count down, then close exactly as Back does. Shuffle keeps its own choices.
    private void StartFinishedAutoClose()
    {
        if (_playerService.IsShufflePlayback || _playingNextEngaged || PlayingNextOverlay.Visibility != Visibility.Visible) return;
        StartPlayingNextCountdown();
        _playingNextFinishedCountdown = true;
        _playingNextRemaining = PlayingNextCountdownSeconds;
        UpdateFinishedCountdownText();
    }

    private void UpdateFinishedCountdownText()
    {
        PlayingNextFinishedCountdownText.Text = $"Closing in {_playingNextRemaining}s";
        PlayingNextFinishedCountdownText.Visibility = Visibility.Visible;
    }

    private void PlayingNextFinishedEngaged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        => CancelFinishedAutoClose();

    private void CancelFinishedAutoClose()
    {
        if (PlayingNextOverlay.Visibility == Visibility.Visible) _playingNextEngaged = true;
        if (_playingNextFinishedCountdown) StopPlayingNextCountdown();
    }

    private void StopPlayingNextCountdown()
    {
        if (_playingNextFinishedCountdown)
        {
            _playingNextFinishedCountdown = false;
            PlayingNextFinishedCountdownText.Visibility = Visibility.Collapsed;
        }
        if (_playingNextTimer != null)
        {
            _playingNextTimer.Stop();
            _playingNextTimer.Tick -= PlayingNextTimer_Tick;
            _playingNextTimer = null;
        }
    }

    private async void PlayingNextTimer_Tick(object? sender, object e)
    {
        if (sender == null || !ReferenceEquals(sender, _playingNextTimer) ||
            _playingNextTimerContentId != _playerService.ContentId || PlayingNextOverlay.Visibility != Visibility.Visible) return;
        if (_playingNextFinishedCountdown)
        {
            _playingNextRemaining--;
            if (_playingNextRemaining <= 0) DismissPlayingNext();
            else UpdateFinishedCountdownText();
            return;
        }
        _playingNextRemaining--;
        if (_playingNextRemaining <= 0)
        {
            StopPlayingNextCountdown();
            // A gate or duplicate boundary that appeared since the countdown began
            // leaves the card up, waiting for the viewer.
            if (!PlayingNextCountdownAllowed || !_playerService.CanAdvanceAutomatically)
            {
                _playingNextRemaining = PlayingNextCountdownSeconds;
                PlayingNextCountdownText.Text = PlayingNextCountdown(_playingNextRemaining);
                PlayingNextCountdownRing.Value = _playingNextRemaining;
                UpdatePlayingNextAutoPlayVisuals();
                return;
            }
            var presentation = Volatile.Read(ref _playingNextPresentationGeneration);
            var manager = _playerService.Manager;
            PlayingNextOverlay.Visibility = Visibility.Collapsed;
            try
            {
                var result = await _playerService.ContinuePlayingNextAsync(Core.Services.PlaybackStartTrigger.Automatic);
                if (result != PlayerService.PlayingNextResult.Admitted &&
                    presentation == Volatile.Read(ref _playingNextPresentationGeneration) &&
                    ReferenceEquals(manager, _playerService.Manager) && _playerService.IsPostRollVideoEnded)
                {
                    // CancelAutomaticAdvance also queues a still-watching update. It must not
                    // turn a failed server mutation into an unattended retry loop.
                    if (result == PlayerService.PlayingNextResult.ShuffleFailed) _failedShufflePresentation = presentation;
                    // A queued viewer start may still be canceled. Keep this card
                    // available, without reviving a dismissed or replaced one.
                    PlayingNextOverlay.Visibility = Visibility.Visible;
                    _playingNextRemaining = PlayingNextCountdownSeconds;
                    PlayingNextCountdownText.Text = PlayingNextCountdown(_playingNextRemaining);
                    PlayingNextCountdownRing.Value = _playingNextRemaining;
                    UpdatePlayingNextAutoPlayVisuals();
                    if (PlayingNextCountdownAllowed && _playerService.HasNextEpisodeForCurrentPlayback &&
                        _playerService.CanAdvanceAutomatically)
                        StartPlayingNextCountdown();
                    else PlayingNextCountdownPanel.Visibility = Visibility.Collapsed;
                }
            }
            catch (Exception ex)
            {
                LocalLog.AppendLine("state_trace.txt", $"PlayingNextTimer error: {ex}");
                ShowPlaybackError($"Failed to start next episode: {ex.Message}");
            }
            return;
        }
        PlayingNextCountdownText.Text = PlayingNextCountdown(_playingNextRemaining);
        PlayingNextCountdownRing.Value = _playingNextRemaining;
    }

    private async Task<bool> GetPlayingNextAutoPlayAsync()
    {
        try
        {
            var response = await _playerService.PlaybackSettingsApi.GetEffectiveSettingsAsync([AutoPlayNextSettingKey]);
            var entry = response.Settings.FirstOrDefault(setting => setting.Key == AutoPlayNextSettingKey);
            return !string.Equals(entry?.EffectiveValue, "false", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            LocalLog.AppendLine("state_trace.txt", $"GetPlayingNextAutoPlayAsync failed: {ex.Message}");
            return true;
        }
    }

    private async Task RefreshPlayingNextAutoPlayAsync(long presentationGeneration)
    {
        var revision = _playingNextAutoPlayRevision;
        var autoPlay = await GetPlayingNextAutoPlayAsync();
        if (revision != _playingNextAutoPlayRevision || presentationGeneration != Volatile.Read(ref _playingNextPresentationGeneration) ||
            PlayingNextOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        ApplyPlayingNextAutoPlay(autoPlay);
    }

    private void OnCreditsAutoPlayPreferenceChanged(bool autoPlay)
    {
        ++_playingNextAutoPlayRevision;
        if (PlayingNextOverlay.Visibility != Visibility.Visible)
        {
            // A pending advance can restore this presentation without reloading the setting.
            _playingNextAutoPlay = autoPlay;
            _playingNextAutoPlayLoaded = true;
            return;
        }
        ApplyPlayingNextAutoPlay(autoPlay);
    }

    private void ApplyPlayingNextAutoPlay(bool autoPlay)
    {
        _playingNextAutoPlay = autoPlay;
        _playingNextAutoPlayLoaded = true;
        // Auto-play governs the next episode only, never the finished screen's own close.
        if (!autoPlay && !_playingNextFinishedCountdown)
        {
            StopPlayingNextCountdown();
            _playingNextRemaining = PlayingNextCountdownSeconds;
            PlayingNextCountdownText.Text = PlayingNextCountdown(_playingNextRemaining);
            PlayingNextCountdownRing.Value = _playingNextRemaining;
        }
        UpdatePlayingNextAutoPlayVisuals();
        if (_playerService.IsPostRollVideoEnded &&
            _playerService.HasNextEpisodeForCurrentPlayback &&
            PlayingNextCountdownAllowed &&
            _playingNextTimer == null)
        {
            _playingNextRemaining = PlayingNextCountdownSeconds;
            PlayingNextCountdownText.Text = PlayingNextCountdown(_playingNextRemaining);
            PlayingNextCountdownRing.Value = _playingNextRemaining;
            StartPlayingNextCountdown();
        }
    }

    private async void PlayingNextAutoplayToggle_Click(object sender, RoutedEventArgs e)
    {
        ++_playingNextAutoPlayRevision;
        var picking = ShuffleActionPending;
        _playingNextAutoPlay = !_playingNextAutoPlay;
        _playingNextAutoPlayLoaded = true;
        if (_playingNextAutoPlay && !picking && _failedShufflePresentation == Volatile.Read(ref _playingNextPresentationGeneration))
            _failedShufflePresentation = -1;
        UpdatePlayingNextAutoPlayVisuals();

        try
        {
            var api = _playerService.PlaybackSettingsApi;
            var owner = api.CaptureContext();
            await api.SetContractSettingValueAsync(owner, AutoPlayNextSettingKey, "profile_device", _playingNextAutoPlay);
            if (api.IsCurrentContext(owner)) api.NotifyLocalizedSettingChanged(AutoPlayNextSettingKey);
        }
        catch (Exception ex)
        {
            LocalLog.AppendLine("state_trace.txt", $"PutDeviceSettingAsync playback.auto_play_next failed: {ex.Message}");
        }

        // Pick Another owns the restart, even if its response beat the setting save.
        if (picking || ShuffleActionPending) return;
        StopPlayingNextCountdown();
        _playingNextRemaining = PlayingNextCountdownSeconds;
        PlayingNextCountdownText.Text = PlayingNextCountdown(_playingNextRemaining);
        PlayingNextCountdownRing.Value = _playingNextRemaining;

        if (PlayingNextCountdownAllowed &&
            _playerService.IsPostRollVideoEnded &&
            PlayingNextOverlay.Visibility == Visibility.Visible)
            StartPlayingNextCountdown();
    }

    private void UpdatePlayingNextAutoPlayVisuals()
    {
        var hasNextEpisode = _playerService.HasNextEpisodeForCurrentPlayback;
        PlayingNextCountdownPanel.Visibility = hasNextEpisode &&
            PlayingNextCountdownAllowed &&
            _playerService.IsPostRollVideoEnded
            ? Visibility.Visible
            : Visibility.Collapsed;
        PlayingNextAutoplayToggle.Visibility = hasNextEpisode ? Visibility.Visible : Visibility.Collapsed;
        PlayingNextAutoplayToggleText.Text = PlayingNextAutoplayText(_playingNextAutoPlay);
        // Auto-play is on but the still-watching limit holds it: without this line the
        // card just sits there with "Auto-play is on" and looks stuck.
        var heldByStillWatching = hasNextEpisode && _playingNextAutoPlayLoaded && _playingNextAutoPlay &&
            _playerService.IsStillWatchingGated;
        if (heldByStillWatching)
            PlayingNextStillWatchingNote.Text = PlayingNextStillWatchingText(
                _playerService.StillWatchingThresholdSetting, _playerService.IsShufflePlayback);
        PlayingNextStillWatchingNote.Visibility = heldByStillWatching ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void PlayingNextPlayNow_Click(object sender, RoutedEventArgs e)
    {
        if (ShuffleActionPending) return;
        var presentation = Interlocked.Increment(ref _playingNextPresentationGeneration);
        var action = _pendingShuffleAction = _playerService.ActiveShuffleId is { } shuffleId
            ? new ShuffleAction(_playerService.Manager, shuffleId, presentation) : null;
        StopPlayingNextCountdown();
        PlayingNextOverlay.Visibility = Visibility.Collapsed;
        var result = PlayerService.PlayingNextResult.Withheld;
        try
        {
            result = await _playerService.ContinuePlayingNextAsync();
        }
        catch (Exception ex)
        {
            // Log and surface the error instead of silently crashing.
            LocalLog.AppendLine("state_trace.txt", $"PlayingNextPlayNow error: {ex}");
            ShowPlaybackError($"Failed to start next episode: {ex.Message}");
        }
        if (action == null) return;
        var current = EndShuffleAction(action);
        if (result == PlayerService.PlayingNextResult.Admitted)
        {
            if (presentation == Volatile.Read(ref _playingNextPresentationGeneration))
                PlayingNextOverlay.Visibility = Visibility.Collapsed;
        }
        else if (current && _playerService.IsPostRollActive && !_playerService.IsWatchTogetherPlayback)
        {
            // A refused solo start needs another viewer decision, never an unattended retry.
            _failedShufflePresentation = presentation;
            PlayingNextOverlay.Visibility = Visibility.Visible;
            UpdateShufflePostRoll();
            if (!_playingNextAutoPlayLoaded) _ = RefreshPlayingNextAutoPlayAsync(presentation);
        }
    }

    private void PlayingNextCancel_Click(object sender, RoutedEventArgs e)
        => DismissPlayingNext();

    private void PlayingNextClose_PointerPressed(
        object sender,
        Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint((UIElement)sender).Properties.IsLeftButtonPressed)
            return;

        // Dismiss on pointer-down so the owned native video HWND cannot regain
        // the gesture before Button.Click is raised during a post-roll resize.
        e.Handled = true;
        DismissPlayingNext();
    }

    private void DismissPlayingNext()
    {
        if (PlayingNextOverlay.Visibility != Visibility.Visible)
            return;

        Interlocked.Increment(ref _playingNextPresentationGeneration);
        StopPlayingNextCountdown();
        PlayingNextOverlay.Visibility = Visibility.Collapsed;
        _playerService.CancelPlayingNext();
    }

    private static string FormatPlayingNextMeta(string? airDate, int runtimeSeconds)
    {
        var parts = new List<string>();
        if (DateTimeOffset.TryParse(airDate, out var parsedDate))
            parts.Add(DateTimeDisplay.FormatDate(parsedDate, medium: true));
        if (runtimeSeconds > 0)
            parts.Add($"{Math.Max(1, (int)Math.Round(runtimeSeconds / 60d))} min");
        return string.Join("  •  ", parts);
    }

    private void UpdatePlayingNextLayout(double windowWidth, double windowHeight)
    {
        if (PlayingNextHero == null || windowWidth <= 0 || windowHeight <= 0)
            return;

        // A fixed width as well as height: the centered panel otherwise sizes the
        // hero from its picture, so it would grow from a sliver when the art arrives.
        var layout = PlayingNextLayout.For(windowWidth);
        var wide = layout.Wide;
        var alignment = wide ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        if (Application.Current.Resources.TryGetValue("AccentBrush", out var accentResource) &&
            accentResource is Microsoft.UI.Xaml.Media.SolidColorBrush accentBrush)
        {
            var color = accentBrush.Color;
            var lamp = Convert.ToInt32(PlayerHudAccent.OnDark($"{color.R:X2}{color.G:X2}{color.B:X2}"), 16);
            PlayingNextLabelText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(255, (byte)(lamp >> 16), (byte)(lamp >> 8), (byte)lamp));
        }
        PlayingNextLabelText.HorizontalAlignment = alignment;
        PlayingNextMetadata.HorizontalAlignment = alignment;
        PlayingNextColumn.HorizontalAlignment = alignment;
        PlayingNextScroller.HorizontalContentAlignment = alignment;
        PlayingNextPrimaryActions.HorizontalAlignment = alignment;
        PlayingNextAutoplayToggle.HorizontalAlignment = alignment;
        foreach (var text in new[] { PlayingNextSeriesText, PlayingNextTitleText, PlayingNextMetaText, PlayingNextOverviewText, PlayingNextStillWatchingNote })
        {
            text.HorizontalAlignment = alignment; text.TextAlignment = wide ? TextAlignment.Left : TextAlignment.Center;
        }
        // Wide: the left margin grows with the window so the picture and its column stay centred.
        PlayingNextComposition.Margin = wide ? new Thickness(layout.LeftMargin, 72, PlayingNextLayout.EdgeMargin, 24) : new Thickness(24, 64, 24, 16);
        PlayingNextComposition.ColumnSpacing = wide ? PlayingNextLayout.Gutter : 0;
        PlayingNextComposition.ColumnDefinitions[0].Width = new GridLength(wide ? layout.SlotWidth : 0);
        // Keep the measured slots stable while changing the desktop breakpoint.
        PlayingNextComposition.RowDefinitions[0].Height = wide ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        PlayingNextComposition.RowDefinitions[1].Height = wide ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(PlayingNextFinishingPanel, wide ? 0 : 1);
        Grid.SetRow(PlayingNextScroller, wide ? 0 : 1);
        PlayingNextFinishingPanel.Width = wide ? double.NaN : layout.SlotWidth;
        PlayingNextFinishingPanel.Margin = wide ? new Thickness(0) : new Thickness(0,0,0,24);
        PlayingNextFinishingSlot.Height = layout.SlotWidth * 9 / 16;
        var availableWidth = layout.ColumnWidth;
        PlayingNextHero.Width = availableWidth;
        PlayingNextHero.Height = Math.Min(availableWidth * 9 / 16, Math.Min(windowHeight * .3, 300));
        FitPlayingNextHeroBesideGutter();
        PositionPlayingNextVideo();
    }

    private bool _playingNextGutterWatched;

    // The picture has a fixed width. While the column scrolls it gives up the scrollbar's gutter instead of being cut by it;
    // its height stays, so the gutter cannot flip the column between scrolling and fitting.
    private void FitPlayingNextHeroBesideGutter()
    {
        if (!_playingNextGutterWatched)
        {
            _playingNextGutterWatched = true;
            PlayingNextScroller.RegisterPropertyChangedCallback(Control.PaddingProperty, (_, _) => FitPlayingNextHeroBesideGutter());
        }
        PlayingNextHero.MaxWidth = Math.Max(0, PlayingNextHero.Width - PlayingNextScroller.Padding.Right);
    }

    private void PlayingNextFinishingSlot_SizeChanged(object sender, SizeChangedEventArgs e) => PositionPlayingNextVideo();
    private void PlayingNextComposition_LayoutUpdated(object? sender, object e) => PositionPlayingNextVideo();
    private Windows.Foundation.Rect? _playingNextVideoBounds;
    private bool _playingNextResizeQueued;

    private void QueuePlayingNextResize()
    {
        if (_playingNextResizeQueued) return;
        _playingNextResizeQueued = true;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _playingNextResizeQueued = false;
            if (Content?.XamlRoot is not { } root) return;
            UpdatePlayingNextLayout(root.Size.Width, root.Size.Height);
            PlayingNextComposition.UpdateLayout();
            _playerService.HandleWindowResize();
        })) _playingNextResizeQueued = false;
    }

    private void PositionPlayingNextVideo()
    {
        if (PlayingNextOverlay.Visibility != Visibility.Visible || Content is not FrameworkElement root || PlayingNextFinishingSlot.ActualWidth <= 0) return;
        var point = PlayingNextFinishingSlot.TransformToVisual(root).TransformPoint(new(0,0));
        var bounds = new Windows.Foundation.Rect(point.X, point.Y, PlayingNextFinishingSlot.ActualWidth, PlayingNextFinishingSlot.ActualHeight);
        if (_playingNextVideoBounds == bounds) return;
        _playingNextVideoBounds = bounds;
        _playerService.PositionPostRollPreview(point.X, point.Y, PlayingNextFinishingSlot.ActualWidth, PlayingNextFinishingSlot.ActualHeight);
    }

    private async Task LoadPlayingNextOnDeckAsync()
    {
        var rowOwner = Interlocked.Increment(ref _playingNextOnDeckGeneration);
        await Task.Yield();
        var nextContentId = _playerService.NextEpisodeContentId;
        var currentContentId = _playerService.WatchDetail?.ContentId;

        try
        {
            var currentSeriesId = _playerService.WatchDetail?.SeriesId;
            var preferences = App.Services.GetRequiredService<EpisodeSpoilerPreferences>();
            await preferences.EnsureLoadedAsync();
            var sections = await App.Services.GetRequiredService<HomeApi>().GetSectionsAsync();
            if (!string.Equals(_playerService.WatchDetail?.ContentId, currentContentId, StringComparison.Ordinal) ||
                PlayingNextOverlay.Visibility != Visibility.Visible)
            {
                return;
            }

            var continueWatching = sections.Sections.FirstOrDefault(section =>
                string.Equals(section.SectionType, "continue_watching", StringComparison.OrdinalIgnoreCase));
            var cards = (continueWatching?.Items ?? [])
                .Where(item =>
                    !string.Equals(item.ContentId, currentContentId, StringComparison.Ordinal) &&
                    (string.IsNullOrWhiteSpace(nextContentId) ||
                     !string.Equals(item.ContentId, nextContentId, StringComparison.Ordinal)) &&
                    (string.IsNullOrWhiteSpace(currentSeriesId) ||
                     !string.Equals(item.SeriesId, currentSeriesId, StringComparison.Ordinal)))
                .Select(item =>
                {
                    var duration = Math.Max(0, item.DurationSeconds ?? 0);
                    var position = Math.Clamp(item.PositionSeconds ?? 0, 0, duration > 0 ? duration : double.MaxValue);
                    var percent = duration > 0 ? Math.Clamp(position / duration * 100, 0, 100) : 0;
                    var minutesLeft = duration > position
                        ? Math.Max(1, (int)Math.Round((duration - position) / 60d))
                        : 0;
                    var episodeMeta = item.SeasonNumber.HasValue && item.EpisodeNumber.HasValue
                        ? $"S{item.SeasonNumber}:E{item.EpisodeNumber}"
                        : "";
                    var ownTitle = EpisodeLabels.OwnTitle(item.EpisodeNumber, item.Title);
                    var displayTitle = string.IsNullOrWhiteSpace(item.SeriesTitle)
                        ? EpisodeLabels.DisplayTitle(item.Type, item.EpisodeNumber, item.Title)
                        : item.SeriesTitle;
                    var subtitle = episodeMeta;
                    if (episodeMeta.Length > 0 && DateTimeDisplay.EpisodeAirDate(item.EpisodeLabels, item.AirDate) is { } dateLabel)
                        subtitle = EpisodeLabels.WithTitle(dateLabel, string.IsNullOrWhiteSpace(item.SeriesTitle) ? null : ownTitle);
                    else if (!string.IsNullOrWhiteSpace(item.SeriesTitle) && ownTitle is not null)
                        subtitle = string.IsNullOrWhiteSpace(subtitle) ? ownTitle : $"{subtitle} · {ownTitle}";
                    else if (string.IsNullOrWhiteSpace(subtitle) && item.Year > 0)
                        subtitle = item.Year.ToString();

                    return new PlayingNextOnDeckItem
                    {
                        ContentId = item.ContentId,
                        Title = displayTitle,
                        Subtitle = subtitle,
                        TimeLeft = minutesLeft > 0 ? $"{minutesLeft} min left" : "",
                        ThumbnailUrl = item.BackdropUrl ?? item.PosterUrl,
                        HideThumbnail = EpisodeSpoilerPolicy.HideImage(item.Type,
                            item.BackdropUrl != null ? item.BackdropIsEpisodeStill : item.PosterIsEpisodeStill,
                            item.UserState?.Played, item.UserState?.IsInProgress, item.PositionSeconds, preferences.HideImages),
                        ProgressPercent = percent,
                    };
                })
                .ToList();

            foreach (var card in cards)
                if (card.ThumbnailUrl is { Length: > 0 } thumbnail)
                    card.ThumbnailSource = card.HideThumbnail
                        ? await LoadEpisodePreviewImageAsync(card.ContentId, thumbnail, true)
                        : new Converters.UrlToImageSourceConverter().Convert(thumbnail, typeof(Microsoft.UI.Xaml.Media.ImageSource), null!, "") as Microsoft.UI.Xaml.Media.ImageSource;
            if (rowOwner != _playingNextOnDeckGeneration || PlayingNextOverlay.Visibility != Visibility.Visible || currentContentId != _playerService.WatchDetail?.ContentId) return;
            PlayingNextOnDeckRepeater.ItemsSource = cards;
            PlayingNextOnDeckScroller.ChangeView(0, null, null, true);
            PlayingNextOnDeckPrev.IsEnabled = false;
            PlayingNextOnDeckNext.IsEnabled = cards.Count > 1;
            PlayingNextOnDeckSection.Visibility = cards.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            LocalLog.AppendLine("state_trace.txt", $"Playing Next On Deck load failed: {ex.Message}");
        }
    }

    private void PlayingNextOnDeckPrev_Click(object sender, RoutedEventArgs e)
    {
        var amount = Math.Max(320, PlayingNextOnDeckScroller.ViewportWidth * 0.8);
        PlayingNextOnDeckScroller.ChangeView(
            Math.Max(0, PlayingNextOnDeckScroller.HorizontalOffset - amount), null, null);
    }

    private void PlayingNextOnDeckNext_Click(object sender, RoutedEventArgs e)
    {
        var amount = Math.Max(320, PlayingNextOnDeckScroller.ViewportWidth * 0.8);
        PlayingNextOnDeckScroller.ChangeView(
            Math.Min(PlayingNextOnDeckScroller.ScrollableWidth,
                PlayingNextOnDeckScroller.HorizontalOffset + amount), null, null);
    }

    private void PlayingNextOnDeckScroller_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        const double epsilon = 1;
        PlayingNextOnDeckPrev.IsEnabled = PlayingNextOnDeckScroller.HorizontalOffset > epsilon;
        PlayingNextOnDeckNext.IsEnabled = PlayingNextOnDeckScroller.HorizontalOffset <
            PlayingNextOnDeckScroller.ScrollableWidth - epsilon;
    }

    private async void PlayingNextOnDeck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PlayingNextOnDeckItem item })
            return;

        Interlocked.Increment(ref _playingNextPresentationGeneration);
        StopPlayingNextCountdown();
        PlayingNextOverlay.Visibility = Visibility.Collapsed;
        try
        {
            await _playerService.PlayAsync(item.ContentId);
        }
        catch (Exception ex)
        {
            LocalLog.AppendLine("state_trace.txt", $"Playing Next On Deck playback failed: {ex}");
            ShowPlaybackError($"Failed to start playback: {ex.Message}");
        }
    }

    /// <summary>F7: update AppWindow.Title on every page navigation.</summary>
    private void OnNavigated_UpdateWindowTitle(object? sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        if (AppWindow == null) return;
        _dynamicShellTitle = false;
        var pageType = e.SourcePageType;
        if (pageType == null)
        {
            AppWindow.Title = DocumentTitle.AppName;
            return;
        }

        // For pages that display a specific item, use a dynamic title
        // instead of the generic page-type label. The actual name gets
        // set later (after the async load) via SetDynamicTitle from the
        // page's code-behind. Start with the generic label as a placeholder
        // so there's never a blank title bar.
        AppWindow.Title = DocumentTitle.FromPageType(pageType);

        // Auto-collapse the nav pane on detail pages so the content gets
        // more horizontal canvas (webui parity — detail pages shift the
        // sidebar from 260px to 64px). Browse-type pages expand back.
        // Only applies in Idle / Minimized states where the pane is
        // visible at all.
        // Navigation never changes pane state. The user's explicit sidebar
        // toggle remains authoritative across browse and detail routes.
    }

    /// <summary>Ctrl+K — global search palette (webui parity with GlobalSearch.tsx).</summary>
    private async void GlobalSearchAccelerator_Invoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (Views.WrappedStory.WrappedOverlay.IsAnyOpen) return;
        await ToggleGlobalSearchAsync();
    }

    private string? CurrentSearchOwner => _navigationService.CurrentPerson?.Invoke() is { SignedIn: true } now ? now.Person : null;

    private void RetireForeignSearch()
    {
        if (_globalSearchOwner == CurrentSearchOwner) return;
        _globalSearchOwner = null;
        _globalSearchQuery = "";
        _activeGlobalSearch?.Hide();
    }

    private async Task ToggleGlobalSearchAsync()
    {
        RetireForeignSearch();
        if (_activeGlobalSearch != null)
        {
            if (_globalSearchOwner != null) _activeGlobalSearch.CloseFromShortcut();
            return;
        }
        if (FocusSettingsSidebarSearch()) return;
        if (TryAdminShellSearch()) return;
        if (CurrentSearchOwner is not { } owner) return;
        var initialQuery = _globalSearchOwner == owner ? _globalSearchQuery : "";
        _globalSearchOwner = owner;
        try
        {
            var dlg = new Controls.GlobalSearchDialog { XamlRoot = this.Content.XamlRoot, InitialQuery = initialQuery };
            _activeGlobalSearch = dlg;
            PlaceLiveDockPicture();
            await dlg.ShowAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GlobalSearchDialog failed: {ex.Message}");
        }
        finally
        {
            _globalSearchQuery = _globalSearchOwner == owner && CurrentSearchOwner == owner
                ? _activeGlobalSearch?.ReopenQuery ?? "" : "";
            _activeGlobalSearch = null;
            PlaceLiveDockPicture();
        }
    }

    /// <summary>
    /// Called by pages (ItemDetailPage, LibraryPage, PersonDetailPage, etc.)
    /// after their data loads to replace the generic window title with the
    /// actual item/library/person name.
    /// </summary>
    public void SetDynamicTitle(string label)
    {
        _dynamicShellTitle = true;
        if (AppWindow != null)
            AppWindow.Title = DocumentTitle.FromLabel(label);
    }

    private async void NavView_Loaded(object sender, RoutedEventArgs e)
    {
        var timing = _navigationHostLoaded ? null : StartupTiming.Current;
        _navigationHostLoaded = true;
        try
        {
            if (TryConsumePendingActivation()) return;
            if (_pendingActivations.HasPending && string.IsNullOrWhiteSpace(_apiClient.BaseUrl))
            {
                // An account link cannot choose a server or restore an unrelated saved account.
                HideMainNavigation();
                _navigationService.Navigate<ServerSelectPage>();
                return;
            }
            timing?.RestoreStarted();
            await TryAutoLoginAsync();
        }
        finally { timing?.RestoreFinished(ContentFrame.Content is HomePage); }
    }

    private void SidebarBrandHost_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        e.Handled = true;
        NavigateToHome();
    }

    private void SidebarBrandHost_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key is not (Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space)) return;
        e.Handled = true;
        NavigateToHome();
    }

    /// <summary>
    /// Receives launch arguments from App. Startup arguments are held in arrival
    /// order until the frame is loaded; later activations are handled in-place.
    /// </summary>
    public void ActivateFromArgument(string? argument)
    {
        if (string.IsNullOrWhiteSpace(argument)) return;
        _pendingActivations.Enqueue(argument);
        if (_navigationHostLoaded) TryConsumePendingActivation();
        Activate();
    }

    private bool TryConsumePendingActivation() => _pendingActivations.DrainReady(
        argument => !_receiverShutdownStarted && !_adminNavigationPending && (!string.IsNullOrWhiteSpace(_apiClient.BaseUrl)
            || !(IsResetActivationRoute(argument) || InviteDeepLink.IsServerLinkRoute(argument))),
        HandleActivation);

    private bool HandleActivation(string argument)
    {
        if (Uri.TryCreate(argument.Trim().Trim('"'), UriKind.Absolute, out var callback) &&
            callback.Scheme == "org.siloserver.silo" && callback.Host.Length == 0 && callback.AbsolutePath == "/auth/callback")
        {
            _autoLoginAttempted = true;
            _ = HandleNativeOAuthActivationAsync(callback.AbsoluteUri);
            return true;
        }
        if (PasswordRecovery.TryParseActivation(argument, _apiClient.BaseUrl, out var resetLink))
        {
            _autoLoginAttempted = true;
            HideMainNavigation();
            _navigationService.Navigate<PasswordRecoveryPage>(resetLink);
            return true;
        }
        if (!InviteDeepLink.TryParse(argument, _apiClient.BaseUrl, out var invitation))
        {
            if (InviteDeepLink.IsServerLinkRoute(argument))
            {
                App.Services.GetRequiredService<ToastService>().Error(AppStrings.Get("native.auth.invite.serverMismatch",
                    fallback: "This invitation could not be opened for the selected server. Select the server that issued it and open the link again."));
                // No page was opened: let cold startup continue with saved-session restore.
            }
            return false;
        }

        // The WebUI does not let an invitation replace an existing signed-in
        // session. Preserve that account and take it home rather than silently
        // clearing credentials or accepting as the wrong user.
        if (_authService.IsLoggedIn)
        {
            if (!string.IsNullOrWhiteSpace(_authService.SelectedProfileId))
                _navigationService.Navigate<HomePage>();
            return true;
        }

        HideMainNavigation();
        _navigationService.Navigate<InviteClaimPage>(invitation);
        return true;
    }

    private async Task HandleNativeOAuthActivationAsync(string callback)
    {
        try
        {
            if (await NativeOAuthCallbacks.TryHandleAsync(callback)) return;
            App.Services.GetRequiredService<ToastService>().Error(AppStrings.Get("web.auth.oauthFailure.sessionExpired", fallback: "This sign-in attempt has expired. Start sign-in again from Silo."));
            if (ContentFrame.Content == null && !_authService.IsLoggedIn)
                _navigationService.Navigate<ServerSelectPage>();
        }
        catch (Exception ex)
        {
            // Callback query values contain one-use credentials; never include the URI or exception message.
            LocalLog.AppendLine("auth_errors.txt", $"native_callback_failed | type={ex.GetType().Name}");
            App.Services.GetRequiredService<ToastService>().Error("Silo could not complete browser sign-in. Please try again.");
        }
    }

    // Current reset links carry the token in the fragment (/reset-password#token); older ones in the path.
    private static bool IsResetActivationRoute(string? argument) => PasswordRecovery.IsResetLinkRoute(argument);

    private void OnNavigated_ConsumePendingActivation(object? sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        if (_navigationHostLoaded && e.SourcePageType != typeof(PasswordRecoveryPage) && _pendingActivations.HasPending
            && !string.IsNullOrWhiteSpace(_apiClient.BaseUrl))
            DispatcherQueue.TryEnqueue(() => TryConsumePendingActivation());
    }

    private bool _autoLoginAttempted;
    private volatile bool _savedRestoreInProgress;

    private async Task TryAutoLoginAsync()
    {
        if (_autoLoginAttempted)
            return;
        _autoLoginAttempted = true;

        var settings = _settingsService.Load();
        HideMainNavigation();
        LocalLog.AppendLine("auth_startup.txt", $"restore_start | saved_servers={settings.Servers.Count}");

        var resolver = new SavedSessionCredentialResolver(_credentialStore);
        ServerEntry? server = null;
        ResolvedSavedSession? savedSession = null;
        foreach (var candidate in settings.Servers.OrderByDescending(entry => entry.LastUsed))
        {
            try
            {
                savedSession = resolver.Resolve(candidate.Url);
                if (savedSession == null)
                    continue;
                server = candidate;
                break;
            }
            catch (Exception ex)
            {
                LocalLog.AppendLine("auth_startup.txt", $"credential_read_failed | type={ex.GetType().Name}");
            }
        }

        if (server == null || savedSession == null)
        {
            LocalLog.AppendLine("auth_startup.txt", "restore_unavailable | reason=no_saved_refresh");
            _navigationService.Navigate<ServerSelectPage>();
            return;
        }

        if (!string.Equals(server.Url, savedSession.ServerUrl, StringComparison.Ordinal))
        {
            server.Url = savedSession.ServerUrl;
            SaveRestoreSettings(settings, "address_migration");
        }
        LocalLog.AppendLine(
            "auth_startup.txt",
            $"restore_candidate | migrated={savedSession.MigratedLegacyCredential}");

        _savedRestoreInProgress = true;
        _authService.ConfigureServer(savedSession.ServerUrl);
        var restoreGeneration = _authService.SetTokens(
            "",
            savedSession.RefreshToken,
            0,
            preserveStoredProfile: true,
            expectedServerUrl: savedSession.ServerUrl);

        var refreshed = false;
        var sessionEnded = false;
        for (var attempt = 1; attempt <= 2 && !refreshed; attempt++)
        {
            try
            {
                using var timeout = new CancellationTokenSource(
                    attempt == 1 ? TimeSpan.FromSeconds(12) : TimeSpan.FromSeconds(8));
                refreshed = await _authService.TryRefreshAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                LocalLog.AppendLine("auth_startup.txt", $"refresh_timeout | attempt={attempt}");
            }
            catch (Exception ex)
            {
                LocalLog.AppendLine("auth_startup.txt", $"refresh_failed | attempt={attempt} | type={ex.GetType().Name}");
            }

            if (refreshed)
                break;

            string? persistedRefresh = null;
            var credentialReadSucceeded = false;
            try
            {
                persistedRefresh = _credentialStore.LoadCredential(savedSession.ServerUrl, "refresh_token");
                credentialReadSucceeded = true;
            }
            catch (Exception ex)
            {
                LocalLog.AppendLine("auth_startup.txt", $"credential_recheck_failed | type={ex.GetType().Name}");
            }

            if (string.IsNullOrWhiteSpace(persistedRefresh))
            {
                sessionEnded = credentialReadSucceeded;
                LocalLog.AppendLine("auth_startup.txt", $"refresh_terminal | attempt={attempt}");
                break;
            }

            if (attempt < 2)
                await Task.Delay(TimeSpan.FromMilliseconds(750));
        }

        if (refreshed)
        {
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                    if (await CompleteAutoLoginAsync(server, settings, restoreGeneration, timeout.Token))
                    {
                        LocalLog.AppendLine("auth_startup.txt", $"restore_complete | attempt={attempt}");
                        _savedRestoreInProgress = false;
                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                    LocalLog.AppendLine("auth_startup.txt", $"bootstrap_timeout | attempt={attempt}");
                }
                catch (Exception ex)
                {
                    LocalLog.AppendLine("auth_startup.txt", $"bootstrap_failed | attempt={attempt} | type={ex.GetType().Name}");
                }

                if (attempt < 2)
                    await Task.Delay(TimeSpan.FromMilliseconds(750));
            }
        }

        if (_authService.IsLoggedIn && _authService.SessionGeneration != restoreGeneration ||
            _authService.ConfiguredServerUrl != savedSession.ServerUrl)
        { _savedRestoreInProgress = false; return; }
        _authService.AbandonRestoreAttempt(restoreGeneration);
        _savedRestoreInProgress = false;
        HideMainNavigation();
        LocalLog.AppendLine("auth_startup.txt", "restore_abandoned");
        if (sessionEnded)
            _navigationService.Navigate<LoginPage>(new LoginNavigationRequest(server, SessionEnded: true));
        else ShowSavedSessionRetry(server);
    }

    private void ShowSavedSessionRetry(ServerEntry server)
    {
        var expectedGeneration = _authService.SessionGeneration;
        LoginNavigationRequest? request = null;
        request = new(server, SessionRestoreUnavailable: true,
            SessionRestoreErrorCode: "session_restore_unavailable", RetryRestoreAsync: Retry);
        _navigationService.Navigate<LoginPage>(request);

        async Task<bool> Retry(CancellationToken ct)
        {
            if (ct.IsCancellationRequested || !_navigationService.IsCurrentEntry(typeof(LoginPage), request) ||
                _authService.SessionGeneration != expectedGeneration || _authService.ConfiguredServerUrl != server.Url)
                throw new OperationCanceledException(ct);
            // The first attempt may already have rotated its refresh token. Never reuse its snapshot.
            var saved = new SavedSessionCredentialResolver(_credentialStore).Resolve(server.Url);
            if (saved == null) throw new ApiException("session_expired", "The saved session has expired. Sign in again.", 401);
            _savedRestoreInProgress = true;
            var generation = _authService.SetTokens("", saved.RefreshToken, 0,
                preserveStoredProfile: true, expectedServerUrl: saved.ServerUrl);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                if (await _authService.TryRefreshAsync(timeout.Token) &&
                    _navigationService.IsCurrentEntry(typeof(LoginPage), request))
                    return await CompleteAutoLoginAsync(server, _settingsService.Load(), generation, timeout.Token);
                if (new SavedSessionCredentialResolver(_credentialStore).Resolve(server.Url) == null)
                    throw new ApiException("session_expired", "The saved session has expired. Sign in again.", 401);
                return false;
            }
            finally
            {
                // Success has entered the authenticated route. Failure retires only this attempt.
                if (_navigationService.IsCurrentEntry(typeof(LoginPage), request))
                {
                    _authService.AbandonRestoreAttempt(generation);
                    expectedGeneration = _authService.SessionGeneration;
                }
                _savedRestoreInProgress = false;
            }
        }
    }

    private static void OnNavigated_AnimatePageEntrance(
        object? sender,
        Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        // A page change that eases in owns the incoming root's opacity and offset
        // for its animation; normalizing it here would cut the entrance short.
        if (e.NavigationTransitionInfo is { } transition
            && transition is not Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo)
            return;
        if (e.Content is FrameworkElement content)
            PageTransitionHelper.AnimateEntrance(content);
    }

    private void SaveRestoreSettings(AppSettings settings, string step)
    {
        // Keep using the in-memory settings if the file cannot be written. Persistence
        // must not block navigation or turn a valid restored session into a sign-in error.
        try { _settingsService.Save(settings); }
        catch (Exception ex)
        {
            LocalLog.AppendLine("auth_startup.txt", $"settings_save_failed | step={step} | type={ex.GetType().Name}");
        }
    }

    private async Task<bool> CompleteAutoLoginAsync(
        ServerEntry server,
        AppSettings settings,
        long restoreGeneration,
        CancellationToken cancellationToken)
    {
        var user = _authService.CurrentUser ?? await _authApi.GetMeAsync(cancellationToken);
        if (!_authService.SetCurrentUser(user, restoreGeneration))
            return false;

        if (user.PasswordChangeRequired)
        {
            HideMainNavigation();
            _navigationService.Navigate<ChoosePasswordPage>();
            return true;
        }

        if (settings.ProfileLaunchMode == "ask")
        {
            // Profile choice is a local launch preference. Authentication is
            // restored, but no saved PIN authority or automatic profile choice
            // may bypass the picker when the user requested it every launch.
            HideMainNavigation();
            _navigationService.Navigate<ProfileSelectPage>();
            return true;
        }

        var profilesResponse = await _authApi.GetProfilesAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_authService.SessionGeneration != restoreGeneration || _authService.ConfiguredServerUrl != server.Url) return false;
        var selectedProfile = !string.IsNullOrEmpty(settings.LastProfileId)
            ? profilesResponse.Profiles.FirstOrDefault(profile => profile.Id == settings.LastProfileId)
            : null;

        selectedProfile ??= profilesResponse.Profiles.Count == 1 && !profilesResponse.Profiles[0].HasPin
            ? profilesResponse.Profiles[0]
            : null;

        if (selectedProfile == null)
        {
            SaveRestoreSettings(settings, "profile_picker");
            HideMainNavigation();
            _navigationService.Navigate<ProfileSelectPage>();
            return true;
        }

        if (selectedProfile.HasPin)
        {
            var persistedProfile = _authService.LoadPersistedProfileSession(server.Url);
            if (persistedProfile is null ||
                !string.Equals(persistedProfile.Value.ProfileId, selectedProfile.Id, StringComparison.Ordinal))
            {
                SaveRestoreSettings(settings, "profile_pin_required");
                HideMainNavigation();
                _navigationService.Navigate<ProfileSelectPage>();
                return true;
            }

            _authService.SelectProfile(
                selectedProfile.Id,
                persistedProfile.Value.ProfileToken,
                selectedProfile);
            _catalogApi.InvalidateLibraryCache();
            try
            {
                await _catalogApi.GetLibrariesAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (_authService.SessionGeneration != restoreGeneration || _authService.ConfiguredServerUrl != server.Url) return false;
            }
            catch (ApiException ex) when (ex.ErrorCode == "profile_unverified")
            {
                HideMainNavigation();
                _navigationService.Navigate<ProfileSelectPage>();
                return true;
            }
        }
        else
        {
            _authService.SelectProfile(selectedProfile.Id, profile: selectedProfile);
            _catalogApi.InvalidateLibraryCache();
        }

        var profileChanged = settings.LastProfileId != selectedProfile.Id;
        settings.LastProfileId = selectedProfile.Id;
        server.LastUsed = DateTime.UtcNow;
        // Persist a new choice before leaving restore. On a routine launch only
        // the last-used timestamp changed. Its flush can overlap Home loading.
        if (profileChanged) SaveRestoreSettings(settings, "profile_restored");
        else _ = SaveRestoredProfileAsync(settings);
        if (!TryEnterAuthenticatedPage(typeof(HomePage), null, out var navigationFailure))
        {
            // Authentication and profile restoration already succeeded. A XAML
            // or page-construction failure must never discard the valid rotated
            // refresh token and force another login.
            LocalLog.AppendLine(
                "auth_startup.txt",
                $"home_navigation_failed | type={navigationFailure?.GetType().Name ?? "Unknown"}");
            HideMainNavigation();
            _navigationService.Navigate<ProfileSelectPage>();
        }
        return true;
    }

    private async Task SaveRestoredProfileAsync(AppSettings settings)
    {
        try { await _settingsService.SaveInBackground(settings); }
        catch (Exception ex)
        {
            LocalLog.AppendLine("auth_startup.txt", $"settings_save_failed | step=profile_restored | type={ex.GetType().Name}");
        }
    }

    private bool _navInitialized;
    private bool _pendingAccessRefresh;
    private bool _pendingDetailCatchUp;
    private bool _pendingDetailCatchUpRequiresRemount;
    private ApiRequestContext? _pendingHomeCatchUp;
    private string? _hydratedShellKey;
    private bool _playerPrewarmed;

    private async Task QueuePlayerPrewarmAsync()
    {
        // Let Home present its first content first. A slow or unavailable server
        // must not indefinitely delay preparation for the first Play.
        if (StartupTiming.Current is { } startup)
            await Task.WhenAny(startup.Presented, Task.Delay(TimeSpan.FromSeconds(3)));
        if (_windowClosed) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_windowClosed || _playerPrewarmed || !CanExposeAuthenticatedNavigation) return;
            _playerPrewarmed = true;
            TryShellAction("player_prewarm", () => _playerService.Prewarm());
        });
    }

    private sealed record PluginAppNavTag(int InstallationId, string RoutePath, string Label);

    private bool CanExposeAuthenticatedNavigation =>
        _authService.IsLoggedIn &&
        !_authService.PasswordChangeRequired &&
        !string.IsNullOrWhiteSpace(_authService.SelectedProfileId);

    private void OnAccessChanged(ApiRequestContext context)
    {
        var owner = _apiClient.CaptureIdentityContext();
        bool IsCurrentAccess()
        {
            // A reconnect can advance the request generation before retirement reaches the UI.
            var current = _apiClient.CaptureContext();
            return (context with { RequestContextGeneration = current.RequestContextGeneration }) == current &&
                _apiClient.IsCurrentIdentityContext(owner);
        }
        if (!IsCurrentAccess()) return;
        App.Services.GetRequiredService<SettingsApi>().LibraryPageState.Invalidate();
        _playerService.NoteCompanionAccessChanged();
        void Refresh()
        {
            if (!IsCurrentAccess() || !CanExposeAuthenticatedNavigation) return;
            using (UiStallLog.Shared.Measure("access-change", UiStallMonitor.LocationOf(ContentFrame.Content)))
            {
                RefreshAppLanguageForOwner(catchUp: true);
                _catalogApi.InvalidateLibraryCache();
                _catalogApi.InvalidateFilterCache();
                _catalogApi.InvalidateRatingCapability();
                App.Services.GetRequiredService<ItemDetailPrefetchCache>().Clear();
                CancelShellHydration();
                RetireSidebarNavigation(retireCustomization: false);
                _pendingAccessRefresh = true;
            }
            ApplyPendingAccessRefresh();
        }
        if (DispatcherQueue.HasThreadAccess) Refresh();
        else DispatcherQueue.TryEnqueue(Refresh);
    }

    private static void NotePointerAction(string kind, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        // Pointer timestamps are in microseconds since boot, before child handlers run.
        var timestamp = e.GetCurrentPoint(null).Timestamp;
        long? age = timestamp == 0 ? null : Math.Max(0, UiStallMonitor.BootMilliseconds - (long)(timestamp / 1_000));
        UiStallLog.PointerPress? press = kind == "click" && timestamp != 0 ? new(e.Pointer.PointerId, timestamp) : null;
        UiStallLog.Shared.NoteInput(kind, e.OriginalSource?.GetType().Name, age, press);
    }

    private void OnReadCatchUpRequested(ApiRequestContext context)
    {
        if (_apiClient.IsCurrentContext(context)) App.Services.GetRequiredService<SettingsApi>().LibraryPageState.Invalidate();
        _realtimeMediaStateRefresh.CatchUp(context);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_windowClosed || !_apiClient.IsCurrentContext(context) || !CanExposeAuthenticatedNavigation) return;
            using var stall = UiStallLog.Shared.Measure("catch-up", UiStallMonitor.LocationOf(ContentFrame.Content));
            _playerService.RefreshNextUpAfterReconnect();
            _playerService.ReloadCompanion();
            RefreshAppLanguageForOwner(catchUp: true);
            _ = App.Services.GetRequiredService<CardOverlayService>().RefreshUnstartedCountsAsync();
            _catalogApi.InvalidateLibraryCache();
            _catalogApi.InvalidateFilterCache();
            _catalogApi.InvalidateRatingCapability();
            App.Services.GetRequiredService<ItemDetailPrefetchCache>().Clear();
            // Keep healthy details mounted, but do not drop shell hydration
            // (including when foreground playback defers it).
            if (ContentFrame.Content is ItemDetailPage detail)
            {
                _pendingDetailCatchUp = true;
                // Remember the decision while playback defers shell hydration:
                // a pre-reconnect companion response may finish in the meantime.
                _pendingDetailCatchUpRequiresRemount |= !detail.CanPreserveOnReconnect;
                ApplyPendingAccessRefresh();
                return;
            }
            // The server drops the event channel every few minutes. A loaded library
            // grid merges the catch-up in place; remounting it reset the scroll to the top.
            if (ContentFrame.Content is LibraryPage library)
            {
                library.HideUnconfirmedCatalogRows();
                _pendingDetailCatchUp = true;
                _pendingDetailCatchUpRequiresRemount |= !library.CanPreserveOnReconnect;
                ApplyPendingAccessRefresh();
                return;
            }
            if (ContentFrame.Content is IssueDetailPage or LivePage or TasteSeedPage)
            {
                // Catch up in place to keep drafts, filters, scroll and dialogs mounted.
                _pendingDetailCatchUp = true;
                ApplyPendingAccessRefresh();
                return;
            }
            if (ContentFrame.Content is HomePage home)
            {
                // The events socket reconnects every few minutes during long
                // playback. Rebuilding Home for each one recreated every row
                // and card when the player closed, and full GCs then had to
                // walk both the new and the retired page.
                if (!IsHomeVisible)
                {
                    // Adopt the same-owner context while Home is covered.
                    home.ViewModel.AdoptReconnectContext(context);
                    _pendingHomeCatchUp = context;
                    return;
                }
                if (NavView.IsPaneVisible)
                {
                    CatchUpHome(home, context);
                    return;
                }
            }
            _pendingAccessRefresh = true;
            ApplyPendingAccessRefresh();
        });
    }

    private void CatchUpHome(HomePage home, ApiRequestContext context)
    {
        _ = RunShellWorkAsync("home_catchup_artwork_widths", () => LearnArtworkWidthsAsync(_shellHydrationCts?.Token ?? default));
        CatchUpLiveDock();
        _ = home.CatchUpAfterReconnectAsync(context);
        if (_hydratedShellKey is { } shellKey &&
            _shellHydrationCts is { IsCancellationRequested: false } owner)
        {
            // Readiness retains the accepted menu during a transient
            // failure; unavailable customization still needs a retry.
            if (!_sidebarCustomizationReady || _uiCustomizationService.IsUnavailable)
                _ = RunShellWorkAsync("home_catchup_ui_customization",
                    () => LoadSidebarCustomizationAsync(shellKey, owner.Token));
            if (_viewModel.NeedsLibraryReload)
                _ = RunShellWorkAsync("home_catchup_library_navigation",
                    () => _viewModel.ReloadLibrariesAsync(owner.Token));
            if (!_sidebarPinsReady)
                _ = RunShellWorkAsync("home_catchup_sidebar_pins",
                    () => RefreshSidebarPinsAsync(shellKey, owner.Token));
            // Changes made elsewhere while the event channel was away.
            else if (_uiCustomizationService.UsesShortcutPins)
                _ = RunShellWorkAsync("home_catchup_sidebar_shortcuts", () => CatchUpShortcutPinsAsync(shellKey, owner.Token));
        }
    }

    /// <summary>Runs a catch-up that arrived while playback covered Home, once Home is visible again.</summary>
    private void ApplyPendingHomeCatchUp()
    {
        if (_pendingHomeCatchUp is not { } context || !CanExposeAuthenticatedNavigation || !NavView.IsPaneVisible ||
            !IsHomeVisible) return;
        _pendingHomeCatchUp = null;
        // A pending access change already remounts the route.
        if (_pendingAccessRefresh) return;
        if (ContentFrame.Content is HomePage home && _apiClient.IsCurrentContext(context))
        {
            using var stall = UiStallLog.Shared.Measure("catch-up", new(nameof(HomePage)));
            CatchUpHome(home, context);
        }
        // Playback moved off Home, or the context moved on without a newer
        // catch-up: keep the ordinary route refresh.
        else _pendingAccessRefresh = true;
    }

    private void OnAccountAuthorityChanged()
    {
        void Refresh()
        {
            UpdateViewAsBanner();
            // A switch in place (Settings) has no navigation of its own to drop the last person's history.
            _navigationService.ReconcileHistory();
            if (ContentFrame.Content is Views.Admin.AdminShellPage admin) admin.ReconcileFrameOwner();
            if (ContentFrame.Content is CollectionEditorPage editor) editor.ReconcileEditorOwner(_navigationService);
            RetireForeignSearch();
            DecodedArtworkCache.RetirePreviousOwners();
            RefreshAppLanguageForOwner();
            // Finishing artwork loaded for one profile is not shown to the next.
            UpdatePlayingNextFinishingArt();
            if (_hydratedShellKey != null &&
                (!CanExposeAuthenticatedNavigation || !string.Equals(_hydratedShellKey, GetAuthenticatedShellKey(), StringComparison.Ordinal)))
            {
                ResetShellProfile(_authService.SelectedProfile);
                RetireSidebarNavigation();
                CancelShellHydration();
                _hydratedShellKey = null;
            }
            // Initial login still belongs to the profile/bootstrap flow.
            if (!CanExposeAuthenticatedNavigation || !NavView.IsPaneVisible) return;
            if (_playerService.State is PlayerState.Expanded or PlayerState.Fullscreen)
            {
                // Every reconnect and token refresh re-reads the account. Only a
                // new shell identity needs the deferred route remount.
                if (!string.Equals(_hydratedShellKey, GetAuthenticatedShellKey(), StringComparison.Ordinal))
                    _pendingAccessRefresh = true;
                return;
            }
            ShowMainNavigation();
        }
        if (DispatcherQueue.HasThreadAccess) Refresh();
        else DispatcherQueue.TryEnqueue(Refresh);
    }

    private void ApplyPendingAccessRefresh(bool shellHydrationStarted = false)
    {
        ApplyPendingHomeCatchUp();
        if ((!_pendingAccessRefresh && !_pendingDetailCatchUp) || !CanExposeAuthenticatedNavigation ||
            _playerService.State is PlayerState.Expanded or PlayerState.Fullscreen) return;
        // Admin hides the shell pane, not the guide beside a docked channel.
        CatchUpLiveDock();
        if (!NavView.IsPaneVisible) return;
        using var stall = UiStallLog.Shared.Measure("access-refresh", UiStallMonitor.LocationOf(ContentFrame.Content));
        // Access changes still remount the route. Reconnect alone preserves pages that refresh in place.
        var catchUpIssue = _pendingDetailCatchUp && !_pendingAccessRefresh ? ContentFrame.Content as IssueDetailPage : null;
        var catchUpLive = _pendingDetailCatchUp && !_pendingAccessRefresh ? ContentFrame.Content as LivePage : null;
        var preserveDetail = !_pendingAccessRefresh && (catchUpIssue != null || catchUpLive != null
            || ContentFrame.Content is TasteSeedPage picker && picker.ViewModel.Session?.CanPreserveOnReconnect == true
            || (!_pendingDetailCatchUpRequiresRemount
                && (ContentFrame.Content is ItemDetailPage detail && detail.CanPreserveOnReconnect
                    || ContentFrame.Content is LibraryPage retainedLibrary && retainedLibrary.CanPreserveOnReconnect)));
        // A retained library rereads its loaded windows in place (merged, not reset).
        if (preserveDetail && _pendingDetailCatchUp && ContentFrame.Content is LibraryPage catchUpLibrary)
            _ = catchUpLibrary.CatchUpAfterReconnectAsync();
        _pendingAccessRefresh = false;
        _pendingDetailCatchUp = false;
        _pendingDetailCatchUpRequiresRemount = false;
        if (catchUpIssue != null)
            _ = RunShellWorkAsync("issue_detail_catch_up", catchUpIssue.CatchUpAfterReconnectAsync);
        if (_liveDockGuide == null && catchUpLive != null)
            _ = RunShellWorkAsync("live_catch_up", catchUpLive.CatchUpAfterReconnectAsync);
        if (shellHydrationStarted || !string.Equals(_hydratedShellKey, GetAuthenticatedShellKey(), StringComparison.Ordinal))
        {
            // A new request authority needs the complete hydration once. Show
            // owns it; do not cancel it when Show calls back with the new key.
            if (!shellHydrationStarted) ShowMainNavigation();
            if (!preserveDetail && ContentFrame.Content is not BoxSetPage)
                TryShellAction("access_active_route", () => _navigationService.RefreshCurrentEntry());
            return;
        }
        if (!preserveDetail) ShowMainNavigation();
        CancelShellHydration();
        _shellHydrationCts = new CancellationTokenSource();
        var shellKey = GetAuthenticatedShellKey();
        _hydratedShellKey = shellKey;
        var token = _shellHydrationCts.Token;
        // AccessChanged already retires authorized data. Transport-only catch-up
        // keeps the accepted same-identity snapshot until replacement reads succeed.
        _ = RunShellWorkAsync("access_ui_customization", () => LoadSidebarCustomizationAsync(shellKey, token));
        _ = RunShellWorkAsync("access_artwork_widths", () => LearnArtworkWidthsAsync(token));
        _ = RunShellWorkAsync("access_library_navigation", () => LoadShellNavigationAsync(shellKey, token));
        _ = RunShellWorkAsync("access_navigation_capabilities", () => RefreshUserNavigationCapabilitiesAsync(shellKey, token));
        _ = RunShellWorkAsync("access_profile_display", () => UpdateProfileDisplayAsync(shellKey, token));
        QueuePluginAppsIfNeeded(shellKey, token);
        // Foreground playback retains its surface and requests. Catch up the covered route when it becomes useful.
        // Box sets consume LibraryCacheInvalidated in place. Re-navigation would
        // retire the visit (and accepted playback still preparing in Idle/Minimized).
        if (!preserveDetail && ContentFrame.Content is not BoxSetPage)
            TryShellAction("access_active_route", () => _navigationService.RefreshCurrentEntry());
    }

    public void ShowMainNavigation()
    {
        if (!CanExposeAuthenticatedNavigation)
        {
            HideMainNavigation();
            return;
        }

        _mainNavigationHidePending = false; // a hide still waiting to apply must not hide the shown shell
        // Restored sessions reach the shell without a later profile event; the same owner is a no-op.
        RefreshAppLanguageForOwner();
        var shellKey = GetAuthenticatedShellKey();
        var shouldHydrateShell = !string.Equals(_hydratedShellKey, shellKey, StringComparison.Ordinal);
        if (shouldHydrateShell)
        {
            ResetShellProfile(_authService.SelectedProfile);
            RetireSidebarNavigation();
            _hydratedShellKey = shellKey;
            CancelShellHydration();
            _shellHydrationCts = new CancellationTokenSource();
            _notificationUnreadCount = 0;
            TryShellAction("shared_appearance_reset", _themeService.ResetSharedAppearance);
            ResetShellBranding();
            UpdateSidebarPanePresentation(NavView.IsPaneOpen);
        }

        // None of the shell decoration below is allowed to invalidate a
        // successful profile selection or page navigation. Themes, plugin
        // links, library pins, and player prewarming are all supplemental.
        TryShellAction("shell_visibility", () =>
        {
            // HideMainNavigation closes the pane while login/profile selection
            // owns the window. Restore the user's last explicit desktop state
            // before revealing it so the wrong state cannot render for a frame.
            var desiredPaneOpen = !_isNarrowShell && DesktopSidebarIsOpen;
            if (NavView.IsPaneOpen != desiredPaneOpen)
                NavView.IsPaneOpen = desiredPaneOpen;
            if (!NavView.IsPaneVisible && !IsAdminShellActive)
                NavView.IsPaneVisible = true;
            ApplyResponsiveShellLayout();
            UpdateSidebarPanePresentation(NavView.IsPaneOpen);
        });

        if (shouldHydrateShell)
        {
            var shellToken = _shellHydrationCts!.Token;
            _playerService.RefreshConnectionObservation();
            var cardOverlayService = App.Services.GetRequiredService<CardOverlayService>();
            cardOverlayService.Invalidate();
            _uiCustomizationService.Invalidate();
            _ = RunShellWorkAsync(
                "card_overlay_settings",
                () => cardOverlayService.EnsureLoadedAsync(shellToken));
            _ = RunShellWorkAsync("ui_customization", () => LoadSidebarCustomizationAsync(shellKey, shellToken));
            _ = RunShellWorkAsync("artwork_widths", () => LearnArtworkWidthsAsync(shellToken));
            _ = RunShellWorkAsync("profile_display", () => UpdateProfileDisplayAsync(shellKey, shellToken));
            _ = RunShellWorkAsync(
                "user_navigation_capabilities",
                () => RefreshUserNavigationCapabilitiesAsync(shellKey, shellToken));
            _ = RunShellWorkAsync("theme_sync", () => SyncThemeAfterNavigationAsync(shellKey, shellToken));
            TryShellAction("theme_switcher", BuildThemeDots);
            QueuePluginAppsIfNeeded(shellKey, shellToken);
            EnsureNotificationSubscription(shellKey);

            // Build the hidden native video host only after authentication and
            // profile selection, at low dispatcher priority. This keeps the first
            // page paint responsive while removing libmpv cold-start work from the
            // user's first Play click.
            if (!_playerPrewarmed)
                _ = RunShellWorkAsync("player_prewarm_queue", QueuePlayerPrewarmAsync);
        }

        if (!_navInitialized)
        {
            _navInitialized = true;

            // Watch for library changes to update nav (marshal to UI thread)
            _viewModel.Libraries.CollectionChanged += (_, _) =>
            {
                UpdateLibraryNavItems();
            };
        }

        if (shouldHydrateShell)
        {
            // Start on the UI context so ObservableCollection changes remain on
            // the owning dispatcher after awaited network requests. Task.Run here
            // previously let sidebar loading race the profile transition.
            var shellToken = _shellHydrationCts!.Token;
            _ = RunShellWorkAsync(
                "library_navigation_load",
                () => LoadShellNavigationAsync(shellKey, shellToken));
        }
        ApplyPendingAccessRefresh(shellHydrationStarted: shouldHydrateShell);
    }

    private async Task LoadSidebarCustomizationAsync(string shellKey, CancellationToken token)
    {
        var context = _apiClient.CaptureContext();
        await _uiCustomizationService.EnsureLoadedAsync(token);
        if (!_apiClient.IsCurrentContext(context) || !IsCurrentShellHydration(shellKey, token)) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_apiClient.IsCurrentContext(context) || !IsCurrentShellHydration(shellKey, token)) return;
            _sidebarCustomizationReady = true;
            ApplyPrimaryMenuCustomization();
        });
    }

    private bool IsCurrentShellHydration(string shellKey, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested &&
        CanExposeAuthenticatedNavigation &&
        string.Equals(_hydratedShellKey, shellKey, StringComparison.Ordinal) &&
        string.Equals(GetAuthenticatedShellKey(), shellKey, StringComparison.Ordinal);

    private void CancelShellHydration()
    {
        _shellHydrationCts?.Cancel();
        _shellHydrationCts?.Dispose();
        _shellHydrationCts = null;
    }

    private void EnsureNotificationSubscription(string shellKey)
    {
        if (_notificationSubscription != null &&
            string.Equals(_notificationSubscriptionShellKey, shellKey, StringComparison.Ordinal))
        {
            return;
        }

        ReleaseNotificationSubscription();
        _notificationSubscriptionShellKey = shellKey;
        // catalog: another device's metadata save must drop cached item detail and
        // refresh an open detail page (DetailMetadataChangeHub), not only Home and Library.
        _notificationSubscription = _eventChannel.Subscribe("notifications", "user_settings", "user_state", "catalog");
        if (_eventChannel.TryGetLatestSnapshot("notifications", out var cached))
            OnShellEventSnapshot("notifications", cached);
    }

    private void ReleaseNotificationSubscription()
    {
        _realtimeMediaStateRefresh.Reset();
        _notificationSubscription?.Dispose();
        _notificationSubscription = null;
        _notificationSubscriptionShellKey = null;
        ReleaseLiveSubscription();
    }

    private void OnShellEventSnapshot(string channel, System.Text.Json.JsonElement data)
    {
        var subscription = _notificationSubscription;
        if (subscription == null ||
            !string.Equals(channel, "notifications", StringComparison.OrdinalIgnoreCase) ||
            data.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return;
        }

        var selectedProfileId = _authService.SelectedProfileId;
        var unread = 0;
        foreach (var row in data.EnumerateArray())
        {
            if (!NotificationBelongsToSelectedProfile(row, selectedProfileId))
                continue;
            if (!row.TryGetProperty("read_at", out var readAt) ||
                readAt.ValueKind is System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined ||
                (readAt.ValueKind == System.Text.Json.JsonValueKind.String &&
                 string.IsNullOrWhiteSpace(readAt.GetString())))
            {
                unread++;
            }
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (subscription != _notificationSubscription) return;
            // The realtime snapshot contains at most 25 recent unread rows.
            // Preserve a larger exact count already loaded from REST instead
            // of briefly regressing the badge to the snapshot lower bound.
            _notificationUnreadCount = Math.Max(_notificationUnreadCount, unread);
            UpdateSidebarPanePresentation(NavView.IsPaneOpen);
            // The realtime snapshot is capped at 25 unread rows. At the cap,
            // refresh the exact count just as the current WebUI does.
            if (unread >= 25)
                _ = RefreshExactNotificationCountAsync(_notificationSubscriptionShellKey!);
        });
    }

    private void OnShellEvent(
        string channel,
        string eventName,
        System.Text.Json.JsonElement data)
    {
        var subscription = _notificationSubscription;
        if (subscription != null && CanExposeAuthenticatedNavigation)
        {
            _realtimeMediaStateRefresh.ReceiveRealtime(channel, eventName, data);
            App.Services.GetService<DetailMetadataChangeHub>()?.Receive(channel, eventName, data);
            _apiClient.LocalizedReads.NotifyRealtime(channel, eventName, data, _authService.SelectedProfileId);
            App.Services.GetRequiredService<SettingsApi>().LibraryPageState.NotifyRealtime(channel, eventName, data);
            if (channel == "user_settings" && eventName == "user_settings.changed" &&
                data.ValueKind == System.Text.Json.JsonValueKind.Object && data.TryGetProperty("key", out var countKey) &&
                countKey.ValueKind == System.Text.Json.JsonValueKind.String && countKey.GetString() == CardOverlayService.UnstartedCountsKey &&
                NotificationBelongsToSelectedProfile(data, _authService.SelectedProfileId))
                DispatcherQueue.TryEnqueue(() => _ = App.Services.GetRequiredService<CardOverlayService>().RefreshUnstartedCountsAsync());
            if (channel == "user_settings" && eventName == "user_settings.changed" &&
                data.ValueKind == System.Text.Json.JsonValueKind.Object && data.TryGetProperty("key", out var key) &&
                key.ValueKind == System.Text.Json.JsonValueKind.String && key.GetString() == "ui.disabled_library_ids" &&
                NotificationBelongsToSelectedProfile(data, _authService.SelectedProfileId))
                _catalogApi.InvalidateLibraryCache();
            App.Services.GetService<NotInterestedService>()?.ReceiveRealtime(channel, eventName, data);
            NotifyEpisodeSpoilerSettingFromRealtime(channel, eventName, data);
            NotifyShortcutPinsFromRealtime(channel, eventName, data);
            NotifyInheritedPreferenceFromRealtime(channel, eventName, data);
            NotifyAppLanguageFromRealtime(channel, eventName, data);
            _playerService.ReceivePlaybackSettingChange(channel, eventName, data);
            if (channel == "user_settings")
                App.Services.GetService<ThemeMusicService>()?.ReceiveSettingChange(channel, eventName, data);
        }
        if (subscription == null ||
            !string.Equals(channel, "notifications", StringComparison.OrdinalIgnoreCase) ||
            !NotificationBelongsToSelectedProfile(data, _authService.SelectedProfileId))
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (subscription != _notificationSubscription) return;
            if (string.Equals(eventName, "notification.created", StringComparison.OrdinalIgnoreCase))
            {
                var isUnread = !data.TryGetProperty("read_at", out var readAt) ||
                    readAt.ValueKind is System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined ||
                    (readAt.ValueKind == System.Text.Json.JsonValueKind.String &&
                     string.IsNullOrWhiteSpace(readAt.GetString()));
                if (isUnread)
                {
                    ++_notificationEventRevision;
                    _notificationUnreadCount++;
                }
                // The WebUI toasts every arrival of a toasting type, read or not, wherever the viewer is.
                NotificationToastPresenter.Show(App.Services.GetRequiredService<ToastService>(), data);
            }
            else if (string.Equals(eventName, "notification.read", StringComparison.OrdinalIgnoreCase))
            {
                var all = data.TryGetProperty("all", out var allValue) &&
                    allValue.ValueKind == System.Text.Json.JsonValueKind.True;
                if (all || data.TryGetProperty("through_created_at", out _))
                {
                    // The server marked through a cutoff. Later deliveries may still be unread.
                    _ = RefreshExactNotificationCountAsync(_notificationSubscriptionShellKey!);
                    return;
                }
                if (!data.TryGetProperty("id", out var id) || id.ValueKind != System.Text.Json.JsonValueKind.String) return;
                ++_notificationEventRevision;
                _notificationUnreadCount = Math.Max(0, _notificationUnreadCount - 1);
            }
            else
            {
                return;
            }

            UpdateSidebarPanePresentation(NavView.IsPaneOpen);
        });
    }

    private static bool NotificationBelongsToSelectedProfile(
        System.Text.Json.JsonElement data,
        string? selectedProfileId)
    {
        if (!data.TryGetProperty("profile_id", out var profileValue) ||
            profileValue.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            return true;
        }

        var eventProfileId = profileValue.GetString();
        return string.IsNullOrWhiteSpace(eventProfileId) ||
            string.IsNullOrWhiteSpace(selectedProfileId) ||
            string.Equals(eventProfileId, selectedProfileId, StringComparison.Ordinal);
    }

    private void OnMarkedAllRead(ApiRequestContext context)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_notificationsApi.IsCurrentContext(context) && _notificationSubscriptionShellKey is { } shellKey)
                _ = RefreshExactNotificationCountAsync(shellKey, _shellHydrationCts?.Token ?? default, retryOnFailure: true);
        });
    }

    private async Task RefreshExactNotificationCountAsync(
        string shellKey, CancellationToken ct = default, bool retryOnFailure = false)
    {
        var request = ++_notificationCountRequest;
        var context = _notificationsApi.RequestContext;
        bool IsCurrent() => !_windowClosed && request == _notificationCountRequest &&
            IsCurrentShellHydration(shellKey, ct) && _notificationsApi.IsCurrentContext(context);
        try
        {
            while (IsCurrent())
            {
                var revision = _notificationEventRevision;
                int count;
                try
                {
                    count = await _notificationsApi.GetUnreadCountAsync(ct);
                }
                catch when (retryOnFailure && IsCurrent())
                {
                    // The POST already succeeded. Retry only the authoritative count.
                    retryOnFailure = false;
                    await Task.Delay(250, ct);
                    continue;
                }
                if (!IsCurrent()) return;
                // A delivery or individual read raced this request. Its delta may already be in the response.
                if (revision != _notificationEventRevision) continue;
                _notificationUnreadCount = count;
                UpdateSidebarPanePresentation(NavView.IsPaneOpen);
                return;
            }
        }
        catch
        {
            // Keep the displayed count until the next successful refresh.
        }
    }

    private void NavigationBackAccelerator_Invoked(
        Microsoft.UI.Xaml.Input.KeyboardAccelerator sender,
        Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = Views.WrappedStory.WrappedOverlay.IsAnyOpen || TryHandleShellBack();
    }

    private void RootGrid_PointerPressed(
        object sender,
        Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        // Observe this routed press once, before it can synchronously commit Back.
        NotePointerAction("click", e);
        if (e.Handled) return;
        var point = e.GetCurrentPoint(RootGrid);
        if (point.Properties.IsXButton1Pressed)
            e.Handled = TryHandleShellBack();
    }

    private void RootGrid_KeyDown(
        object sender,
        Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape
            && _playerService.State == PlayerState.Minimized
            && _playerService.BufferingQualityPill is "prompt" or "undo")
        {
            _playerService.KeepBufferingQuality();
            e.Handled = true;
            return;
        }
        if (e.Key != Windows.System.VirtualKey.GamepadB)
            return;

        e.Handled = TryHandleShellBack();
    }

    private bool TryHandleShellBack()
    {
        if (_playerService.BufferingQualityPill is "prompt" or "undo")
        {
            _playerService.KeepBufferingQuality();
            return true;
        }
        if (PlayingNextOverlay.Visibility == Visibility.Visible)
        {
            DismissPlayingNext();
            return true;
        }

        if (_isNarrowShell && NavView.IsPaneOpen)
        {
            CloseMobileNavigationPane();
            return true;
        }

        if (_playerService.State is PlayerState.Expanded or PlayerState.Fullscreen)
            return false;

        // Back from the guide beside a docked channel is back to the player.
        if (_liveDockGuide != null)
        {
            _playerService.Expand();
            return true;
        }

        if (TryAdminShellBack())
            return true;

        if (!_navigationService.CanGoBack)
            return false;

        _navigationService.GoBack();
        return true;
    }

    private string GetAuthenticatedShellKey()
    {
        var userId = _authService.CurrentUser?.Id.ToString() ?? "";
        var username = _authService.CurrentUser?.Username ?? "";
        var role = _authService.CurrentUser?.Role ?? "";
        var profileId = _authService.SelectedProfileId ?? "";
        var profileName = _authService.SelectedProfile?.Name ?? "";
        var profileFlags = _authService.SelectedProfile is { } profile
            ? $"{profile.IsPrimary}:{profile.IsChild}:{profile.MaxContentRating}:{profile.MaxPlaybackQuality}:{profile.RequestsAllowed}"
            : "";
        var server = _authService.ConfiguredServerUrl ?? "";
        var context = _apiClient.CaptureIdentityContext();
        return string.Join("|", server, userId, username, role, profileId, profileName, profileFlags,
            context.AuthenticationGeneration, context.IdentityGeneration, context.BaseUrl);
    }

    private async Task LoadShellNavigationAsync(
        string shellKey,
        CancellationToken cancellationToken)
    {
        var context = _apiClient.CaptureContext();
        await _viewModel.ReloadLibrariesAsync(cancellationToken);
        if (!_apiClient.IsCurrentContext(context) || !IsCurrentShellHydration(shellKey, cancellationToken))
            return;

        await RefreshSidebarPinsAsync(shellKey, cancellationToken);
    }

    private async Task RefreshUserNavigationCapabilitiesAsync(
        string shellKey,
        CancellationToken cancellationToken)
    {
        try
        {
            var requestStatus = await _requestsApi.GetStatusAsync(cancellationToken);
            if (!IsCurrentShellHydration(shellKey, cancellationToken))
                return;
            var showRequests = await _requestsApi.ShouldShowNavigationAsync(requestStatus, cancellationToken);
            if (!IsCurrentShellHydration(shellKey, cancellationToken)) return;
            RequestsNavItem.Visibility = showRequests
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch
        {
            if (!IsCurrentShellHydration(shellKey, cancellationToken)) return;
            // WebUI keeps Requests hidden until the capability explicitly says
            // it is enabled.
            RequestsNavItem.Visibility = Visibility.Collapsed;
        }

        try
        {
            var capability = await _notificationsApi.GetCapabilityAsync(cancellationToken);
            if (!IsCurrentShellHydration(shellKey, cancellationToken))
                return;
            _notificationsAvailable = capability.InApp.Enabled;
            NotificationsNavItem.Visibility = _notificationsAvailable
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (_notificationsAvailable)
                await RefreshExactNotificationCountAsync(shellKey, cancellationToken);
            else
                _notificationUnreadCount = 0;
            if (!IsCurrentShellHydration(shellKey, cancellationToken))
                return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch
        {
            // Worker modes and older servers may not expose notification APIs.
            _notificationsAvailable = false;
            _notificationUnreadCount = 0;
            NotificationsNavItem.Visibility = Visibility.Collapsed;
        }

        await RefreshLiveChannelEntryAsync(shellKey, cancellationToken);
        await RefreshIssuesNavItemAsync(shellKey, cancellationToken);
        await RefreshLiveNavItemAsync(shellKey, cancellationToken);
        UpdateSidebarPanePresentation(NavView.IsPaneOpen);
    }

    /// <summary>
    /// AppSidebar.tsx <c>showIssuesNav</c>: Issues shows only while the status says the viewer can report. A status that is
    /// loading, failed or unknown, a server without issues and a viewer who may not report all keep it hidden.
    /// </summary>
    private async Task RefreshIssuesNavItemAsync(string shellKey, CancellationToken cancellationToken)
    {
        if (_issueStatus == null) { IssuesNavItem.Visibility = Visibility.Collapsed; return; }
        try { await _issueStatus.GetAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        catch { }
        if (!IsCurrentShellHydration(shellKey, cancellationToken)) return;
        UpdateIssuesNavItem();
    }

    /// <summary>
    /// AppSidebar.tsx <c>showDiscoverNav</c>: a custom menu drops For You and Calendar, which can leave the Discover
    /// heading with no row under it.
    /// </summary>
    private void UpdateDiscoverHeader() =>
        ShellDiscoverHeader.Visibility = new[] { RecommendationsNavItem, RequestsNavItem, CalendarNavItem, LiveNavItem,
                NotificationsNavItem, _liveChannelNavItem }.Any(item => item?.Visibility == Visibility.Visible)
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void UpdateIssuesNavItem() =>
        IssuesNavItem.Visibility = _issueStatus?.CanReport == true ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateSidebarPanePresentation(bool isOpen)
    {
        // AppSidebar keeps both brand variants in the same fixed 260px surface
        // and cross-fades them, avoiding a one-frame logo pop at either edge.
        SiloWordmarkImage.Opacity = isOpen ? 1 : 0;
        SiloMarkImage.Opacity = isOpen ? 0 : 1;
        LibrariesCompactDividerIcon.Visibility = isOpen ? Visibility.Collapsed : Visibility.Visible;
        UpdateLibraryNavigationVisibility(isOpen);

        // PaneFooter is custom content and retains its expanded desired width
        // unless it is explicitly constrained. Pin it to the 64px rail while
        // compact so the profile icon cannot be centered at x=130 and
        // clipped in half by the native pane viewport.
        SidebarFooterPanel.Width = isOpen ? NavView.OpenPaneLength : NavView.CompactPaneLength;
        SidebarFooterPanel.HorizontalAlignment = HorizontalAlignment.Left;
        SidebarFooterSeparator.Width = isOpen ? double.NaN : NavView.CompactPaneLength;
        SidebarFooterSeparator.Margin = new Thickness(0, 0, 0, 8);

        ProfileNameText.Opacity = isOpen ? 1 : 0;
        ProfileNameText.Visibility = isOpen ? Visibility.Visible : Visibility.Collapsed;
        UpdateAdminFooterPresentation(isOpen);
        ProfileAvatarSlot.Width = 28;
        ProfileAvatarSlot.Margin = isOpen ? new Thickness(-5, 0, -5, 0) : new Thickness(0);
        ProfileFooterContent.Spacing = isOpen ? 10 : 0;
        ProfileFooterButton.MinWidth = 0;
        ProfileFooterButton.HorizontalAlignment = isOpen ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        ProfileFooterButton.Width = isOpen ? double.NaN : 40;
        ProfileFooterButton.Height = 52;
        ProfileFooterButton.Margin = isOpen ? new Thickness(12, 0, 12, 0) : new Thickness(12, 0, 0, 0);
        ProfileFooterButton.Padding = isOpen ? new Thickness(12) : new Thickness(0);
        ProfileFooterButton.HorizontalContentAlignment = isOpen
            ? HorizontalAlignment.Left
            : HorizontalAlignment.Center;

        var hasUnread = _notificationsAvailable && _notificationUnreadCount > 0;
        NotificationUnreadBadge.Visibility = hasUnread ? Visibility.Visible : Visibility.Collapsed;
        // InfoBadge renders Value=-1 as the compact notification dot and caps
        // larger values at 99+. The explicit inset keeps the numeric pill away
        // from NavigationView's right-side clip boundary.
        NotificationUnreadBadge.Margin = isOpen
            ? new Thickness(0, 2, 8, 0)
            : new Thickness(0, 2, 20, 0);
        // WinUI renders values above 99 as "99+", matching AppSidebar.tsx.
        NotificationUnreadBadge.Value = isOpen ? _notificationUnreadCount : -1;
    }

    private async Task RunShellWorkAsync(string stage, Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
            // Profile/server changes intentionally retire in-flight shell work.
        }
        catch (Exception ex)
        {
            LogNavigationFailure(stage, ex);
        }
    }

    private static void TryShellAction(string stage, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            LogNavigationFailure(stage, ex);
        }
    }

    private static void LogNavigationFailure(string stage, Exception exception)
    {
        LocalLog.AppendLine(
            "navigation_errors.txt",
            $"{stage} | {exception.GetType().FullName}: {exception.Message}{Environment.NewLine}{exception}");
    }

    private void AudiobookAccelerator_Invoked(
        Microsoft.UI.Xaml.Input.KeyboardAccelerator sender,
        Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_playerService.IsAudiobook || _playerService.State == PlayerState.Idle || Views.WrappedStory.WrappedOverlay.IsAnyOpen)
            return;
        var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Content.XamlRoot);
        if (focused is TextBox or PasswordBox or ComboBox)
            return;

        switch (sender.Key)
        {
            case Windows.System.VirtualKey.Space:
            case Windows.System.VirtualKey.K:
                _playerService.ToggleAudiobookPlayback();
                break;
            case Windows.System.VirtualKey.Left:
                _playerService.SeekTo(Math.Max(0, _playerService.Position - _playerService.SeekIntervals.AudiobookBack));
                break;
            case Windows.System.VirtualKey.Right:
                _playerService.SeekTo(Math.Min(_playerService.Duration, _playerService.Position + _playerService.SeekIntervals.AudiobookForward));
                break;
            case Windows.System.VirtualKey.Up:
                SetAudiobookVolume(Math.Min(100, _playerService.Volume + 5));
                break;
            case Windows.System.VirtualKey.Down:
                SetAudiobookVolume(Math.Max(0, _playerService.Volume - 5));
                break;
            case Windows.System.VirtualKey.M:
                if (_playerService.Mpv != null)
                {
                    _playerService.IsMuted = !_playerService.Mpv.GetMute();
                    _playerService.Mpv.SetMute(_playerService.IsMuted);
                    _playerService.SaveVolumeState();
                }
                break;
            case Windows.System.VirtualKey.N:
                _playerService.SeekToNextAudiobookChapter();
                break;
            case Windows.System.VirtualKey.P:
                _playerService.SeekToPreviousAudiobookChapter();
                break;
            case Windows.System.VirtualKey.E:
                if (_playerService.State == PlayerState.Minimized) _playerService.Expand();
                else _playerService.Minimize();
                break;
            case Windows.System.VirtualKey.Escape:
                if (_playerService.State == PlayerState.Expanded) _playerService.Minimize();
                else return;
                break;
            default:
                return;
        }
        args.Handled = true;
    }

    private void RootGrid_CharacterReceived(
        UIElement sender,
        Microsoft.UI.Xaml.Input.CharacterReceivedRoutedEventArgs args)
    {
        if (!_playerService.IsAudiobook || _playerService.State == PlayerState.Idle ||
            args.Character is not ('<' or '>'))
            return;

        var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Content.XamlRoot);
        if (focused is TextBox or PasswordBox or ComboBox)
            return;

        var direction = args.Character == '>' ? 1 : -1;
        _playerService.SetAudiobookPlaybackRate(
            _playerService.AudiobookPlaybackRate + direction * SettingsService.AudiobookRateStep);
        args.Handled = true;
    }

    private void SetAudiobookVolume(double volume)
    {
        if (_playerService.Mpv == null) return;
        _playerService.Volume = volume;
        _playerService.Mpv.SetVolume(volume);
        if (volume > 0 && _playerService.IsMuted)
        {
            _playerService.IsMuted = false;
            _playerService.Mpv.SetMute(false);
        }
        _playerService.SaveVolumeState();
    }

    private TextSizeWatch? _viewerTextSize;

    private void OnNavigated_ApplyAccessibility(object? sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        // The page being left stops reporting; the arriving one is walked once, then watched for what it loads later.
        _viewerTextSize?.Stop();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            App.Services.GetRequiredService<AccessibilityService>().ApplySaved(ContentFrame.Content as DependencyObject);
            (_viewerTextSize ??= new TextSizeWatch(DispatcherQueue))
                .WatchViewerPage(App.Services.GetRequiredService<AccessibilityService>(), ContentFrame.Content);
        });
    }

    private void OnNavigated_SynchronizeShellChrome(object? sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        if (!_navigationService.IsRefreshingCurrentEntry) LeaveLiveDockGuide();
        _lastShellPageType = e.SourcePageType;
        _lastShellParameter = e.Parameter;
        UpdateLiveNavItem();

        if (e.SourcePageType == typeof(PasswordRecoveryPage))
        {
            HideMainNavigation();
            NavView.SelectedItem = null;
            return;
        }
        if (!CanExposeAuthenticatedNavigation)
        {
            NavView.SelectedItem = null;
            return;
        }

        // Restore the authenticated shell at the frame boundary so navigation
        // never leaves the user-controlled pane in a transient hidden state.
        if (!IsAdminShellActive) _mainNavigationHidePending = false;
        if (!NavView.IsPaneVisible && !IsAdminShellActive)
            NavView.IsPaneVisible = true;
        ApplyResponsiveShellLayout(duringFrameNavigation: true);
        SynchronizeSelectedNavigationItem(e.SourcePageType, e.Parameter);
        QueueSettingsSidebarSynchronization();
        if (e.SourcePageType != typeof(ProfileSelectPage) &&
            !string.Equals(_hydratedShellKey, GetAuthenticatedShellKey(), StringComparison.Ordinal))
        {
            // Navigated may run inside a NavigationView callback. Rehydrate only
            // after that callback unwinds, and only if this route still owns the frame.
            var destination = e.Content;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (ReferenceEquals(ContentFrame.Content, destination) &&
                    CanExposeAuthenticatedNavigation &&
                    !string.Equals(_hydratedShellKey, GetAuthenticatedShellKey(), StringComparison.Ordinal))
                    ShowMainNavigation();
            });
        }
    }

    private void ResynchronizeSelectedNavigationItem()
    {
        if (_lastShellPageType != null)
            SynchronizeSelectedNavigationItem(_lastShellPageType, _lastShellParameter);
    }

    private void SynchronizeSelectedNavigationItem(Type pageType, object? parameter) =>
        NavView.SelectedItem = NavigationItemFor(pageType, parameter);

    /// <summary>
    /// The row that stands for a page, following AppSidebar.tsx's active state. The WebUI marks every row that names the
    /// page; NavigationView marks one, so a row already selected stays and a click keeps its highlight where it was made.
    /// </summary>
    private NavigationViewItem? NavigationItemFor(Type pageType, object? parameter)
    {
        // The WebUI's sub-routes (/recommendations/section, /requests/browse, /rooms/:id, /collections/:id/edit,
        // /issues/:id) keep their section's row.
        var tag = pageType switch
        {
            var type when type == typeof(HomePage) => "Home",
            var type when type == typeof(SearchPage) => "Search",
            var type when type == typeof(RecommendationsPage) || type == typeof(RecommendationSectionPage) => "Recommendations",
            var type when type == typeof(RequestsPage) || type == typeof(RequestBrowsePage) => "Requests",
            var type when type == typeof(CalendarPage) => "Calendar",
            var type when type == typeof(LivePage) => "Live",
            var type when type == typeof(NotificationsPage) => "Notifications",
            var type when type == typeof(WatchTogetherJoinPage) || type == typeof(WatchTogetherRoomPage) => "WatchParty",
            var type when type == typeof(CollectionsPage) || type == typeof(CollectionEditorPage) => "Collections",
            var type when type == typeof(DownloadsPage) => "Downloads",
            var type when type == typeof(IssuesPage) || type == typeof(IssueDetailPage) => "Issues",
            _ => null,
        };
        if (tag != null)
        {
            // A custom menu replaces these fixed rows with its own shortcut.
            var destination = tag switch { "Home" => "home", "Recommendations" => "for_you", "Calendar" => "calendar", _ => null };
            var shortcut = destination == null ? null
                : FindShortcutNavigationItem(item => item.Type == "builtin" && item.Destination == destination);
            return shortcut ?? FindNavigationItemByStringTag(tag);
        }

        if (pageType == typeof(LibraryPage)) return FindLibraryNavigationItem(parameter);
        if (pageType == typeof(CollectionBrowsePage)) return FindCollectionNavigationItem(parameter);
        if (pageType == typeof(CatalogPage)) return FindCatalogNavigationItem(parameter);
        if (pageType == typeof(PluginRoutePage)) return FindPluginNavigationItem(parameter);
        return null;
    }

    private NavigationViewItem? FindNavigationItemByStringTag(string tag) =>
        FindNavigationItem(item =>
            item.Tag is string itemTag &&
            string.Equals(itemTag, tag, StringComparison.Ordinal));

    private NavigationViewItem? FindShortcutNavigationItem(Func<PrimaryMenuItem, bool> predicate) =>
        FindNavigationItem(item => item.Tag is PrimaryMenuNavTag shortcut && predicate(shortcut.Item));

    private NavigationViewItem? FindLibraryRow(int libraryId) =>
        FindNavigationItem(item => item.Tag is Library candidate && candidate.Id == libraryId);

    /// <summary>Of two rows for one destination, the selected one; otherwise the first that exists.</summary>
    private NavigationViewItem? PreferSelectedNavigationItem(NavigationViewItem? first, NavigationViewItem? second) =>
        second != null && ReferenceEquals(NavView.SelectedItem, second) ? second : first ?? second;

    private NavigationViewItem? FindLibraryNavigationItem(object? parameter)
    {
        var library = parameter switch
        {
            Library value => value,
            LibraryPage.NavigationArgs args => args.Library,
            _ => null,
        };
        if (library == null) return null;

        var row = FindLibraryRow(library.Id);
        var shortcut = FindShortcutNavigationItem(item => item.Type == "library" && item.LibraryId == library.Id);
        // A closed Libraries section hides the row; the shortcut is the one in sight.
        return row is { Visibility: Visibility.Visible }
            ? PreferSelectedNavigationItem(row, shortcut)
            : shortcut ?? row;
    }

    private NavigationViewItem? FindCatalogNavigationItem(object? parameter)
    {
        if (parameter is not CatalogNavigation navigation)
            return null;

        var topLevelTag = navigation.Source.ToLowerInvariant() switch
        {
            "favorites" => "Favorites",
            "watchlist" => "Watchlist",
            "history" => "History",
            _ => null,
        };
        if (topLevelTag != null)
            return FindNavigationItemByStringTag(topLevelTag);

        if (!string.Equals(navigation.Source, "section", StringComparison.OrdinalIgnoreCase) ||
            navigation.LibraryId is not int libraryId ||
            string.IsNullOrWhiteSpace(navigation.SectionId))
        {
            return null;
        }

        var shortcut = FindShortcutNavigationItem(item => item.Type == "section" && item.LibraryId == libraryId &&
            string.Equals(item.SectionId, navigation.SectionId, StringComparison.Ordinal));
        return FindLibraryChildNavigationItem(libraryId, "section", navigation.SectionId, shortcut);
    }

    private NavigationViewItem? FindCollectionNavigationItem(object? parameter)
    {
        if (parameter is not CollectionBrowsePage.NavArgs navigation)
            return null;

        // For personal collections the library is only the page the card was opened from.
        var owner = navigation.IsUserCollection ? null : navigation.LibraryId;
        var shortcut = FindShortcutNavigationItem(item => item.Type == "collection" && item.LibraryId == owner &&
            string.Equals(item.CollectionId, navigation.CollectionId, StringComparison.Ordinal));
        return owner is int libraryId
            ? FindLibraryChildNavigationItem(libraryId, "collection", navigation.CollectionId, shortcut)
            : shortcut;
    }

    private NavigationViewItem? FindLibraryChildNavigationItem(int libraryId, string type, string id, NavigationViewItem? shortcut)
    {
        var row = FindLibraryRow(libraryId);
        if (shortcut != null && row is not { Visibility: Visibility.Visible, IsExpanded: true })
            return shortcut;

        var pinned = row?.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(item =>
            item.Tag is SidebarPinNavTag pin &&
            pin.LibraryId == libraryId &&
            string.Equals(pin.PinType, type, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(pin.PinId, id, StringComparison.Ordinal));
        return PreferSelectedNavigationItem(pinned, shortcut) ?? row;
    }

    private NavigationViewItem? FindPluginNavigationItem(object? parameter)
    {
        if (parameter is not PluginRoutePage.NavigationArgs navigation)
            return null;

        return FindNavigationItem(item =>
            item.Tag is PluginAppNavTag plugin &&
            plugin.InstallationId == navigation.InstallationId &&
            string.Equals(plugin.RoutePath, navigation.RoutePath, StringComparison.Ordinal));
    }

    private NavigationViewItem? FindNavigationItem(Func<NavigationViewItem, bool> predicate)
    {
        NavigationViewItem? Search(IEnumerable<object> items)
        {
            foreach (var candidate in items)
            {
                if (candidate is not NavigationViewItem item)
                    continue;
                if (predicate(item))
                    return item;

                var nested = Search(item.MenuItems);
                if (nested != null)
                    return nested;
            }

            return null;
        }

        return Search(NavView.MenuItems);
    }

    private Task UpdateProfileDisplayAsync(
        string shellKey,
        CancellationToken cancellationToken)
    {
        if (!IsCurrentShellHydration(shellKey, cancellationToken)) return Task.CompletedTask;
        var profileId = _authService.SelectedProfileId;
        if (!string.IsNullOrEmpty(profileId))
            return LoadProfileNameAsync(profileId, shellKey, cancellationToken);
        return Task.CompletedTask;
    }

    private int _profilePresentationRevision;

    private void ResetProfileSwitchPresentation()
    {
        ProfileSwitchButton.Visibility = Visibility.Visible;
        SettingsSidebarProfile.IsEnabled = true;
    }

    private async Task LoadProfileNameAsync(
        string profileId,
        string shellKey,
        CancellationToken cancellationToken)
    {
        if (!IsCurrentShellHydration(shellKey, cancellationToken)) return;
        var revision = ++_profilePresentationRevision;
        try
        {
            var authApi = App.Services.GetRequiredService<Core.Api.AuthApi>();
            var response = await authApi.GetProfilesAsync(cancellationToken);
            if (revision != _profilePresentationRevision) return;
            if (!IsCurrentShellHydration(shellKey, cancellationToken))
                return;
            var profile = response.Profiles.FirstOrDefault(p => p.Id == profileId);
            // A household that does not answer for this profile keeps Switch Profile, as one that cannot be read does.
            if (profile == null) ResetProfileSwitchPresentation();
            else
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!IsCurrentShellHydration(shellKey, cancellationToken))
                        return;
                    if (revision != _profilePresentationRevision) return;
                    var canSwitch = Core.Services.ProfileLimits.CanSwitch(response.Profiles.Count, response.MaxProfiles, profile.HasPin);
                    ProfileSwitchButton.Visibility = canSwitch ? Visibility.Visible : Visibility.Collapsed;
                    // Profile management remains available even when there is nobody to switch to.
                    SettingsSidebarProfile.IsEnabled = true;
                    SetProfileLabels(profile);
                    _ = ApplyProfileAvatarAsync(profile.AvatarUrl);
                    // Permission changes retire route reads too. Queue their refresh before
                    // RefreshSelectedProfile synchronously raises ProfileChanged and rehydrates the shell.
                    if ((_authService.SelectedProfile?.RequestsAllowed ?? true) != profile.RequestsAllowed)
                        _pendingAccessRefresh = true;
                    _authService.RefreshSelectedProfile(profile);
                });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch
        {
            // Non-critical, leave default text. AppSidebar.tsx offers Switch Profile while the household cannot be read.
            if (revision == _profilePresentationRevision && IsCurrentShellHydration(shellKey, cancellationToken))
                ResetProfileSwitchPresentation();
        }
    }

    private long _profileAvatarGeneration;
    private string? _profileAvatarAddress;

    private void ResetShellProfile(Core.Models.Auth.Profile? profile)
    {
        Interlocked.Increment(ref _profileAvatarGeneration);
        ClearProfileAvatar();
        SetProfileLabels(profile);
        // Another owner starts with Switch Profile offered until its household is read.
        ResetProfileSwitchPresentation();
    }

    private void SetProfileLabels(Core.Models.Auth.Profile? profile)
    {
        var name = profile?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            const string key = "web.profiles.streams.profileFallback";
            ProfileNameText.Text = ProfileDropdownName.Text = AppStrings.Get(key, fallback: "Profile");
            Localized.SetText(ProfileNameText, key);
            Localized.SetText(ProfileDropdownName, key);
        }
        else
        {
            Localized.SetText(ProfileNameText, null);
            Localized.SetText(ProfileDropdownName, null);
            ProfileNameText.Text = ProfileDropdownName.Text = name;
        }
        RefreshProfileMenuName();
        ProfileInitialText.Text = AvatarInitials.One(name);
        MobileProfileInitialText.Text = ProfileInitialText.Text;
        ProfileDropdownInitial.Text = ProfileInitialText.Text;
        var username = _authService.CurrentUser?.Username ?? "";
        ProfileDropdownUsername.Text = username;
        ProfileDropdownUsername.Visibility = string.IsNullOrWhiteSpace(username) ||
            (profile != null && string.Equals(username, profile.Name, StringComparison.Ordinal)) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task ApplyProfileAvatarAsync(string? avatarUrl)
    {
        if (_hydratedShellKey is not { } shellKey) return;
        var cancellationToken = _shellHydrationCts?.Token ?? CancellationToken.None;
        var generation = Interlocked.Increment(ref _profileAvatarGeneration);
        // Another picture, or none: the initial shows until the new one is here, and stays if it cannot be had.
        if (avatarUrl != _profileAvatarAddress) ClearProfileAvatar();
        if (!Uri.TryCreate(avatarUrl, UriKind.Absolute, out var avatarUri))
        {
            ClearProfileAvatar();
            return;
        }

        Microsoft.UI.Xaml.Media.Imaging.BitmapImage bitmap;
        try
        {
            var path = await App.Services.GetRequiredService<ImageService>().GetImageDiskPathAsync(
                avatarUri.AbsolutePath,
                "profile-avatar",
                avatarUrl!,
                App.Services.GetRequiredService<HttpClient>(), cancellationToken);
            if (string.IsNullOrWhiteSpace(path) || generation != Volatile.Read(ref _profileAvatarGeneration))
                return;
            bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path))
            {
                DecodePixelWidth = 96,
            };
        }
        catch
        {
            return;
        }

        if (generation != Volatile.Read(ref _profileAvatarGeneration) || !IsCurrentShellHydration(shellKey, cancellationToken))
            return;

        bitmap.ImageFailed += (_, _) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (generation == Volatile.Read(ref _profileAvatarGeneration) &&
                    ReferenceEquals(ProfileAvatarBrush.ImageSource, bitmap))
                {
                    ClearProfileAvatar();
                }
            });
        };
        ProfileAvatarBrush.ImageSource = bitmap;
        ProfileDropdownAvatarBrush.ImageSource = bitmap;
        MobileProfileAvatarBrush.ImageSource = bitmap;
        ProfileAvatarImage.Visibility = Visibility.Visible;
        ProfileDropdownAvatarImage.Visibility = Visibility.Visible;
        MobileProfileAvatarImage.Visibility = Visibility.Visible;
        _profileAvatarAddress = avatarUrl;
    }

    /// <summary>Both headers and the profile menu go back to the initial.</summary>
    private void ClearProfileAvatar()
    {
        _profileAvatarAddress = null;
        ProfileAvatarBrush.ImageSource = null;
        ProfileDropdownAvatarBrush.ImageSource = null;
        MobileProfileAvatarBrush.ImageSource = null;
        ProfileAvatarImage.Visibility = Visibility.Collapsed;
        ProfileDropdownAvatarImage.Visibility = Visibility.Collapsed;
        MobileProfileAvatarImage.Visibility = Visibility.Collapsed;
    }

    public void HideMainNavigation()
    {
        LeaveLiveDockGuide();
        ResetShellProfile(null);
        RestoreAppSidebar();
        ApplyMainNavigationHidden();
        RetireSidebarNavigation();
        _hydratedShellKey = null;
        _pendingDetailCatchUp = false;
        CancelShellHydration();
        _pendingDetailCatchUpRequiresRemount = false;
        _pendingHomeCatchUp = null;
        ReleaseNotificationSubscription();
        _brandingLoadGate.Cancel();
    }

    private void NavView_PaneClosing(
        NavigationView sender,
        NavigationViewPaneClosingEventArgs args)
    {
        if (!_isNarrowShell && NavView.IsPaneVisible && CanExposeAuthenticatedNavigation)
        {
            // NavigationView can request a pane close while changing selection,
            // rebuilding the frame, or realizing a detail page. Those framework
            // requests must never overwrite the user's persistent desktop state.
            // The preference is changed only on input from the real pane-toggle
            // button, so an open preference means this close is unsolicited.
            if (DesktopSidebarIsOpen)
            {
                args.Cancel = true;
                ScheduleDesktopPaneSynchronization();
                return;
            }
        }

        UpdateSidebarPanePresentation(isOpen: false);
    }

    private void NavView_PointerPressed(
        object sender,
        Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
    {
        if (!_isNarrowShell) ObservePaneToggle(args.OriginalSource as DependencyObject);
    }

    private void NavView_PreviewKeyDown(
        object sender,
        Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (_isNarrowShell ||
            args.Key is not (Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space))
        {
            return;
        }

        ObservePaneToggle(args.OriginalSource as DependencyObject);
    }

    private void PaneToggle_Click(object sender, RoutedEventArgs args)
    {
        if (_isNarrowShell || !NavView.IsPaneVisible || !CanExposeAuthenticatedNavigation) return;
        // WinUI may already have opened the pane or had its close canceled by
        // PaneClosing. Toggle the saved state, not that transient native state.
        RememberDesktopSidebarState(!DesktopSidebarIsOpen);
        ScheduleDesktopPaneSynchronization();
    }

    private void RememberDesktopSidebarState(bool isOpen)
    {
        // Only a committed activation changes the saved pane width.
        if (!_sidebarPresentation.Toggle(isOpen)) return;
        try
        {
            var settings = _settingsService.Load();
            if (settings.DesktopSidebarOpen != isOpen)
            {
                settings.DesktopSidebarOpen = isOpen;
                _settingsService.Save(settings);
            }
        }
        catch (Exception ex)
        {
            LocalLog.AppendLine("sidebar_state.txt", $"Could not persist desktop sidebar state: {ex.Message}");
        }
    }

    private void ObservePaneToggle(DependencyObject? source)
    {
        for (var current = source;
             current != null && !ReferenceEquals(current, NavView);
             current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current))
        {
            if (current is not Button button)
                continue;

            // The template can replace its button. Input only identifies the live
            // instance; a canceled press leaves no pending change to commit.
            if (IsPaneToggleInputSource(button))
            {
                button.Click -= PaneToggle_Click;
                button.Click += PaneToggle_Click;
            }
            return;
        }
    }

    private static bool IsPaneToggleInputSource(Button button)
    {
        var name = button.Name ?? string.Empty;
        return name.Contains("TogglePane", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("PaneToggle", StringComparison.OrdinalIgnoreCase);
    }

    private void OnNavViewIsPaneOpenChanged(
        DependencyObject sender,
        DependencyProperty property)
    {
        if (_synchronizingDesktopPaneState ||
            _isNarrowShell ||
            !NavView.IsPaneVisible ||
            !CanExposeAuthenticatedNavigation)
        {
            return;
        }

        if (NavView.IsPaneOpen != DesktopSidebarIsOpen)
            ScheduleDesktopPaneSynchronization();
        else
            UpdateSidebarPanePresentation(DesktopSidebarIsOpen);
    }

    private bool _desktopPaneSynchronizationQueued;
    private void ScheduleDesktopPaneSynchronization()
    {
        if (_desktopPaneSynchronizationQueued || _synchronizingDesktopPaneState) return;
        _desktopPaneSynchronizationQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _desktopPaneSynchronizationQueued = false;
            SynchronizeDesktopPaneState();
        })) _desktopPaneSynchronizationQueued = false;
    }

    private void SynchronizeDesktopPaneState()
    {
        if (_synchronizingDesktopPaneState ||
            IsAdminShellActive ||
            _isNarrowShell ||
            !NavView.IsPaneVisible ||
            !CanExposeAuthenticatedNavigation)
        {
            return;
        }

        _synchronizingDesktopPaneState = true;
        try
        {
            var desiredMode = DesktopSidebarIsOpen
                ? NavigationViewPaneDisplayMode.Left
                : NavigationViewPaneDisplayMode.LeftCompact;
            if (NavView.PaneDisplayMode != desiredMode)
            {
                ClosePaneBeforeCompactMode(desiredMode);
                NavView.PaneDisplayMode = desiredMode;
            }
            if (NavView.IsPaneOpen != DesktopSidebarIsOpen)
                NavView.IsPaneOpen = DesktopSidebarIsOpen;
            UpdateSidebarPanePresentation(DesktopSidebarIsOpen);
            _desktopPaneSynchronizationFailures = 0;
        }
        catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == unchecked((int)0x80004005))
        {
            // WinUI can refuse a mode switch while the previous pane change is
            // still settling. This runs from the dispatcher, where an escaped
            // exception ends the process, so log it and reconcile again shortly.
            LocalLog.AppendException("navigation_errors.txt", ex, "desktop_pane_sync");
            if (++_desktopPaneSynchronizationFailures <= 8)
                _ = RetryDesktopPaneSynchronizationAsync();
        }
        finally
        {
            _synchronizingDesktopPaneState = false;
        }
    }

    private void ClosePaneBeforeCompactMode(NavigationViewPaneDisplayMode mode)
    {
        // LeftCompact changes WinUI's SplitView from inline to overlay. Close
        // first so the mode switch does not move an open pane into the popup.
        if (mode == NavigationViewPaneDisplayMode.LeftCompact && NavView.IsPaneOpen)
            NavView.IsPaneOpen = false;
    }

    private int _desktopPaneSynchronizationFailures;
    // Entering the narrow shell closes the pane once. A close WinUI refused stays
    // pending, so the retry still closes it even though the shell is already narrow.
    private bool _narrowPaneClosePending;
    private async Task RetryDesktopPaneSynchronizationAsync()
    {
        await Task.Delay(120);
        if (!_windowClosed) ScheduleDesktopPaneSynchronization();
    }

    private async Task RetryResponsiveShellLayoutAsync()
    {
        await Task.Delay(120);
        if (!_windowClosed) ApplyResponsiveShellLayout();
    }

    // A hide WinUI refused stays pending until it applies or the shell is shown again.
    private bool _mainNavigationHidePending;
    private int _mainNavigationHideFailures;

    // Hide the pane before closing it so the authenticated-pane guard does not
    // treat login/profile transitions as an accidental collapse. NavigationView
    // refuses pane changes (0x80004005, or 0x8000FFFF) while its own pane state
    // is still settling, here right after the profile flyout closes (native
    // profile-menu, PR 145: Switch Profile threw from IsPaneVisible and the app
    // closed). A refused hide is logged and retried after the layout pass; the
    // close waits for it, since the guard would cancel a close of a visible pane.
    private void ApplyMainNavigationHidden()
    {
        try
        {
            NavView.IsPaneVisible = false;
            NavView.IsPaneOpen = false;
            _mainNavigationHidePending = false;
            _mainNavigationHideFailures = 0;
        }
        catch (System.Runtime.InteropServices.COMException ex)
            when (ex.HResult is unchecked((int)0x80004005) or unchecked((int)0x8000FFFF))
        {
            LocalLog.AppendException("navigation_errors.txt", ex, "hide_main_navigation");
            _mainNavigationHidePending = true;
            if (++_mainNavigationHideFailures <= 8)
                _ = RetryMainNavigationHideAsync();
        }
    }

    private async Task RetryMainNavigationHideAsync()
    {
        await Task.Delay(120);
        if (!_windowClosed && _mainNavigationHidePending) ApplyMainNavigationHidden();
    }

    public void RestoreMainPane()
    {
        if (!CanExposeAuthenticatedNavigation)
        {
            HideMainNavigation();
            return;
        }

        _mainNavigationHidePending = false;
        NavView.IsPaneVisible = true;
        ApplyResponsiveShellLayout();
        UpdateSidebarPanePresentation(NavView.IsPaneOpen);
    }

    private void OnMiniPlayerAudiobookPresentationChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_windowClosed && _playerService.State == PlayerState.Minimized)
            SyncMiniPlayerDock();
    });

    private void SyncMiniPlayerDock()
    {
        var isAudiobook = _playerService.IsAudiobook;
        var dock = isAudiobook ? AudiobookMiniPlayerDock : VideoMiniPlayerDock;
        if (MiniPlayerBarControl.Parent is Panel previousDock && previousDock != dock)
        {
            previousDock.Children.Remove(MiniPlayerBarControl);
            dock.Children.Add(MiniPlayerBarControl);
        }
        NavView.Margin = new Thickness(0, 0, 0, isAudiobook ? 0 : 132);
    }

    // The profile picker hides the shell while a profile is active. A player that ends or shrinks there must not bring it back.
    private bool KeepsMainNavigationHidden => IsAdminShellActive || ContentFrame.Content is ProfileSelectPage;

    private void OnPlayerStateChanged(PlayerState state)
    {
        var threadId = Environment.CurrentManagedThreadId;
        var hasAccess = DispatcherQueue.HasThreadAccess;
        LogState($"OnPlayerStateChanged: state={state} thread={threadId} hasUIAccess={hasAccess}");

        // Ensure XAML updates run on the UI thread
        if (!hasAccess)
        {
            LogState($"  Dispatching to UI thread...");
            DispatcherQueue.TryEnqueue(() => OnPlayerStateChanged(state));
            return;
        }

        LogState($"  Executing state={state} on UI thread");
        // Official #4296: remember the control that opens Now Listening before
        // the mini player collapses, so collapsing can return focus to it.
        var nowListeningOpener = state is PlayerState.Expanded or PlayerState.Fullscreen && _playerService.IsAudiobook
            ? CaptureNowListeningOpener()
            : null;
        switch (state)
        {
            case PlayerState.Idle:
                if (_localizedRefreshPending) OnLocalizedReadsInvalidated(_apiClient.LocalizedReads.Generation);
                StopPlayingNextCountdown();
                PlayingNextOverlay.Visibility = Visibility.Collapsed;
                AudiobookNowListeningControl.Visibility = Visibility.Collapsed;
                AudiobookNowListeningControl.Deactivate();
                MiniPlayerBarControl.Visibility = Visibility.Collapsed;
                MiniPlayerBarControl.Deactivate();
                MiniPlayerBarControl.ResetSleepTimer();
                if (!KeepsMainNavigationHidden) NavView.IsPaneVisible = CanExposeAuthenticatedNavigation;
                NavView.Margin = new Thickness(0);
                ApplyResponsiveShellLayout();
                LogState($"  -> Idle: NavView.IsPaneVisible={NavView.IsPaneVisible} _navInitialized={_navInitialized}");
                break;

            case PlayerState.Expanded:
            case PlayerState.Fullscreen:
                MiniPlayerBarControl.Deactivate();
                MiniPlayerBarControl.Visibility = Visibility.Collapsed;
                if (_playerService.IsAudiobook)
                {
                    AudiobookNowListeningControl.Visibility = Visibility.Visible;
                    AudiobookNowListeningControl.Activate();
                }
                else
                {
                    AudiobookNowListeningControl.Visibility = Visibility.Collapsed;
                    AudiobookNowListeningControl.Deactivate();
                }
                // Do NOT hide NavView — the popup window covers it.
                // Hiding it caused the sidebar to disappear and not come back.
                LogState($"  -> Expanded/Fullscreen: NavView untouched");
                break;

            case PlayerState.PictureInPicture:
                AudiobookNowListeningControl.Visibility = Visibility.Collapsed;
                AudiobookNowListeningControl.Deactivate();
                MiniPlayerBarControl.Deactivate();
                MiniPlayerBarControl.Visibility = Visibility.Collapsed;
                if (!KeepsMainNavigationHidden) NavView.IsPaneVisible = CanExposeAuthenticatedNavigation;
                NavView.Margin = new Thickness(0);
                ApplyResponsiveShellLayout();
                break;

            case PlayerState.Minimized:
                AudiobookNowListeningControl.Visibility = Visibility.Collapsed;
                AudiobookNowListeningControl.Deactivate();
                if (!KeepsMainNavigationHidden) NavView.IsPaneVisible = CanExposeAuthenticatedNavigation;
                if (_playerService.IsLiveTv)
                {
                    // A docked channel has its own bar above the pages (MainWindow.LiveDock.cs).
                    MiniPlayerBarControl.Deactivate();
                    MiniPlayerBarControl.Visibility = Visibility.Collapsed;
                    NavView.Margin = new Thickness(0);
                }
                else
                {
                    SyncMiniPlayerDock();
                    MiniPlayerBarControl.Visibility = Visibility.Visible;
                    MiniPlayerBarControl.Activate();
                }
                ApplyResponsiveShellLayout();
                break;
        }
        SyncLiveDock(state);
        // Every path above settles Now Listening's visibility; the covered shell
        // is inert exactly while it is shown (open, collapse, stop, PiP, video).
        SyncNowListeningFocusScope(state, nowListeningOpener);
        SyncHomeRealtimeActivity();
        UpdateAdminChrome();
        ApplyPendingAccessRefresh();
    }

    private object? _loadingOverlayOwner;
    private readonly object _legacyLoadingOverlayOwner = new();

    public void ShowLoadingOverlay(object? owner = null)
    {
        var currentOwner = owner ?? _legacyLoadingOverlayOwner;
        // Legacy callers may reuse their own surface, never take a request's
        // loading surface (or replace a playback error).
        if (owner == null)
        {
            var previousOwner = Interlocked.CompareExchange(ref _loadingOverlayOwner, currentOwner, null);
            if (previousOwner != null && !ReferenceEquals(previousOwner, currentOwner)) return;
        }
        else
            Interlocked.Exchange(ref _loadingOverlayOwner, currentOwner);
        DispatcherQueue.TryEnqueue(() =>
        {
            // A playback that starts under an open ended screen does not keep the previous title's picture.
            UpdatePlayingNextFinishingArt();
            if (!ReferenceEquals(Volatile.Read(ref _loadingOverlayOwner), currentOwner)) return;
            LoadingState.Visibility = Visibility.Visible;
            LoadingStatusText.Visibility = Visibility.Collapsed;
            ErrorState.Visibility = Visibility.Collapsed;
            // The loading cover is black in every theme (upstream PlayerLoadingCover).
            RetireLoadingBackdropUnlessOwnedBy(currentOwner);
            LoadingOverlay.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black);
            LoadingOverlay.Visibility = Visibility.Visible;
        });
    }

    /// <summary>Shows a status line under the loading cover that <paramref name="owner"/> still owns.</summary>
    public void ShowLoadingStatus(object owner, string text)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(Volatile.Read(ref _loadingOverlayOwner), owner)) return;
            LoadingState.Visibility = Visibility.Visible;
            ErrorState.Visibility = Visibility.Collapsed;
            LoadingStatusText.Text = text;
            LoadingStatusText.Visibility = Visibility.Visible;
            AutomationProperties.SetName(LoadingStatusText, text);
            LoadingOverlay.Visibility = Visibility.Visible;
        });
    }

    public void HideLoadingOverlay(object? owner = null)
        => HideLoadingOverlay(owner, static collapse => collapse());

    internal void HideLoadingOverlay(object? owner, Action<Action> runIfCurrent)
    {
        var currentOwner = owner ?? _legacyLoadingOverlayOwner;
        DispatcherQueue.TryEnqueue(() =>
        {
            runIfCurrent(() =>
            {
                if (!ReferenceEquals(Interlocked.CompareExchange(ref _loadingOverlayOwner, null, currentOwner), currentOwner)) return;
                LoadingOverlay.Visibility = Visibility.Collapsed;
                ClearLoadingBackdrop();
            });
        });
    }

    public void ShowPlaybackError(string message)
        => ShowPlaybackError("Media Unavailable", message);

    public void ShowPlaybackError(string title, string detail)
    {
        var currentOwner = new object();
        Interlocked.Exchange(ref _loadingOverlayOwner, currentOwner);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(Volatile.Read(ref _loadingOverlayOwner), currentOwner)) return;
            LoadingState.Visibility = Visibility.Collapsed;
            ErrorState.Visibility = Visibility.Visible;
            ClearLoadingBackdrop();
            LoadingOverlay.Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppBackgroundBrush"];
            ErrorTitle.Text = title;
            ErrorDetail.Text = detail;
            LoadingOverlay.Visibility = Visibility.Visible;
        });
    }

    private void ErrorDismiss_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        Interlocked.Exchange(ref _loadingOverlayOwner, null);
        LoadingOverlay.Visibility = Visibility.Collapsed;
        ClearLoadingBackdrop();
    }

    private static void LogState(string msg)
    {
        LocalLog.AppendLine("state_trace.txt", msg);
    }

    public Task ShowSubtitleAiDialogAsync(XamlRoot? dialogXamlRoot = null, Func<bool>? isCurrent = null, bool activate = true, Func<ContentDialog, Task>? showDialog = null)
        => _subtitleAiDialog.ShowSubtitleAiDialogAsync(dialogXamlRoot ?? RootGrid.XamlRoot, isCurrent, activate, showDialog);

    public async void NavigateToHome()
    {
        if (_adminNavigationPending) return;
        try
        {
            if (ContentFrame.Content is Views.Admin.AdminShellPage shell && shell.RequiresLeaveConfirmation && _adminAuthority?.IsAvailable == true)
            {
                // Confirm before Frame.Navigate: an intentional cancellation is not a page failure.
                _adminNavigationPending = true;
                if (!await shell.CanLeaveAsync() || _windowClosed || !ReferenceEquals(ContentFrame.Content, shell)) return;
                // Discard's health render may still be queued when the Frame guard runs.
                _adminNavigationApproved = true;
            }
            var accepted = _navigationService.Navigate<HomePage>();
            // A cancelled or deferred request can be accepted without committing Home.
            if (_navigationService.IsCurrentEntry(typeof(HomePage), null))
                SynchronizeSelectedNavigationItem(typeof(HomePage), null);
            else if (!accepted)
            {
                var failure = new InvalidOperationException("The navigation frame rejected the Home page.");
                LogNavigationFailure("navigate_home", failure);
                ShowPlaybackError("Page failed to open", "Silo could not open Home. The current page is still available.");
            }
        }
        finally { CompleteAdminNavigation(); }
    }

    public bool TryEnterAuthenticatedPage(Type pageType, object? parameter, out Exception? failure)
    {
        failure = null;
        if (!CanExposeAuthenticatedNavigation)
        {
            failure = new InvalidOperationException("An authenticated profile is required before opening this page.");
            LogNavigationFailure("authenticated_page_guard", failure);
            HideMainNavigation();
            return false;
        }

        try
        {
            if (!_navigationService.Navigate(pageType, parameter))
                throw new InvalidOperationException($"The navigation frame rejected {pageType.Name}.");

            if (pageType == typeof(HomePage) && _navigationService.IsCurrentEntry(pageType, parameter))
                SynchronizeSelectedNavigationItem(typeof(HomePage), null);

            // Reveal and hydrate the shell only after the destination page is
            // alive. Supplemental shell failures are isolated and logged by
            // ShowMainNavigation and cannot undo this navigation.
            ShowMainNavigation();
            return true;
        }
        catch (Exception ex)
        {
            failure = ex;
            LogNavigationFailure($"authenticated_page_{pageType.Name}", ex);
            return false;
        }
    }

    private async Task SyncThemeAfterNavigationAsync(
        string shellKey,
        CancellationToken cancellationToken)
    {
        var brandingLoadVersion = _brandingLoadGate.BeginNextLoad();
        var branding = await _themeService.SyncFromServerAsync(cancellationToken);
        if (!IsCurrentShellHydration(shellKey, cancellationToken))
            return;
        TryShellAction("theme_switcher_refresh", BuildThemeDots);
        // The theme and both sidebar images come from the same document. Keep
        // the independent retry if the appearance read failed.
        if (!_brandingLoadGate.IsCurrent(brandingLoadVersion)) return;
        branding ??= await _settingsApi.GetServerBrandingAsync(cancellationToken);
        await LoadShellBrandingAsync(shellKey, cancellationToken, branding, brandingLoadVersion);
    }

    private void ResetShellBranding()
    {
        _brandingLoadGate.Cancel();
        var isLightAppearance = ThemeService.IsLightAppearance(_themeService.CurrentTheme);
        var defaultWordmark = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(
            new Uri(isLightAppearance
                ? "ms-appx:///Assets/silo-wordmark-sidebar-light.png"
                : "ms-appx:///Assets/silo-wordmark-sidebar.png"));
        var defaultMark = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(
            new Uri("ms-appx:///Assets/silo-icon-1024.png"));
        SiloWordmarkImage.Source = defaultWordmark;
        MobileSiloWordmarkImage.Source = defaultWordmark;
        SiloMarkImage.Source = defaultMark;
        DocumentTitle.SetServerName("Silo");
    }

    private async Task LoadShellBrandingAsync(
        string shellKey,
        CancellationToken cancellationToken,
        ServerBrandingResponse branding,
        int brandingLoadVersion)
    {
        if (!IsCurrentShellHydration(shellKey, cancellationToken)
            || !_brandingLoadGate.IsCurrent(brandingLoadVersion)) return;

        var isLightAppearance = ThemeService.IsLightAppearance(_themeService.CurrentTheme);
        var assetChoice = BrandingAssetSelector.Select(branding, isLightAppearance);
        var wordmarkUrl = _apiClient.ResolveServerUrl(assetChoice.WordmarkUrl);
        var markUrl = _apiClient.ResolveServerUrl(assetChoice.MarkUrl);
        var imageService = App.Services.GetRequiredService<ImageService>();
        var httpClient = App.Services.GetRequiredService<HttpClient>();
        var wordmarkPathTask = Uri.TryCreate(wordmarkUrl, UriKind.Absolute, out _)
            ? imageService.GetImageDiskPathAsync(shellKey, "server-wordmark", wordmarkUrl!, httpClient, cancellationToken)
            : Task.FromResult<string?>(null);
        var markPathTask = Uri.TryCreate(markUrl, UriKind.Absolute, out _)
            ? imageService.GetImageDiskPathAsync(shellKey, "server-mark", markUrl!, httpClient, cancellationToken)
            : Task.FromResult<string?>(null);
        await Task.WhenAll(wordmarkPathTask, markPathTask);
        if (!IsCurrentShellHydration(shellKey, cancellationToken)
            || !_brandingLoadGate.IsCurrent(brandingLoadVersion)) return;
        var wordmarkPath = await wordmarkPathTask;
        var markPath = await markPathTask;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrentShellHydration(shellKey, cancellationToken)
                || !_brandingLoadGate.IsCurrent(brandingLoadVersion)) return;

            var defaultWordmark = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(
                new Uri(isLightAppearance
                    ? "ms-appx:///Assets/silo-wordmark-sidebar-light.png"
                    : "ms-appx:///Assets/silo-wordmark-sidebar.png"));
            SiloWordmarkImage.Source = defaultWordmark;
            MobileSiloWordmarkImage.Source = defaultWordmark;
            if (!string.IsNullOrWhiteSpace(wordmarkPath))
            {
                var source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(wordmarkPath));
                SiloWordmarkImage.Source = source;
                MobileSiloWordmarkImage.Source = source;
            }
            if (!string.IsNullOrWhiteSpace(markPath))
                SiloMarkImage.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(markPath));

            DocumentTitle.SetServerName(branding.ServerName);
            if (AppWindow != null && ContentFrame.CurrentSourcePageType != null)
                AppWindow.Title = DocumentTitle.FromPageType(ContentFrame.CurrentSourcePageType);
        });
    }

    private static string LibraryNavigationIconName(string type) => SiloPlayer.Core.Services.LibraryTypeIcons.IconName(type);

    public void UpdateLibraryNavItems() => QueueSidebarPublication();

    private sealed record PrimaryMenuNavTag(PrimaryMenuItem Item);

    private void OnUICustomizationChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(ReportArtworkViewport);
        ApplyPrimaryMenuCustomization();
    }

    /// <summary>
    /// Applies the current desktop-family primary menu while retaining the
    /// complete library tree and fixed Discover/Your Stuff areas below it.
    /// This mirrors AppSidebar.tsx: a customized primary menu replaces the
    /// default Home/Recommendations/Calendar shortcuts, not the safe browsing
    /// fallbacks.
    /// </summary>
    private void ApplyPrimaryMenuCustomization() => QueueSidebarPublication();

    private NavigationViewItem? ResolvePrimaryMenuItem(PrimaryMenuItem source, NavigationViewItem? existing = null)
    {
        string label;
        string icon;
        if (source.Type == "builtin")
        {
            (label, icon) = source.Destination switch
            {
                "home" => (AppStrings.Get("web.shell.sidebar.home"), "house"),
                "for_you" => (AppStrings.Get("web.shell.sidebar.forYou"), "sparkles"),
                "calendar" => (AppStrings.Get("web.shell.sidebar.calendar"), "calendar-days"),
                // Global media-family routes are not available yet. Match the
                // WebUI by omitting them instead of silently choosing a library.
                _ => ("", ""),
            };
            if (label.Length == 0) return null;
        }
        else if (source.Type == "library" && source.LibraryId is int libraryId)
        {
            var library = _viewModel.Libraries.FirstOrDefault(candidate => candidate.Id == libraryId);
            if (library is null) return null;
            label = string.IsNullOrWhiteSpace(source.Label) ? library.Name : source.Label!;
            icon = LibraryNavigationIconName(library.Type);
        }
        else if (source.Type == "section" && source.LibraryId > 0 && !string.IsNullOrWhiteSpace(source.SectionId))
        {
            if (!_viewModel.Libraries.Any(candidate => candidate.Id == source.LibraryId)) return null;
            label = ResolveMenuPinLabel(source);
            icon = "layout-grid";
        }
        else if (source.Type == "collection" && !string.IsNullOrWhiteSpace(source.CollectionId))
        {
            if (source.LibraryId is int ownerId && !_viewModel.Libraries.Any(candidate => candidate.Id == ownerId))
                return null;
            label = ResolveMenuPinLabel(source);
            icon = "folder-open";
        }
        else
        {
            return null;
        }

        var item = existing ?? new NavigationViewItem();
        if (!Equals(item.Content, label)) item.Content = label;
        AutomationProperties.SetName(item, label);
        SetSidebarIcon(item, icon);
        item.Tag = new PrimaryMenuNavTag(source.Clone());
        return item;
    }

    private void RemoveDynamicLibraryNavItems()
    {
        var headerIndex = NavView.MenuItems.IndexOf(LibrariesHeader);
        if (headerIndex < 0)
            return;

        var removeIndex = headerIndex + 1;
        while (removeIndex < NavView.MenuItems.Count &&
               NavView.MenuItems[removeIndex] is not NavigationViewItemHeader)
        {
            RetainRemovedNavigationItem(NavView.MenuItems[removeIndex]);
            NavView.MenuItems.RemoveAt(removeIndex);
        }
    }

    // ===== Sidebar pins (nav.shortcuts, see MainWindow.SidebarPins.cs; ui.sidebar_pins on older servers) =====

    private sealed class SidebarPinRow
    {
        public string Type { get; set; } = "";
        public string Id { get; set; } = "";
        public string Label { get; set; } = "";
    }

    private sealed class SidebarPinNavTag
    {
        public int LibraryId { get; set; }
        public string PinType { get; set; } = "";
        public string PinId { get; set; } = "";
        public string Label { get; set; } = "";
    }

    private Dictionary<string, List<SidebarPinRow>> _sidebarPins = [];
    private readonly SemaphoreSlim _sidebarPinsMutationGate = new(1, 1);
    private long _sidebarPinsWriteEpoch;

    private Grid BuildPinnedSidebarContent(
        NavigationViewItem pinItem,
        SidebarPinNavTag pin)
    {
        var ownerKey = _hydratedShellKey;
        var retirement = _sidebarRetirementGeneration;
        var ownerContext = _apiClient.CaptureIdentityContext();
        var content = new Grid { MinWidth = 144 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = pin.Label,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        content.Children.Add(label);

        var unpinButton = new Button
        {
            Content = SiloPlayer.Controls.WebUiIcon.Navigation("pin-off", 12),
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            Margin = new Thickness(4, 0, 0, 0),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Opacity = 0,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(unpinButton, 1);
        ToolTipService.SetToolTip(unpinButton, "Unpin");
        Localized.SetToolTip(unpinButton, "web.shell.sidebar.unpin");
        AppLocalization.Register(unpinButton, () => AutomationProperties.SetName(unpinButton, AppStrings.Get("web.shell.sidebar.unpin") + " " + pin.Label));
        content.Children.Add(unpinButton);

        void ShowUnpin() => unpinButton.Opacity = 1;
        void HideUnpin()
        {
            if (unpinButton.FocusState == FocusState.Unfocused)
                unpinButton.Opacity = 0;
        }

        pinItem.PointerEntered += (_, _) => ShowUnpin();
        pinItem.PointerExited += (_, _) => HideUnpin();
        pinItem.GotFocus += (_, _) => ShowUnpin();
        pinItem.LostFocus += (_, _) => HideUnpin();
        unpinButton.GotFocus += (_, _) => ShowUnpin();
        unpinButton.LostFocus += (_, _) => HideUnpin();
        unpinButton.Click += async (_, _) =>
        {
            if (retirement != _sidebarRetirementGeneration || ownerKey == null || !_apiClient.IsCurrentIdentityContext(ownerContext) ||
                !IsCurrentShellHydration(ownerKey, CancellationToken.None)) return;
            pinItem.IsEnabled = false;
            try
            {
                await RemoveSidebarPinAsync(
                    pin.LibraryId,
                    pin.PinType,
                    pin.PinId);
            }
            catch
            {
                if (retirement != _sidebarRetirementGeneration || ownerKey == null || !_apiClient.IsCurrentIdentityContext(ownerContext) ||
                    !IsCurrentShellHydration(ownerKey, CancellationToken.None)) return;
                pinItem.IsEnabled = true;
                App.Services.GetRequiredService<ToastService>().Error(
                    $"Silo could not unpin {pin.Label}.");
            }
            finally
            {
                if (retirement == _sidebarRetirementGeneration && ownerKey != null &&
                    _apiClient.IsCurrentIdentityContext(ownerContext) && ContainsSidebarItem(pinItem))
                    pinItem.IsEnabled = true;
            }
        };

        return content;
    }

    public bool IsSidebarPin(int libraryId, string pinType, string pinId)
    {
        return _sidebarPins.TryGetValue(libraryId.ToString(), out var pins)
            && pins.Any(pin =>
                string.Equals(pin.Type, pinType, StringComparison.OrdinalIgnoreCase)
             && string.Equals(pin.Id, pinId, StringComparison.Ordinal));
    }

    private bool _pluginAppsReady;
    private long _pluginAppsRevision;
    private (PluginAppNavTag Tag, string? Category)[] _publishedPluginLinks = [];

    private void QueuePluginAppsIfNeeded(string shellKey, CancellationToken shellToken)
    {
        // A replacement hydration must take over an unpublished read, but keep
        // an accepted snapshot (including an empty list) for the same shell.
        if (_pluginAppsReady) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_pluginAppsReady && IsCurrentShellHydration(shellKey, shellToken))
                _ = RunShellWorkAsync("plugin_navigation", () => RefreshPluginAppsAsync(shellKey, shellToken));
        });
    }

    private async Task RefreshPluginAppsAsync(
        string shellKey,
        CancellationToken cancellationToken)
    {
        if (!IsCurrentShellHydration(shellKey, cancellationToken)) return;

        // Settings can start a newer discovery without replacing the shell owner.
        var revision = ++_pluginAppsRevision;
        IReadOnlyList<PluginSettingsSummary>? installations;
        try
        {
            installations = (await _settingsApi.GetPluginSettingsListAsync(cancellationToken)).Installations;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch
        {
            installations = null;
        }
        DispatcherQueue.TryEnqueue(() =>
        {
            if (revision == _pluginAppsRevision && IsCurrentShellHydration(shellKey, cancellationToken))
                BuildPluginApps(installations);
        });
    }

    private void BuildPluginApps(IReadOnlyList<PluginSettingsSummary>? installations)
    {
        var headerIndex = NavView.MenuItems.IndexOf(AppsHeader);
        void RemoveRoutes()
        {
            while (headerIndex >= 0 && NavView.MenuItems.Count > headerIndex + 1)
            {
                RetainRemovedNavigationItem(NavView.MenuItems[headerIndex + 1]);
                NavView.MenuItems.RemoveAt(headerIndex + 1);
            }
        }

        if (installations == null || !CanExposeAuthenticatedNavigation)
        {
            ++_pluginAppsRevision;
            _pluginAppsReady = false;
            _publishedPluginLinks = [];
            RemoveRoutes();
            AppsHeader.Visibility = Visibility.Collapsed;
            return;
        }
        // Settings temporarily detaches the app tree and revalidates on return.
        if (headerIndex < 0) return;
        var links = installations
            .SelectMany(installation => installation.Routes
                .Where(route => route.Navigable &&
                    route.NavigationKind.Equals("user", StringComparison.OrdinalIgnoreCase))
                .Select(route => (
                    Tag: new PluginAppNavTag(installation.Id, route.Path,
                        string.IsNullOrWhiteSpace(route.NavigationLabel) ? installation.PluginId : route.NavigationLabel),
                    Category: installation.Category?.Split('/')[0].Trim())))
            .ToArray();

        // Settings may have changed plugin installations. Revalidate the data,
        // but keep existing WinUI nodes (and focus) for an identical snapshot.
        if (_pluginAppsReady && links.SequenceEqual(_publishedPluginLinks)) return;
        _publishedPluginLinks = links;
        _pluginAppsReady = true;
        RemoveRoutes();

        AppsHeader.Visibility = links.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (links.Length == 0) return;

        var distinctCategories = links
            .Select(link => string.IsNullOrWhiteSpace(link.Category) ? "Other" : link.Category!)
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var grouped = distinctCategories.Count >= 2;
        var insertIndex = headerIndex + 1;
        var orderedGroups = links
            .GroupBy(link => string.IsNullOrWhiteSpace(link.Category) ? "Other" : link.Category!,
                StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(group => group.Key.Equals("Other", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase);

        foreach (var group in orderedGroups)
        {
            if (grouped)
            {
                var header = new NavigationViewItemHeader { Content = group.Key.ToUpperInvariant() };
                if (group.Key.Equals("Other", StringComparison.OrdinalIgnoreCase))
                {
                    Localized.SetUppercase(header, true);
                    Localized.SetContent(header, "web.shell.sidebar.otherApps");
                }
                NavView.MenuItems.Insert(insertIndex++, header);
            }
            foreach (var link in group)
            {
                NavView.MenuItems.Insert(insertIndex++, new NavigationViewItem
                {
                    Content = link.Tag.Label,
                    Tag = link.Tag,
                    Icon = SiloPlayer.Controls.WebUiIcon.Navigation("puzzle"),
                });
            }
        }

        ResynchronizeSelectedNavigationItem();
    }

    public IReadOnlyList<(string Id, string Label)> GetSidebarPins(int libraryId, string pinType)
    {
        if (!_sidebarPins.TryGetValue(libraryId.ToString(), out var pins))
            return [];
        return pins
            .Where(pin => string.Equals(pin.Type, pinType, StringComparison.OrdinalIgnoreCase))
            .Select(pin => (pin.Id, pin.Label))
            .ToList();
    }

    public Library? FindLibrary(int libraryId)
        => _viewModel.Libraries.FirstOrDefault(library => library.Id == libraryId);

    public Library? FindLibraryByType(string mediaType)
    {
        static string Normalize(string value)
        {
            var normalized = value.Trim().TrimEnd('s').ToLowerInvariant();
            return normalized is "manga" or "comic" ? "comic" : normalized;
        }
        var singular = Normalize(mediaType);
        return _viewModel.Libraries.FirstOrDefault(library =>
            Normalize(library.Type).Equals(singular, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<bool> ToggleSidebarPinAsync(
        int libraryId,
        string pinType,
        string pinId,
        string label)
    {
        var shellKey = _hydratedShellKey;
        var context = _apiClient.CaptureContext();
        if (!IsCurrentSidebarMutation(shellKey, context)) throw new OperationCanceledException("The sidebar pin action owner was retired.");
        var shortcuts = await RequireShortcutPinModeAsync();
        if (!IsCurrentSidebarMutation(shellKey, context)) throw new OperationCanceledException("The sidebar pin action owner was retired.");
        if (shortcuts)
        {
            var settings = _settingsService.Load();
            await _uiCustomizationService.EnsureLoadedForPinToggleAsync(settings, () => _settingsService.SaveInBackground(settings));
            if (!IsCurrentSidebarMutation(shellKey, context)) throw new OperationCanceledException("The sidebar pin action owner was retired.");
            if (!_uiCustomizationService.UsesShortcutPins || _uiCustomizationService.IsUnavailable)
                throw new InvalidOperationException("Silo could not load the shared sidebar pins.");
            ApplyShortcutPins();
            var present = !IsSidebarPin(libraryId, pinType, pinId);
            await SetShortcutPinAsync(libraryId, pinType, pinId, label, present);
            if (!IsCurrentSidebarMutationOwner(shellKey)) throw new OperationCanceledException("The sidebar pin action owner was retired.");
            return IsSidebarPin(libraryId, pinType, pinId);
        }
        await _sidebarPinsMutationGate.WaitAsync();
        try
        {
            if (!IsCurrentSidebarMutation(shellKey, context)) throw new OperationCanceledException("The sidebar pin action owner was retired.");
            var settingsApi = App.Services.GetRequiredService<SettingsApi>();
            var entry = await settingsApi.GetSettingAsync("sidebar_pins");
            if (!IsCurrentSidebarMutation(shellKey, context)) throw new OperationCanceledException("The sidebar pin action owner was retired.");
            var map = ParseSidebarPins(entry.Value, out var complete);
            if (!complete) throw new InvalidDataException("Saved sidebar pins could not be read completely; no changes were saved.");
            var key = libraryId.ToString();
            var pins = map.TryGetValue(key, out var existing) ? existing : [];
            var index = pins.FindIndex(pin =>
                string.Equals(pin.Type, pinType, StringComparison.OrdinalIgnoreCase)
                && string.Equals(pin.Id, pinId, StringComparison.Ordinal));
            bool nowPinned;
            if (index >= 0)
            {
                pins.RemoveAt(index);
                if (pins.Count == 0) map.Remove(key);
                else map[key] = pins;
                nowPinned = false;
            }
            else
            {
                pins.Add(new SidebarPinRow { Type = pinType, Id = pinId, Label = label });
                map[key] = pins;
                nowPinned = true;
            }

            var serializable = map.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.Select(pin => new Dictionary<string, string>
                {
                    ["type"] = pin.Type,
                    ["id"] = pin.Id,
                    ["label"] = pin.Label,
                }).ToList());
            await settingsApi.SetContractSettingValueAsync(context, "ui.sidebar_pins", "profile", serializable);
            // An acknowledged write survives request-only catch-up, but never
            // a change of shell/profile ownership.
            if (!IsCurrentSidebarMutationOwner(shellKey)) throw new OperationCanceledException("The sidebar pin action owner was retired.");
            Interlocked.Increment(ref _sidebarPinsWriteEpoch);
            _sidebarPins = map;
            UpdateLibraryNavItems();
            return nowPinned;
        }
        finally { _sidebarPinsMutationGate.Release(); }
    }

    private async Task RemoveSidebarPinAsync(
        int libraryId,
        string pinType,
        string pinId)
    {
        var shellKey = _hydratedShellKey;
        var context = _apiClient.CaptureContext();
        if (!IsCurrentSidebarMutation(shellKey, context)) return;
        var shortcuts = await RequireShortcutPinModeAsync();
        if (!IsCurrentSidebarMutation(shellKey, context)) return;
        if (shortcuts)
        {
            // The destination names the entry; the label travels with it because the item schema asks for one.
            var label = GetSidebarPins(libraryId, pinType).FirstOrDefault(pin => pin.Id == pinId).Label ?? "";
            await SetShortcutPinAsync(libraryId, pinType, pinId, label, present: false);
            return;
        }
        await _sidebarPinsMutationGate.WaitAsync();
        try
        {
            if (!IsCurrentSidebarMutation(shellKey, context)) return;
            var entry = await _settingsApi.GetSettingAsync("sidebar_pins");
            if (!IsCurrentSidebarMutation(shellKey, context)) return;
            var map = ParseSidebarPins(entry.Value, out var complete);
            if (!complete) throw new InvalidDataException("Saved sidebar pins could not be read completely; no changes were saved.");
            var key = libraryId.ToString();
            if (!map.TryGetValue(key, out var pins))
                return;

            pins.RemoveAll(pin =>
                string.Equals(pin.Type, pinType, StringComparison.OrdinalIgnoreCase)
                && string.Equals(pin.Id, pinId, StringComparison.Ordinal));
            if (pins.Count == 0)
                map.Remove(key);

            var serializable = map.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.Select(pin => new Dictionary<string, string>
                {
                    ["type"] = pin.Type,
                    ["id"] = pin.Id,
                    ["label"] = pin.Label,
                }).ToList());
            await _settingsApi.SetContractSettingValueAsync(context, "ui.sidebar_pins", "profile", serializable);
            if (!IsCurrentSidebarMutationOwner(shellKey)) return;
            Interlocked.Increment(ref _sidebarPinsWriteEpoch);
            _sidebarPins = map;
            UpdateLibraryNavItems();
        }
        finally { _sidebarPinsMutationGate.Release(); }
    }

    // The shell key includes API identity generations, not request generations.
    private bool IsCurrentSidebarMutationOwner(string? shellKey) =>
        shellKey != null && IsCurrentShellHydration(shellKey, CancellationToken.None);

    private bool IsCurrentSidebarMutation(string? shellKey, ApiRequestContext context) =>
        _apiClient.IsCurrentContext(context) && IsCurrentSidebarMutationOwner(shellKey);

    /// <summary>
    /// Reloads the cached sidebar pins from the server setting and rebuilds
    /// the library nav. Call on sign-in and after any CollectionBrowsePage
    /// pin toggle.
    /// </summary>
    public async Task RefreshSidebarPinsAsync(
        string? shellKey = null,
        CancellationToken cancellationToken = default)
    {
        shellKey ??= _hydratedShellKey;
        var context = _apiClient.CaptureContext();
        if (!CanExposeAuthenticatedNavigation)
        {
            _sidebarPins = [];
            UpdateLibraryNavItems();
            return;
        }

        // A successful pin mutation supersedes snapshots already in flight.
        var writeEpoch = Volatile.Read(ref _sidebarPinsWriteEpoch);
        bool? shortcuts;
        try { shortcuts = await _uiCustomizationService.ReadShortcutPinModeAsync(cancellationToken); }
        catch (OperationCanceledException) { return; }
        if (shellKey == null || !_apiClient.IsCurrentContext(context) || !IsCurrentShellHydration(shellKey, cancellationToken))
            return;
        if (shortcuts != false)
        {
            if (shortcuts == true) await LoadShortcutPinsAsync(shellKey, cancellationToken);
            else _sidebarPinsReady = false;
            return;
        }
        try
        {
            var settingsApi = App.Services.GetRequiredService<SiloPlayer.Core.Api.SettingsApi>();
            var entry = await settingsApi.GetSettingAsync("sidebar_pins", cancellationToken);
            if (writeEpoch != Volatile.Read(ref _sidebarPinsWriteEpoch) ||
                !_apiClient.IsCurrentContext(context) || shellKey == null || !IsCurrentShellHydration(shellKey, cancellationToken))
                return;
            _sidebarPins = ParseSidebarPins(entry.Value, out var complete);
            _sidebarPinsReady = complete;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch
        {
            // Retain accepted same-owner pins, but let a later Home catch-up retry.
            if (writeEpoch == Volatile.Read(ref _sidebarPinsWriteEpoch) &&
                _apiClient.IsCurrentContext(context) && shellKey != null && IsCurrentShellHydration(shellKey, cancellationToken))
                _sidebarPinsReady = false;
            return;
        }
        if (!_apiClient.IsCurrentContext(context) || shellKey == null || !IsCurrentShellHydration(shellKey, cancellationToken))
            return;
        if (!CanExposeAuthenticatedNavigation)
            _sidebarPins = [];
        UpdateLibraryNavItems();
    }

    private static Dictionary<string, List<SidebarPinRow>> ParseSidebarPins(string? raw, out bool complete)
    {
        static bool ReadString(System.Text.Json.JsonElement row, string name, out string value)
        {
            value = "";
            if (!row.TryGetProperty(name, out var field) || field.ValueKind == System.Text.Json.JsonValueKind.Null) return true;
            if (field.ValueKind != System.Text.Json.JsonValueKind.String) return false;
            value = field.GetString() ?? "";
            return true;
        }

        var map = new Dictionary<string, List<SidebarPinRow>>();
        complete = true;
        if (string.IsNullOrWhiteSpace(raw)) return map;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                complete = false;
                return map;
            }
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != System.Text.Json.JsonValueKind.Array)
                {
                    complete = false;
                    continue;
                }
                var entries = new List<SidebarPinRow>();
                var seen = new HashSet<(string Type, string Id)>();
                foreach (var el in prop.Value.EnumerateArray())
                {
                    if (el.ValueKind != System.Text.Json.JsonValueKind.Object ||
                        !ReadString(el, "type", out var type) || !ReadString(el, "id", out var id) ||
                        !ReadString(el, "label", out var label) || string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(id))
                    {
                        complete = false;
                        continue;
                    }
                    if (seen.Add((type.ToLowerInvariant(), id)))
                        entries.Add(new SidebarPinRow { Type = type, Id = id, Label = label });
                    else complete = false;
                }
                if (!map.TryAdd(prop.Name, entries)) complete = false;
            }
        }
        catch (System.Text.Json.JsonException) { complete = false; }
        // Valid rows remain useful for display. Mutations must reject incomplete
        // snapshots rather than writing a filtered map over the stored value.
        return map;
    }

    // ===== Collapsible Libraries =====

    private bool _librariesExpanded = true;

    private void LibrariesHeader_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        // AppSidebar disables section toggles while labels are hidden. The
        // compact rail must always keep library icons available.
        if (!NavView.IsPaneOpen)
        {
            e.Handled = true;
            return;
        }

        ToggleLibrariesSection();
        e.Handled = true;
    }

    private void LibrariesHeader_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key is not (Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space)) return;
        e.Handled = true;
        if (!NavView.IsPaneOpen) return;
        ToggleLibrariesSection();
    }

    private void ToggleLibrariesSection()
    {
        _librariesExpanded = !_librariesExpanded;
        LibrariesChevron.Source = new Microsoft.UI.Xaml.Media.Imaging.SvgImageSource(new Uri($"ms-appx:///Assets/Icons/{(_librariesExpanded ? "chevron-down" : "chevron-right")}.svg"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(
            LibrariesHeader,
            AppStrings.Get(_librariesExpanded ? "web.shell.sidebar.collapse" : "web.shell.sidebar.expand",
                new Dictionary<string, object?> { ["name"] = AppStrings.Get("web.shell.sidebar.libraries") },
                _librariesExpanded ? "Collapse libraries" : "Expand libraries"));
        UpdateLibraryNavigationVisibility(isOpen: true);
    }

    private void UpdateLibraryNavigationVisibility(bool isOpen)
    {
        var headerIndex = NavView.MenuItems.IndexOf(LibrariesHeader);
        if (headerIndex < 0)
            return;

        // The expanded sidebar honors the user's Libraries toggle. The detail
        // rail always exposes library icons, matching AppSidebar.tsx's
        // `(showLabels ? librariesExpanded : true)` contract.
        var visible = !isOpen || _librariesExpanded;
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        var changed = false;
        for (var i = headerIndex + 1; i < NavView.MenuItems.Count; i++)
        {
            if (NavView.MenuItems[i] is NavigationViewItemHeader)
                break;
            if (NavView.MenuItems[i] is NavigationViewItem { Tag: Library } item && item.Visibility != visibility)
            {
                item.Visibility = visibility;
                changed = true;
            }
        }
        if (changed && _liveDockGuide == null && _settingsSidebarPage == null)
            ResynchronizeSelectedNavigationItem();
    }

    // Appearance follows the server-wide theme. Profile theme switching was
    // retired upstream; keep the legacy host empty for existing shell layout.
    private void BuildThemeDots()
    {
        ThemeDotsPanel.Children.Clear();
        ThemeDotsPanel.Visibility = Visibility.Collapsed;
    }
    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var origin = ContentFrame.Content;
        var identity = _apiClient.CaptureIdentityContext();
        void OpenSettings(object? closedSender, object args)
        {
            ProfileFooterFlyout.Closed -= OpenSettings;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_windowClosed && CanExposeAuthenticatedNavigation &&
                    _apiClient.IsCurrentIdentityContext(identity) && ReferenceEquals(origin, ContentFrame.Content))
                    _navigationService.Navigate<SettingsPage>();
            });
        }
        // Settings replaces the sidebar containing the popup's anchor. Wait
        // for the presenter to close, then leave its native callback before
        // navigating. A newer route or profile must not inherit this click.
        if (ProfileFooterFlyout.IsOpen)
        {
            ProfileFooterFlyout.Closed += OpenSettings;
            ProfileFooterFlyout.Hide();
        }
        else OpenSettings(null, EventArgs.Empty);
    }

    private void DismissProfileFlyout()
    {
        ProfileFooterFlyout.Hide();
        // Flyout presenters live in a separate popup root. A navigation in the
        // same routed event can otherwise leave that root painted over the new
        // page until the next pointer action.
        DispatcherQueue.TryEnqueue(() => ProfileFooterFlyout.Hide());
    }

    private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        try
        {
            if (args.InvokedItemContainer is NavigationViewItem { Tag: SettingsSidebarTag settingsTag }
                && ContentFrame.Content is SettingsPage settings)
            {
                LeaveLiveDockGuide();
                settings.SelectSettingsSection(settingsTag.Section);
                SynchronizeSettingsSidebarSelection();
                return;
            }
            if (args.InvokedItemContainer is NavigationViewItem item && item.Tag is string tag)
            {
                switch (tag)
                {
                    case "Home":
                        _navigationService.Navigate<HomePage>();
                        break;
                    case "Search":
                        _navigationService.Navigate<SearchPage>();
                        break;
                    case "Catalog":
                        _navigationService.Navigate<CatalogPage>();
                        break;
                    case "Recommendations":
                        _navigationService.Navigate<RecommendationsPage>();
                        break;
                    case "Calendar":
                        _navigationService.Navigate<CalendarPage>();
                        break;
                    case "Live":
                        OpenLive();
                        break;
                    case "Requests":
                        _navigationService.Navigate<RequestsPage>();
                        break;
                    case "Notifications":
                        _navigationService.Navigate<NotificationsPage>();
                        break;
                    case "Favorites":
                        _navigationService.Navigate<CatalogPage>(new CatalogNavigation("favorites"));
                        break;
                    case "Watchlist":
                        _navigationService.Navigate<CatalogPage>(new CatalogNavigation("watchlist"));
                        break;
                    case "WatchParty":
                        _navigationService.Navigate<WatchTogetherJoinPage>();
                        break;
                    case "History":
                        _navigationService.Navigate<CatalogPage>(new CatalogNavigation("history"));
                        break;
                    case "Collections":
                        _navigationService.Navigate<CollectionsPage>();
                        break;
                    case "Issues":
                        _navigationService.Navigate<IssuesPage>();
                        break;
                    case "Downloads":
                        _navigationService.Navigate<DownloadsPage>();
                        break;
                }
            }
            else if (args.InvokedItemContainer is NavigationViewItem libItem && libItem.Tag is Library library)
            {
                _navigationService.Navigate<LibraryPage>(library);
            }
            else if (args.InvokedItemContainer is NavigationViewItem primaryItem &&
                     primaryItem.Tag is PrimaryMenuNavTag primaryTag)
            {
                NavigatePrimaryMenuItem(primaryTag.Item);
            }
            else if (args.InvokedItemContainer is NavigationViewItem pinItem && pinItem.Tag is SidebarPinNavTag pinTag)
            {
                if (string.Equals(pinTag.PinType, "section", StringComparison.OrdinalIgnoreCase))
                {
                    _navigationService.Navigate<CatalogPage>(new CatalogNavigation(
                        Source: "section",
                        Title: pinTag.Label,
                        Scope: "library",
                        SectionId: pinTag.PinId,
                        LibraryId: pinTag.LibraryId));
                }
                else
                {
                    _navigationService.Navigate<CollectionBrowsePage>(new CollectionBrowsePage.NavArgs
                    {
                        CollectionId = pinTag.PinId,
                        Title = pinTag.Label,
                        IsUserCollection = false,
                        LibraryId = pinTag.LibraryId,
                    });
                }
            }
            else if (args.InvokedItemContainer is NavigationViewItem pluginItem &&
                     pluginItem.Tag is PluginAppNavTag pluginTag)
            {
                _navigationService.Navigate<PluginRoutePage>(new PluginRoutePage.NavigationArgs(
                    pluginTag.InstallationId,
                    pluginTag.RoutePath,
                    pluginTag.Label));
            }

            CloseMobileNavigationPane();
        }
        catch (Exception ex)
        {
            LogNavigationFailure("sidebar_navigation", ex);
            ShowPlaybackError(
                "Page failed to open",
                "Silo could not open that page. The current page is still available, and you can dismiss this message and continue navigating.");
        }
    }

    private void NavigatePrimaryMenuItem(PrimaryMenuItem item)
    {
        if (item.Type == "builtin")
        {
            switch (item.Destination)
            {
                case "home": _navigationService.Navigate<HomePage>(); return;
                case "for_you": _navigationService.Navigate<RecommendationsPage>(); return;
                case "calendar": _navigationService.Navigate<CalendarPage>(); return;
            }
        }

        if (item.Type == "library" && item.LibraryId is int libraryId)
        {
            var library = _viewModel.Libraries.FirstOrDefault(candidate => candidate.Id == libraryId);
            if (library != null) _navigationService.Navigate<LibraryPage>(library);
            return;
        }

        if (item.Type == "section" && item.LibraryId is int sectionLibraryId &&
            !string.IsNullOrWhiteSpace(item.SectionId))
        {
            _navigationService.Navigate<CatalogPage>(new CatalogNavigation(
                Source: "section",
                Title: ResolveMenuPinLabel(item),
                Scope: "library",
                SectionId: item.SectionId,
                LibraryId: sectionLibraryId));
            return;
        }

        if (item.Type == "collection" && !string.IsNullOrWhiteSpace(item.CollectionId))
        {
            _navigationService.Navigate<CollectionBrowsePage>(new CollectionBrowsePage.NavArgs
            {
                CollectionId = item.CollectionId,
                Title = ResolveMenuPinLabel(item),
                IsUserCollection = item.LibraryId is null,
                LibraryId = item.LibraryId,
            });
        }
    }

    private void SwitchProfile_Click(object sender, RoutedEventArgs e)
    {
        // Navigate to profile select, keeping existing auth
        DismissProfileFlyout();
        // A live session is stopped by the profile that started it: its stop goes out before another one is chosen.
        if (_playerService.IsLiveTv) _ = _playerService.CloseAsync();
        HideMainNavigation();
        _navigationService.Navigate<ProfileSelectPage>("switch");
    }

    private async void Logout_Click(object sender, RoutedEventArgs e)
    {
        LeaveLiveDockGuide();
        DismissProfileFlyout();
        try
        {
            await _playerService.CloseAsync();
            await _playerService.DrainFinalPlaybackWritesAsync();
        }
        catch
        {
            // Signing out must not be blocked by a failed final playback report.
        }

        await _authService.LogoutAsync();
    }

    private void OnAuthLoggedOut()
    {
        if (_savedRestoreInProgress) return; // Restore owns its retry/login route and preserves the selected server.
        if (_authService.IsLoggedIn) return; // Starting or ending View as: another session is already in place (OnViewAsChanged).
        _pendingAccessRefresh = false;
        RetireAppLanguageOwner();
        DispatcherQueue.TryEnqueue(async () =>
        {
            DecodedArtworkCache.RetirePreviousOwners();
            TryShellAction("shared_appearance_logout", _themeService.ResetSharedAppearance);
            try
            {
                await _playerService.CloseAsync();
            }
            catch
            {
                // Auth loss is authoritative; close the UI even if playback cleanup fails.
            }

            RestorePersonalChoices();
            UpdateViewAsBanner();
            var settings = _settingsService.Load();
            if (!string.IsNullOrEmpty(settings.LastProfileId))
            {
                settings.LastProfileId = null;
                _settingsService.Save(settings);
            }

            HideMainNavigation();
            _navigationService.Navigate<ServerSelectPage>();
        });
    }

    private void OnProfileVerificationRequired()
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            RetireForeignSearch();
            if (ContentFrame.Content is CollectionEditorPage editor) editor.ReconcileEditorOwner(_navigationService);
            try
            {
                await _playerService.CloseAsync();
            }
            catch
            {
                // Losing profile authorization must still return to the PIN chooser.
            }

            _catalogApi.InvalidateLibraryCache();
            HideMainNavigation();
            _navigationService.Navigate<ProfileSelectPage>();
        });
    }

    private void OnCredentialStoreFailed(Exception exception)
    {
        App.Services.GetRequiredService<ToastService>().Error(
            "Windows could not update Silo's secure sign-in data. You may need to sign in again after restarting.");
        LocalLog.AppendLine("auth_errors.txt", $"credential_store | {exception.GetType().Name}: {exception.Message}");
    }

}
