using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Media.Animation;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;

namespace SiloPlayer.Helpers;

public class NavigationService
{
    private Frame? _frame;
    private Type? _currentPageType;
    private object? _currentParameter;
    private Replacement? _replacement;
    private long _committedNavigations;
    private readonly UiStallNavigation _stallNavigation = new();
    private readonly List<WeakReference<Page>> _localizedPages = [];
    private readonly HistoryOwner _history = new();
    private bool _dropNextEntry;
    // Another person's entries are still on the stacks: the Frame refused the edit.
    private bool _purgePending;
    private sealed record Replacement(Frame Frame, Type? Origin, object? OriginParameter, Type Target, object? TargetParameter);

    /// <summary>
    /// Gives the shared shell one opportunity to stage a route transition
    /// before the Frame swaps its content. Returning true means the request was
    /// accepted and will be committed later through <see cref="NavigateImmediately"/>.
    /// </summary>
    public Func<Type, object?, bool>? NavigationRequestHandler { get; set; }
    public Func<bool>? BackNavigationRequestHandler { get; set; }

    public Frame? Frame
    {
        get => _frame;
        set
        {
            if (_frame != null)
            {
                _frame.Navigated -= OnNavigated;
                _frame.Navigating -= GuardHistory;
            }
            _frame = value;
            if (_frame != null)
            {
                Guard(_frame);
                _frame.Navigated += OnNavigated;
                if (_frame.Content is Page page) PageBackdrop.SetEnabled(page, true);
            }
        }
    }

    public event EventHandler<NavigationEventArgs>? Navigated;
    // An explicit request can reveal the current page without a Frame transition.
    internal event Action? CurrentRouteRequested;

    public bool CanGoBack => !HistoryBlocked && (Frame?.CanGoBack ?? false);
    public bool CanGoForward => !HistoryBlocked && (Frame?.CanGoForward ?? false);

    /// <summary>Who is using the app (the shell answers): whether anyone is signed in, and the person once a
    /// profile is chosen.</summary>
    public Func<(bool SignedIn, string? Person)>? CurrentPerson { get; set; }

    /// <summary>
    /// Whether Back and Forward are closed: what is behind them is not the current person's (official pageOwner).
    /// That is so while no profile is chosen, and while another person's entries could not be removed yet.
    /// </summary>
    public bool HistoryBlocked
        => _purgePending || CurrentPerson?.Invoke() is { } now && _history.IsForeign(now.SignedIn, now.Person);

    /// <summary>Holds a frame to that rule, whoever calls its GoBack or GoForward.</summary>
    public void Guard(Frame frame)
    {
        // Also suppress the Frame's implicit transition on Forward and restored
        // entries, where WinUI has no GoForward(transition) overload.
        frame.ContentTransitions = new TransitionCollection();
        frame.Navigating -= GuardHistory;
        frame.Navigating += GuardHistory;
    }

    // No stack is edited here: the Frame is in the middle of a navigation.
    private void GuardHistory(object sender, NavigatingCancelEventArgs e)
    {
        if (e.NavigationMode is NavigationMode.Back or NavigationMode.Forward && HistoryBlocked) e.Cancel = true;
    }

    /// <summary>Where a page goes when the Back or Forward it was waiting to replay has since been closed.</summary>
    public void LeaveDroppedHistory()
    {
        if (CurrentPerson?.Invoke() is not { } now) return;
        if (!now.SignedIn) Navigate<SiloPlayer.Views.ServerSelectPage>();
        else if (now.Person is null) Navigate<SiloPlayer.Views.ProfileSelectPage>();
        else Navigate<SiloPlayer.Views.HomePage>();
    }

    /// <summary>
    /// Drops the history and the kept pages of whoever used the app before, when the person really changed
    /// (official #6668). The shell calls it when the identity changes; every navigation calls it too.
    /// </summary>
    public void ReconcileHistory() => ReconcileHistory(sessionChanged: false);

    internal void ReconcileHistory(bool sessionChanged)
    {
        if (CurrentPerson?.Invoke() is not { } now) return;
        if (!_history.Observe(now.SignedIn, now.Person) && !sessionChanged) return;
        // A cached page would otherwise come back with the last person's titles, search or filters.
        foreach (var reference in _localizedPages)
            if (reference.TryGetTarget(out var page)) page.NavigationCacheMode = NavigationCacheMode.Disabled;
        // The page on screen is theirs too and would enter the history with the next navigation. Settings
        // switches the person in place and belongs to nobody, unless the session ended.
        _dropNextEntry = sessionChanged || !now.SignedIn || Frame?.Content is not SiloPlayer.Views.SettingsPage;
        ClearHistory();
    }

