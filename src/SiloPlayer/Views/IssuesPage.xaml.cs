using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Issues;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Views;

/// <summary>
/// The viewer's issues (WebUI <c>pages/Issues.tsx</c> behind <c>RequireIssuesEnabled</c>, official #5579 at bc17dc056):
/// a status filter, then the reports newest first, 25 a page with Load more. The rows are a virtualising list.
/// The page is retained, so a return from one issue keeps the filter and rows while they are fresh.
/// </summary>
public sealed partial class IssuesPage : Page
{
    private readonly IssueStatusStore _status;
    private readonly IssuesApi _api;
    private readonly IssuesPageGate _gate;
    private readonly AccessibilityService? _accessibility;
    private CancellationTokenSource? _visit;
    private bool _redirected;
    private bool _syncingFilters;

    public IssuesListViewModel ViewModel { get; }

    public IssuesPage()
    {
        _status = App.Services.GetRequiredService<IssueStatusStore>();
        _api = App.Services.GetRequiredService<IssuesApi>();
        _accessibility = App.Services.GetService<AccessibilityService>();
        ViewModel = App.Services.GetRequiredService<IssuesListViewModel>();
        _gate = new IssuesPageGate(_status);
        InitializeComponent();
        TitleIcon.Content = WebUiIcon.Create("flag", 24, IssueUi.Resource("PrimaryTextBrush"));
        IssuesList.ItemsSource = ViewModel.Rows;
        NavigationCacheMode = NavigationCacheMode.Required;
        AppLocalization.Register(this, () => { AppLocalization.ApplyDirection(this); Render(); RefreshRows(); });
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
    }

