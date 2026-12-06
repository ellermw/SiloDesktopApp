using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using U = SiloPlayer.Controls.AdminSettingsUi;
using static SiloPlayer.Views.Admin.LogsNativeUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminIssuesPage : Page, IAdminPageSuspension, IAdminGutterScrollPage
{
    private static readonly string[] Statuses = ["open", "resolved", "dismissed"];
    private readonly AdminIssuesApi _api = App.Services.GetRequiredService<AdminIssuesApi>();
    private readonly AdminIssueCountStore _counts = App.Services.GetRequiredService<AdminIssueCountStore>();
    private readonly AdminIssueSettingsAvailability _settingsAvailability = App.Services.GetRequiredService<AdminIssueSettingsAvailability>();
    private readonly AdminMonitorAuthority _authority = App.Services.GetRequiredService<AdminMonitorAuthority>();
    private readonly AccessibilityService? _accessibility = App.Services.GetService<AccessibilityService>();
    private readonly StackPanel _body = Stack(16);
    private readonly LogsWrapPanel _tabs = new() { Spacing = 4, RowSpacing = 4 };
    private readonly StackPanel _results = Stack(12);
    private readonly TextBlock _filterLabel = Text("", 12);
    private readonly ScrollViewer _scroll = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollMode = ScrollMode.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };
    private readonly TextBox _search = new() { MinWidth = 0, MaxWidth = 384, MinHeight = 32, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _settings = Button(T("page.settingsLink"), "AdminIssuesSettings", icon: "settings-2");
    private readonly Button _refresh = Button(T("queue.refresh"), "AdminIssuesRefresh", "GhostButtonStyle", "refresh-cw");
    private readonly ComboBox _category = U.Select(T("queue.categoryLabel"), "AdminIssuesCategory",
        new[] { ("", T("queue.allCategories")) }.Concat(IssuesApi.Categories.Select(key => (key, IssueText.CategoryLabel(key)))));
    private readonly Border _disabled;
    private readonly Border _titleFilter;
    private readonly LogsWrapPanel _filters;
    private AdminRouteRequest _request = new(AdminRoute.IssueQueue);
    private AdminAuthorityLifetime? _lifetime;
    private AdminIssueQueue? _queue;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _debounce;
    private string? _catalogTitle;
    private bool _syncing;
    private bool _refreshing;

    public FrameworkElement ScrollContent => _body;
    public AdminIssueQueue? Queue => _queue;

    public AdminIssuesPage()
    {
        InitializeComponent();
        AutomationProperties.SetAutomationId(this, "AdminIssuesPage");
        AutomationProperties.SetAutomationId(_body, "AdminIssuesBody");
        AutomationProperties.SetAutomationId(_results, "AdminIssuesResults");
        AutomationProperties.SetName(_results, T("queue.listLabel"));
        AutomationProperties.SetName(_tabs, T("queue.tabsLabel"));
        AutomationProperties.SetAutomationId(_search, "AdminIssuesSearch");
        AutomationProperties.SetName(_search, T("queue.searchLabel"));
        _search.PlaceholderText = T("queue.searchPlaceholder");
        _category.Height = double.NaN;
        _category.Width = double.NaN;
        _category.MinWidth = 166;
        _category.SelectedIndex = 0;
        _disabled = WithId(Panel(new TextBlock(), 8, 12, border: true), "AdminIssuesDisabled");
        var clear = Button("", "AdminIssuesClearTitle", "GhostButtonStyle", "x");
        AutomationProperties.SetName(clear, T("queue.clearTitleFilter"));
        clear.Click += async (_, _) =>
        {
            if (_queue is not { } queue) return;
            ReplaceLocation("content_id", null);
            await queue.SetFilterAsync(queue.Filter with { ContentId = null });
        };
        var chip = new Grid { ColumnSpacing = 4, MaxWidth = 340 };
        chip.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        chip.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        chip.Children.Add(_filterLabel);
        Grid.SetColumn(clear, 1);
        chip.Children.Add(clear);
        _titleFilter = WithId(Panel(chip, 12, 4, border: true), "AdminIssuesTitleFilter");
        _settings.Click += (_, _) => AdminShellPage.Open(new(AdminRoute.IssueSettings));
        _refresh.Click += async (_, _) => await RefreshQueueAsync();
        _category.SelectionChanged += async (_, _) =>
        {
            if (!_syncing && _queue is { } queue)
                await queue.SetFilterAsync(queue.Filter with { Category = AdminIssueQueue.NonEmpty(Selected(_category)) });
        };
        _filters = new LogsWrapPanel { Spacing = 8, RowSpacing = 8, TrailingActions = _refresh,
            Children = { _search, _category, _titleFilter, _refresh } };
        _filters.SizeChanged += (_, e) => _search.Width = Math.Min(384, Math.Max(0, e.NewSize.Width));
        _body.Padding = new(0, 0, 0, 32);
        _body.Children.Add(Header(T("page.title"), T("page.subtitle"), _settings));
        _body.Children.Add(_disabled);
        _body.Children.Add(_tabs);
        _body.Children.Add(_filters);
        _body.Children.Add(_results);
        _scroll.Content = _body;
        var root = new Grid { Children = { _scroll } };
        InitializeIssueSheet(root);
        Content = root;
        Loaded += async (_, _) => await ActivateAsync();
        Unloaded += (_, _) => SuspendAdminPage();
        RenderSettingsLinks();
        RenderCounts();
        RenderQueue();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is AdminRouteRequest request) _request = request;
    }

    private async Task ActivateAsync()
    {
        if (_lifetime != null || !_authority.IsAvailable || !IsLoaded) return;
        var lifetime = _lifetime = new(_authority);
        lifetime.Retired += AuthorityRetired;
        try
        {
            var owner = lifetime.Open();
            var queue = _queue = new(_api, owner, _request, _counts);
            queue.Changed += RenderQueue;
            _counts.Changed += CountsChanged;
            _settingsAvailability.Changed += SettingsAvailabilityChanged;
            _syncing = true;
            _search.Text = "";
            _category.SelectedIndex = 0;
            _syncing = false;
            _debounce = DispatcherQueue.CreateTimer();
            _debounce.Interval = TimeSpan.FromMilliseconds(300);
            _debounce.IsRepeating = false;
            _debounce.Tick += SearchElapsed;
            _search.TextChanged += SearchEdited;
            RenderSettingsLinks();
            RenderCounts();
            await Task.WhenAll(queue.RefreshAsync(), ReadCountsAsync(owner, force: false), ReadCatalogTitleAsync(queue, owner));
        }
        catch (OperationCanceledException) { }
    }

    private void AuthorityRetired() => DispatcherQueue.TryEnqueue(async () =>
    {
        SuspendAdminPage();
        await ActivateAsync();
    });

    private void CountsChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_queue != null) RenderCounts();
    });

    private void SettingsAvailabilityChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_queue != null) RenderSettingsLinks();
    });

    private void SearchEdited(object sender, TextChangedEventArgs args)
    {
        _debounce?.Stop();
        _debounce?.Start();
    }

    private async void SearchElapsed(Microsoft.UI.Dispatching.DispatcherQueueTimer timer, object args)
    {
        if (_queue is { } queue)
            await queue.SetFilterAsync(queue.Filter with { Search = AdminIssueQueue.NonEmpty(_search.Text.Trim()) });
    }

    private async Task ReadCatalogTitleAsync(AdminIssueQueue queue, MonitorAuthorityLease owner)
    {
        if (queue.Filter.ContentId is not { } id || App.Services.GetService<CatalogApi>() is not { } catalog) return;
        try
        {
            var item = await catalog.GetItemDetailAsync(id, owner.Token);
            if (owner.IsCurrent && ReferenceEquals(_queue, queue) && queue.Filter.ContentId == id)
            {
                _catalogTitle = IssueText.TargetName(IssueText.TargetOfItem(item, item.Type is "season" or "episode" ? item.Type : "movie"));
                RenderTitleFilter(queue);
            }
        }
        catch (Exception) { } // A missing title still has an identifiable filter chip.
    }

    private async Task ReadCountsAsync(MonitorAuthorityLease owner, bool force)
    {
        try { await _counts.GetAsync(owner, force); }
        catch (Exception) { } // The queue can be read even when counts are unavailable.
    }

    private async Task RefreshQueueAsync()
    {
        if (_refreshing || _queue is not { } queue || _lifetime?.Owner is not { } owner) return;
        _refreshing = true;
        _refresh.IsEnabled = false;
        var content = _refresh.Content;
        var busy = Inline();
        busy.Children.Add(new ProgressRing { Width = 16, Height = 16, IsActive = true });
        busy.Children.Add(Text(T("queue.refresh")));
        _refresh.Content = busy;
        try { await Task.WhenAll(queue.RefreshAsync(), ReadCountsAsync(owner, force: true)); }
        finally
        {
            _refresh.Content = content;
            if (ReferenceEquals(queue, _queue))
            {
                _refreshing = false;
                _refresh.IsEnabled = true;
            }
        }
    }

    private void ReplaceLocation(string key, string? value)
    {
        _request = _request.WithQuery(key, value);
        AdminShellPage.TryReplace(this, _request);
    }

    private void RenderCounts()
    {
        var counts = _counts.Snapshot;
        _disabled.Visibility = Visible(counts?.Enabled == false);
        _tabs.Children.Clear();
        var status = _queue?.Filter.Status ?? AdminIssueQueue.StatusOf(_request.Get("status"));
        foreach (var key in Statuses)
        {
            var label = IssueText.StatusLabel(key);
            var selected = key == status;
            var tab = Button(label, "AdminIssuesTab_" + key, selected ? "OutlineButtonStyle" : "GhostButtonStyle");
            if (counts != null)
            {
                var count = key switch { "open" => counts.Open, "resolved" => counts.Resolved, _ => counts.Dismissed };
                var content = Inline(6);
                content.Children.Add(Text(label));
                content.Children.Add(Pill(AdminText.FormatNumber(count), filled: key == "open" && count > 0));
                tab.Content = content;
                AutomationProperties.SetName(tab, label + " " + AdminText.FormatNumber(count));
            }
            AutomationProperties.SetItemStatus(tab, selected ? label : "");
            tab.Click += async (_, _) =>
            {
                if (_queue is not { } queue || queue.Filter.Status == key) return;
                ReplaceLocation("status", key == "open" ? null : key);
                var read = queue.SetFilterAsync(queue.Filter with { Status = key });
                RenderCounts();
                if (_tabs.Children.OfType<Button>().FirstOrDefault(button => AutomationProperties.GetAutomationId(button) == "AdminIssuesTab_" + key) is { } current)
                    current.Focus(FocusState.Programmatic);
                await read;
            };
            _tabs.Children.Add(tab);
        }
        _accessibility?.ApplySaved(_tabs);
    }

    private void RenderSettingsLinks()
    {
        _settings.IsEnabled = AdminShellPage.CanOpen(new(AdminRoute.IssueSettings));
        var notice = DisabledText(_settings.IsEnabled);
        _disabled.Child = notice;
        _accessibility?.ApplySaved(notice);
    }

    private static TextBlock DisabledText(bool canOpenSettings)
    {
        var text = Text("", 13);
        var message = T("queue.disabled");
        var start = message.IndexOf("<link>", StringComparison.Ordinal);
        var end = message.IndexOf("</link>", StringComparison.Ordinal);
        if (start < 0 || end < start) { text.Text = message; return text; }
        if (!canOpenSettings)
        {
            text.Text = message.Remove(end, 7).Remove(start, 6);
            return text;
        }
        text.Inlines.Add(new Run { Text = message[..start] });
        var link = new Hyperlink { Inlines = { new Run { Text = message[(start + 6)..end] } } };
        link.Click += (_, _) => AdminShellPage.Open(new(AdminRoute.IssueSettings));
        text.Inlines.Add(link);
        text.Inlines.Add(new Run { Text = message[(end + 7)..] });
        return text;
    }

    private void RenderTitleFilter(AdminIssueQueue? queue)
    {
        var visibility = Visible(queue?.Filter.ContentId != null);
        var label = (queue?.TitleFilterName() ?? _catalogTitle) is { } title
            ? T("queue.titleFilter", new { title }) : T("queue.titleFilterUnknown");
        if (_titleFilter.Visibility == visibility && _filterLabel.Text == label) return;
        _filterLabel.Text = label;
        _titleFilter.Visibility = visibility;
        _filters.InvalidateMeasure();
    }

    private void RenderQueue()
    {
        _queueButtons.Clear();
        _results.Children.Clear();
        var queue = _queue;
        RenderTitleFilter(queue);
        if (queue == null || queue is { Loading: true, Rows.Count: 0 })
        {
            var skeletons = Stack(8);
            for (var index = 0; index < 4; index++) skeletons.Children.Add(U.Skeleton(60));
            _results.Children.Add(WithId(skeletons, "AdminIssuesLoading"));
        }
        else if (queue.Rows.Count == 0)
        {
            var empty = Stack(8);
            var title = Text(T(queue.Error != null ? "queue.loadFailed" : queue.Filtered ? "queue.noMatches" : "queue.allClear"), 16);
            title.FontWeight = FontWeights.SemiBold;
            empty.Children.Add(title);
            var description = queue.Error ?? T(queue.Filtered ? "queue.noMatchesDetail" : "queue.empty." + queue.Filter.Status);
            if (description.Length > 0) empty.Children.Add(Text(description, 14, true));
            if (queue.Error != null)
            {
                var retry = Button(AppStrings.Get("common.tryAgain"), "AdminIssuesRetry");
                retry.Click += async (_, _) => await queue.RefreshAsync();
                empty.Children.Add(retry);
            }
            _results.Children.Add(WithId(Panel(empty, 10, 24, border: true), "AdminIssuesEmpty"));
        }
        else
        {
            var rows = Stack();
            rows.Opacity = queue.Loading ? .6 : 1;
            foreach (var issue in queue.Rows) rows.Children.Add(QueueRow(issue));
            _results.Children.Add(Panel(rows, 10, 0, border: true));
            if (queue.Error is { } error)
            {
                var text = Text(error, 13);
                text.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive);
                AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
                _results.Children.Add(WithId(text, "AdminIssuesMoreError"));
            }
            if (queue.NextCursor != null)
            {
                var more = Button(T(queue.LoadingMore ? "queue.loadingMore" : "queue.loadMore"), "AdminIssuesMore");
                more.IsEnabled = !queue.LoadingMore;
                more.Click += async (_, _) => await queue.MoreAsync();
                _results.Children.Add(more);
            }
        }
        _accessibility?.ApplySaved(_results);
    }

    /// <summary>
    /// <c>QueueRow</c> (official #5910): a poster, the title with its year and season or episode, the newest report's first line,
    /// version, report count and relative time; the category and tracker badges sit to the right once the row is wide enough and
    /// under the line when it is not. There is no status badge: the tabs already filter by status.
    /// </summary>
    private Button QueueRow(AdminIssue row)
    {
        var target = AdminIssueQueue.ViewerTarget(row.Target);
        var body = Stack(4);
        var heading = new LogsWrapPanel { Spacing = 8, RowSpacing = 0 };
        var title = Text(AdminIssueSummary.TitleWithYear(row.Target));
        title.FontWeight = FontWeights.SemiBold;
        title.TextReadingOrder = TextReadingOrder.DetectFromContent;
        heading.Children.Add(title);
        if (IssueText.TargetDetail(target) is { } detail)
        {
            var line = Text(detail, 12, true);
            line.TextReadingOrder = TextReadingOrder.DetectFromContent;
            heading.Children.Add(line);
        }
        body.Children.Add(heading);
        if (row.LatestDescription?.Trim() is { Length: > 0 } words)
        {
            var preview = Text(string.Join(' ', words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), 12, true);
            preview.TextWrapping = TextWrapping.NoWrap;
            preview.TextTrimming = TextTrimming.CharacterEllipsis;
            preview.TextReadingOrder = TextReadingOrder.DetectFromContent;
            preview.LineHeight = 16;
            body.Children.Add(WithId(preview, "AdminIssuePreview_" + row.Id));
        }
        var meta = new LogsWrapPanel { Spacing = 10, RowSpacing = 4, CenterItemsVertically = true };
        var inlineBadges = new LogsWrapPanel { Spacing = 8, RowSpacing = 4, CenterItemsVertically = true };
        inlineBadges.Children.Add(IssueUi.CategoryBadge(row.Category));
        if (TrackerPill(row.Tracker.State) is { } inlineTracker) inlineBadges.Children.Add(inlineTracker);
        meta.Children.Add(inlineBadges);
        if (AdminIssueQueue.HasVersion(row)) meta.Children.Add(Text(AdminIssueQueue.VersionLabel(row.Version), 12, true));
        meta.Children.Add(Text(T("queue.reportCount", new { count = row.ReportCount }), 12, true));
        if (DashboardFormat.RelativeTime(row.UpdatedAt, DateTimeOffset.UtcNow) is { } time)
        {
            var when = Text(time, 12, true);
            ToolTipService.SetToolTip(when, IssueUi.MediumDateTime(row.UpdatedAt));
            meta.Children.Add(when);
        }
        body.Children.Add(meta);
        var badges = Stack(4);
        badges.HorizontalAlignment = HorizontalAlignment.Right;
        badges.VerticalAlignment = VerticalAlignment.Center;
        var category = IssueUi.CategoryBadge(row.Category);
        category.HorizontalAlignment = HorizontalAlignment.Right;
        badges.Children.Add(category);
        if (TrackerPill(row.Tracker.State) is { } tracker) badges.Children.Add(tracker);
        var chevron = IssueUi.Icon("chevron-right", 16, Brush("SecondaryTextBrush"));
        chevron.Opacity = .6;
        chevron.VerticalAlignment = VerticalAlignment.Center;
        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var poster = IssuePoster(row.PosterUrl, row.Target.Kind, 40);
        poster.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(poster);
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);
        Grid.SetColumn(badges, 2);
        grid.Children.Add(badges);
        Grid.SetColumn(chevron, 3);
        grid.Children.Add(chevron);
        void Layout(double width)
        {
            var wide = width >= 560 * (_accessibility?.TextScaleFactor ?? 1);
            badges.Visibility = Visible(wide);
            inlineBadges.Visibility = Visible(!wide);
            badges.MaxWidth = Math.Max(100, width * .35);
        }
        Layout(0);
        grid.SizeChanged += (_, e) => Layout(e.NewSize.Width);
        var button = Button("", "AdminIssueRow_" + row.Id, "GhostButtonStyle");
        button.Content = grid;
        button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new(16, 12, 16, 12);
        button.BorderThickness = new(0, 0, 0, 1);
        button.BorderBrush = Brush("BorderBrush");
        AutomationProperties.SetName(button, IssueText.TargetName(target));
        button.Click += (_, _) => OpenIssueSheet(row, button);
        _queueButtons[row.Id] = button;
        return button;
    }

    private static Border? TrackerPill(string state) => state is "" or "none" ? null :
        Pill(TrackerLabel(state), error: state is "failed" or "unsupported");

    private static string TrackerLabel(string state) =>
        T("tracker.state." + (state is "pending" or "sent" or "unsupported" or "failed" or "detached" ? state : "none"));

    private static Border Pill(string label, bool filled = false, bool error = false)
    {
        var text = Text(label, 11);
        if (filled) text.Foreground = Brush("AccentForegroundBrush");
        if (error) text.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive);
        return new Border
        {
            Child = text, CornerRadius = new(6), Padding = new(6, 1, 6, 1),
            BorderBrush = error ? text.Foreground : Brush("BorderBrush"), BorderThickness = new(filled ? 0 : 1),
            Background = filled ? Brush("PrimaryTextBrush") : null, HorizontalAlignment = HorizontalAlignment.Right,
        };
    }

    public void SuspendAdminPage()
    {
        CloseIssueSheet();
        _debounce?.Stop();
        if (_debounce != null) _debounce.Tick -= SearchElapsed;
        _debounce = null;
        _search.TextChanged -= SearchEdited;
        if (_queue != null)
        {
            _counts.Changed -= CountsChanged;
            _settingsAvailability.Changed -= SettingsAvailabilityChanged;
            _queue.Changed -= RenderQueue;
            _queue.Dispose();
            _queue = null;
        }
        _lifetime?.Dispose();
        _lifetime = null;
        _catalogTitle = null;
        _posters.Clear();
        _refreshing = false;
        _refresh.IsEnabled = true;
        _results.Children.Clear();
    }

    partial void InitializeIssueSheet(Grid root);
    partial void OpenIssueSheet(AdminIssue row, Button opener);
    partial void CloseIssueSheet();
    private static string T(string key, object? values = null) => AdminIssuesText.T("web.admin.issues." + key, values);
    private static Visibility Visible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    private static TElement WithId<TElement>(TElement element, string id) where TElement : FrameworkElement
    {
        AutomationProperties.SetAutomationId(element, id);
        return element;
    }
}
