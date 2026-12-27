using System.Collections.ObjectModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Markup;
using SiloPlayer.Controls.Admin;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using Windows.Foundation;
using A = SiloPlayer.Controls.AdminMonitorUi;
using P = SiloPlayer.Core.Services.Admin.AdminLiveInsightsPresentation;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// Insights › Live (official <c>LiveTvTab.tsx</c>, 8050e7785): four totals, the channels watched most, how sessions played, why streams were
/// converted and why sessions failed, and the ended sessions newest first, 25 at a time. The page is built once: the placeholders stand where
/// the figures arrive, a new window keeps them until its own are here, a re-read changes what differs and "Show more" adds rows under the
/// ones shown. A session list that cannot be read says so in its card, with the totals above it untouched.
/// </summary>
internal sealed class AdminInsightsLiveTab : AdminInsightsTabBase<AdminLiveInsightsReport>
{
    private readonly AdminLiveInsightsApi _api = App.Services.GetRequiredService<AdminLiveInsightsApi>();
    private readonly Tile[] _tiles;
    private readonly ListCard _channels, _methods, _reasons, _failures;
    private readonly StackPanel _body;
    private readonly StackPanel _skeleton = new() { Spacing = 12 };
    private readonly TextBlock _empty;
    private readonly AdminInsightsLiveTable _table = new();
    private readonly ContentControl _errorSlot = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
    private readonly Button _more;
    private readonly CancellationTokenSource _closed = new();
    private AdminLiveInsightsReport? _report;
    private Exception? _shownError;
    private Button? _retry;

    internal AdminInsightsLiveTab(AdminInsightsPage page) : base(page)
    {
        var tiles = new AdminInsightsGrid(12, (AdminInsightsGrid.Sm, 2), (AdminInsightsGrid.Xl, 4));
        _tiles = P.Kpis(new AdminLiveInsights()).Select(kpi => new Tile(kpi.Label)).ToArray();
        for (var index = 0; index < _tiles.Length; index++)
        {
            AutomationProperties.SetAutomationId(_tiles[index].Card, "AdminInsightsLiveTile" + index);
            tiles.Add(_tiles[index].Card);
        }

        static string Sessions(double count) => AdminInsightsRules.SessionCount((long)count);
        _channels = new ListCard("Channels", L("topChannels"), 0, P.WatchTime);
        _methods = new ListCard("Methods", L("methods"), 1, Sessions);
        _reasons = new ListCard("Reasons", L("reasons"), 2, Sessions);
        _failures = new ListCard("Failures", L("failures"), 3, Sessions);
        var cards = new AdminInsightsGrid(20, (AdminInsightsGrid.Xl, 2))
            .Add(_channels.View).Add(_methods.View).Add(_reasons.View).Add(_failures.View);

        for (var index = 0; index < 5; index++) _skeleton.Children.Add(DashboardUi.Skeleton(48, 8));
        AutomationProperties.SetAutomationId(_skeleton, "AdminInsightsLiveSkeleton");
        _empty = A.Text(L("empty"), 14, A.Muted, trim: false);
        _empty.TextAlignment = TextAlignment.Center;
        _empty.HorizontalAlignment = HorizontalAlignment.Center;
        _empty.Margin = new Thickness(0, 16, 0, 16);
        _empty.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(_empty, "AdminInsightsLiveEmpty");
        _table.Visibility = Visibility.Collapsed;
        _errorSlot.Visibility = Visibility.Collapsed;
        _more = A.Outline(L("more"));
        AutomationProperties.SetName(_more, L("more"));
        AutomationProperties.SetAutomationId(_more, "AdminInsightsLiveMore");
        _more.HorizontalAlignment = HorizontalAlignment.Center;
        // A disabled button gives its focus away unless told not to, and the page would follow that focus.
        _more.AllowFocusWhenDisabled = true;
        _more.Visibility = Visibility.Collapsed;
        _more.Click += async (_, _) => await LoadMoreAsync();

        var history = new Border
        {
            CornerRadius = new CornerRadius(16), Padding = new Thickness(24), Background = A.Solid(A.Surface),
            Child = new StackPanel
            {
                Spacing = 24,
                Children =
                {
                    A.Text(L("recent"), 14, A.Foreground, FontWeights.Bold, trim: false),
                    new StackPanel { Spacing = 12, Children = { _skeleton, _empty, _table, _errorSlot, _more } },
                },
            },
        };
        AutomationProperties.SetAutomationId(history, "AdminInsightsLiveSessions");
        _body = AdminInsightsLayout.Stack(tiles, cards, history);
        AutomationProperties.SetAutomationId(_body, "AdminInsightsLive");
    }

