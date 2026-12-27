using System.Collections.ObjectModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using SiloPlayer.Controls.Admin;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using Windows.Foundation;
using A = SiloPlayer.Controls.AdminMonitorUi;
using P = SiloPlayer.Core.Services.Admin.AdminInsightsDownloadsPresentation;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// Insights › Downloads (official <c>DownloadsTab.tsx</c>, 8007b626d): every file the server sent outside a playback session, all of them,
/// those still being sent or those sent at about playback speed. The card and its table are built once and kept: a new filter keeps the rows
/// on screen until its own arrive, a re-read changes the rows that changed, and "Load more" adds the next 50 under the ones shown.
/// </summary>
internal sealed class AdminInsightsDownloadsTab : AdminInsightsTabBase<AdminInsightsDownloadPages>
{
    private readonly Border _card;
    private readonly ContentControl _viewSlot = new() { IsTabStop = false };
    private readonly FrameworkElement _speedNote;
    private readonly StackPanel _skeleton = new() { Spacing = 12 };
    private readonly TextBlock _empty;
    private readonly AdminInsightsDownloadsTable _table = new();
    private readonly ContentControl _errorSlot = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
    private readonly Button _more;
    private readonly CancellationTokenSource _closed = new();
    private AdminInsightsDownloadPages? _pages;
    private AdminInsightsDownloadsView _view = AdminInsightsDownloadsView.All;

    internal AdminInsightsDownloadsTab(AdminInsightsPage page) : base(page)
    {
        var title = I("web.admin.insights.downloads.title");
        var titles = new StackPanel
        {
            Spacing = 2,
            Children = { A.Text(title, 14, A.Foreground, FontWeights.Bold, trim: false), A.Text(I("web.admin.insights.downloads.subtitle"), 12, A.Muted, trim: false) },
        };
        AutomationProperties.SetName(_viewSlot, I("web.admin.insights.downloads.view.label"));
        AutomationProperties.SetAutomationId(_viewSlot, "AdminInsightsDownloadsViews");
        _viewSlot.Content = ViewToggle();
        _speedNote = AdminInsightsUi.Notice(I("web.admin.insights.downloads.playbackSpeedNote"));
        _speedNote.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(_speedNote, "AdminInsightsDownloadsSpeedNote");
        for (var index = 0; index < 5; index++) _skeleton.Children.Add(DashboardUi.Skeleton(48, 8));
        AutomationProperties.SetAutomationId(_skeleton, "AdminInsightsDownloadsSkeleton");
        _empty = A.Text("", 14, A.Muted, trim: false);
        _empty.TextAlignment = TextAlignment.Center;
        _empty.HorizontalAlignment = HorizontalAlignment.Center;
        _empty.Margin = new Thickness(0, 40, 0, 40);
        _empty.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(_empty, "AdminInsightsDownloadsEmpty");
        _table.Visibility = Visibility.Collapsed;
        _errorSlot.Visibility = Visibility.Collapsed;
        _more = A.Outline("");
        _more.HorizontalAlignment = HorizontalAlignment.Center;
        // A disabled button gives its focus away unless told not to, and the page would follow that focus.
        _more.AllowFocusWhenDisabled = true;
        _more.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(_more, "AdminInsightsDownloadsMore");
        _more.Click += async (_, _) => await LoadMoreAsync();
        var content = new StackPanel { Spacing = 16, Children = { _speedNote, _skeleton, _empty, _table, _errorSlot, _more } };
        _card = new Border
        {
            CornerRadius = new CornerRadius(16), Padding = new Thickness(24), Background = A.Solid(A.Surface),
            Child = new StackPanel { Spacing = 24, Children = { new AdminInsightsCardHeader(titles, _viewSlot, centered: false), content } },
        };
    }

    private static string I(string key, params (string, object?)[] values) => AdminInsightsText.T(key, values);

    private bool ActiveOnly => _view == AdminInsightsDownloadsView.Active;
    private bool AtPlaybackSpeedOnly => _view == AdminInsightsDownloadsView.PlaybackSpeed;

    // The route takes no library: a library chosen on another tab stays in the location and is not sent.
    protected override string KeyFor(AdminInsightsFilterState filters)
        => AdminInsightsApi.DownloadsPath(filters.ToWindow(omitLibrary: true), ActiveOnly, AtPlaybackSpeedOnly);

