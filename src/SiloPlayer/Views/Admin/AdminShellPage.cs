using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using Windows.UI;
using A = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// The Admin shell (WebUI <c>AdminLayout</c> + <c>AdminSidebar</c>). It
/// replaces the whole app shell: MainWindow hides its 260px sidebar and phone
/// header while this page owns the frame. Desktop (≥1024): fixed 240px sidebar
/// with logo, scoped search, the Monitor section (Dashboard, Insights with
/// live badge, Logs topic → Server Log / Client Diagnostics / Settings), the
/// Manage section's registered pages only (<see cref="AdminPageRegistry"/>;
/// a topic appears with its first registered page), build card and Back to
/// App; Server Activity top-right, always shown. Narrow: glass header (menu,
/// ▶ tile, ADMIN eyebrow + title, search, 44px Server Activity) and a 320px
/// drawer. Admin pages load in the inner frame with an
/// <see cref="AdminRouteRequest"/> and swap in place (no entrance animation);
/// <see cref="TryReplace"/> keeps a page's URL state for Back without remounting it.
/// </summary>
public sealed partial class AdminShellPage : Page
{
    public const double SidebarWidth = 240;
    public const double DesktopBreakpoint = 1024;
    public const double ContentMaxWidth = 1560;
    // WebUI AdminLayout (#5613): mobile header @max-[16.75rem] hides the decorative logo tile and tightens the menu gap.
    // The header border's own horizontal chrome is 12px margin + 1px border + 12px padding on each side (50px total).
    private const double NarrowHeaderCompactRem = 16.75;
    private const double NarrowHeaderChromeWidth = 50;
    public static readonly TimeSpan ServerStatusStaleAfter = TimeSpan.FromSeconds(15);

    /// <summary>Raised whenever the shell changes route; popovers close on it.</summary>
    public static event Action<AdminRoute>? RouteChanged;

    private readonly AdminMonitorAuthority? _authority;
    private readonly AdminMonitorApi? _api;
    private readonly ServerActivityStore? _store;
    private readonly NavigationService? _navigation;
    private readonly SettingsService? _settings;
    private readonly ThemeService? _theme;
    private readonly AccessibilityService? _accessibility;
    private readonly SidebarPalette _sidebarPalette = new();
    private readonly Grid _root = new();
    private readonly Grid _desktopSidebarHost = new() { Width = SidebarWidth, HorizontalAlignment = HorizontalAlignment.Left };
    private SidebarView? _desktopSidebar;
    private SidebarView? _drawerSidebar;
    private readonly Border _narrowHeader = new();
    private Border? _narrowLogoTile;
    private Grid? _narrowLeft;
    private readonly TextBlock _narrowTitle = new();
    private readonly Grid _drawerLayer = new() { Visibility = Visibility.Collapsed };
    private readonly Grid _drawerPanelHost = new();
    private readonly Grid _contentColumn = new();
    private readonly Grid _contentHost = new();
    private Frame _frame;
    private string? _frameOwner;
    private string? CurrentPerson => _navigation?.CurrentPerson?.Invoke().Person;
    private readonly UiStallNavigation _stallNavigation = new();
    private readonly StackPanel _restartBannerHost = new() { Visibility = Visibility.Collapsed };
    private bool _activityButtonSuppressed;
    private readonly ServerActivityButton _desktopActivity = new();
    private readonly ServerActivityButton _narrowActivity = new() { ButtonSize = 44, Compact = true };
    private readonly AdminNavTopicState _topics;
    private readonly AdminPageRegistry _registry;
    private readonly IReadOnlyList<IAdminNavBadgeSource> _badgeSources;
    private readonly AdminIssueSettingsAvailability? _issueSettingsAvailability;
    private readonly AdminIssueCountStore? _issueCounts;
    private bool? _issueSettingsSupported;
    private bool? _issueQueueSupported;
    private MonitorAuthorityLease? _lease;
    private IDisposable? _reads;
    private AdminRoute _route = AdminRoute.Dashboard;
    private AdminRouteRequest _request = new(AdminRoute.Dashboard);
    private AdminIndicatorBuildInfo? _build;
    private bool _buildLoading = true;
    private bool _buildFailed;
    private AdminIndicatorServerStatus? _serverStatus;
    private long _serverStatusGeneration;
    private DateTimeOffset _serverStatusReadAt = DateTimeOffset.MinValue;
    private string? _restartDismissedSignature;
    private int _sessionCount;
    private bool _active;
    /// <summary>Between OnNavigatedTo and OnNavigatedFrom: the Frame, not the visual tree, decides that Admin is open.</summary>
    private bool _navigated;
    /// <summary>The authority, store and badge subscriptions and the lease are held.</summary>
    private bool _attached;
    /// <summary>Departed by an unload while the Frame still shows this page, so a Loaded takes it up again.</summary>
    private bool _detachedByUnload;
    private bool _narrow;
    private double _gutter;
    private ContentDialog? _restartDialog;
    private bool _restartPending;