    private static string L(string key) => AdminLiveInsightsText.T("web.admin.insights.liveTv." + key);

    // The routes take no library: one chosen on another tab stays in the location and is not sent.
    protected override string KeyFor(AdminInsightsFilterState filters)
        => AdminLiveInsightsApi.SummaryPath(filters.ToWindow(omitLibrary: true));

    protected override Task<AdminLiveInsightsReport> LoadAsync(MonitorAuthorityLease lease, AdminInsightsFilterState filters, bool refresh, CancellationToken ct)
        => CreateLoad(lease, filters, refresh)(ct);

    protected override Func<CancellationToken, Task<AdminLiveInsightsReport>> CreateLoad(MonitorAuthorityLease lease, AdminInsightsFilterState filters, bool refresh)
    {
        if (CachedResult(KeyFor(filters)) is { } cached) return cached.ReloadAsync;
        var api = _api;
        var window = filters.ToWindow(omitLibrary: true);
        return ct => AdminLiveInsightsReport.ReadAsync(
            token => api.GetSummaryAsync(lease, window, token),
            (cursor, token) => api.GetHistoryAsync(lease, window, cursor, token), 1, ct);
    }

    // "Show more" and Retry take no press while a read is on its way.
    protected override bool ShowsFetching => true;

    protected override FrameworkElement BuildSkeleton() => Layout(null);

    protected override FrameworkElement BuildBody(AdminLiveInsightsReport data, AdminInsightsFilterState filters) => Layout(data);

    protected override void OnDisposed()
    {
        _closed.Cancel();
        _closed.Dispose();
    }

    private async Task LoadMoreAsync()
    {
        if (_report is not { IsLoadingMore: false } report || !CanPage(report)) return;
        var more = report.LoadMoreAsync(_closed.Token);
        Redraw();
        await more;
        Redraw();
    }

    private FrameworkElement Layout(AdminLiveInsightsReport? report)
    {
        _report = report;
        var totals = report?.Totals;
        var kpis = totals == null ? null : P.Kpis(totals);
        for (var index = 0; index < _tiles.Length; index++) _tiles[index].Show(kpis?[index]);
        _channels.Show(totals == null ? null : P.TopChannels(totals), L("empty"));
        _methods.Show(totals == null ? null : P.PlayMethods(totals), P.PlayMethodsEmptyText(totals?.Sessions ?? 0));
        _reasons.Show(totals == null ? null : P.Reasons(totals), L("noReasons"));
        _failures.Show(totals == null ? null : P.Failures(totals), L("noFailures"));

        IReadOnlyList<AdminLiveHistoryRow> rows = [];
        if (report != null)
        {
            // Times are on this machine's clock, as the official table writes them.
            var timestamp = DateTimeDisplay.ZonedTimestampFormatter();
            rows = P.Rows(report.Rows, value => timestamp(value.ToLocalTime()));
            _table.Show(rows);
        }
        _skeleton.Visibility = report == null ? Visibility.Visible : Visibility.Collapsed;
        // "None" only once a page has been read: a list that could not be read says that instead.
        _empty.Visibility = report is { PageCount: > 0 } && rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _table.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var error = report == null || IsPlaceholder ? null : report.HistoryError;
        ShowError(error);
        var busy = report?.IsLoadingMore == true || IsPlaceholder || IsFetching;
        if (_retry != null) _retry.IsEnabled = !busy;
        _more.IsEnabled = !busy;
        _more.Visibility = error == null && report?.HasMore == true ? Visibility.Visible : Visibility.Collapsed;
        return _body;
    }