    private ToggleButton[] FilterButtons => [FilterAll, FilterOpen, FilterResolved, FilterDismissed];

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        _visit?.Cancel();
        _visit = new CancellationTokenSource();
        var visit = _visit.Token;
        _redirected = false;
        ViewModel.ClearIfOwnerChanged(_api.CaptureIdentityContext());
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        ViewModel.Rows.CollectionChanged += Rows_CollectionChanged;
        ViewModel.ReportingRefused += ViewModel_ReportingRefused;
        _gate.Changed += Gate_Changed;
        _status.Changed += Status_Changed;
        _api.ReportsChanged += Api_ReportsChanged;
        Render();
        await _gate.EvaluateAsync(visit);
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _visit?.Cancel();
        ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
        ViewModel.Rows.CollectionChanged -= Rows_CollectionChanged;
        ViewModel.ReportingRefused -= ViewModel_ReportingRefused;
        _gate.Changed -= Gate_Changed;
        _status.Changed -= Status_Changed;
        _api.ReportsChanged -= Api_ReportsChanged;
        // A retained page must not draw the last visit's content when it is reattached.
        _gate.Reset();
        Render();
    }

    // Status and report events arrive on any thread; the page follows them on its own.
    private void Status_Changed() => DispatcherQueue.TryEnqueue(() => { if (IsLoaded) _gate.Follow(); });

    private void Api_ReportsChanged(IssueReportsChange change) => DispatcherQueue.TryEnqueue(() =>
    {
        ViewModel.Invalidate();
        // WebUI invalidates the list queries: the list on screen is read again in place.
        if (IsLoaded && _gate.State == IssuesGateState.Open) _ = ViewModel.ReloadAsync();
    });

    private void ViewModel_ReportingRefused() => _ = _status.GetFreshAsync().ContinueWith(_ => { }, TaskScheduler.Default);

    private void Gate_Changed()
    {
        if (_visit is not { IsCancellationRequested: false }) return;
        if (_gate.State == IssuesGateState.Open) _ = ViewModel.EnsureLoadedAsync();
        Render();
        if (_gate.State == IssuesGateState.Closed && !_redirected)
        {
            // <Navigate to="/" replace />: reporting is off, so the page leaves without a Back entry.
            _redirected = true;
            App.Services.GetRequiredService<NavigationService>().NavigateReplacingCurrentEntry<HomePage>();
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e) => Render();

    private void Rows_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Render();
        // The first and last rows draw the card's rounded corners; a page added below moves the last row.
        DispatcherQueue.TryEnqueue(RefreshRows);
    }

    private async void GateRetry_Click(object sender, RoutedEventArgs e)
    {
        if (_visit is not { IsCancellationRequested: false } visit) return;
        await _gate.EvaluateAsync(visit.Token);
    }

    private void ListRetry_Click(object sender, RoutedEventArgs e) => _ = ViewModel.RetryAsync();

    private void LoadMore_Click(object sender, RoutedEventArgs e) => _ = ViewModel.LoadMoreAsync();

    private void Filter_Toggled(object sender, RoutedEventArgs e)
    {
        // Pressing the pressed filter keeps it (Render presses it again); Render itself sets IsChecked without choosing.
        if (_syncingFilters || sender is not ToggleButton { Tag: string filter }) return;
        _ = ViewModel.SetFilterAsync(filter);
        Render();
    }

    private void IssuesList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is IssueReport report)
            OpenReport(report);
    }

    /// <summary>Opens one issue. The detail page arrives with the next work item; until then a row does nothing.</summary>
    partial void OpenReport(IssueReport report);

    private void IssuesList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not IssueReport report || args.ItemContainer is not ListViewItem container) return;
        if (container.ContentTemplateRoot is IssueRowView row)
        {
            row.Show(report, args.ItemIndex, ViewModel.Rows.Count);
            AutomationProperties.SetName(container, row.SpokenName);
            _accessibility?.ApplySaved(row);
        }
    }

    private void RefreshRows()
    {
        for (var index = 0; index < ViewModel.Rows.Count; index++)
            if (IssuesList.ContainerFromIndex(index) is ListViewItem { ContentTemplateRoot: IssueRowView row } container)
            {
                row.Show(ViewModel.Rows[index], index, ViewModel.Rows.Count);
                AutomationProperties.SetName(container, row.SpokenName);
            }
    }

    private void Render()
    {
        if (TitleRow == null) return;
        var open = _gate.State == IssuesGateState.Open;
        TitleRow.Visibility = SubtitleText.Visibility = FilterGroup.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        GateLoadingText.Visibility = _gate.State is IssuesGateState.Loading or IssuesGateState.Closed ? Visibility.Visible : Visibility.Collapsed;
        GateErrorPanel.Visibility = _gate.State == IssuesGateState.Failed ? Visibility.Visible : Visibility.Collapsed;
        if (_gate.State == IssuesGateState.Failed) GateErrorText.Text = IssuesPageGate.ErrorText(_gate.Error);

        _syncingFilters = true;
        foreach (var button in FilterButtons)
        {
            var pressed = (string)button.Tag == ViewModel.Filter;
            button.IsChecked = pressed;
            button.Background = pressed ? IssueUi.Resource("SecondaryBackgroundBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.Foreground = IssueUi.Resource(pressed ? "SecondaryForegroundBrush" : "PrimaryTextBrush");
        }
        _syncingFilters = false;

        LoadingSkeleton.Visibility = open && ViewModel.IsLoading ? Visibility.Visible : Visibility.Collapsed;
        ErrorCard.Visibility = open && ViewModel.LoadFailed ? Visibility.Visible : Visibility.Collapsed;
        EmptyCard.Visibility = open && ViewModel.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitleText.Text = AppStrings.Get(ViewModel.EmptyTitleKey);
        EmptyDetailText.Visibility = ViewModel.ShowsEmptyDetail ? Visibility.Visible : Visibility.Collapsed;
        IssuesList.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        GateContent.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        LoadMoreButton.Visibility = open && ViewModel.HasMore && ViewModel.Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LoadMoreButton.IsEnabled = !ViewModel.IsLoadingMore;
        LoadMoreText.Text = AppStrings.Get(ViewModel.IsLoadingMore ? "web.issues.list.loadingMore" : "web.issues.list.loadMore");
    }

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        if (width <= 0) return;
        // mx-auto max-w-4xl px-4 py-8 sm:px-6 inside the shell's 16/32px vertical gutter. The list spans the page so its
        // scrollbar sits at the window edge; the column and its gutters are the list's padding (as Notifications, PR #383).
        var viewport = WebUiViewport.Width(this, width);
        var gutter = viewport >= 640 ? 24 : 16;
        var column = Math.Min(width, 896);
        var side = (width - column) / 2 + gutter;
        var vertical = viewport >= 1024 ? 64 : 48;
        GateColumn.Margin = IssuesList.Padding = new Thickness(side, vertical, side, vertical);
        ListHeader.Width = Math.Max(0, column - 2 * gutter);
        // sm: the flag grows to h-7 and the heading to text-3xl. Two headings keep their own text-size baselines.
        var small = viewport < 640;
        TitleIcon.Content = WebUiIcon.Create("flag", small ? 24 : 28, IssueUi.Resource("PrimaryTextBrush"));
        TitleText.Visibility = small ? Visibility.Visible : Visibility.Collapsed;
        TitleTextLarge.Visibility = small ? Visibility.Collapsed : Visibility.Visible;
    }
}