    protected override Task<AdminInsightsDownloadPages> LoadAsync(MonitorAuthorityLease lease, AdminInsightsFilterState filters, bool refresh, CancellationToken ct)
        => CreateLoad(lease, filters, refresh)(ct);

    protected override Func<CancellationToken, Task<AdminInsightsDownloadPages>> CreateLoad(MonitorAuthorityLease lease, AdminInsightsFilterState filters, bool refresh)
    {
        if (CachedResult(KeyFor(filters)) is { } cached) return cached.ReloadAsync;
        var api = Page.Insights;
        var window = filters.ToWindow(omitLibrary: true);
        var (active, atPlaybackSpeed) = (ActiveOnly, AtPlaybackSpeedOnly);
        return ct => AdminInsightsDownloadPages.ReadAsync(
            (cursor, token) => api.GetDownloadsAsync(lease, window, active, atPlaybackSpeed, cursor, token), 1, ct);
    }

    protected override bool ShowsFetching => true;
    protected override bool DrawsRefreshError => true;

    protected override FrameworkElement BuildSkeleton() => Layout(null, Filters);

    protected override FrameworkElement BuildBody(AdminInsightsDownloadPages data, AdminInsightsFilterState filters) => Layout(data, filters);

    protected override FrameworkElement BuildError(Exception error, Action retry)
    {
        _pages = null;
        _speedNote.Visibility = AtPlaybackSpeedOnly ? Visibility.Visible : Visibility.Collapsed;
        _skeleton.Visibility = _empty.Visibility = _table.Visibility = _more.Visibility = Visibility.Collapsed;
        ShowError(AdminInsightsUi.SectionError(error.Message, retry));
        return _card;
    }

    protected override void OnDisposed()
    {
        _closed.Cancel();
        _closed.Dispose();
    }

    private async Task LoadMoreAsync()
    {
        if (_pages is not { HasMore: true, IsLoadingMore: false } pages || !CanPage(pages)) return;
        var more = pages.LoadMoreAsync(_closed.Token);
        Redraw();
        await more;
        Redraw();
    }

    private FrameworkElement Layout(AdminInsightsDownloadPages? pages, AdminInsightsFilterState filters)
    {
        _pages = pages;
        _speedNote.Visibility = AtPlaybackSpeedOnly ? Visibility.Visible : Visibility.Collapsed;
        // The rows kept from another filter stay up while the new ones are read; with none to keep, the placeholder rows show.
        var waiting = pages == null || IsPlaceholder && pages.Rows.Count == 0;
        IReadOnlyList<AdminInsightsDownloadRow> rows = waiting ? [] : P.Rows(pages!.Rows, filters.Tz, DateTimeDisplay.ZonedTimestampFormatter());
        var error = waiting || IsPlaceholder ? null : pages!.MoreError ?? RefreshError;
        _skeleton.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        _empty.Text = P.EmptyText(_view, filters.UserId);
        _empty.Visibility = !waiting && rows.Count == 0 && error == null ? Visibility.Visible : Visibility.Collapsed;
        if (!waiting) _table.Show(rows);
        _table.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (error == null) ShowError(null);
        else
        {
            var nextPage = pages!.MoreError != null;
            ShowError(AdminInsightsUi.SectionError(error.Message, () =>
            {
                if (nextPage) _ = LoadMoreAsync();
                else ReadAgain();
            }, retryEnabled: !IsFetching));
        }
        var loading = pages?.IsLoadingMore == true;
        // "Load more" and its busy wording are the Downloads admin page's strings, as on the official tab.
        var label = AdminPreparedFilesText.T(loading ? "web.admin.downloads.controls.loadingMore" : "web.admin.downloads.controls.loadMore");
        if (AutomationProperties.GetName(_more) != label)
        {
            _more.Content = A.Text(label, 12, A.Foreground, FontWeights.Medium, trim: false);
            AutomationProperties.SetName(_more, label);
        }
        _more.IsEnabled = !loading && !IsPlaceholder && !IsFetching;
        _more.Visibility = !waiting && error == null && pages!.HasMore ? Visibility.Visible : Visibility.Collapsed;
        return _card;
    }

