using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views.Admin;

namespace SiloPlayer;

/// <summary>
/// Admin Monitor chrome in the app shell:
/// <list type="bullet">
/// <item>the acting-admin-only "Admin" footer item directly above Profile (AppSidebar.tsx);</item>
/// <item>the main-shell Server Activity indicator: fixed 20px/24px top-right at ≥1024,
/// in the narrow header between Search and the avatar below 1024; hidden while idle
/// (hideWhenEmpty), until Home's first rows have loaded, and while the full-window
/// player, loading cover, Playing Next or the reader covers the shell; shown with the
/// mini player;</item>
/// <item>the admin shell replacing the app shell (no 260px sidebar or app header while
/// <see cref="AdminShellPage"/> owns the frame; the shell shows its own indicator).</item>
/// </list>
/// </summary>
public sealed partial class MainWindow
{
    private AdminMonitorAuthority? _adminAuthority;
    private AdminMaintenanceApi? _maintenanceApi;
    private ServerActivityStore? _serverActivity;
    private bool _criticalContentLoaded;
    private HomeViewModel? _criticalContentSource;
    private bool _criticalContentSawLoading;

    private bool IsAdminShellActive => ContentFrame.Content is AdminShellPage;

    /// <summary>Called from the constructor after InitializeComponent.</summary>
    private void InitializeAdminMonitor()
    {
        try { _adminAuthority = App.Services.GetService<AdminMonitorAuthority>(); }
        catch (InvalidOperationException) { _adminAuthority = null; }
        if (_adminAuthority != null) _adminAuthority.AvailabilityChanged += OnAdminAvailabilityChanged;
        _maintenanceApi = App.Services.GetService<AdminMaintenanceApi>();
        if (_maintenanceApi != null) _maintenanceApi.CatalogChanged += OnMaintenanceCatalogChanged;
        // The shared store is app-lifetime: resolving it here starts the admin channel
        // lease for an acting admin even before any indicator is shown.
        try { _serverActivity = App.Services.GetService<ServerActivityStore>(); }
        catch (InvalidOperationException) { }
        _serverActivity?.SetSubtitleJobsVisible(Visible);
        VisibilityChanged += OnAdminMonitorWindowVisibilityChanged;
        MainServerActivityButton.HideWhenEmpty = true;
        MobileServerActivityButton.HideWhenEmpty = true;
        MobileServerActivityButton.ButtonSize = 40; // official h-10 w-10 below lg
        MobileServerActivityButton.Compact = true;
        AdminFooterButton.Click += AdminFooter_Click;
        _navigationService.Navigated += OnNavigated_AdminMonitor;
        ContentFrame.Navigating += OnAdminNavigating;
        // An automatic refresh of the current route (reconnect, access or language change) is not a departure: while an Admin page holds a draft it is skipped
        // instead of opening the unsaved-changes dialog (NavigationService.RefreshCurrentEntry). Nothing is deferred: no timer, nothing to run later.
        _navigationService.CurrentPageHoldsUnsavedEdits = () => AdminPageHoldsUnsavedEdits;
        // The full-window loading cover, Playing Next and the audiobook player cover the
        // shell like the WebUI's standalone /watch route: the indicator hides under them.
        foreach (var cover in new UIElement[] { PlayingNextOverlay, LoadingOverlay, AudiobookNowListeningControl })
            cover.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => UpdateAdminChrome());
        UpdateAdminFooterPresentation(NavView.IsPaneOpen);
        UpdateAdminChrome();
    }

    /// <summary>The collapsed 64px rail keeps the Shield aligned with the avatar slot and hides the label.</summary>
    private void UpdateAdminFooterPresentation(bool isOpen)
    {
        AdminFooterLabel.Opacity = isOpen ? 1 : 0;
        AdminFooterLabel.Visibility = isOpen ? Visibility.Visible : Visibility.Collapsed;
        AdminFooterContent.Spacing = isOpen ? 10 : 0;
        AdminFooterIconSlot.Margin = isOpen ? new Thickness(0) : new Thickness(5, 0, 5, 0);
        AdminFooterButton.HorizontalAlignment = isOpen ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        AdminFooterButton.Width = isOpen ? double.NaN : 40;
        AdminFooterButton.Margin = isOpen ? new Thickness(12, 0, 12, 0) : new Thickness(12, 0, 0, 0);
        AdminFooterButton.Padding = isOpen ? new Thickness(12) : new Thickness(0, 12, 0, 12);
        AdminFooterButton.HorizontalContentAlignment = isOpen ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        // Active (any /admin path): bg-sidebar-accent/90; the shell replaces the sidebar, so this is
        // visible only transiently, but it keeps the item's state truthful.
        AdminFooterButton.Background = IsAdminShellActive
            ? (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SidebarAccentBrush"]
            : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private void DisposeAdminMonitor()
    {
        VisibilityChanged -= OnAdminMonitorWindowVisibilityChanged;
        if (_adminAuthority != null) _adminAuthority.AvailabilityChanged -= OnAdminAvailabilityChanged;
        if (_maintenanceApi != null) _maintenanceApi.CatalogChanged -= OnMaintenanceCatalogChanged;
        _navigationService.Navigated -= OnNavigated_AdminMonitor;
        ContentFrame.Navigating -= OnAdminNavigating;
        _navigationService.CurrentPageHoldsUnsavedEdits = null;
        DetachCriticalContentSource();
    }

    private void OnAdminMonitorWindowVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args) =>
        _serverActivity?.SetSubtitleJobsVisible(args.Visible);

    private bool _adminNavigationApproved;
    private bool _adminNavigationPending;

    /// <summary>
    /// The Admin shell is on screen, its page holds unsaved edits for a current owner, and the account still acts as admin. The same condition guards every departure
    /// below. It is false once the account no longer acts as admin (the role is read live), so a refresh that must take them away is never skipped.
    /// </summary>
    private bool AdminPageHoldsUnsavedEdits => ContentFrame.Content is AdminShellPage { RequiresLeaveConfirmation: true } && _adminAuthority?.IsAvailable == true;

    private async void OnAdminNavigating(object sender, Microsoft.UI.Xaml.Navigation.NavigatingCancelEventArgs e)
    {
        if (_adminNavigationApproved || !AdminPageHoldsUnsavedEdits) return;
        var shell = (AdminShellPage)ContentFrame.Content;
        e.Cancel = true;
        if (_adminNavigationPending) return;
        var type = e.SourcePageType;
        var parameter = e.Parameter;
        var mode = e.NavigationMode;
        _adminNavigationPending = true;
        try
        {
            if (!await shell.CanLeaveAsync() || !ReferenceEquals(ContentFrame.Content, shell)) return;
            _adminNavigationApproved = true;
            if (mode == Microsoft.UI.Xaml.Navigation.NavigationMode.Back && ContentFrame.CanGoBack) _navigationService.GoBackImmediately();
            else if (mode == Microsoft.UI.Xaml.Navigation.NavigationMode.Forward && ContentFrame.CanGoForward) _navigationService.GoForwardImmediately();
            else _navigationService.NavigateImmediately(type, parameter);
        }
        finally { CompleteAdminNavigation(); }
    }

    private void CompleteAdminNavigation()
    {
        _adminNavigationApproved = false;
        _adminNavigationPending = false;
        // A cancelled departure has no Navigated event. Resume outside the frame callback either way.
        if (_navigationHostLoaded && _pendingActivations.HasPending)
            DispatcherQueue.TryEnqueue(() => { if (!_windowClosed) TryConsumePendingActivation(); });
    }

    private void OnMaintenanceCatalogChanged(ApiRequestContext context, long epoch) => DispatcherQueue.TryEnqueue(() =>
    {
        // The API action lease is disposed before this callback runs. Check its authority epoch
        // and context instead; a retired account must never refresh another owner's shell.
        if (_windowClosed || _adminAuthority is not { IsAvailable: true } authority || authority.Epoch != epoch
            || !_apiClient.IsCurrentContext(context)) return;
        _catalogApi.InvalidateLibraryCache();
        if (_hydratedShellKey is { } key && IsCurrentShellHydration(key, _shellHydrationCts?.Token ?? CancellationToken.None))
            _ = RunShellWorkAsync("maintenance_library_navigation", () => _viewModel.ReloadLibrariesAsync(_shellHydrationCts?.Token ?? CancellationToken.None));
    });

    private void OnAdminAvailabilityChanged() => DispatcherQueue.TryEnqueue(UpdateAdminChrome);

    private void AdminFooter_Click(object sender, RoutedEventArgs e)
    {
        if (_isNarrowShell) CloseMobileNavigationPane();
        AdminShellPage.Open(new AdminRouteRequest(AdminRoute.Dashboard));
    }

    private void OnNavigated_AdminMonitor(object? sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        if (e.Content is HomePage home && !_criticalContentLoaded) AttachCriticalContentSource(home.ViewModel);
        else if (e.Content is not HomePage)
        {
            // Every route other than Home releases the deferred widgets on mount.
            DetachCriticalContentSource();
            if (e.Content is not (ProfileSelectPage or LoginPage or ServerSelectPage)) _criticalContentLoaded = true;
        }
        UpdateAdminChrome();
    }

    private void AttachCriticalContentSource(HomeViewModel viewModel)
    {
        DetachCriticalContentSource();
        _criticalContentSource = viewModel;
        _criticalContentSawLoading = viewModel.IsLoading;
        viewModel.PropertyChanged += OnCriticalContentChanged;
        viewModel.Sections.CollectionChanged += OnCriticalSectionsChanged;
        viewModel.FeaturedSections.CollectionChanged += OnCriticalSectionsChanged;
        EvaluateCriticalContent();
    }

    private void DetachCriticalContentSource()
    {
        if (_criticalContentSource is not { } viewModel) return;
        viewModel.PropertyChanged -= OnCriticalContentChanged;
        viewModel.Sections.CollectionChanged -= OnCriticalSectionsChanged;
        viewModel.FeaturedSections.CollectionChanged -= OnCriticalSectionsChanged;
        _criticalContentSource = null;
    }

    private void OnCriticalContentChanged(object? sender, PropertyChangedEventArgs e) => DispatcherQueue.TryEnqueue(EvaluateCriticalContent);
    private void OnCriticalSectionsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        DispatcherQueue.TryEnqueue(EvaluateCriticalContent);

    /// <summary>Home's first rows (or its settled empty/error state) release the indicator, as markCriticalContentLoaded.</summary>
    private void EvaluateCriticalContent()
    {
        if (_criticalContentSource is not { } vm) return;
        if (vm.IsLoading) _criticalContentSawLoading = true;
        var loaded = vm.Sections.Count + vm.FeaturedSections.Count > 0 ||
                     !string.IsNullOrEmpty(vm.ErrorMessage) ||
                     (_criticalContentSawLoading && !vm.IsLoading);
        if (!loaded) return;
        _criticalContentLoaded = true;
        DetachCriticalContentSource();
        UpdateAdminChrome();
    }

    /// <summary>Re-evaluates every Admin Monitor surface of the app shell.</summary>
    internal void UpdateAdminChrome()
    {
        var acting = _adminAuthority?.IsAvailable == true && CanExposeAuthenticatedNavigation;
        var adminShell = IsAdminShellActive;
        AdminFooterButton.Visibility = acting ? Visibility.Visible : Visibility.Collapsed;
        if (!CanExposeAuthenticatedNavigation)
        {
            _criticalContentLoaded = false;
            DetachCriticalContentSource();
        }

        EnsureSidebarPinTitles();

        var shellContext = acting && !adminShell && _criticalContentLoaded &&
                           ContentFrame.Content is not (EbookReaderPage or ProfileSelectPage or PasswordRecoveryPage);
        UpdateAdminActivityVisibility();
        MainServerActivityButton.Eligible = shellContext && !_isNarrowShell;
        MobileServerActivityButton.Eligible = shellContext && _isNarrowShell;


        if (adminShell)
        {
            // The admin area replaces the whole app shell.
            ScheduleAdminNavigationHide();
            NavView.SelectedItem = null;
            if (MobileShellHeader.Visibility != Visibility.Collapsed) MobileShellHeader.Visibility = Visibility.Collapsed;
        }
    }

    internal bool IsAdminActivitySuppressed =>
        !IsShellWindowVisible ||
        _playerService is { State: PlayerState.Expanded or PlayerState.Fullscreen } ||
        PlayingNextOverlay.Visibility == Visibility.Visible ||
        LoadingOverlay.Visibility == Visibility.Visible ||
        AudiobookNowListeningControl.Visibility == Visibility.Visible;

    private void UpdateAdminActivityVisibility()
    {
        var covered = IsAdminActivitySuppressed;
        MainServerActivityButton.Suppressed = covered;
        MobileServerActivityButton.Suppressed = covered;
        if (ContentFrame.Content is AdminShellPage shell) shell.SetActivityButtonSuppressed(covered);
    }

    private bool _adminNavigationHideQueued;

    private void ScheduleAdminNavigationHide()
    {
        if (_adminNavigationHideQueued) return;
        _adminNavigationHideQueued = true;
        // Navigated runs inside the frame/pane transition. Leave that callback
        // before hiding, and use the shared COM guard and bounded retries.
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _adminNavigationHideQueued = false;
            if (_windowClosed || !IsAdminShellActive) return;
            if (NavView.IsPaneVisible || NavView.IsPaneOpen || _mainNavigationHidePending)
                ApplyMainNavigationHidden();
        })) _adminNavigationHideQueued = false;
    }

    /// <summary>Back inside Admin walks admin pages before leaving the shell.</summary>
    private bool TryAdminShellBack() => ContentFrame.Content is AdminShellPage shell && shell.TryGoBack();

    /// <summary>Ctrl+K inside Admin opens the scoped admin search.</summary>
    private bool TryAdminShellSearch() => ContentFrame.Content is AdminShellPage shell && shell.TryOpenSearch();
}