    public AdminShellPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Disabled;
        try
        {
            _authority = App.Services.GetService<AdminMonitorAuthority>();
            _api = App.Services.GetService<AdminMonitorApi>();
            _store = App.Services.GetService<ServerActivityStore>();
            _navigation = App.Services.GetService<NavigationService>();
            _settings = App.Services.GetService<SettingsService>();
            _theme = App.Services.GetService<ThemeService>();
            _accessibility = App.Services.GetService<AccessibilityService>();
            _issueSettingsAvailability = App.Services.GetService<AdminIssueSettingsAvailability>();
            _issueCounts = App.Services.GetService<AdminIssueCountStore>();
        }
        catch (InvalidOperationException) { }
        _sidebarPalette.Refresh();
        _registry = CreateRegistry();
        IEnumerable<IAdminNavBadgeSource> badgeSources = [];
        try { badgeSources = App.Services.GetServices<IAdminNavBadgeSource>(); }
        catch (InvalidOperationException) { }
        _badgeSources = badgeSources.Where(source => _registry.IsRegistered(source.Route)).ToArray();
        _topics = new AdminNavTopicState(ReadTopics, WriteTopics, null);
        _frame = CreateFrame();
        BuildLayout();
        Content = _root;
        SizeChanged += (_, e) => ApplyResponsiveLayout(e.NewSize.Width);
        KeyDown += OnKeyDown;
        // A page that leaves the visual tree without a Frame navigation (the window content is replaced or the window
        // closes) must not stay subscribed to the long-lived authority and store: their events would run into it.
        Loaded += (_, _) => OnShellLoaded();
        // Decided a moment later: WinUI can raise Unloaded for an element that was removed and put back in the same
        // pass (and then it is loaded), and such a page must keep everything it has.
        Unloaded += (_, _) =>
        {
            void Release()
            {
                if (!IsLoaded) StopTextSize();
                if (IsLoaded || !_attached) return;
                _detachedByUnload = _navigated;
                Depart();
            }
            if (DispatcherQueue?.TryEnqueue(Release) != true) Release();
        };
    }

    private Frame CreateFrame()
    {
        _frameOwner = CurrentPerson;
        var frame = new Frame();
        frame.Navigated += OnFrameNavigated;
        _navigation?.Guard(frame);
        frame.Navigating += (_, args) =>
        {
            // The outer history may already have accepted the new owner before our dispatcher callback.
            if (frame != _frame || _frameOwner != CurrentPerson) args.Cancel = true;
        };
        return frame;
    }

    internal bool ReconcileFrameOwner()
    {
        if (!_active || _frameOwner == CurrentPerson || _authority?.IsAvailable != true) return false;
        // A frame also retains its current request and page-local Back state. Replace it rather
        // than editing stacks that WinUI can lock after a cancelled navigation.
        Depart();
        _frame.Navigated -= OnFrameNavigated;
        _contentColumn.Children.Remove(_frame);
        _frame = CreateFrame();
        Grid.SetRow(_frame, 1);
        _contentColumn.Children.Add(_frame);
        _shownParameter = null;
        _route = AdminRoute.Dashboard;
        _request = new(_route);
        _active = true;
        Attach();
        Navigate(_request, initialMount: true);
        return true;
    }

    /// <summary>The route currently shown (tests and MainWindow chrome).</summary>
    public AdminRoute CurrentRoute => _route;

    /// <summary>The shown location, including URL state a page replaced in place.</summary>
    public AdminRouteRequest CurrentRequest => _request;

    /// <summary>The built-in Monitor pages; Manage pages arrive only through DI <see cref="AdminPageRegistration"/>s.</summary>
    private static readonly AdminPageRegistration[] MonitorPages =
    [
        new(AdminRoute.Dashboard, typeof(AdminDashboardPage)),
        new(AdminRoute.Insights, typeof(AdminInsightsPage)),
        new(AdminRoute.ServerLog, typeof(AdminLogsPage)),
        new(AdminRoute.ClientDiagnostics, typeof(AdminDiagnosticsPage)),
        new(AdminRoute.LoggingSettings, typeof(AdminLoggingSettingsPage)),
    ];

    /// <summary>The Monitor pages plus every registered Manage page; a registration that is not a Page fails here.</summary>
    public static AdminPageRegistry CreateRegistry()
    {
        IEnumerable<AdminPageRegistration> registrations = [];
        try { registrations = App.Services.GetServices<AdminPageRegistration>(); }
        catch (InvalidOperationException) { }
        var registry = new AdminPageRegistry(MonitorPages, registrations);
        foreach (var route in registry.Routes)
        {
            if (!typeof(Page).IsAssignableFrom(registry.PageTypeOf(route)))
                throw new InvalidOperationException($"Admin route {route} is not registered with a Page type.");
            // A message key must never render as a sidebar label, title or search entry.
            if (AdminRouteCatalog.MissingTextKeys(route) is { Count: > 0 } missing)
                throw new InvalidOperationException($"Admin route {route} is registered without catalog text: {string.Join(", ", missing)}.");
        }
        return registry;
    }

    /// <summary>Whether a location has a native page (registered route, valid descendant path).</summary>
    public static bool CanOpen(AdminRouteRequest request) =>
        App.Services.GetService<NavigationService>()?.Frame?.Content is AdminShellPage shell
            ? shell._registry.CanOpen(request) : CreateRegistry().CanOpen(request);

    /// <summary>
    /// Whether a WebUI admin href has a native page here (the catalog resolves it to a route whose page is registered). Rows that link to
    /// another admin page (Activity usernames, Server Activity tasks) render as links only then, and as the same text otherwise.
    /// </summary>
    public static bool CanOpenHref(string href) =>
        AdminRouteCatalog.TryResolve(href, out var resolution) && resolution is { OpensRoute: true, Request: { } request } && CanOpen(request);

    /// <summary>
    /// <see cref="CanOpenHref"/> with the page registry resolved once (lazily) for a whole render, so a list of rows does not enumerate the
    /// DI registrations and every route's text keys again for each row.
    /// </summary>
    public static Func<string, bool> CreateHrefProbe()
    {
        AdminPageRegistry? registry = null;
        return href =>
        {
            if (!AdminRouteCatalog.TryResolve(href, out var resolution) || resolution is not { OpensRoute: true, Request: { } request }) return false;
            registry ??= App.Services.GetService<NavigationService>()?.Frame?.Content is AdminShellPage shell ? shell._registry : CreateRegistry();
            return registry.CanOpen(request);
        };
    }

    /// <summary>Opens an admin location: in the shell when it is showing, otherwise enters Admin. False when it has no native page.</summary>
    public static bool Open(AdminRouteRequest request)
    {
        request = AdminRouteCatalog.RedirectLegacyActivity(request);
        var navigation = App.Services.GetService<NavigationService>();
        if (navigation?.Frame?.Content is AdminShellPage shell)
        {
            if (!shell._registry.CanOpen(request)) return false;
            shell.Navigate(request);
            return true;
        }
        if (!CreateRegistry().CanOpen(request)) return false;
        return navigation?.Navigate(typeof(AdminShellPage), request) == true;
    }

    /// <summary>
    /// Opens a WebUI admin href (a cross-link or server-provided link) through
    /// the WebUI's redirects, showing a moved tab's notice. Returns the
    /// resolution so a caller can present an unsupported or unavailable target
    /// truthfully; nothing opens unless it has a native page.
    /// </summary>
    public static AdminRouteResolution? TryOpenHref(string href)
    {
        if (!AdminRouteCatalog.TryResolve(href, out var resolution)) return null;
        if (resolution.IsCatchAll) return resolution with { Kind = AdminRouteResolutionKind.Unsupported, Request = null };
        if (resolution is { Kind: AdminRouteResolutionKind.Route, Request: { } request })
        {
            if (!Open(request)) return resolution with { Kind = AdminRouteResolutionKind.Unsupported, Request = null };
            if (resolution.NoticeTitleKey is { } title)
                App.Services.GetService<SiloPlayer.Services.ToastService>()?.Info(
                    AdminText.T(title) + (resolution.NoticeDescriptionKey is { } description ? " " + AdminText.T(description) : ""));
        }
        return resolution;
    }

    /// <summary>A settings acknowledgement invalidates the shell's short-lived restart snapshot.</summary>
    internal void RefreshSettingsStatus()
    {
        if (_active && _lease?.IsCurrent == true)
        {
            _ = LoadServerStatusAsync(_lease, force: true);
            _ = LoadBrandingAsync(_lease);
        }
    }


    /// <summary>
    /// Replaces the shown page's location in place (WebUI <c>navigate(…, {replace: true})</c>):
    /// URL state such as tabs and filters, or Collections <c>/new</c> becoming
    /// <c>/:id/edit</c>. The page stays mounted and Back later returns to the
    /// replaced location. Only the shown page may replace, and only within its route.
    /// </summary>
    public static bool TryReplace(Page owner, AdminRouteRequest request) =>
        App.Services.GetService<NavigationService>()?.Frame?.Content is AdminShellPage shell && shell.ReplaceRequest(owner, request);

    public bool ReplaceRequest(Page owner, AdminRouteRequest request)
    {
        if (!_active || !ReferenceEquals(_frame.Content, owner) || request.Route != _route || !_registry.CanOpen(request)) return false;
        if (request.Equals(_request)) return true;
        _request = request;
        ApplyRouteTitles();
        return true;
    }

    /// <summary>Back within admin pages first (Alt+Left, mouse back, gamepad B).</summary>
    internal Grid MonitorOverlayRoot => _root;
    private AdminLoggingSettingsPage? _loggingHealthSource;
    private bool _loggingRestartObserved;

    public bool RequiresLeaveConfirmation => _frame.Content switch
    {
        AdminLoggingSettingsPage logging => logging.SettingsHealth.DirtyCount > 0,
        IAdminNavigationGuard guard => guard.RequiresLeaveConfirmation,
        _ => false,
    };

    public Task<bool> CanLeaveAsync() => _frame.Content switch
    {
        IAdminLoggingNavigationGuard logging => logging.CanLeaveAsync(),
        IAdminNavigationGuard guard => guard.CanLeaveAsync(),
        _ => Task.FromResult(true),
    };

    public bool TryGoBack()
    {
        if (!_active || _frameOwner != CurrentPerson || _navigation?.HistoryBlocked == true) return false;
        var frame = _frame;
        if (_drawerLayer.Visibility == Visibility.Visible) { CloseDrawer(); return true; }
        var users = _frame.Content as AdminUsersPage;
        var localBack = users?.CanGoBackToUsers == true;
        if (!localBack && !_frame.CanGoBack) return false;
        _ = GoBackAsync();
        return true;

        async Task GoBackAsync()
        {
            if (!await CanLeaveAsync() || !_active || frame != _frame || _frameOwner != CurrentPerson) return;
            if (localBack)
            {
                if (ReferenceEquals(_frame.Content, users)) users!.GoBackToUsers();
            }
            else if (_frame.CanGoBack)
            {
                var target = _frame.BackStack.LastOrDefault()?.Parameter as AdminRouteRequest;
                using var stall = _stallNavigation.Begin(NavigationMode.Back, StallLocation(_route), StallLocation(target?.Route ?? AdminRoute.Dashboard));
                _frame.GoBack(new SuppressNavigationTransitionInfo());
            }
        }
    }

    /// <summary>Ctrl+K inside Admin opens the scoped admin search instead of the app search.</summary>
    public bool TryOpenSearch()
    {
        _ = ShowSearchAsync();
        return true;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _navigated = true;
        _active = true;
        // RequireAdmin: fail closed for ordinary users, non-primary or unresolved profiles.
        if (_authority?.IsAvailable != true)
        {
            LeaveAdmin();
            return;
        }
        Attach();
        // Like the WebUI catch-all, a location without a native page lands on the Dashboard.
        Navigate(InitialRequest(e.Parameter), initialMount: true);
        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : App.MainWindowInstance?.Bounds.Width ?? 1440);
    }

    private void Attach()
    {
        if (_attached || _authority == null) return;
        _attached = true;
        if (App.MainWindowInstance is { } window) SetActivityButtonSuppressed(window.IsAdminActivitySuppressed);
        _authority.AvailabilityChanged += OnAvailabilityChanged;
        if (_store != null) _store.Changed += OnStoreChanged;
        foreach (var source in _badgeSources) source.Changed += OnBadgeChanged;
        if (_theme != null) _theme.PaletteChanged += OnPaletteChanged;
        if (_accessibility != null) _accessibility.TextScaleChanged += OnTextScaleChanged;
        if (_issueSettingsAvailability != null) _issueSettingsAvailability.Changed += OnIssueAvailabilityChanged;
        _sidebarPalette.Refresh();
        Recapture();
    }

    /// <summary>The same page back in the tree after an unload without a navigation: take the subscriptions and lease again.</summary>
    private void OnShellLoaded()
    {
        if (!_detachedByUnload || !_navigated || _attached) return;
        _detachedByUnload = false;
        if (_frame.Content is AdminInsightsPage insights) insights.CloseRetiredSheets();
        if (_frame.Content is AdminPlaybackHistoryPage history) history.CloseRetiredSheet();
        _active = true;
        if (_authority?.IsAvailable != true)
        {
            LeaveAdmin();
            return;
        }
        if (ReconcileFrameOwner()) return;
        Attach();
        if (!_active) return;
        // Depart suspended the page under the shell, and several pages do not come back from a suspension. The
        // location is opened again as a fresh page, in place: no new Back entry, Forward kept.
        var reopened = false;
        if (PageType(_request) is { } type)
        {
            var back = _frame.BackStack.Count;
            var forward = _frame.ForwardStack.ToList();
            using (_stallNavigation.Begin(NavigationMode.Refresh, StallLocation(_route), StallLocation(_request.Route)))
                reopened = _frame.Navigate(type, _request with { }, new SuppressNavigationTransitionInfo());
            if (reopened)
            {
                while (_frame.BackStack.Count > back) _frame.BackStack.RemoveAt(_frame.BackStack.Count - 1);
                foreach (var entry in forward) _frame.ForwardStack.Add(entry);
            }
        }
        // OnFrameNavigated did all of this for a reopened page.
        if (reopened) return;
        AttachRestartBanner();
        AttachLoggingHealth();
        RefreshSidebars();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _navigated = false;
        _detachedByUnload = false;
        Depart();
    }

    private void Depart()
    {
        _attached = false;
        // An outer Frame departure need not navigate or unload its nested Frame.
        switch (_frame.Content)
        {
            case AdminInsightsPage page: page.SuspendMonitor(clearVisuals: IsLoaded); break;
            case AdminDashboardPage page: _ = page.SuspendMonitorAsync(); break;
            case AdminLogsPage page: page.SuspendMonitor(); break;
            case AdminDiagnosticsPage page: page.SuspendMonitor(); break;
            case AdminLoggingSettingsPage page: page.SuspendMonitor(); break;
            case IAdminPageSuspension page: page.SuspendAdminPage(); break;
        }
        Retire();
        _active = false;
        if (_authority != null) _authority.AvailabilityChanged -= OnAvailabilityChanged;
        if (_store != null) _store.Changed -= OnStoreChanged;
        foreach (var source in _badgeSources) source.Changed -= OnBadgeChanged;
        if (_theme != null) _theme.PaletteChanged -= OnPaletteChanged;
        if (_accessibility != null) _accessibility.TextScaleChanged -= OnTextScaleChanged;
        if (_issueSettingsAvailability != null) _issueSettingsAvailability.Changed -= OnIssueAvailabilityChanged;
        _desktopActivity.Eligible = false;
        _narrowActivity.Eligible = false;
    }

    private void Retire()
    {
        RetirePluginApps();
        RetireBranding();
        DetachLoggingHealth();
        _closeSearch?.Invoke();
        _restartDialog?.Hide();
        _restartDialog = null;
        SetRestartPending(false);
        _restartBannerHost.Children.Clear();
        _restartBannerHost.Visibility = Visibility.Collapsed;
        _reads?.Dispose();
        _reads = null;
        _lease?.Dispose();
        _lease = null;
        _build = null;
        _buildLoading = true;
        _buildFailed = false;
        _serverStatus = null;
        _serverStatusReadAt = DateTimeOffset.MinValue;
        _sessionCount = 0;
        if (IsLoaded)
        {
            _desktopSidebar?.Refresh();
            _drawerSidebar?.Refresh();
        }
    }

    private void OnAvailabilityChanged() => DispatcherQueue?.TryEnqueue(() =>
    {
        if (!_active || ReconcileFrameOwner()) return;
        Retire();
        if (_authority?.IsAvailable != true)
        {
            LeaveAdmin();
            return;
        }
        Recapture();
        AttachLoggingHealth();
        RefreshSidebars();
    });

    private void Recapture()
    {
        try { _lease = _authority!.Capture(); }
        catch (OperationCanceledException) { LeaveAdmin(); return; }
        SynchronizeActivityReads();
        _desktopActivity.Eligible = true;
        _narrowActivity.Eligible = true;
        if (_store != null) _sessionCount = _store.Current.Sessions.Count;
        _ = LoadBuildAsync(_lease);
        _ = LoadBrandingAsync(_lease);
        _ = LoadServerStatusAsync(_lease, force: true);
        _ = LoadPluginAppsAsync(_lease);
        RefreshIssueAvailability();
        if (_issueSettingsAvailability != null) _ = _issueSettingsAvailability.ProbeAsync(_lease);
    }

    private void OnIssueAvailabilityChanged() => DispatcherQueue.TryEnqueue(RefreshIssueAvailability);

    private void RefreshIssueAvailability()
    {
        if (!_active) return;
        var settingsSupported = _issueSettingsAvailability?.Current;
        var queueSupported = _issueCounts?.QueueAvailable;
        if (settingsSupported == _issueSettingsSupported && queueSupported == _issueQueueSupported) return;
        _issueSettingsSupported = settingsSupported;
        _issueQueueSupported = queueSupported;
        if (_desktopSidebar is { } desktop)
        {
            _desktopSidebarHost.Children.Remove(desktop.Root);
            _desktopSidebar = null;
        }
        if (_drawerSidebar is { } drawer)
        {
            _drawerPanelHost.Children.Remove(drawer.Root);
            _drawerSidebar = BuildSidebar(embedded: true);
            _drawerPanelHost.Children.Insert(0, _drawerSidebar.Root);
        }
        RefreshSidebars();
        _refreshPluginSearch?.Invoke();
        if (IsUnavailableIssueRoute(_route))
            Navigate(new AdminRouteRequest(AdminRoute.Dashboard));
        PruneUnavailableIssueHistory();
    }

    private bool IsUnavailableIssueRoute(AdminRoute route) => route switch
    {
        AdminRoute.IssueSettings => _issueSettingsSupported == false,
        AdminRoute.IssueQueue => _issueQueueSupported == false,
        _ => false,
    };

    private void PruneUnavailableIssueHistory()
    {
        if (_issueSettingsSupported != false && _issueQueueSupported != false) return;
        foreach (var stack in new[] { _frame.BackStack, _frame.ForwardStack })
            for (var i = stack.Count - 1; i >= 0; i--)
                if (stack[i].Parameter is AdminRouteRequest request && IsUnavailableIssueRoute(request.Route)) stack.RemoveAt(i);
    }

    /// <summary>WebUI RequireAdmin sends a non-admin principal back to the app.</summary>
    private void LeaveAdmin()
    {
        _active = false;
        _desktopActivity.Eligible = false;
        _narrowActivity.Eligible = false;
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (_navigation?.Frame?.Content is AdminShellPage) App.MainWindowInstance?.NavigateToHome();
        });
    }

    private void OnStoreChanged(ServerActivitySnapshot snapshot) => DispatcherQueue?.TryEnqueue(() =>
    {
        snapshot = _store?.Current ?? ServerActivitySnapshot.Empty;
        if (!_active || _lease?.IsCurrent != true || snapshot.Epoch != _lease.Epoch || snapshot.Sessions.Count == _sessionCount) return;
        _sessionCount = snapshot.Sessions.Count;
        RefreshSidebars();
    });

    public void Navigate(AdminRouteRequest request) => Navigate(request, initialMount: false);

    private async void Navigate(AdminRouteRequest request, bool initialMount)
    {
        request = AdminRouteCatalog.RedirectLegacyActivity(request);
        // A route without a native page is never opened and never falls back to another page.
        var frame = _frame;
        if (!_active || _frameOwner != CurrentPerson || PageType(request) is not { } type) return;
        if (!await CanLeaveAsync() || !_active || frame != _frame || _frameOwner != CurrentPerson) return;
        CloseDrawer();
        // A fresh instance per entry lets a replaced location find its own stack entry.
        // The outer frame owns the logical action when opening or remounting the shell.
        using var stall = _stallNavigation.Begin(NavigationMode.New, StallLocation(_route), StallLocation(request.Route), publishAction: !initialMount);
        _frame.Navigate(type, request with { }, new SuppressNavigationTransitionInfo());
    }

    /// <summary>The registered page of a location, or null when it has none.</summary>
    public Type? PageType(AdminRouteRequest request)
    {
        request = AdminRouteCatalog.RedirectLegacyActivity(request);
        return _registry.CanOpen(request) ? _registry.PageTypeOf(request.Route) : null;
    }

    internal AdminRouteRequest InitialRequest(object? parameter)
    {
        if (parameter is AdminRouteRequest request)
        {
            request = AdminRouteCatalog.RedirectLegacyActivity(request);
            if (_registry.CanOpen(request)) return request;
        }
        return new AdminRouteRequest(AdminRoute.Dashboard);
    }

    private static UiStallLog.Location StallLocation(AdminRoute route) => new(nameof(AdminShellPage), route.ToString());

    private void OnFrameNavigated(object sender, NavigationEventArgs e)
    {
        var request = e.Parameter as AdminRouteRequest ?? new AdminRouteRequest(AdminRoute.Dashboard);
        _stallNavigation.Committed(e.NavigationMode, request.Route.ToString());
        PersistDepartedLocation();
        PruneUnavailableIssueHistory();
        _shownParameter = e.Parameter as AdminRouteRequest;
        _request = request;
        var route = request.Route;
        ApplyContentGutter();

        if (_frame.Content is AdminMaintenancePage maintenance) maintenance.AttachRestart(ConfirmRestartAsync, _restartPending);
        AttachRestartBanner();
        AttachLoggingHealth();
        ApplyTextSize();
        _route = route;
        _topics.Arrive(AdminNavigation.TopicOf(route));
        ApplyRouteTitles();
        RefreshSidebars();
        RouteChanged?.Invoke(route);
        if (_lease != null) _ = LoadServerStatusAsync(_lease, force: false);
    }

    // How long after a navigation a page is still drawing what its first reads bring, and how often it is looked at meanwhile.
    private static readonly TimeSpan TextSizeSettle = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TextSizeInterval = TimeSpan.FromMilliseconds(100);
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _textSizeTimer;
    private FrameworkElement? _textSizePage;
    private bool _textSizeStale;
    private bool _textSizeWalked;
    private DateTimeOffset _textSizeUntil;
    /// <summary>How many times a page in the frame has been walked for the app's text size (the fixtures).</summary>
    internal int TextSizeWalks { get; private set; }

    /// <summary>
    /// The app's text size for a page shown in the shell's frame. Only the outer frame's navigation walks a new page, so without this a
    /// page reached from another admin page is drawn at the default size. The page is walked once it has loaded. While its first content
    /// is still arriving, a layout change brings another look that sizes only what is new. Nothing is walked or watched while the text
    /// is at its default and was never changed.
    /// </summary>
    private void ApplyTextSize()
    {
        StopTextSize();
        if (_frame.Content is not FrameworkElement page || _accessibility is not { NeedsApplySaved: true }) return;
        _textSizePage = page;
        _textSizeStale = true;
        _textSizeWalked = false;
        _textSizeUntil = DateTimeOffset.UtcNow + TextSizeSettle;
        page.LayoutUpdated += OnTextSizeLayout;
        if (_textSizeTimer == null)
        {
            _textSizeTimer = DispatcherQueue.CreateTimer();
            _textSizeTimer.Interval = TextSizeInterval;
            _textSizeTimer.Tick += (_, _) => WalkTextSize();
        }
        _textSizeTimer.Start();
        if (page.IsLoaded) WalkTextSize();
    }

    private void OnTextSizeLayout(object? sender, object args) => _textSizeStale = true;

    private void WalkTextSize()
    {
        if (_textSizePage is not { } page || !ReferenceEquals(_frame.Content, page)) { StopTextSize(); return; }
        if (page.IsLoaded && _textSizeStale)
        {
            // Templates are applied first, so a control's text is sized from its own value and not from an already scaled parent.
            page.UpdateLayout();
            TextSizeWalks++;
            // The first walk puts a revisited page at today's size; later ones leave the sizes the page already has.
            if (_textSizeWalked) _accessibility?.ApplySavedToNew(page);
            else _accessibility?.ApplySaved(page);
            _textSizeWalked = true;
            // The layout this walk itself changed is settled here, so only what the page draws next asks for another.
            page.UpdateLayout();
            _textSizeStale = false;
        }
        if (DateTimeOffset.UtcNow >= _textSizeUntil) StopTextSize();
    }

    private void StopTextSize()
    {
        _textSizeTimer?.Stop();
        if (_textSizePage != null) _textSizePage.LayoutUpdated -= OnTextSizeLayout;
        _textSizePage = null;
    }

    private AdminRouteRequest? _shownParameter;

    private void ApplyRouteTitles()
    {
        _narrowTitle.Text = AdminNavigation.HeaderTitle(_request);
        App.MainWindowInstance?.SetDynamicTitle(AdminNavigation.TabTitle(_request));
    }

    /// <summary>
    /// The departed page's stack entry still holds the location it was opened
    /// with; give it the location the page last replaced in place, so Back and
    /// Forward return to the same tab, filter or editor id.
    /// </summary>
    private void PersistDepartedLocation()
    {
        if (_shownParameter is not { } original || ReferenceEquals(original, _request)) return;
        // The entry carries this exact instance; value equality is only a fallback should the
        // parameter come back as another instance.
        if (!Replace(_frame.BackStack, byReference: true) && !Replace(_frame.ForwardStack, byReference: true)
            && !Replace(_frame.BackStack, byReference: false)) Replace(_frame.ForwardStack, byReference: false);

        bool Replace(IList<PageStackEntry> stack, bool byReference)
        {
            for (var index = stack.Count - 1; index >= 0; index--)
            {
                var entry = stack[index];
                if (byReference ? !ReferenceEquals(entry.Parameter, original) : !original.Equals(entry.Parameter as AdminRouteRequest)) continue;
                stack[index] = new PageStackEntry(entry.SourcePageType, _request, entry.NavigationTransitionInfo);
                return true;
            }
            return false;
        }
    }

    private void OnBadgeChanged() => DispatcherQueue?.TryEnqueue(() =>
    {
        if (_active && _lease?.IsCurrent == true)
        {
            RefreshIssueAvailability();
            RefreshSidebars();
        }
    });

    private void AttachLoggingHealth()
    {
        DetachLoggingHealth();
        if (!_active || _lease?.IsCurrent != true || _frame.Content is not AdminLoggingSettingsPage logging) return;
        _loggingHealthSource = logging;
        logging.SettingsHealthChanged += OnLoggingHealthChanged;
        OnLoggingHealthChanged(logging.SettingsHealth);
    }

    private void DetachLoggingHealth()
    {
        if (_loggingHealthSource != null) _loggingHealthSource.SettingsHealthChanged -= OnLoggingHealthChanged;
        _loggingHealthSource = null; _loggingRestartObserved = false;
    }
    private void OnLoggingHealthChanged(LoggingSettingsHealth health)
    {
        if (!_active || _lease?.IsCurrent != true || !ReferenceEquals(_frame.Content, _loggingHealthSource)) return;
        var newlyRequired = health.RestartRequired && !_loggingRestartObserved;
        _loggingRestartObserved = health.RestartRequired;
        if (newlyRequired) _ = LoadServerStatusAsync(_lease, force: true);
    }

    // ── Data ─────────────────────────────────────────────────

    private void AttachRestartBanner()
    {
        if (_restartBannerHost.Parent is Panel previous) previous.Children.Remove(_restartBannerHost);
        if (_frame.Content is not FrameworkElement page) return;
        void Attach()
        {
            if (!_active || !ReferenceEquals(_frame.Content, page)) return;
            var content = ((page as Page)?.Content as ScrollViewer)?.Content as StackPanel
                ?? FindPageScroller(page)?.Content as StackPanel
                ?? (page as IAdminGutterScrollPage)?.ScrollContent as StackPanel;
            if (content != null && !content.Children.Contains(_restartBannerHost))
            {
                content.Children.Insert(0, _restartBannerHost);
                RenderRestartBanner();
            }
        }
        if (page.IsLoaded) Attach();
        else
        {
            RoutedEventHandler? loaded = null;
            loaded = (_, _) => { page.Loaded -= loaded; Attach(); };
            page.Loaded += loaded;
        }
    }

    private static ScrollViewer? FindPageScroller(DependencyObject root)
    {
        if (root is ScrollViewer scroller) return scroller;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindPageScroller(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    private async Task LoadBuildAsync(MonitorAuthorityLease lease)
    {
        if (_api == null) return;
        try
        {
            var build = await _api.GetIndicatorBuildInfoAsync(lease);
            if (!ReferenceEquals(lease, _lease) || !lease.IsCurrent) return;
            _build = build;
            _buildFailed = false;
        }
        catch (OperationCanceledException) when (!lease.IsCurrent) { return; }
        catch (Exception)
        {
            if (!ReferenceEquals(lease, _lease) || !lease.IsCurrent) return;
            _buildFailed = true;
        }
        _buildLoading = false;
        RefreshSidebars();
    }

    private async Task LoadServerStatusAsync(MonitorAuthorityLease lease, bool force)
    {
        if (_api == null || (!force && DateTimeOffset.UtcNow - _serverStatusReadAt < ServerStatusStaleAfter)) return;
        _serverStatusReadAt = DateTimeOffset.UtcNow;
        var generation = ++_serverStatusGeneration;
        try
        {
            var status = await _api.GetIndicatorServerStatusAsync(lease);
            if (generation != _serverStatusGeneration || !ReferenceEquals(lease, _lease) || !lease.IsCurrent) return;
            // The flag latches for the process; a dismissal holds until the mark count changes,
            // and is forgotten once nothing is owed.
            if (!status.RestartRequired) _restartDismissedSignature = null;
            _serverStatus = status;
            RenderRestartBanner();
        }
        catch (OperationCanceledException) when (!lease.IsCurrent) { }
        catch (Exception ex) { Core.Services.LocalLog.AppendLine("admin_monitor.txt", $"server status read failed: {ex.GetType().Name}"); }
    }

    private IReadOnlyDictionary<string, bool> ReadTopics() => _settings?.Load().AdminNavOpenTopics ?? new Dictionary<string, bool>();

    private void WriteTopics(IReadOnlyDictionary<string, bool> topics)
    {
        if (_settings == null) return;
        var settings = _settings.Load();
        settings.AdminNavOpenTopics = new Dictionary<string, bool>(topics);
        _settings.Save(settings);
    }

    // ── Layout ───────────────────────────────────────────────

    private void BuildLayout()
    {
        _root.Background = A.Brush("AppBackgroundBrush");
        // Faint top gradient (from-primary/6, h-40, blurred).
        var glow = new Border
        {
            Height = 160, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1),
                GradientStops =
                {
                    new GradientStop { Color = A.WithAlpha(A.Primary, 0.06), Offset = 0 },
                    new GradientStop { Color = A.WithAlpha(A.Primary, 0), Offset = 1 },
                },
            },
        };
        Grid.SetRowSpan(glow, 2);
        _root.Children.Add(glow);

        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Desktop sidebar: fixed 240px, bg-sidebar/92 with a right border.
        Grid.SetRowSpan(_desktopSidebarHost, 2);
        _root.Children.Add(_desktopSidebarHost);

        // Narrow glass header.
        BuildNarrowHeader();
        _root.Children.Add(_narrowHeader);

        // Content column.
        _contentColumn.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _contentColumn.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _contentColumn.MaxWidth = ContentMaxWidth;
        _contentColumn.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetRow(_frame, 1);
        _contentColumn.Children.Add(_frame);
        _contentHost.Children.Add(_contentColumn);
        Grid.SetRow(_contentHost, 1);
        _contentHost.Tag = "content";
        _root.Children.Add(_contentHost);

        // Desktop activity indicator: fixed end-5 top-5, always shown in Admin.
        _desktopActivity.HideWhenEmpty = false;
        _desktopActivity.HorizontalAlignment = HorizontalAlignment.Right;
        _desktopActivity.VerticalAlignment = VerticalAlignment.Top;
        _desktopActivity.Margin = new Thickness(0, 20, 20, 0);
        Grid.SetRowSpan(_desktopActivity, 2);
        Canvas.SetZIndex(_desktopActivity, 40);
        _root.Children.Add(_desktopActivity);
        _desktopActivity.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => ActivityButtonVisibilityChanged?.Invoke());

        // Drawer overlay (narrow): scrim + 320px panel.
        var scrim = new Border { Background = A.Solid(Microsoft.UI.Colors.Black, 0.5) };
        scrim.Tapped += (_, _) => CloseDrawer();
        _drawerLayer.Children.Add(scrim);
        _drawerPanelHost.HorizontalAlignment = HorizontalAlignment.Left;
        _drawerLayer.Children.Add(_drawerPanelHost);
        Grid.SetRowSpan(_drawerLayer, 2);
        Canvas.SetZIndex(_drawerLayer, 50);
        _root.Children.Add(_drawerLayer);
    }

    private void BuildNarrowHeader()
    {
        var menu = SquareButton("menu", AdminText.T("web.admin.shell.mobileHeader.openNavigation"), bordered: false);
        menu.VerticalAlignment = VerticalAlignment.Center;
        menu.Click += (_, _) => OpenDrawer();
        _narrowLogoTile = new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1),
            BorderBrush = A.Solid(A.Border, 0.7), Background = A.Brush("SurfaceBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Child = new TextBlock { Text = "▶", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = A.Solid(A.Primary), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        _narrowTitle.FontSize = 15;
        _narrowTitle.FontWeight = FontWeights.ExtraBold;
        _narrowTitle.Foreground = A.Solid(A.Foreground);
        _narrowTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        // e130f262d (#4674, #4691): the title is leading-normal with no top margin ("truncate clips to the line box: a tighter leading cuts off descenders and
        // accents"), and the 10px leading-none eyebrow ends in an ellipsis instead of being cut when a long word overflows the column.
        _narrowTitle.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        _narrowTitle.LineHeight = 22.5;
        var eyebrow = A.Eyebrow(AdminText.T("web.admin.shell.mobileHeader.eyebrow"), A.Muted, 160);
        eyebrow.TextTrimming = TextTrimming.CharacterEllipsis;
        eyebrow.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        eyebrow.LineHeight = 10;
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { eyebrow, _narrowTitle } };
        // Nested Grids give titles a finite * width so TextTrimming trims with an ellipsis rather than overlapping the right buttons.
        // The logo tile carries its 8px gap as Margin so collapsing it under 16.75rem removes the gap too.
        var brand = new Grid();
        brand.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        brand.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        brand.Children.Add(_narrowLogoTile);
        Grid.SetColumn(titles, 1);
        brand.Children.Add(titles);
        _narrowLeft = new Grid { ColumnSpacing = 10 };
        _narrowLeft.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _narrowLeft.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _narrowLeft.Children.Add(menu);
        Grid.SetColumn(brand, 1);
        _narrowLeft.Children.Add(brand);
        var search = SquareButton("search", AdminText.T("web.admin.shell.search.label"), bordered: true);
        search.Click += (_, _) => _ = ShowSearchAsync();
        _narrowActivity.HideWhenEmpty = false;
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Children = { search, _narrowActivity } };
        var grid = new Grid { ColumnSpacing = 4 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(_narrowLeft);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        _narrowHeader.Child = grid;
        _narrowHeader.Margin = new Thickness(12, 12, 12, 0);
        _narrowHeader.Padding = new Thickness(12, 10, 12, 10);
        _narrowHeader.CornerRadius = new CornerRadius(16);
        _narrowHeader.Background = A.Solid(A.Surface, 0.85);
        _narrowHeader.BorderBrush = A.Solid(A.Border, 0.7);
        _narrowHeader.BorderThickness = new Thickness(1);
        Canvas.SetZIndex(_narrowHeader, 30);
    }

    private static Button SquareButton(string icon, string name, bool bordered)
    {
        var button = A.Plain(A.Icon(icon, 20, A.Muted), name);
        button.Width = 44;
        button.Height = 44;
        button.CornerRadius = new CornerRadius(12);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        if (bordered)
        {
            button.BorderThickness = new Thickness(1);
            button.BorderBrush = A.Solid(A.Border, 0.7);
            button.Background = A.Solid(A.Surface, 0.7);
        }
        ToolTipService.SetToolTip(button, bordered ? AdminText.T("web.admin.shell.search.title", new { shortcut = "Ctrl K" }) : null);
        return button;
    }

    /// <summary>Raised when the floating desktop activity button shows or goes.</summary>
    internal event Action? ActivityButtonVisibilityChanged;

    /// <summary>The column on show (a page's own scroll content, or the shell's) when the header sits in it; otherwise null.</summary>
    internal FrameworkElement? ActivityColumn(FrameworkElement header)
    {
        // During a navigation the frame already names the incoming page while the outgoing header is still there.
        var column = (_frame.Content as IAdminGutterScrollPage)?.ScrollContent ?? _contentColumn;
        if (!column.IsLoaded) return null;
        for (DependencyObject? node = header; node != null; node = VisualTreeHelper.GetParent(node))
            if (ReferenceEquals(node, column)) return column;
        return null;
    }

    /// <summary>
    /// The end padding a page header needs for the official <c>--activity-inset</c>: how far its column ends from the window's end while
    /// the activity button floats over the content. Null when the header is not in the column on show. It is read from layout widths and
    /// the header's place within the page's column, never from window coordinates: a ScrollViewer centres its content outside the layout
    /// pass, so those can be stale when the layout is updated.
    /// </summary>
    internal double? ActivityHeaderPadding(FrameworkElement header, double startMargin, double offeredWidth)
    {
        if (ActivityColumn(header) is not { } column) return null;
        if (_narrow || !_desktopActivity.IsTriggerShown) return 0;
        var area = ActualWidth - SidebarWidth;
        // A left-aligned column (Home Sections) starts at the gutter; the others are centred once the area outgrows them.
        var columnStart = column.HorizontalAlignment == HorizontalAlignment.Left ? _gutter : Math.Max(_gutter, (area - ContentMaxWidth) / 2);
        var start = columnStart + header.TransformToVisual(column).TransformPoint(new(-startMargin, 0)).X;
        return ServerActivityPresentation.HeaderEndPadding(area - start - offeredWidth);
    }

    internal void SetActivityButtonSuppressed(bool suppressed)
    {
        _activityButtonSuppressed = suppressed;
        SynchronizeActivityReads();
        _desktopActivity.Suppressed = suppressed || _narrow;
        _narrowActivity.Suppressed = suppressed || !_narrow;
    }

    private void SynchronizeActivityReads()
    {
        // The sidebar's live session badge is also hidden when the host is suppressed.
        if (_active && !_activityButtonSuppressed && _lease?.IsCurrent == true)
            _reads ??= _store?.AcquireReads();
        else
        {
            _reads?.Dispose();
            _reads = null;
        }
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0) return;
        var narrow = width < DesktopBreakpoint;
        var changed = narrow != _narrow || !narrow && _desktopSidebar == null;
        _narrow = narrow;
        _desktopSidebarHost.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        _narrowHeader.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        ApplyNarrowHeaderCompact(width);
        SetActivityButtonSuppressed(_activityButtonSuppressed);
        if (!narrow) CloseDrawer();

        // Gutter: 1rem / 1.5rem (≥640) / 2rem (≥1024) / 2.5rem (≥1280); lg:pt-14 lg:pb-8; ms-[240px].
        _gutter = width >= 1280 ? 40 : width >= 1024 ? 32 : width >= 640 ? 24 : 16;
        _contentHost.Margin = narrow ? new Thickness(0) : new Thickness(SidebarWidth, 0, 0, 0);
        ApplyContentGutter();
        if (changed) RefreshSidebars();
        if (_restartBannerHost.Parent != null) RenderRestartBanner();
    }

    private void ApplyNarrowHeaderCompact(double width)
    {
        if (_narrowLogoTile == null || _narrowLeft == null) return;
        var scale = _accessibility?.TextScaleFactor ?? 1;
        var contentWidth = Math.Max(0, width - NarrowHeaderChromeWidth);
        var compact = contentWidth < NarrowHeaderCompactRem * 16 * scale;
        _narrowLogoTile.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        _narrowLeft.ColumnSpacing = compact ? 4 : 10;
    }

    private void OnTextScaleChanged() => DispatcherQueue?.TryEnqueue(() =>
    {
        if (!_active) return;
        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : App.MainWindowInstance?.Bounds.Width ?? 1440);
    });

    /// <summary>
    /// WebUI pads its scrolling document with the gutters, so the scrollbar sits at the viewport
    /// edge and wheel input over a gutter scrolls the page. An <see cref="IAdminGutterScrollPage"/>
    /// gets the full content-area width: its scroller spans the gutters while its content keeps
    /// the same centred max-width column. Other pages keep the gutter outside their frame.
    /// </summary>
    private void ApplyContentGutter()
    {
        // lg:pt-14: level with the end of the activity control (top-5, h-9).
        var top = _narrow ? 16 : 56;
        var bottom = _narrow ? 16 : 32;
        // Only narrow layouts keep the extra inset above these page headers. Editors have their own layout.
        if (_frame.Content is AdminIntegrationsPage integrations) integrations.SetHeaderTopInset(_narrow ? 24 : 0);
        if (_frame.Content is AdminCollectionsPage collections && _request.Segments.Count == 0) collections.SetListTopInset(_narrow ? 24 : 0);
        if (_frame.Content is IAdminGutterScrollPage page)
        {
            _contentColumn.MaxWidth = double.PositiveInfinity;
            _contentColumn.Margin = new Thickness(0, top, 0, bottom);
            page.ScrollContent.MaxWidth = ContentMaxWidth;
            page.ScrollContent.Margin = new Thickness(_gutter, 0, _gutter, 0);
        }
        else
        {
            _contentColumn.MaxWidth = ContentMaxWidth;
            _contentColumn.Margin = new Thickness(_gutter, top, _gutter, bottom);
        }
    }

    private void OpenDrawer()
    {
        var width = Math.Min(320, Math.Max(0, (ActualWidth > 0 ? ActualWidth : 800) - 48));
        _drawerPanelHost.Width = width;
        if (_drawerSidebar == null)
        {
            _drawerSidebar = BuildSidebar(embedded: true);
            _drawerPanelHost.Children.Add(_drawerSidebar.Root);
            var close = SquareButton("x", AdminText.T("web.admin.shell.drawer.close"), bordered: false);
            SetSidebarIconColor((Viewbox)close.Content, _sidebarPalette.Muted);
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.VerticalAlignment = VerticalAlignment.Top;
            close.Margin = new Thickness(0, 16, 16, 0);
            close.Click += (_, _) => CloseDrawer();
            _drawerPanelHost.Children.Add(close);
        }
        _drawerSidebar.Refresh();
        _drawerLayer.Visibility = Visibility.Visible;
        ((Button)_drawerPanelHost.Children[1]).Focus(FocusState.Programmatic);
    }

    private void CloseDrawer()
    {
        if (_drawerLayer.Visibility != Visibility.Visible) return;
        _drawerLayer.Visibility = Visibility.Collapsed;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && _drawerLayer.Visibility == Visibility.Visible)
        {
            CloseDrawer();
            e.Handled = true;
        }
    }

    private void RefreshSidebars()
    {
        if (!_narrow && _desktopSidebar == null)
        {
            _desktopSidebar = BuildSidebar(embedded: false);
            _desktopSidebarHost.Children.Add(_desktopSidebar.Root);
        }
        _desktopSidebar?.Refresh();
        _drawerSidebar?.Refresh();
    }

    // ── Sidebar ──────────────────────────────────────────────

    private sealed record SidebarView(Grid Root, Action Refresh);

    // The mounted controls share these brushes, including the sidebar's translucent fills.
    private sealed class SidebarPalette
    {
        public readonly SolidColorBrush DesktopBackground = new();
        public readonly SolidColorBrush DrawerBackground = new();
        public readonly SolidColorBrush SidebarBorder = new();
        public readonly SolidColorBrush SidebarAccent = new();
        public readonly SolidColorBrush Border = new();
        public readonly SolidColorBrush SearchBackground = new();
        public readonly SolidColorBrush SelectedBackground = new();
        public readonly SolidColorBrush Foreground = new();
        public readonly SolidColorBrush Muted = new();
        public readonly SolidColorBrush Primary = new();
        public readonly SolidColorBrush AccentForeground = new();

        public void Refresh()
        {
            DrawerBackground.Color = A.ColorOf("SidebarBackgroundColor", A.Surface);
            DesktopBackground.Color = A.WithAlpha(DrawerBackground.Color, 0.92);
            SidebarBorder.Color = A.WithAlpha(A.ColorOf("SidebarBorderColor", A.Border), 0.7);
            SidebarAccent.Color = A.WithAlpha(A.ColorOf("SidebarAccentColor", A.Surface), 0.4);
            Border.Color = A.WithAlpha(A.Border, 0.7);
            SearchBackground.Color = A.WithAlpha(A.Surface, 0.7);
            SelectedBackground.Color = A.ColorOf("SurfaceHoverColor", A.Surface);
            Foreground.Color = A.Foreground;
            Muted.Color = A.Muted;
            Primary.Color = A.Primary;
            AccentForeground.Color = A.ColorOf("AccentForegroundColor", Color.FromArgb(255, 0x14, 0x14, 0x17));
        }
    }

    private void OnPaletteChanged()
    {
        _sidebarPalette.Refresh();
        // Refresh the bundled wordmark variant, without rebuilding either sidebar.
        _desktopSidebar?.Refresh();
        _drawerSidebar?.Refresh();
    }

    private SidebarView BuildSidebar(bool embedded)
    {
        var updates = new List<Action>();
        var grid = new Grid
        {
            Background = embedded ? _sidebarPalette.DrawerBackground : _sidebarPalette.DesktopBackground,
            BorderBrush = _sidebarPalette.SidebarBorder,
            BorderThickness = embedded ? new Thickness(0) : new Thickness(0, 0, 1, 0),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(grid, AdminText.T("web.admin.shell.sidebar.navigation"));
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Logo → app home.
        var lightWordmark = UseLightWordmark;
        var logo = A.Plain(ServerWordmark(lightWordmark), AdminText.T("web.admin.shell.sidebar.home"));
        logo.HorizontalAlignment = HorizontalAlignment.Left;
        logo.Margin = new Thickness(20, 24, 20, 16);
        logo.Click += (_, _) => App.MainWindowInstance?.NavigateToHome();
        grid.Children.Add(logo);
        var wordmark = _serverWordmark;
        var brand = _serverBrandName;
        updates.Add(() =>
        {
            var light = UseLightWordmark;
            if (ReferenceEquals(wordmark, _serverWordmark) && brand == _serverBrandName && lightWordmark == light) return;
            wordmark = _serverWordmark;
            brand = _serverBrandName;
            lightWordmark = light;
            logo.Content = ServerWordmark(light);
        });

        // Search (desktop only; the phone header has its own button).
        if (!embedded)
        {
            var content = new Grid { ColumnSpacing = 10 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.Children.Add(A.Icon("search", 16, _sidebarPalette.Muted));
            var label = A.Text(AdminText.T("web.admin.shell.sidebar.search"), 13, A.Muted);
            label.Foreground = _sidebarPalette.Muted;
            Grid.SetColumn(label, 1);
            content.Children.Add(label);
            var kbd = new Border
            {
                BorderBrush = _sidebarPalette.Border, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2, 6, 2),
                Child = new TextBlock { Text = "Ctrl K", FontSize = 10, FontFamily = A.Mono, Foreground = _sidebarPalette.Muted },
                IsHitTestVisible = false,
            };
            Grid.SetColumn(kbd, 2);
            content.Children.Add(kbd);
            var search = A.Plain(content, AdminText.T("web.admin.shell.search.label"), new Thickness(12, 0, 12, 0));
            search.Height = 40;
            search.CornerRadius = new CornerRadius(12);
            search.BorderThickness = new Thickness(1);
            search.BorderBrush = _sidebarPalette.Border;
            search.Background = _sidebarPalette.SearchBackground;
            search.Margin = new Thickness(12, 0, 12, 16);
            search.HorizontalAlignment = HorizontalAlignment.Stretch;
            search.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            ToolTipService.SetToolTip(search, AdminText.T("web.admin.shell.search.title", new { shortcut = "Ctrl K" }));
            search.Click += (_, _) => _ = ShowSearchAsync();
            Grid.SetRow(search, 1);
            grid.Children.Add(search);
        }

        // Sections (space-y-5): Monitor, then Manage with only its registered pages.
        var nav = new StackPanel { Margin = new Thickness(12, 0, 12, 0), Spacing = 20 };
        foreach (var section in AdminRouteCatalog.Sections)
        {
            var entries = section.Entries.Where(entry => entry switch
            {
                AdminNavLeaf leaf => _registry.IsVisible(leaf.Route),
                AdminNavTopic topic => _registry.HasAny(topic),
                _ => false,
            }).ToArray();
            if (entries.Length == 0) continue;
            var block = new StackPanel();
            var heading = A.Eyebrow(AdminText.T(section.LabelKey), A.Muted, 180);
            heading.Foreground = _sidebarPalette.Muted;
            heading.Margin = new Thickness(8, 0, 8, 8);
            block.Children.Add(heading);
            var list = new StackPanel { Spacing = 2 };
            foreach (var entry in entries)
                list.Children.Add(entry is AdminNavTopic topic ? TopicEntry(topic, embedded, updates) : NavItem((AdminNavLeaf)entry, embedded, updates));
            block.Children.Add(list);
            nav.Children.Add(block);
        }
        FrameworkElement? pluginGroup = null;
        IReadOnlyList<AdminPluginApp>? pluginApps = null;
        MonitorAuthorityLease? pluginLease = null;
        var pluginFailed = false;
        updates.Add(() =>
        {
            var lease = _lease is { IsCurrent: true } ? _lease : null;
            if (ReferenceEquals(pluginApps, _pluginApps) && pluginFailed == _pluginAppsFailed && ReferenceEquals(pluginLease, lease)) return;
            pluginApps = _pluginApps; pluginFailed = _pluginAppsFailed; pluginLease = lease;
            if (pluginGroup != null) nav.Children.Remove(pluginGroup);
            pluginGroup = BuildPluginAppsGroup(embedded);
            if (pluginGroup != null) nav.Children.Add(pluginGroup);
        });
        var scroller = new ScrollViewer { Content = nav, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroller, 2);
        grid.Children.Add(scroller);

        // Footer: build card and Back to App.
        var buildValue = new TextBlock
        {
            Text = AdminNavigation.BuildDisplay(_build, _buildLoading, _buildFailed),
            FontFamily = A.Mono, FontSize = 12, LineHeight = 20, Margin = new Thickness(0, 4, 0, 0),
            Foreground = A.Brush("SidebarForegroundBrush", _sidebarPalette.Foreground), TextTrimming = TextTrimming.CharacterEllipsis,
        };
        updates.Add(() =>
        {
            var text = AdminNavigation.BuildDisplay(_build, _buildLoading, _buildFailed);
            if (buildValue.Text != text) buildValue.Text = text;
            var title = AdminNavigation.BuildTitle(_build);
            if (!Equals(ToolTipService.GetToolTip(buildValue), title)) ToolTipService.SetToolTip(buildValue, title);
        });
        var buildHeading = A.Eyebrow(AdminText.T("web.admin.shell.sidebar.build.heading"), A.Muted, 180);
        buildHeading.Foreground = _sidebarPalette.Muted;
        var buildCard = new Border
        {
            CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Padding = new Thickness(12, 8, 12, 8),
            BorderBrush = _sidebarPalette.SidebarBorder,
            Background = _sidebarPalette.SidebarAccent,
            Child = new StackPanel { Children = { buildHeading, buildValue } },
        };
        var backContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var backLabel = A.Text(AdminText.T("web.admin.shell.sidebar.backToApp"), 13, A.Muted, FontWeights.Medium);
        backLabel.Foreground = _sidebarPalette.Muted;
        backContent.Children.Add(A.Icon("arrow-left", 18, _sidebarPalette.Muted));
        backContent.Children.Add(backLabel);
        var back = A.Plain(backContent, null, new Thickness(12, 10, 12, 10));
        back.CornerRadius = new CornerRadius(12);
        back.HorizontalContentAlignment = HorizontalAlignment.Left;
        back.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (embedded) back.MinHeight = 44;
        back.Click += (_, _) => App.MainWindowInstance?.NavigateToHome();
        var footer = new StackPanel { Spacing = 12, Margin = new Thickness(12, 0, 12, 16), Children = { buildCard, back } };
        Grid.SetRow(footer, 3);
        grid.Children.Add(footer);
        return new(grid, () => { foreach (var update in updates) update(); });
    }

    /// <summary>A leaf's badge: Insights keeps its live-session pill; other routes come from their registered source.</summary>
    private AdminNavBadge? BadgeOf(AdminRoute route)
    {
        if (route == AdminRoute.Insights)
            return _sessionCount > 0
                ? new AdminNavBadge(AdminNavBadgeKind.Live, _sessionCount, AdminText.T("web.admin.shell.sidebar.liveSessions", AdminText.Count(_sessionCount)))
                : null;
        if (_lease?.IsCurrent != true) return null;
        foreach (var source in _badgeSources)
            if (source.Route == route && source.Current is { } badge) return badge;
        return null;
    }

    private FrameworkElement? BadgeView(AdminNavBadge? badge)
    {
        if (badge == null) return null;
        switch (badge.Kind)
        {
            case AdminNavBadgeKind.Live: return A.LiveBadge(badge.AccessibleLabel, false);
            case AdminNavBadgeKind.Attention:
            {
                // SideNavAttentionDot: h-2 w-2 rounded-full bg-amber-400 with a screen-reader label.
                var dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = A.Solid(A.Amber400), VerticalAlignment = VerticalAlignment.Center };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(dot, badge.AccessibleLabel);
                return dot;
            }
            default:
            {
                // bg-primary text-primary-foreground rounded-full px-1.5 py-px text-[10px] font-semibold tabular-nums.
                var pill = new Border
                {
                    CornerRadius = new CornerRadius(6), Padding = new Thickness(6, 1, 6, 1), Background = _sidebarPalette.Primary, VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = AdminText.FormatNumber(badge.Count), FontSize = 10, FontWeight = FontWeights.SemiBold,
                        Foreground = _sidebarPalette.AccentForeground,
                    },
                };
                pill.SizeChanged += (_, _) => pill.CornerRadius = new CornerRadius(Math.Min(pill.ActualWidth, pill.ActualHeight) / 2);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(pill, badge.AccessibleLabel);
                return pill;
            }
        }
    }

    private FrameworkElement NavItem(AdminNavLeaf leaf, bool embedded, List<Action> updates)
    {
        var route = leaf.Route;
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = A.Icon(leaf.Icon, 18, _sidebarPalette.Muted);
        grid.Children.Add(icon);
        var label = A.Text(AdminNavigation.SidebarLabel(route), 13, A.Muted, FontWeights.Medium);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        updates.Add(TrackBadge(grid, () => BadgeOf(route), 2, 2));
        var button = A.Plain(grid, AdminNavigation.SidebarLabel(route), new Thickness(12, 10, 12, 10));
        button.CornerRadius = new CornerRadius(12);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (embedded) button.MinHeight = 44;
        button.Click += (_, _) => Navigate(new AdminRouteRequest(route));
        return TrackSelection(button, route, label, icon, updates, 3, 18, -12);
    }

    private FrameworkElement TrackSelection(Button button, AdminRoute route, TextBlock label, Viewbox? icon,
        List<Action> updates, double width, double height, double offset)
    {
        var activeBar = new Border
        {
            Width = width, Height = height, CornerRadius = new CornerRadius(0, 2, 2, 0), Background = _sidebarPalette.Primary,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(offset, 0, 0, 0), IsHitTestVisible = false, Visibility = Visibility.Collapsed,
        };
        var normalBackground = button.Background; // A.Plain sets a theme-independent transparent brush.
        bool? selected = null;
        updates.Add(() =>
        {
            var active = _route == route;
            if (selected == active) return;
            selected = active;
            var foreground = active ? _sidebarPalette.Primary : _sidebarPalette.Muted;
            label.Foreground = foreground;
            if (icon != null) SetSidebarIconColor(icon, foreground);
            else label.FontWeight = active ? FontWeights.Medium : FontWeights.Normal;
            button.Background = active ? _sidebarPalette.SelectedBackground : normalBackground;
            activeBar.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button, active ? "current page" : "");
        });
        return new Grid { Children = { button, activeBar } };
    }

    private static void SetSidebarIconColor(Viewbox icon, Brush brush) =>
        ((Microsoft.UI.Xaml.Shapes.Path)((Canvas)icon.Child).Children[0]).Stroke = brush;

    private Action TrackBadge(Panel host, Func<AdminNavBadge?> badge, int index, int column = 0)
    {
        FrameworkElement? element = null;
        AdminNavBadge? displayed = null;
        return () =>
        {
            var current = badge();
            if (current == displayed) return;
            displayed = current;
            if (element != null) host.Children.Remove(element);
            element = BadgeView(current);
            if (element == null) return;
            Grid.SetColumn(element, column);
            host.Children.Insert(index, element);
        };
    }

    /// <summary>The topic's heading stays mounted and its leaves are retained after their first expansion.</summary>
    private FrameworkElement TopicEntry(AdminNavTopic topic, bool embedded, List<Action> updates)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = A.Icon(topic.Icon, 18, _sidebarPalette.Muted);
        grid.Children.Add(icon);
        var label = A.Text(AdminText.T(topic.LabelKey), 13, A.Muted, FontWeights.Medium);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        var trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        trailing.Children.Add(A.Icon("chevron-right", 14, _sidebarPalette.Muted));
        Grid.SetColumn(trailing, 2);
        grid.Children.Add(trailing);
        var heading = A.Plain(grid, AdminText.T(topic.LabelKey), new Thickness(12, 10, 12, 10));
        heading.CornerRadius = new CornerRadius(12);
        heading.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (embedded) heading.MinHeight = 44;
        heading.Click += (_, _) =>
        {
            _topics.Toggle(topic.Id);
            RefreshSidebars();
        };

        var entry = new StackPanel { Children = { heading } };
        var leafUpdates = new List<Action>();
        Border? leaves = null;
        bool? expanded = null;
        updates.Add(() =>
        {
            var open = _topics.IsOpen(topic.Id);
            if (expanded != open)
            {
                expanded = open;
                var foreground = open ? _sidebarPalette.Foreground : _sidebarPalette.Muted;
                label.Foreground = foreground;
                SetSidebarIconColor(icon, foreground);
                trailing.Children[^1] = A.Icon(open ? "chevron-down" : "chevron-right", 14, _sidebarPalette.Muted);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(heading, open ? "expanded" : "collapsed");
                if (open && leaves == null)
                {
                    var children = new StackPanel { Spacing = 1 };
                    foreach (var leaf in topic.Leaves.Where(leaf => _registry.IsVisible(leaf.Route)))
                        children.Children.Add(SubItem(leaf.Route, embedded, leafUpdates));
                    leaves = new Border
                    {
                        Margin = new Thickness(21, 2, 0, 6),
                        Padding = new Thickness(12, 0, 0, 0),
                        BorderBrush = _sidebarPalette.Border,
                        BorderThickness = new Thickness(1, 0, 0, 0),
                        Child = children,
                    };
                    entry.Children.Add(leaves);
                }
                if (leaves != null) leaves.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            }
            foreach (var update in leafUpdates) update();
        });
        updates.Add(TrackBadge(trailing, () => AdminNavigation.TopicBadge(topic, _topics.IsOpen(topic.Id), _registry.IsVisible, BadgeOf), 0));
        return entry;
    }

    private FrameworkElement SubItem(AdminRoute route, bool embedded, List<Action> updates)
    {
        var label = A.Text(AdminNavigation.SidebarLabel(route), 12.5, A.Muted, FontWeights.Normal);
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(label);
        var updateBadge = TrackBadge(row, () => BadgeOf(route), 1, 1);
        updates.Add(() =>
        {
            updateBadge();
            var spacing = row.Children.Count > 1 ? 8 : 0;
            if (row.ColumnSpacing != spacing) row.ColumnSpacing = spacing;
        });
        var button = A.Plain(row, AdminNavigation.SidebarLabel(route), new Thickness(10, 6, 10, 6));
        button.CornerRadius = new CornerRadius(8);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (embedded) button.MinHeight = 44;
        button.Click += (_, _) => Navigate(new AdminRouteRequest(route));
        return TrackSelection(button, route, label, null, updates, 2, 16, -13);
    }

    // ── Restart banner ───────────────────────────────────────

    private void RenderRestartBanner()
    {
        _restartBannerHost.Children.Clear();
        _restartBannerHost.Visibility = Visibility.Collapsed;
        if (_serverStatus is not { RestartRequired: true } status) return;
        var signature = status.RestartMarkCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (_restartDismissedSignature == signature) return;

        var grid = new LogsWrapPanel { Spacing = 12, RowSpacing = 12, GrowFields = true };
        grid.Children.Add(new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(8), Background = A.Solid(A.Amber500, 0.15),
            Child = new Viewbox { Width = 14, Height = 14, Child = A.Icon("alert-triangle", 14, A.Amber400) },
        });
        var title = A.Text(AdminText.T("web.admin.common.restartBanner.title"), 13, A.Foreground, FontWeights.Medium);
        title.LineHeight = 19.5; title.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        var description = A.Text(AdminText.T("web.admin.common.restartBanner.description"), 11.5, A.Muted, trim: false);
        description.LineHeight = 17.25; description.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        var text = new StackPanel
        {
            MinWidth = 256,
            Children =
            {
                title, description,
            },
        };
        grid.Children.Add(text);
        var later = A.Plain(A.Text(AdminText.T("web.admin.common.restartBanner.later"), 12, A.Foreground, FontWeights.Medium), null, new Thickness(12, 6, 12, 6));
        later.Click += (_, _) => { _restartDismissedSignature = signature; RenderRestartBanner(); };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { later },
        };
        // Maintenance always offers the action in its header, even after Later (official RestartBanner.tsx).
        if (_frame.Content is not AdminMaintenancePage)
        {
            var restart = A.Outline(AdminText.T("web.admin.common.restartBanner.restart"), "rotate-ccw");
            restart.IsEnabled = !_restartPending;
            restart.Click += (_, _) => _ = ConfirmRestartAsync();
            actions.Children.Add(restart);
        }
        grid.TrailingActions = actions;
        grid.Children.Add(actions);
        _restartBannerHost.Visibility = Visibility.Visible;
        _restartBannerHost.Children.Add(new Border
        {
            // lg:mt-2 keeps the banner off the activity control above its corner.
            Margin = new Thickness(0, _narrow ? 0 : 8, 0, (ActualWidth < 640 ? 16 : 24) - (_restartBannerHost.Parent is StackPanel owner ? owner.Spacing : 0)),
            Padding = new Thickness(ActualWidth < 640 ? 16 : 20, 12, ActualWidth < 640 ? 16 : 20, 12),
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(1),
            BorderBrush = A.Solid(A.Amber500, 0.30),
            Background = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 0),
                GradientStops =
                {
                    new GradientStop { Color = A.WithAlpha(A.Warning, 0.16), Offset = 0 },
                    new GradientStop { Color = A.WithAlpha(A.Warning, 0.06), Offset = 1 },
                },
            },
            Child = grid,
        });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(_restartBannerHost, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
    }

    /// <summary>One restart intent at a time for both entry points: the banner and the Maintenance header.</summary>
    private void SetRestartPending(bool pending)
    {
        _restartPending = pending;
        if (_frame.Content is AdminMaintenancePage maintenance) maintenance.ShowRestartPending(pending);
    }

    private async Task ConfirmRestartAsync()
    {
        // Capture the displayed owner's lease before showing confirmation.
        if (!_active || _restartPending || _restartDialog != null || _api == null || _lease is not { IsCurrent: true } lease) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = AdminText.T("web.admin.common.restartServer.confirmTitle"),
            Content = A.Text(AdminText.T("web.admin.common.restartServer.confirmDescription"), 14, A.Foreground, trim: false),
            PrimaryButtonText = AdminText.T("web.admin.common.restartServer.confirm"),
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (Application.Current.Resources.TryGetValue("WebUiContentDialogStyle", out var style) && style is Style dialogStyle)
            dialog.Style = dialogStyle;
        // variant="destructive" beside an outline Cancel; a Windows contrast theme keeps the dialog's own buttons.
        if (AdminNotificationSettingsPage.DestructiveConfirmStyle() is { } destructive)
        {
            dialog.PrimaryButtonStyle = destructive;
            if (Application.Current.Resources.TryGetValue("OutlineButtonStyle", out var cancel) && cancel is Style outline)
                dialog.CloseButtonStyle = outline;
        }
        _restartDialog = dialog;
        try
        {
            var answer = await dialog.ShowAsync();
            if (answer != ContentDialogResult.Primary || !_active || !ReferenceEquals(_lease, lease) || !lease.IsCurrent) return;
            SetRestartPending(true);
            RenderRestartBanner();
            var result = await _api.RequestMonitorServerRestartAsync(lease);
            if (!_active || !ReferenceEquals(_lease, lease) || !lease.IsCurrent) return;
            App.Services.GetService<SiloPlayer.Services.ToastService>()?.Success(AdminText.T(result.Status == "already_requested"
                ? "web.admin.common.restartServer.alreadyRequested" : "web.admin.common.restartServer.shuttingDown"));
        }
        catch (Exception)
        {
            // A response timeout is also a cancellation, but the restart may have been accepted.
            bool IsCurrent() => _active && ReferenceEquals(_lease, lease) && lease.IsCurrent;
            if (IsCurrent())
                App.Services.GetService<SiloPlayer.Services.ToastService>()?.Error(AdminText.T("web.admin.common.restartServer.failed"), isCurrent: IsCurrent);
        }
        finally
        {
            if (ReferenceEquals(_restartDialog, dialog)) _restartDialog = null;
            if (_active && ReferenceEquals(_lease, lease) && lease.IsCurrent)
            {
                SetRestartPending(false);
                RenderRestartBanner();
                await LoadServerStatusAsync(lease, force: true);
            }
        }
    }

    // ── Scoped admin search ──────────────────────────────────

    private Grid? _searchOverlay;
    private Action? _closeSearch;

    private async Task ShowSearchAsync()
    {
        if (_searchOverlay != null || XamlRoot == null || !_active || _lease?.IsCurrent != true) return;
        var lease = _lease;
        var previousFocus = FocusManager.GetFocusedElement(XamlRoot) as Control;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var layer = new Grid { Background = A.Solid(Microsoft.UI.Colors.Black, 0.5), TabFocusNavigation = KeyboardNavigationMode.Cycle };
        Grid.SetRowSpan(layer, 2);
        Canvas.SetZIndex(layer, 100);
        var query = new TextBox

        {
            PlaceholderText = AdminText.T("web.admin.homeRows.commandDialog.searchPlaceholder"),
            BorderThickness = new Thickness(0), Background = A.Solid(Microsoft.UI.Colors.Transparent, 0),
            FontSize = 14, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Stretch,
        };
        // Use the same native editing template as the app search palette: no Fluent focus fill.
        query.Foreground = A.Solid(A.Foreground);
        query.VerticalContentAlignment = VerticalAlignment.Center;
        query.Padding = new Thickness(0, 14, 0, 14);
        query.Template = (ControlTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="TextBox">
                <Grid Background="{TemplateBinding Background}">
                    <ScrollViewer x:Name="ContentElement" Padding="{TemplateBinding Padding}"
                                  Foreground="{TemplateBinding Foreground}"
                                  HorizontalScrollMode="Auto" HorizontalScrollBarVisibility="Hidden"
                                  VerticalScrollMode="Disabled" VerticalScrollBarVisibility="Hidden"
                                  IsTabStop="False" ZoomMode="Disabled" />
                    <TextBlock x:Name="PlaceholderTextContentPresenter" Text="{TemplateBinding PlaceholderText}"
                               Padding="{TemplateBinding Padding}" Foreground="{StaticResource SecondaryTextBrush}"
                               FontSize="{TemplateBinding FontSize}" FontFamily="{TemplateBinding FontFamily}"
                               TextTrimming="CharacterEllipsis" VerticalAlignment="Center" IsHitTestVisible="False" />
                </Grid>
            </ControlTemplate>
            """);
        query.Resources["TextControlBackground"] = A.Solid(Microsoft.UI.Colors.Transparent, 0);
        query.Resources["TextControlBackgroundFocused"] = A.Solid(Microsoft.UI.Colors.Transparent, 0);
        query.Resources["TextControlBorderBrushFocused"] = A.Solid(Microsoft.UI.Colors.Transparent, 0);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(query, AdminText.T("web.admin.shell.search.label"));
        var searchRow = new Grid { Height = 48, ColumnSpacing = 12, Padding = new Thickness(16, 0, 16, 0), BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = A.Solid(A.Border) };
        searchRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        searchRow.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var searchIcon = A.Icon("search", 16, A.Muted); searchIcon.VerticalAlignment = VerticalAlignment.Center;
        searchRow.Children.Add(searchIcon); Grid.SetColumn(query, 1); searchRow.Children.Add(query);
        var escape = new Border { CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = A.Solid(A.Border), Background = A.Solid(A.Surface), Padding = new Thickness(6, 2, 6, 2), VerticalAlignment = VerticalAlignment.Center, Child = A.Text("ESC", 10, A.Muted, FontWeights.Medium) };
        Grid.SetColumn(escape, 2); searchRow.Children.Add(escape);
        var results = new StackPanel { Spacing = 4, Padding = new Thickness(8) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(results, AdminText.T("web.admin.homeRows.commandDialog.resultsLabel"));
        var scroll = new ScrollViewer { Content = results, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var footer = A.Text("", 12, A.Muted);
        var footerHost = new Border { BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = A.Solid(A.Border), Padding = new Thickness(16, 8, 16, 8), Child = footer };
        var content = new Grid();
        content.RowDefinitions.Add(new() { Height = GridLength.Auto });
        content.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new() { Height = GridLength.Auto });
        content.Children.Add(searchRow); Grid.SetRow(scroll, 1); content.Children.Add(scroll); Grid.SetRow(footerHost, 2); content.Children.Add(footerHost);
        var panel = new Border { VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center, Background = A.Solid(A.ColorOf("PopoverColor", A.Surface)), BorderBrush = A.Solid(A.Border), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Child = content };
        layer.Children.Add(panel);
        var selectedIndex = 0;
        IReadOnlyList<AdminNavPage> matches = [];
        IReadOnlyList<AdminPluginApp> pluginMatches = [];
        var buttons = new List<Button>();
        void Position()
        {
            var size = XamlRoot?.Size ?? new Windows.Foundation.Size(ActualWidth, ActualHeight);
            panel.Width = Math.Max(0, Math.Min(576, size.Width - 32));
            panel.MaxHeight = Math.Max(0, Math.Min(544, size.Height * 0.82 - 16));
            panel.Margin = new Thickness(0, size.Height * 0.18, 0, 0);
            escape.Visibility = size.Width >= 640 ? Visibility.Visible : Visibility.Collapsed;
        }
        void Select(int index)
        {
            selectedIndex = buttons.Count == 0 ? 0 : (index + buttons.Count) % buttons.Count;
            for (var i = 0; i < buttons.Count; i++)
            {
                buttons[i].Background = A.Solid(A.ColorOf("SurfaceHoverColor", A.Surface), i == selectedIndex ? 1 : 0);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(buttons[i], i == selectedIndex ? "selected" : "");

            }
        }
        void Close()
        {
            if (!ReferenceEquals(_searchOverlay, layer)) return;
            _root.Children.Remove(layer); _searchOverlay = null; _closeSearch = null; _refreshPluginSearch = null;
            if (lease.IsCurrent) previousFocus?.Focus(FocusState.Programmatic);
            done.TrySetResult();
        }
        void Pick(int index)
        {
            if (!_active || !ReferenceEquals(_lease, lease) || !lease.IsCurrent || index < 0 || index >= buttons.Count) return;
            if (index >= matches.Count)
            {
                var app = pluginMatches[index - matches.Count]; Close(); _ = OpenPluginAppAsync(app, lease); return;
            }
            var route = matches[index].Route; Close(); Navigate(new AdminRouteRequest(route));
        }
        void Render()
        {
            // Registered pages only, grouped by section loose pages and by topic, so "Settings" always reads under its topic.
            var groups = AdminNavigation.SearchGroups(query.Text, _registry.IsVisible);
            var groupOf = groups.SelectMany(found => found.Pages.Select(page => (page.Route, found.LabelKey))).ToDictionary(pair => pair.Route, pair => pair.LabelKey);
            matches = groups.SelectMany(found => found.Pages).ToArray(); buttons.Clear(); results.Children.Clear();
            pluginMatches = SearchPluginApps(query.Text);
            if (matches.Count == 0 && pluginMatches.Count == 0)
            {
                var empty = A.Text(AdminText.T("web.admin.homeRows.commandDialog.noMatches"), 14, A.Muted);
                empty.TextAlignment = TextAlignment.Center;
                results.Children.Add(new Border { Padding = new Thickness(12, 24, 12, 24), Child = empty });
            }
            else
            {
                string? group = null;
                for (var index = 0; index < matches.Count; index++)
                {
                    var page = matches[index]; var targetIndex = index;
                    var section = groupOf[page.Route];
                    if (group != section)
                    {
                        results.Children.Add(new Border { Padding = new Thickness(8, group == null ? 0 : 8, 8, 4), Child = A.Text(AdminText.T(section), 12, A.Muted, FontWeights.Medium) });
                        group = section;
                    }
                    var row = new Grid { ColumnSpacing = 12 };
                    row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
                    var icon = A.Icon(page.Icon, 16, A.Muted); icon.Margin = new Thickness(2, 4, 2, 0); icon.VerticalAlignment = VerticalAlignment.Top; row.Children.Add(icon);
                    var labels = new StackPanel { Spacing = 2 };
                    labels.Children.Add(A.Text(page.Label, 14, A.Foreground, FontWeights.Medium));
                    var description = A.Text(page.Description, 12, A.Muted, trim: false); description.TextWrapping = TextWrapping.Wrap; description.LineHeight = 19.5; labels.Children.Add(description);
                    Grid.SetColumn(labels, 1); row.Children.Add(labels);
                    var item = A.Plain(row, page.Label, new Thickness(12, 8, 12, 8));
                    item.HorizontalAlignment = HorizontalAlignment.Stretch; item.HorizontalContentAlignment = HorizontalAlignment.Stretch; item.CornerRadius = new CornerRadius(6);
                    item.PointerEntered += (_, _) => Select(targetIndex); item.Click += (_, _) => Pick(targetIndex);
                    results.Children.Add(item); buttons.Add(item);
                }
            }
            if (pluginMatches.Count > 0)
            {
                results.Children.Add(new Border { Padding = new Thickness(8, matches.Count == 0 ? 0 : 8, 8, 4), Child = A.Text(AdminText.T("web.admin.shell.nav.group.pluginApps"), 12, A.Muted, FontWeights.Medium) });
                foreach (var app in pluginMatches)
                {
                    var targetIndex = buttons.Count;
                    var labels = new StackPanel { Spacing = 2 };
                    labels.Children.Add(A.Text(app.Label, 14, A.Foreground, FontWeights.Medium));
                    labels.Children.Add(A.Text(AdminText.T("web.admin.shell.nav.pluginApp.description", new { plugin = app.PluginId }), 12, A.Muted, trim: false));
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { PluginIcon(PuzzleIconPath, 16, A.Solid(A.Muted)), labels } };
                    var item = A.Plain(row, app.Label, new Thickness(12, 8, 12, 8));
                    item.Tag = app;
                    item.HorizontalAlignment = HorizontalAlignment.Stretch; item.HorizontalContentAlignment = HorizontalAlignment.Stretch; item.CornerRadius = new CornerRadius(6);
                    item.PointerEntered += (_, _) => Select(targetIndex); item.Click += (_, _) => Pick(targetIndex);
                    results.Children.Add(item); buttons.Add(item);
                }
            }
            Select(0);
            footer.Text = AdminText.T(query.Text.Trim().Length > 0 ? "web.admin.homeRows.commandDialog.matchCount" : "web.admin.homeRows.commandDialog.sectionCount", new { count = buttons.Count });
        }
        query.TextChanged += (_, _) => Render();
        layer.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Escape) Close();
            else if (e.Key is Windows.System.VirtualKey.Down or Windows.System.VirtualKey.Up)
            {
                Select(selectedIndex + (e.Key == Windows.System.VirtualKey.Down ? 1 : -1));
                if (buttons.Count > 0) buttons[selectedIndex].StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            }
            else if (e.Key == Windows.System.VirtualKey.Enter) Pick(selectedIndex);
            else return;
            e.Handled = true;
        };
        layer.Tapped += (_, e) => { if (ReferenceEquals(e.OriginalSource, layer)) Close(); };
        SizeChangedEventHandler reposition = (_, _) => Position();
        _root.SizeChanged += reposition;
        _searchOverlay = layer; _closeSearch = Close;
        _refreshPluginSearch = Render;
        layer.Loaded += (_, _) => query.Focus(FocusState.Programmatic);
        Position(); Render(); _root.Children.Add(layer);
        try { await done.Task; }
        finally { _root.SizeChanged -= reposition; Close(); }

    }
}

/// <summary>
/// An Admin page whose root vertical scroller should span the shell gutters, as WebUI's
/// document scroll does; the shell applies the gutters and max width to <see cref="ScrollContent"/>.
/// </summary>
internal interface IAdminGutterScrollPage
{
    FrameworkElement ScrollContent { get; }
}