    private void ShowError(FrameworkElement? error)
    {
        _errorSlot.Content = error;
        _errorSlot.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private FrameworkElement ViewToggle()
    {
        var toggle = DashboardUi.Segmented(P.Views.Select(view => (view, P.ViewLabel(view), P.ViewLabel(view))).ToArray(), _view, Choose);
        var buttons = ((StackPanel)((Border)toggle).Child).Children.OfType<Button>().ToArray();
        for (var index = 0; index < buttons.Length; index++)
            AutomationProperties.SetAutomationId(buttons[index], "AdminInsightsDownloadsView_" + P.Views[index]);
        return toggle;
    }

    private void Choose(AdminInsightsDownloadsView view)
    {
        if (view == _view) return;
        _view = view;
        var focus = _viewSlot.XamlRoot != null && FocusManager.GetFocusedElement(_viewSlot.XamlRoot) is Button focused &&
            AutomationProperties.GetAutomationId(focused).StartsWith("AdminInsightsDownloadsView_", StringComparison.Ordinal)
                ? focused.FocusState : FocusState.Unfocused;
        var toggle = (Border)ViewToggle();
        _viewSlot.Content = toggle;
        if (focus != FocusState.Unfocused)
        {
            // A new button takes focus only once a layout pass has put it in the tree.
            _viewSlot.UpdateLayout();
            ((StackPanel)toggle.Child).Children.OfType<Button>().ElementAt(P.Views.ToList().IndexOf(view)).Focus(focus);
        }
        Reload();
    }
}

/// <summary>
/// The downloads table: a header over virtualized rows that share the header's columns. A column's width depends only on the room the
/// table has, never on what is in it, so rows added by "Load more" move nothing already on screen; narrower than its narrowest columns the
/// table scrolls sideways inside its card.
/// </summary>
internal sealed class AdminInsightsDownloadsTable : Grid
{
    // Started, File, Account, App, Sent, Speed, cell padding included: what each column needs, and what it takes when there is room
    // (the text columns' official 16, 12 and 14rem).
    private static readonly double[] Narrowest = [176, 180, 130, 150, 168, 144];
    private static readonly double[] Roomy = [176, 280, 216, 248, 168, 144];

    private readonly ObservableCollection<AdminInsightsDownloadRow> _items = [];
    private readonly ItemsRepeater _rows = new() { Layout = new StackLayout() };
    private readonly StackPanel _content = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Grid _header;
    private readonly HashSet<Grid> _realized = [];
    private double[] _widths = Narrowest;

    internal AdminInsightsDownloadsTable()
    {
        _header = Cells(new[] { "started", "file", "account", "app", "sent", "speed" }
            .Select(column => (UIElement)AdminInsightsTable.HeaderText(AdminInsightsText.T("web.admin.insights.downloads.column." + column))).ToArray());
        _header.Padding = new Thickness(0, 10, 0, 10);
        _rows.ItemTemplate = (DataTemplate)XamlReader.Load(
            "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><ContentControl IsTabStop='False' HorizontalContentAlignment='Stretch'/></DataTemplate>");
        _rows.ItemsSource = _items;
        _rows.ElementPrepared += (_, args) => Fill((ContentControl)args.Element, args.Index);
        _rows.ElementClearing += (_, args) => Empty((ContentControl)args.Element);
        _content.Children.Add(_header);
        _content.Children.Add(_rows);
        Children.Add(new ScrollViewer
        {
            Content = _content, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled, IsTabStop = false,
        });
        AutomationProperties.SetAutomationId(this, "AdminInsightsDownloadsTable");
    }

    /// <summary>Makes the table read as <paramref name="rows"/>, touching only the rows that are new, gone or different.</summary>
    internal void Show(IReadOnlyList<AdminInsightsDownloadRow> rows)
    {
        var shown = _items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        if (!rows.Any(row => shown.Contains(row.Id))) _items.Clear();
        var kept = rows.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        for (var index = _items.Count - 1; index >= 0; index--)
            if (!kept.Contains(_items[index].Id)) _items.RemoveAt(index);
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (index < _items.Count && _items[index].Id == row.Id)
            {
                if (_items[index] != row) _items[index] = row;
                continue;
            }
            for (var later = index + 1; later < _items.Count; later++)
                if (_items[later].Id == row.Id) { _items.RemoveAt(later); break; }
            _items.Insert(index, row);
        }
    }

    protected override Size MeasureOverride(Size available)
    {
        var widths = Widths(available.Width);
        if (!widths.SequenceEqual(_widths) || double.IsNaN(_content.Width))
        {
            _widths = widths;
            _content.Width = widths.Sum();
            Apply(_header);
            foreach (var row in _realized) Apply(row);
        }
        return base.MeasureOverride(available);
    }