    private void ClearHistory()
    {
        if (Frame is not { } frame) return;
        _purgePending = true;
        try
        {
            frame.BackStack.Clear();
            frame.ForwardStack.Clear();
            _purgePending = false;
        }
        catch (System.Runtime.InteropServices.COMException failure) when (failure.HResult == unchecked((int)0x800710DD))
        {
            // The Frame refuses stack edits after a cancelled navigation. Back and Forward stay closed, and the
            // next navigation it commits clears both.
        }
    }
    public bool IsRefreshingCurrentEntry { get; private set; }

    // A Settings refresh replaces the page, but the pending profile choice belongs to the whole visit.
    internal long SettingsProfileUseRevision { get; set; }

    /// <summary>
    /// True while the page on screen holds unsaved edits that a refresh would lose (the shell answers for an Admin page with a draft, and only while the account
    /// still acts as admin). A refresh of the current entry is then skipped: it neither navigates nor asks. See <see cref="RefreshCurrentEntry"/>.
    /// </summary>
    public Func<bool>? CurrentPageHoldsUnsavedEdits { get; set; }

    public void InvalidateLocalizedPageCaches()
    {
        _localizedPages.RemoveAll(reference => !reference.TryGetTarget(out _));
        foreach (var reference in _localizedPages)
            if (reference.TryGetTarget(out var page) && !ReferenceEquals(page, Frame?.Content)
                && page is not SiloPlayer.Views.SettingsPage)
                page.NavigationCacheMode = NavigationCacheMode.Disabled;
    }
    public bool IsCurrentEntry(Type pageType, object? parameter) =>
        _currentPageType == pageType && ReferenceEquals(_currentParameter, parameter);

    public void GoBack()
    {
        ReconcileHistory();
        if (!CanGoBack)
            return;
        if (BackNavigationRequestHandler?.Invoke() == true)
            return;

        GoBackImmediately();
    }

    public void GoBackImmediately()
    {
        ReconcileHistory();
        if (HistoryBlocked || Frame is not { CanGoBack: true } frame) return;
        var target = frame.BackStack.LastOrDefault();
        using var stall = _stallNavigation.Begin(NavigationMode.Back, UiStallMonitor.LocationOf(frame.Content),
            StallDestination(target?.SourcePageType, target?.Parameter));
        frame.GoBack(PageTransitionHelper.ForPageChange());
    }

    public void GoForwardImmediately()
    {
        ReconcileHistory();
        if (HistoryBlocked || Frame is not { CanGoForward: true } frame) return;
        var target = frame.ForwardStack.LastOrDefault();
        using var stall = _stallNavigation.Begin(NavigationMode.Forward, UiStallMonitor.LocationOf(frame.Content),
            StallDestination(target?.SourcePageType, target?.Parameter));
        frame.GoForward();
    }

    public bool Navigate(Type pageType, object? parameter = null)
    {
        if (Frame == null) return false;
        if (_currentPageType == pageType && SameRouteParameter(pageType, _currentParameter, parameter))
        {
            CurrentRouteRequested?.Invoke();
            return false;
        }

        if (NavigationRequestHandler?.Invoke(pageType, parameter) == true)
            return true;

        return NavigateImmediately(pageType, parameter);
    }

    /// <summary>
    /// Commits a navigation that has already been staged by the shared shell.
    /// This deliberately bypasses <see cref="NavigationRequestHandler"/>.
    /// </summary>
    public bool NavigateImmediately(Type pageType, object? parameter = null)
    {
        using var timing = SiloPlayer.Core.Services.LibraryPerformanceTrace.Measure("navigation-commit", 16);
        if (Frame == null) return false;
        if (_currentPageType == pageType && SameRouteParameter(pageType, _currentParameter, parameter))
            return false;

        // Give each new person route its own history key, separate from the resource ID.
        if (pageType == typeof(PersonDetailPage) && PersonDetailPage.PersonKey(parameter) is { } personId)
        {
            var previous = parameter;
            parameter = new PersonDetailPage.NavigationArgs(personId);
            if (_replacement is { } replacement && replacement.Target == pageType && ParametersEqual(replacement.TargetParameter, previous))
                _replacement = replacement with { TargetParameter = parameter };
        }
        if (pageType == typeof(ItemDetailPage) && parameter is string or ItemDetailNavigationArgs)
        {
            var previous = parameter;
            parameter = parameter is ItemDetailNavigationArgs detail
                ? new ItemDetailNavigationArgs(detail.ContentId, detail.LibraryId)
                : new ItemDetailNavigationArgs((string)parameter);
            if (_replacement is { } replacement && replacement.Target == pageType && ParametersEqual(replacement.TargetParameter, previous))
                _replacement = replacement with { TargetParameter = parameter };
        }
        // Each search keeps its own live query, view and filters with its history entry.
        if (pageType == typeof(SearchPage) && parameter is not SearchVisit)
        {
            var previous = parameter;
            parameter = SearchPage.VisitFor(parameter);
            if (_replacement is { } replacement && replacement.Target == pageType && ParametersEqual(replacement.TargetParameter, previous))
                _replacement = replacement with { TargetParameter = parameter };
        }

        ReconcileHistory();
        // Route changes swap in place (PageTransitionHelper), like the in-place
        // refresh of the current route below.
        using var stall = _stallNavigation.Begin(NavigationMode.New, UiStallMonitor.LocationOf(Frame.Content), StallDestination(pageType, parameter));
        return Frame.Navigate(pageType, parameter, PageTransitionHelper.ForPageChange());
    }