    // The same failure keeps its panel, and so its Retry and the focus on it.
    private void ShowError(Exception? error)
    {
        if (ReferenceEquals(error, _shownError)) return;
        _shownError = error;
        _retry = null;
        _errorSlot.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        if (error == null)
        {
            _errorSlot.Content = null;
            return;
        }
        // Retry reads the page that failed: the first one, or the next.
        var panel = (Border)AdminInsightsUi.SectionError(error.Message, () => _ = LoadMoreAsync());
        _retry = ((StackPanel)panel.Child).Children.OfType<Button>().FirstOrDefault();
        if (_retry != null) _retry.AllowFocusWhenDisabled = true;
        _errorSlot.Content = panel;
    }

    /// <summary>A KPI card whose value arrives in the room its placeholder held.</summary>
    private sealed class Tile
    {
        private readonly TextBlock _value;
        private readonly FrameworkElement _placeholder;

        internal Tile(string label)
        {
            Card = (Border)AdminInsightsUi.KpiCard(label, "\u00a0");
            var stack = (StackPanel)Card.Child;
            _value = (TextBlock)stack.Children[1];
            stack.Children.RemoveAt(1);
            _placeholder = DashboardUi.Skeleton(20, 6, 64);
            _placeholder.HorizontalAlignment = HorizontalAlignment.Left;
            stack.Children.Add(new Grid { Children = { _value, _placeholder } });
        }

        internal Border Card { get; }

        internal void Show(AdminInsightsKpi? kpi)
        {
            var text = kpi?.Value ?? "\u00a0";
            if (_value.Text != text) _value.Text = text;
            _value.Foreground = A.Solid(kpi?.Accent is { } tone ? A.LabelColor(tone) : A.Foreground);
            _placeholder.Visibility = kpi == null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>One bar list card. It is drawn again only when its rows or empty message differ.</summary>
    private sealed class ListCard
    {
        // The room of five bar rows, held while loading and by a shorter list, so the cards below do not move when the rows arrive.
        private const double RowHeight = 32, RowGap = 4;
        private const int HeldRows = 5;

        private string _empty = "";
        private readonly int _series;
        private readonly Func<double, string> _format;
        private IReadOnlyList<AdminInsightsBarRow>? _rows;

        internal ListCard(string id, string title, int series, Func<double, string> format)
        {
            _series = series;
            _format = format;
            View = new AdminInsightsCard(title, null, null, Body);
            AutomationProperties.SetAutomationId(View, "AdminInsightsLiveCard_" + id);
        }

        internal AdminInsightsCard View { get; }

        internal void Show(IReadOnlyList<AdminInsightsBarRow>? rows, string empty)
        {
            if (rows == null ? _rows == null : _rows != null && empty == _empty && rows.SequenceEqual(_rows)) return;
            _empty = empty;
            _rows = rows;
            View.Rebuild();
        }

        private FrameworkElement Body()
        {
            var slot = new Grid { MinHeight = HeldRows * RowHeight + (HeldRows - 1) * RowGap };
            if (_rows == null)
            {
                var placeholder = new StackPanel { Spacing = RowGap };
                for (var index = 0; index < HeldRows; index++) placeholder.Children.Add(DashboardUi.Skeleton(RowHeight, 4));
                slot.Children.Add(placeholder);
            }
            else
            {
                var list = AdminInsightsLayout.RowList(_rows, _format, _empty, _series);
                list.VerticalAlignment = _rows.Count == 0 ? VerticalAlignment.Center : VerticalAlignment.Top;
                slot.Children.Add(list);
            }
            return slot;
        }
    }
}

/// <summary>
/// The sessions table: a header over virtualized rows that share the header's columns. A column's width depends only on the room the table
/// has, never on what is in it, so rows added by "Show more" move nothing already on screen; narrower than its narrowest columns the table
/// scrolls sideways inside its card. Long text wraps.
/// </summary>
internal sealed class AdminInsightsLiveTable : Grid
{
    // Started, Channel, Viewer, Watch time, Play method, Why, cell padding included: what each needs, and what it takes when there is room.
    private static readonly double[] Narrowest = [180, 200, 132, 108, 136, 220];
    private static readonly double[] Roomy = [190, 280, 190, 120, 160, 360];

    private readonly ObservableCollection<AdminLiveHistoryRow> _items = [];
    private readonly ItemsRepeater _rows = new() { Layout = new StackLayout() };
    private readonly StackPanel _content = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Grid _header;
    private readonly HashSet<Grid> _realized = [];
    private double[] _widths = Narrowest;

