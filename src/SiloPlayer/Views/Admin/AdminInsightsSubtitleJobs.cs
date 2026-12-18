using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using A = SiloPlayer.Controls.AdminMonitorUi;
using P = SiloPlayer.Core.Services.Admin.AdminSubtitleJobsPresentation;

namespace SiloPlayer.Views.Admin;

internal sealed class AdminInsightsSubtitleJobs : IDisposable
{
    private readonly ServerActivityStore _store;
    private readonly Border _view = new()
    {
        Background = A.Solid(A.Surface, 0.72), BorderBrush = A.Solid(A.Border, 0.72),
        BorderThickness = new(1), CornerRadius = new(16), Visibility = Visibility.Collapsed,
    };
    private readonly Button _toggle;
    private readonly TextBlock _title = A.Text("", 14, A.Foreground, FontWeights.SemiBold, trim: false);
    private readonly ContentControl _count = new() { IsTabStop = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly ContentControl _chevron = new() { IsTabStop = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _details = new();
    private readonly StackPanel _queue = new();
    private readonly StackPanel _history = new();
    private readonly Border _historySection;
    private readonly TextBlock _historyTitle = A.Text("", 14, A.Foreground, FontWeights.SemiBold, trim: false);
    private readonly ComboBox _periodPicker = new() { MinHeight = 30 };
    private readonly DispatcherQueueTimer _queuePoll;
    private readonly DispatcherQueueTimer _historyPoll;
    private readonly IDisposable _demand;
    private readonly IDisposable _localization;
    private readonly List<string> _cursors = [];
    private AdminSubtitleJobsSnapshot _snapshot = AdminSubtitleJobsSnapshot.Empty;
    private AdminSubtitleJobPeriod _period;
    private AdminSubtitleJobPage? _page;
    private AdminSubtitleJobHistory? _report;
    private CancellationTokenSource? _pageRequest;
    private CancellationTokenSource? _historyRequest;
    private bool _pageFailed;
    private bool _historyFailed;
    private bool _expanded;
    private bool _disposed;
    private XamlRoot? _host;

    public FrameworkElement View => _view;

    public AdminInsightsSubtitleJobs(ServerActivityStore store, Action<bool> expand)
    {
        _store = store;
        var label = new LogsWrapPanel { Spacing = 10, CenterItemsVertically = true };
        label.Children.Add(A.Icon("captions", 16, A.Muted));
        label.Children.Add(_title);
        label.Children.Add(_count);
        var header = new Grid
        {
            ColumnDefinitions = { new() { Width = new(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } },
            ColumnSpacing = 8, Children = { label, _chevron },
        };
        Grid.SetColumn(_chevron, 1);
        _toggle = A.Plain(header, padding: new(16, 12, 16, 12));
        _toggle.HorizontalAlignment = HorizontalAlignment.Stretch;
        _toggle.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _toggle.Click += (_, _) => expand(!_expanded);
        AutomationProperties.SetHeadingLevel(_toggle, AutomationHeadingLevel.Level2);
        AutomationProperties.SetAutomationId(_toggle, "AdminSubtitleJobsToggle");
        AutomationProperties.SetAutomationId(_view, "AdminSubtitleJobsPanel");

        var historyHeader = new LogsWrapPanel
        {
            Margin = new(16, 12, 16, 8), Spacing = 8, CenterItemsVertically = true, TrailingActions = _periodPicker,
        };
        historyHeader.Children.Add(_historyTitle);
        historyHeader.Children.Add(_periodPicker);
        AutomationProperties.SetHeadingLevel(_historyTitle, AutomationHeadingLevel.Level3);
        AutomationProperties.SetAutomationId(_periodPicker, "AdminSubtitleJobsPeriod");
        _periodPicker.SelectionChanged += OnPeriodChanged;
        _historySection = Divider(new StackPanel { Children = { historyHeader, _history } });
        _details.Children.Add(_queue);
        _details.Children.Add(_historySection);
        _view.Child = new StackPanel { Children = { _toggle, _details } };
        AutomationProperties.SetAutomationId(_details, "AdminSubtitleJobsDetails");
        _view.Loaded += (_, _) =>
        {
            if (_host != null) _host.Changed -= OnHostChanged;
            _host = _view.XamlRoot;
            if (_host != null) _host.Changed += OnHostChanged;
            if (_expanded) Reveal();
        };

        _queuePoll = _view.DispatcherQueue.CreateTimer();
        _queuePoll.IsRepeating = false;
        _queuePoll.Tick += (_, _) => _ = ReadPageAsync();
        _historyPoll = _view.DispatcherQueue.CreateTimer();
        _historyPoll.IsRepeating = false;
        _historyPoll.Interval = TimeSpan.FromMinutes(1);
        _historyPoll.Tick += (_, _) => _ = ReadHistoryAsync();
        _localization = AppLocalization.Register(_view, Localize);
        Localize();
        _store.Changed += OnStoreChanged;
        _demand = _store.AcquireReads();
        ApplySnapshot(_store.Current.SubtitleJobs);
    }

    public void SetExpanded(bool expanded)
    {
        if (_expanded == expanded) return;
        _expanded = expanded;
        var peer = FrameworkElementAutomationPeer.FromElement(_toggle);
        peer?.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
            expanded ? ExpandCollapseState.Collapsed : ExpandCollapseState.Expanded,
            expanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);
        if (!expanded) ClearDetails();
        Render();
        if (!expanded) return;
        Reveal();
        _ = ReadHistoryAsync();
    }

    private void Reveal() => _view.DispatcherQueue.TryEnqueue(() =>
    {
        if (!_disposed && _expanded && _toggle.IsLoaded)
            _toggle.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
    });

    private void OnStoreChanged(ServerActivitySnapshot change)
    {
        if (ReferenceEquals(change.SubtitleJobs, _snapshot)) return;
        _view.DispatcherQueue.TryEnqueue(() =>
        {
            if (!_disposed) ApplySnapshot(_store.Current.SubtitleJobs);
        });
    }

    private void ApplySnapshot(AdminSubtitleJobsSnapshot snapshot)
    {
        if (ReferenceEquals(_snapshot, snapshot)) return;
        var previous = _snapshot;
        _snapshot = snapshot;
        if (previous.Grant != snapshot.Grant || (!snapshot.Available && previous.Available)) ClearDetails();
        Render();
        if (!CanRead) return;
        // A one-shot history tick can land during a first-page retry. Once
        // the queue settles, restart that read even if the last report failed.
        if (!_historyPoll.IsRunning) _ = ReadHistoryAsync();
        if (previous.QueueRevision != snapshot.QueueRevision) _ = ReadPageAsync(restart: true);
    }

    private bool CanRead => !_disposed && _expanded && _snapshot.Available && !_snapshot.Loading;
    private bool HostVisible => _host?.IsHostVisible != false && App.MainWindowInstance?.Visible != false;

    private void OnHostChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (!HostVisible)
        {
            _queuePoll.Stop();
            _historyPoll.Stop();
            return;
        }
        if (CanRead && !_queuePoll.IsRunning) _ = ReadPageAsync();
        if (CanRead && !_historyPoll.IsRunning) _ = ReadHistoryAsync();
    }

    public async Task RefreshAsync()
    {
        await _store.RefreshSubtitleJobsAsync();
        if (_disposed) return;
        ApplySnapshot(_store.Current.SubtitleJobs);
        await Task.WhenAll(ReadPageAsync(), ReadHistoryAsync());
    }

    private void ChangePage(string? next)
    {
        if (!CanRead) return;
        if (next == null) _cursors.RemoveAt(_cursors.Count - 1);
        else _cursors.Add(next);
        _page = null;
        _pageFailed = false;
        Cancel(ref _pageRequest);
        // The count and accessible name are scoped to the first page.
        Render();
        _ = ReadPageAsync();
    }

    private async Task ReadPageAsync(bool restart = false)
    {
        if (!CanRead || !HostVisible || _cursors.Count == 0) return;
        if (restart) Cancel(ref _pageRequest);
        if (_pageRequest != null) return;
        _queuePoll.Stop();
        using var request = _pageRequest = new();
        var grant = _snapshot.Grant;
        RenderQueue();
        try
        {
            var page = await _store.ReadSubtitleJobsPageAsync(grant, _cursors[^1], request.Token);
            if (!Current(request, _pageRequest, grant)) return;
            _page = page;
            _pageFailed = false;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested || !Current(request, _pageRequest, grant)) { }
        catch (Exception) { if (Current(request, _pageRequest, grant)) _pageFailed = true; }
        finally
        {
            if (ReferenceEquals(request, _pageRequest))
            {
                _pageRequest = null;
                if (CurrentGrant(grant))
                {
                    RenderQueue();
                    _queuePoll.Interval = TimeSpan.FromSeconds(_page?.Items.Count > 0 ? 5 : 30);
                    if (HostVisible) _queuePoll.Start();
                }
            }
        }
    }

    private async Task ReadHistoryAsync()
    {
        if (!CanRead || !HostVisible || _historyRequest != null) return;
        _historyPoll.Stop();
        using var request = _historyRequest = new();
        var grant = _snapshot.Grant;
        try
        {
            var history = await _store.ReadSubtitleJobsHistoryAsync(grant, _period, request.Token);
            if (!Current(request, _historyRequest, grant)) return;
            _report = history;
            _historyFailed = false;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested || !Current(request, _historyRequest, grant)) { }
        catch (Exception) { if (Current(request, _historyRequest, grant)) _historyFailed = true; }
        finally
        {
            if (ReferenceEquals(request, _historyRequest))
            {
                _historyRequest = null;
                if (CurrentGrant(grant))
                {
                    RenderHistory();
                    if (HostVisible) _historyPoll.Start();
                }
            }
        }
    }

    private bool Current(CancellationTokenSource request, CancellationTokenSource? active, long grant) =>
        ReferenceEquals(request, active) && !request.IsCancellationRequested && CurrentGrant(grant);

    private bool CurrentGrant(long grant) => CanRead &&
        _store.Current.SubtitleJobs is { Available: true } current && current.Grant == grant;

    private void OnPeriodChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_periodPicker.SelectedIndex is < 0 or > 2 || (int)_period == _periodPicker.SelectedIndex) return;
        _period = (AdminSubtitleJobPeriod)_periodPicker.SelectedIndex;
        Cancel(ref _historyRequest);
        _report = null;
        _historyFailed = false;
        RenderHistory();
        _ = ReadHistoryAsync();
    }

    private void Localize()
    {
        _title.Text = P.Text("title");
        _historyTitle.Text = P.Text("recent");
        AutomationProperties.SetName(_periodPicker, P.Text("period"));
        _periodPicker.ItemsSource = new[] { P.Text("day"), P.Text("week"), P.Text("month") };
        _periodPicker.SelectedIndex = (int)_period;
        Render();
    }

    private void Render()
    {
        _view.Visibility = _expanded || _snapshot.Available ? Visibility.Visible : Visibility.Collapsed;
        _details.Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed;
        _historySection.Visibility = CanRead ? Visibility.Visible : Visibility.Collapsed;
        var count = _cursors.Count == 0 ? _snapshot.FirstPage?.Total : null;
        var countText = count is { } total ? P.Number(total) : null;
        _count.Content = countText == null ? null : AdminSubtitleJobRow.Badge(countText);
        AutomationProperties.SetName(_toggle, countText == null ? _title.Text : $"{_title.Text} {countText}");
        AutomationProperties.SetItemStatus(_toggle, _expanded ? "expanded" : "collapsed");
        _chevron.Content = A.Icon(_expanded ? "chevron-up" : "chevron-down", 16, A.Muted);
        RenderQueue();
        RenderHistory();
    }

    private void RenderQueue()
    {
        var focus = AutoscanUi.FocusedIdIn(_view.XamlRoot, _queue);
        _queue.Children.Clear();
        if (!_expanded) return;
        var page = _cursors.Count == 0 ? _snapshot.FirstPage : _page;
        if (_snapshot.Loading || (_pageRequest != null && page == null))
        {
            var busy = A.Spinner(20, A.Muted);
            busy.Margin = new(16);
            AutomationProperties.SetAutomationId(busy, "AdminSubtitleJobsLoading");
            _queue.Children.Add(Divider(busy));
            return;
        }
        if (_snapshot.HasError || !_snapshot.Available || _pageFailed)
            _queue.Children.Add(Divider(Message(P.Text("loadError"), error: true)));
        if (page != null && page.Items.Count == 0)
            _queue.Children.Add(Divider(Message(AppStrings.Get("web.ui.select.noResults", fallback: "No results found"))));
        foreach (var job in page?.Items ?? [])
            _queue.Children.Add(Divider(AdminSubtitleJobRow.Create(job, _store, _snapshot, compact: false)));
        if (_snapshot.Available && (_cursors.Count > 0 || !string.IsNullOrEmpty(page?.Page.NextCursor)))
        {
            var actions = new LogsWrapPanel { Spacing = 8, Margin = new(12) };
            if (_cursors.Count > 0)
                actions.Children.Add(Pager(AppStrings.Get("common.back", fallback: "Back"), "Previous", () => ChangePage(null)));
            if (page?.Page.NextCursor is { Length: > 0 } next)
                actions.Children.Add(Pager(P.Text("more"), "Next", () => ChangePage(next)));
            _queue.Children.Add(Divider(actions));
        }
        AutoscanUi.RestoreFocusById(_view.DispatcherQueue, _queue, focus, () => !_disposed && _expanded);
    }

    private void RenderHistory()
    {
        _history.Children.Clear();
        if (!CanRead) return;
        if (_historyFailed) _history.Children.Add(Message(P.Text("historyError"), error: true));
        if (_report is not { } report) return;
        if (P.IsHistoryEmpty(report))
        {
            _history.Children.Add(Message(P.Text("empty")));
            return;
        }
        var stats = new LogsWrapPanel { Spacing = 24, RowSpacing = 12 };
        stats.Children.Add(Stat("completed", Count(report.Completed)));
        stats.Children.Add(Stat("failed", Count(report.Failed)));
        if (report.Languages.Count > 0)
        {
            var languages = new LogsWrapPanel { Spacing = 16, RowSpacing = 4 };
            foreach (var entry in report.Languages)
                languages.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 4,
                    Children = { A.Text(P.Language(entry.Language), 12, A.Foreground, trim: false), Count(entry.Completed, 12) },
                });
            stats.Children.Add(Stat("languages", languages));
        }
        _history.Children.Add(new Border { Child = stats, Padding = new(16, 12, 16, 12), Background = A.Solid(A.Foreground, 0.035) });
        foreach (var job in report.Recent)
            _history.Children.Add(Divider(AdminSubtitleJobRow.Create(job, _store, _snapshot, compact: false)));
    }

    private static FrameworkElement Stat(string label, UIElement value) =>
        new StackPanel { Spacing = 4, Children = { A.Text(P.Text(label), 12, A.Muted, trim: false), value } };

    private static TextBlock Count(int number, double size = 16) =>
        A.Text(P.Number(number), size, A.Foreground, FontWeights.SemiBold);

    private static Border Divider(UIElement child) => new()
    {
        Child = child, BorderBrush = A.Solid(A.Border, 0.72), BorderThickness = new(0, 1, 0, 0),
    };

    private static FrameworkElement Message(string text, bool error = false)
    {
        var label = A.Text(text, error ? 14 : 12, error ? A.Destructive : A.Muted, trim: false);
        label.Margin = new(16, 10, 16, 12);
        if (error) AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Assertive);
        return label;
    }

    private static Button Pager(string text, string id, Action invoke)
    {
        var button = AdminSubtitleJobRow.Outline(A.Text(text, 12, A.Foreground, FontWeights.Medium), text);
        AutomationProperties.SetAutomationId(button, "AdminSubtitleJobs" + id);
        button.Click += (_, _) => invoke();
        return button;
    }

    private void ClearDetails()
    {
        _queuePoll.Stop();
        _historyPoll.Stop();
        Cancel(ref _pageRequest);
        Cancel(ref _historyRequest);
        _cursors.Clear();
        _page = null;
        _report = null;
        _pageFailed = _historyFailed = false;
    }

    private static void Cancel(ref CancellationTokenSource? request)
    {
        var previous = request;
        request = null;
        previous?.Cancel();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _store.Changed -= OnStoreChanged;
        _localization.Dispose();
        _demand.Dispose();
        if (_host != null) _host.Changed -= OnHostChanged;
        _host = null;
        ClearDetails();
    }
}