    public bool Navigate<TPage>(object? parameter = null) where TPage : Page
    {
        return Navigate(typeof(TPage), parameter);
    }

    /// <summary>
    /// Reread the active route after access changes without adding a history entry. Returns true when the route was reread (or refreshes itself in place).
    /// A page that holds unsaved edits is left exactly as it is: an automatic refresh (reconnect, access or language change) is not a departure, so it never opens
    /// the unsaved-changes dialog by itself and never discards a draft. Nothing is remembered and nothing runs later: the page rereads when the admin saves,
    /// reloads or leaves. Returns false when skipped, rejected, or cancelled before anything was committed.
    /// </summary>
    public bool RefreshCurrentEntry()
    {
        var frame = Frame;
        var pageType = _currentPageType;
        var parameter = _currentParameter;
        if (frame == null || pageType == null) return false;
        if (CurrentPageHoldsUnsavedEdits?.Invoke() == true) return false;
        if (pageType == typeof(SiloPlayer.Views.ActivateDevicePage) && frame.Content is SiloPlayer.Views.ActivateDevicePage activation)
        {
            // Recreating the page would discard the typed code and cancel a decision already sent.
            activation.ViewModel.RefreshForCurrentContext();
            return true;
        }
        if (pageType == typeof(SiloPlayer.Views.BoxSetPage) && frame.Content is SiloPlayer.Views.BoxSetPage boxSet)
        {
            // Replacing this route would cancel its accepted Play while the player
            // is still preparing in Idle/Minimized. The model refreshes read authority
            // in place, retaining mounted detail and retiring a changed viewer itself.
            _ = boxSet.ViewModel.RefreshAsync();
            return true;
        }
        if (pageType == typeof(SiloPlayer.Views.RecommendationsPage) && frame.Content is SiloPlayer.Views.RecommendationsPage recommendations)
        {
            // The context notification and shell refresh can arrive in either order.
            // Whichever sees the new viewer or metadata language first owns the one fresh read.
            recommendations.RefreshForCurrentContext();
            return true;
        }
        if (pageType == typeof(SiloPlayer.Views.RequestsPage) && frame.Content is SiloPlayer.Views.RequestsPage requests)
        {
            // Access changes and event-channel catch-up retire reads, not an open removal
            // confirmation or its outcome. Keep the visit mounted while rereading fresh authority.
            requests.ViewModel.InvalidateCache();
            _ = requests.ViewModel.RefreshAsync();
            return true;
        }
        ReconcileHistory();
        // Another person's Forward entries are never put back after the refresh.
        PageStackEntry[] forward = _purgePending ? [] : frame.ForwardStack.ToArray();
        if (frame.Content is Page current) current.NavigationCacheMode = NavigationCacheMode.Disabled;
        _replacement = new(frame, pageType, parameter, pageType, parameter);
        IsRefreshingCurrentEntry = true;
        var committedBefore = _committedNavigations;
        try
        {
            bool accepted;
            using (_stallNavigation.Begin(NavigationMode.Refresh, UiStallMonitor.LocationOf(frame.Content), StallDestination(pageType, parameter)))
                accepted = frame.Navigate(pageType, parameter, new SuppressNavigationTransitionInfo());
            if (!accepted) { _replacement = null; return false; }
            if (_committedNavigations == committedBefore)
            {
                // A Navigating handler cancelled this refresh. Navigate still answers true, nothing was committed, and the Frame refuses stack edits until its
                // next navigation: leave the stacks alone, and do not leave the replacement recorded above for a later, unrelated navigation.
                _replacement = null;
                return false;
            }
            if (ReferenceEquals(Frame, frame) && _currentPageType == pageType && ParametersEqual(_currentParameter, parameter))
            {
                try
                {
                    frame.ForwardStack.Clear();
                    foreach (var entry in forward) frame.ForwardStack.Add(entry);
                }
                catch (System.Runtime.InteropServices.COMException failure) when (failure.HResult == unchecked((int)0x800710DD))
                {
                    // Last resort: the Frame refused the stack edit although a navigation was counted as committed. Drop the replacement all the same.
                    _replacement = null;
                }
            }
            return true;
        }
        catch { _replacement = null; throw; }
        finally { IsRefreshingCurrentEntry = false; }
    }