    private static double[] Widths(double room)
    {
        var narrowest = Narrowest.Sum();
        var roomy = Roomy.Sum();
        if (!double.IsFinite(room)) return Roomy;
        if (room >= roomy) return Roomy.Select(width => Math.Floor(width * room / roomy)).ToArray();
        var share = Math.Max(0, (room - narrowest) / (roomy - narrowest));
        return Narrowest.Select((width, index) => Math.Floor(width + (Roomy[index] - width) * share)).ToArray();
    }

    private void Fill(ContentControl slot, int index)
    {
        if (index < 0 || index >= _items.Count) return;
        Empty(slot);
        var row = Row(_items[index]);
        Apply(row);
        _realized.Add(row);
        slot.Content = row;
    }

    private void Empty(ContentControl slot)
    {
        if (slot.Content is Grid row) _realized.Remove(row);
        slot.Content = null;
    }

    private void Apply(Grid row)
    {
        for (var index = 0; index < _widths.Length; index++) row.ColumnDefinitions[index].Width = new GridLength(_widths[index]);
    }

    private Grid Cells(IReadOnlyList<UIElement> cells)
    {
        var grid = new Grid();
        for (var index = 0; index < cells.Count; index++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_widths[index]) });
            var cell = new Border { Child = cells[index], Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            SetColumn(cell, index);
            grid.Children.Add(cell);
        }
        return grid;
    }

    private Grid Row(AdminInsightsDownloadRow row)
    {
        var state = row.Active
            ? Start(DashboardUi.Stadium(AdminInsightsTable.OutlineBadge(AdminInsightsText.T("web.admin.insights.downloads.active"))))
            : (FrameworkElement)A.Text(row.Duration, 11, A.Muted, trim: false);
        FrameworkElement? atPlaybackSpeed = null;
        if (row.AtPlaybackSpeed)
        {
            var badge = A.Badge(AdminInsightsText.T("web.admin.insights.downloads.atPlaybackSpeed"), A.Warning, fontSize: 10,
                backgroundAlpha: 0.10, borderAlpha: 0.25, foreground: A.LabelColor(ActivityTone.Warning), radius: 999);
            // A radius larger than the badge draws an ellipse: it is kept at half the height.
            atPlaybackSpeed = Start(DashboardUi.Stadium(badge));
        }
        var grid = Cells(
        [
            Stack(A.Text(row.Started, 12, A.Foreground, trim: false), state),
            Stack(Line(row.Title, main: true), Line(row.Episode), Line(row.Kind)),
            Stack(Line(row.Account, main: true), Line(row.Address)),
            Stack(Line(row.App, main: true), Line(row.AppVersion), Line(row.UserAgent)),
            Stack(A.Text(row.Sent, 12, A.Foreground, trim: false), A.Text(row.Requests, 11, A.Muted, trim: false)),
            Stack(A.Text(row.Speed, 12, A.Foreground, trim: false), atPlaybackSpeed),
        ]);
        // The rule above each row is also the header's: none is left under the last one.
        grid.BorderThickness = new Thickness(0, 1, 0, 0);
        grid.BorderBrush = A.Solid(A.Border, 0.5);
        grid.Padding = new Thickness(0, 8, 0, 8);
        AutomationProperties.SetAutomationId(grid, "AdminInsightsDownloadsRow");
        grid.Tag = row.Id;
        return grid;
    }

    private static FrameworkElement Start(FrameworkElement element)
    {
        element.HorizontalAlignment = HorizontalAlignment.Left;
        return element;
    }

    /// <summary>A cell's main value or a smaller line under it, trimmed with the whole text in its tooltip; no line for nothing.</summary>
    private static TextBlock? Line(string? text, bool main = false)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var line = A.Text(text, main ? 12 : 11, main ? A.Foreground : A.Muted, main ? FontWeights.Medium : null);
        line.TextReadingOrder = TextReadingOrder.DetectFromContent;
        ToolTipService.SetToolTip(line, text);
        return line;
    }

    private static StackPanel Stack(params FrameworkElement?[] lines)
    {
        var stack = new StackPanel { Spacing = 2 };
        foreach (var line in lines)
            if (line != null) stack.Children.Add(line);
        return stack;
    }
}