    internal AdminInsightsLiveTable()
    {
        _header = Cells(new[]
        {
            AdminLiveInsightsText.T("web.admin.insights.liveTv.col.started"),
            AdminLiveInsightsText.T("web.admin.insights.liveTv.col.channel"),
            AdminLiveInsightsText.T("web.admin.insights.liveTv.col.viewer"),
            AdminInsightsText.T("web.admin.insights.activity.kpi.watchTime"),
            SiloPlayer.Core.Localization.AppStrings.Get("web.player.info.playMethod", fallback: "Play method"),
            SiloPlayer.Core.Localization.AppStrings.Get("web.tv.live.info.why", fallback: "Why"),
        }.Select(label => (UIElement)A.Text(label, 12, A.Muted, FontWeights.Medium, trim: false)).ToArray());
        _header.Padding = new Thickness(0, 0, 0, 4);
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
        AutomationProperties.SetAutomationId(this, "AdminInsightsLiveTable");
    }

    /// <summary>Makes the table read as <paramref name="rows"/>, touching only the rows that are new, gone or different.</summary>
    internal void Show(IReadOnlyList<AdminLiveHistoryRow> rows)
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
            var cell = new Border { Child = cells[index], Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Top };
            SetColumn(cell, index);
            grid.Children.Add(cell);
        }
        return grid;
    }

    private Grid Row(AdminLiveHistoryRow row)
    {
        var channel = new Grid { ColumnSpacing = 8 };
        channel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        channel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        // The history keeps a channel's name, not its logo: its initials stand in.
        if (row.Initials is { } initials) channel.Children.Add(Initials(initials));
        var name = Line(row.Channel, 13, A.Foreground, FontWeights.Medium);
        name.VerticalAlignment = VerticalAlignment.Center;
        SetColumn(name, 1);
        channel.Children.Add(name);

        var why = new StackPanel { Spacing = 2 };
        foreach (var reason in row.Why.Split('\n', StringSplitOptions.RemoveEmptyEntries)) why.Children.Add(Line(reason, 12, A.Muted));

        var method = new StackPanel();
        if (row.Method is { } played) method.Children.Add(Line(played, 13, A.Foreground));
        if (row.Failed) method.Children.Add(Line(AdminLiveInsightsText.T("web.admin.insights.liveTv.failed"), 13, A.LabelColor(ActivityTone.Warning)));

        var viewer = new StackPanel { Children = { Line(row.Profile, 13, A.Foreground) } };
        if (row.Client is { } client) viewer.Children.Add(Line(client, 12, A.Muted));

        var grid = Cells(
        [
            Line(row.Started, 12, A.Foreground),
            new StackPanel { Spacing = 2, Children = { channel, Line(row.Programs, 12, A.Muted) } },
            viewer,
            Line(row.Watched, 13, A.Foreground),
            method,
            why,
        ]);
        // The rule above each row is also the header's: none is left under the last one.
        grid.BorderThickness = new Thickness(0, 1, 0, 0);
        grid.BorderBrush = A.Solid(A.Border, 0.6);
        grid.Padding = new Thickness(0, 8, 0, 8);
        AutomationProperties.SetAutomationId(grid, "AdminInsightsLiveRow");
        grid.Tag = row.Id;
        return grid;
    }

    private static TextBlock Line(string text, double size, Windows.UI.Color color, Windows.UI.Text.FontWeight? weight = null)
    {
        var line = A.Text(text, size, color, weight, trim: false);
        line.TextReadingOrder = TextReadingOrder.DetectFromContent;
        return line;
    }

    private static FrameworkElement Initials(string initials)
    {
        var text = A.Text(initials, 9, A.Foreground, FontWeights.Bold, trim: false);
        text.Foreground = A.Brush("SecondaryForegroundBrush");
        text.TextWrapping = TextWrapping.NoWrap;
        text.HorizontalAlignment = HorizontalAlignment.Center;
        text.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAccessibilityView(text, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return new Border
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
            Background = A.Brush("SecondaryBackgroundBrush"), BorderBrush = A.Brush("BorderBrush"),
            VerticalAlignment = VerticalAlignment.Top, Child = text,
        };
    }
}