    /// <summary>Resolve an intermediate route without leaving a redirect in Back history.
    /// The replacement is applied when the Frame commits, including shell-staged navigation.</summary>
    public bool NavigateReplacingCurrentEntry<TPage>(object? parameter = null) where TPage : Page
    {
        if (Frame == null) return false;
        _replacement = new(Frame, _currentPageType, _currentParameter, typeof(TPage), parameter);
        try
        {
            var accepted = Navigate<TPage>(parameter);
            if (!accepted) _replacement = null;
            return accepted;
        }
        catch { _replacement = null; throw; }
    }

    private void OnNavigated(object sender, NavigationEventArgs e)
    {
        // Counted so RefreshCurrentEntry can tell a committed refresh from one a Navigating handler cancelled.
        _committedNavigations++;
        // The outer commit can be reported before the Admin shell mounts its inner route.
        var destination = e.Content is AdminShellPage shell
            ? new UiStallLog.Location(nameof(AdminShellPage), shell.InitialRequest(e.Parameter).Route.ToString())
            : UiStallMonitor.LocationOf(e.Content);
        _stallNavigation.Committed(e.NavigationMode, destination.ToString());
        // Loaded is a lifecycle marker, not a measurement of the page's own handlers or layout.
        UiStallLog.Shared.SetBreadcrumb("navigated", e.SourcePageType?.Name);
        if (e.Content is FrameworkElement { IsLoaded: false } arriving) arriving.Loaded += PageLoadedForStallLog;
        // WinUI implicit Page styles do not apply to application-derived Pages.
        // Navigation is the shared attachment seam; the helper protects auth/custom backgrounds.
        if (e.Content is Page page)
        {
            PageBackdrop.SetEnabled(page, true);
            _localizedPages.RemoveAll(reference => !reference.TryGetTarget(out _));
            if (!_localizedPages.Any(reference => reference.TryGetTarget(out var tracked) && ReferenceEquals(tracked, page)))
                _localizedPages.Add(new(page));
        }
        var replacement = _replacement;
        _replacement = null;
        if (replacement != null && ReferenceEquals(Frame, replacement.Frame) && e.NavigationMode == NavigationMode.New &&
            e.SourcePageType == replacement.Target && ParametersEqual(e.Parameter, replacement.TargetParameter) &&
            Frame.BackStack.LastOrDefault() is { } previous && previous.SourcePageType == replacement.Origin &&
            ParametersEqual(previous.Parameter, replacement.OriginParameter))
            Frame.BackStack.RemoveAt(Frame.BackStack.Count - 1);
        _currentPageType = e.SourcePageType;
        _currentParameter = e.Parameter;
        ReconcileHistory();
        if (_dropNextEntry || _purgePending)
        {
            _dropNextEntry = false;
            ClearHistory();
        }
        Navigated?.Invoke(this, e);
    }

    private static void PageLoadedForStallLog(object sender, RoutedEventArgs e)
    {
        var page = (FrameworkElement)sender;
        page.Loaded -= PageLoadedForStallLog;
        UiStallLog.Shared.SetBreadcrumb("page-loaded", page.GetType().Name);
    }

    private static UiStallLog.Location StallDestination(Type? pageType, object? parameter) =>
        new(pageType?.Name ?? "none", pageType == typeof(AdminShellPage)
            ? ((parameter as AdminRouteRequest)?.Route ?? AdminRoute.Dashboard).ToString() : null);

    private static bool SameRouteParameter(Type pageType, object? left, object? right)
    {
        if (pageType == typeof(ItemDetailPage))
        {
            static (string? Id, int? Library) DetailRoute(object? value) => value is ItemDetailNavigationArgs args
                ? args.SeriesVisit is { } visit ? (visit.ContentId, visit.DetailLibraryId) : (args.ContentId, args.LibraryId)
                : (value as string, null);
            return DetailRoute(left) == DetailRoute(right);
        }
        // The search on screen may have been edited since its page was opened.
        if (pageType == typeof(SearchPage)) return SearchPage.VisitFor(left).Shows(SearchPage.VisitFor(right));
        return ParametersEqual(left, right) || (pageType == typeof(PersonDetailPage) && PersonDetailPage.PersonKey(left) is { } personId
            && personId == PersonDetailPage.PersonKey(right));
    }

    private static bool ParametersEqual(object? left, object? right) =>
        ReferenceEquals(left, right) || Equals(left, right);
}
