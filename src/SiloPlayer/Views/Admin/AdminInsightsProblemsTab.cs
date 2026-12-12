using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls.Admin;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using A = SiloPlayer.Controls.AdminMonitorUi;
using P = SiloPlayer.Core.Services.Admin.AdminInsightsProblemsPresentation;
using V = SiloPlayer.Core.Services.Admin.AdminInsightsProblemsView;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// Insights › Problems (official <c>ProblemsTab.tsx</c>, e0fef3293): playback that failed to start, buffered heavily or ended before a
/// picture, and the starts the server refused. Its grouping and filters live in the page's location, so they survive leaving the page.
/// A recent problem opens that session in Playback History.
/// </summary>
internal sealed class AdminInsightsProblemsTab(AdminInsightsPage page) : AdminInsightsTabBase<AdminInsightsProblems>(page)
{
    private const double NameWidth = 256;

    /// <summary>The menu a choice was made from: it gets the focus back in the rebuilt result.</summary>
    private string? _focusId;

    private V View => V.Parse(Page.Location.Query);

    protected override object? OwnState => View;

    protected override string KeyFor(AdminInsightsFilterState filters) => AdminInsightsApi.ProblemsPath(filters.ToWindow(), View);

    protected override Task<AdminInsightsProblems> LoadAsync(MonitorAuthorityLease lease, AdminInsightsFilterState filters, bool refresh, CancellationToken ct)
        => Page.Insights.GetProblemsAsync(lease, filters.ToWindow(), View, refresh, ct);

    protected override FrameworkElement BuildSkeleton()
    {
        var cards = new AdminInsightsGrid(12, (AdminInsightsGrid.Sm, 2), (AdminInsightsGrid.Xl, 5));
        for (var index = 0; index < 5; index++) cards.Add(DashboardUi.Skeleton(112, 16));
        var skeleton = AdminInsightsLayout.Stack(cards, AdminInsightsLayout.CardSkeleton(256), AdminInsightsLayout.CardSkeleton(256));
        AutomationProperties.SetAutomationId(skeleton, "AdminInsightsProblemsLoading");
        return skeleton;
    }

    private static string I(string key, params (string, object?)[] values) => AdminInsightsText.T(key, values);
    private static string Column(string key) => I("web.admin.insights.problems.column." + key);

    protected override FrameworkElement BuildBody(AdminInsightsProblems data, AdminInsightsFilterState filters)
    {
        var view = View;
        var empty = P.EmptyText(data.Coverage);
        var body = AdminInsightsLayout.Stack(
            FilterRow(view),
            Cards(data),
            Notes(data),
            GroupCard(data, view, empty),
            RecentCard(data, empty),
            data.Refusals.Count > 0 ? RefusedCard(data) : null);
        if (!IsPlaceholder) _focusId = null;
        return body;
    }

    // ── Filters ──────────────────────────────────────────────

    /// <summary>A shadcn <c>Select</c> of the official tab: the page's own filter menu under the control's accessible name.</summary>
    private Button Menu(string key, string name, string parameter, string selected, IReadOnlyList<(string Label, string Value)> items)
    {
        var id = "problems" + key;
        var label = items.FirstOrDefault(item => item.Value == selected).Label ?? selected;
        var button = Page.OptionMenu(id, label, items, selected, value =>
        {
            _focusId = id;
            return V.With(Page.Location, parameter, value.Length == 0 ? null : value);
        });
        AutomationProperties.SetName(button, name);
        AutomationProperties.SetItemStatus(button, label);
        button.MinWidth = 136;
        button.MaxWidth = 224;
        button.MinHeight = 32;
        if (_focusId == id) button.Loaded += (_, _) => button.Focus(FocusState.Programmatic);
        return button;
    }

    private FrameworkElement FilterRow(V view)
    {
        var row = new LogsWrapPanel { Spacing = 8, RowSpacing = 8, CenterItemsVertically = true };
        row.Children.Add(Menu("PlayMethod", I("web.admin.insights.problems.groupBy.playMethod"), V.PlayMethodParameter, view.PlayMethod ?? "",
            V.PlayMethods.Select(method => (P.PlayMethodLabel(method), method))
                .Prepend((AdminPlaybackAuditText.T("web.admin.history.filter.allMethods"), "")).ToArray()));
        row.Children.Add(Menu("Reason", I("web.admin.insights.problems.groupBy.adaptationReason"), V.ReasonParameter, view.AdaptationReason ?? "",
            V.ReasonCodes.Select(code => (P.ReasonLabel(code), code))
                .Prepend((I("web.admin.insights.problems.filter.allReasons"), "")).ToArray()));
        foreach (var chip in P.Chips(view)) row.Children.Add(Chip(chip));
        return row;
    }

    private FrameworkElement Chip(AdminInsightsProblemsChip chip)
    {
        var label = A.Text(chip.Label, 12, A.Foreground);
        label.TextReadingOrder = TextReadingOrder.DetectFromContent;
        label.MaxWidth = 280;
        ToolTipService.SetToolTip(label, chip.Label);
        var remove = A.Plain(A.Icon("x", 12, A.Muted), chip.RemoveLabel, new Thickness(3));
        AutomationProperties.SetAutomationId(remove, "AdminInsightsProblemsRemove_" + chip.Parameter);
        remove.Click += (_, _) => Page.ReplaceLocation(V.With(Page.Location, chip.Parameter, null));
        return new Border
        {
            CornerRadius = new(6), BorderThickness = new(1), BorderBrush = A.Solid(A.Border), Background = A.Solid(A.Foreground, 0.04),
            Padding = new(10, 2, 6, 2), MinHeight = 28,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { label, remove } },
        };
    }

    // ── Cards ────────────────────────────────────────────────

    private static TextBlock Line(string text, double size = 12) => A.Text(text, size, A.Muted, trim: false);

    private static StackPanel Lines(IEnumerable<string> lines)
    {
        var stack = new StackPanel();
        foreach (var line in lines) stack.Children.Add(Line(line));
        return stack;
    }

    private static FrameworkElement Card(string id, string label, long value, UIElement subtext, ActivityTone? accent = null)
    {
        var card = AdminInsightsUi.KpiCard(label, P.Number(value), subtext, accent);
        AutomationProperties.SetAutomationId(card, "AdminInsightsProblemsCard_" + id);
        AutomationProperties.SetName(card, label);
        return card;
    }

    private static FrameworkElement Cards(AdminInsightsProblems data)
    {
        var totals = data.Totals;
        // The fifth card takes the whole second row at two columns (sm:col-span-2 xl:col-span-1).
        var grid = new AdminInsightsGrid(12, (AdminInsightsGrid.Sm, 2), (AdminInsightsGrid.Xl, 5)) { FillLastRow = true };
        grid.Add(Card("problems", I("web.admin.insights.problems.card.problems"), totals.Problems, Lines(P.ProblemsCardLines(data)),
            totals.Problems > 0 ? ActivityTone.Warning : null));
        grid.Add(Card("failed", I("web.admin.insights.problems.card.failedStarts"), P.FailedStartsValue(data), Lines(P.FailedStartsCardLines(data))));
        grid.Add(Card("buffering", I("web.admin.insights.problems.kind.heavyBuffering"), totals.HeavyBuffering, Unverified(data.Coverage)));
        grid.Add(Card("ended", I("web.admin.insights.problems.kind.endedBeforePicture"), totals.EndedBeforePicture,
            Line(I("web.admin.insights.problems.card.notCounted"))));
        grid.Add(Card("unsupported", I("web.admin.insights.problems.kind.notSupported"), totals.RefusedStarts.NotSupported,
            NotSupported(data.NotSupportedReasons)));
        return grid;
    }

    private static UIElement Unverified(AdminInsightsProblemsCoverage coverage)
    {
        var row = new LogsWrapPanel { Spacing = 4, RowSpacing = 2, CenterItemsVertically = true };
        if (P.WebUnverified(coverage) is not { } note) return row;
        row.Children.Add(Line(note));
        var explanation = I("web.admin.insights.problems.unverifiedTooltip");
        var info = A.Plain(A.Icon("info", 14, A.Muted), explanation, new Thickness(2));
        AutomationProperties.SetAutomationId(info, "AdminInsightsProblemsUnverified");
        ToolTipService.SetToolTip(info, new ToolTip { Content = new TextBlock { Text = explanation, TextWrapping = TextWrapping.Wrap, MaxWidth = 280 } });
        row.Children.Add(info);
        return row;
    }

    /// <summary>The "not counted" line, then each reason with its count and the clients it came from.</summary>
    private static UIElement NotSupported(IReadOnlyList<AdminInsightsNotSupportedReason> reasons)
    {
        var stack = new StackPanel { Spacing = 6, Children = { Line(I("web.admin.insights.problems.card.notCounted")) } };
        if (reasons.Count == 0) return stack;
        var list = new StackPanel { Spacing = 6, Padding = new(0, 0, 4, 0) };
        foreach (var reason in reasons)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(Line(P.RefusalReasonLabel(reason.Reason)));
            var count = A.Text(P.Number(reason.Count), 12, A.Foreground, FontWeights.SemiBold, trim: false);
            count.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetColumn(count, 1);
            row.Children.Add(count);
            var clients = Line(string.Join(", ", reason.Clients.Select(P.DisplayName)), 11);
            clients.TextReadingOrder = TextReadingOrder.DetectFromContent;
            list.Children.Add(new StackPanel { Children = { row, clients } });
        }
        stack.Children.Add(new ScrollViewer
        {
            Content = list, MaxHeight = 160, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false,
        });
        return stack;
    }

    private static FrameworkElement? Notes(AdminInsightsProblems data)
    {
        var notes = P.Notes(data);
        if (notes.Count == 0) return null;
        var stack = new StackPanel { Spacing = 4 };
        foreach (var note in notes) stack.Children.Add(Line(note));
        AutomationProperties.SetAutomationId(stack, "AdminInsightsProblemsNotes");
        return stack;
    }

    // ── Groups ───────────────────────────────────────────────

    private FrameworkElement GroupCard(AdminInsightsProblems data, V view, string empty)
    {
        var header = new LogsWrapPanel { Spacing = 12, RowSpacing = 8, CenterItemsVertically = true };
        header.Children.Add(A.Text(I("web.admin.insights.problems.groupBy.label"), 12, A.Muted, FontWeights.Medium, trim: false));
        header.Children.Add(Menu("GroupBy", I("web.admin.insights.problems.groupBy.label"), V.GroupByParameter, view.GroupBy,
            V.GroupByValues.Select(value => (P.GroupByLabel(value), value)).ToArray()));
        header.Children.Add(Line(I("web.admin.insights.problems.groupBy.hint")));

        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(data.Groups.Count == 0 ? Empty(empty) : GroupTable(data));
        if (data.GroupsTruncated) content.Children.Add(Line(P.Truncated(groups: true, data.Groups.Count)));
        var card = new Border
        {
            CornerRadius = new(16), Padding = new(24), Background = A.Solid(A.Surface),
            Child = new StackPanel { Spacing = 24, Children = { header, content } },
        };
        AutomationProperties.SetAutomationId(card, "AdminInsightsProblemsGroups");
        return card;
    }

    private FrameworkElement GroupTable(AdminInsightsProblems data)
    {
        var table = Table();
        for (var column = 1; column < 7; column++) table.Align(column, HorizontalAlignment.Right);
        // The rows follow the grouping the data was read with, which lags the selector while a new read is in flight.
        Header(table,
            P.GroupByLabel(data.GroupBy),
            I("web.admin.insights.devices.versions.sessionsColumn"),
            Column("withPicture"),
            I("web.admin.insights.problems.card.failedStarts"),
            I("web.admin.insights.problems.kind.endedBeforePicture"),
            I("web.admin.insights.problems.kind.heavyBuffering"),
            I("web.admin.insights.problems.refusedStarts"));
        foreach (var group in data.Groups)
        {
            var label = P.GroupLabel(data.GroupBy, group.Key);
            var heavy = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { Figure(group.HeavyBuffering) } };
            if (P.Unverified(group) is { } unverified) heavy.Children.Add(A.Text(unverified, 11, A.Muted, trim: false));
            table.AddRow([
                GroupName(data.GroupBy, group.Key, label), Figure(group.Sessions), Figure(group.PicturedSessions), Figure(group.FailedStarts),
                Figure(group.EndedBeforePicture), heavy, Figure(group.RefusedStarts)]);
        }
        return table;
    }

    private UIElement GroupName(string groupBy, string key, string label)
    {
        var text = Name(label, 14, FontWeights.Medium);
        if (P.GroupFilter(groupBy, key) is not { } filter) return text;
        var button = A.LinkButton(text, label, A.Foreground);
        button.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetAutomationId(button, "AdminInsightsProblemsGroup_" + key);
        button.Click += (_, _) => Page.ReplaceLocation(V.With(Page.Location, filter.Parameter, filter.Value));
        return button;
    }

    // ── Lists ────────────────────────────────────────────────

    /// <summary>
    /// A seven column table. It reads its column widths on its first measure, before its cells are in the live tree and have the app's
    /// font, so a long value was cut in a column with room for it: the widths are read again once the table is loaded.
    /// </summary>
    private static AdminInsightsTable Table()
    {
        var table = new AdminInsightsTable(7);
        table.Loaded += (_, _) => table.InvalidateMeasure();
        return table;
    }

    private static void Header(AdminInsightsTable table, params string[] labels) =>
        table.AddHeader(labels.Select(label => (UIElement)AdminInsightsTable.HeaderText(label)).ToArray());

    private static TextBlock Figure(long value) => A.Text(P.Number(value), 14, A.Foreground, trim: false);

    private static TextBlock Cell(string text, double size = 12) => A.Text(text, size, A.Foreground, trim: true);

    /// <summary>A name that is cut at the column's width and read whole from its tooltip.</summary>
    private static TextBlock Name(string text, double size, Windows.UI.Text.FontWeight? weight = null, bool muted = false)
    {
        var block = A.Text(text, size, muted ? A.Muted : A.Foreground, weight);
        block.MaxWidth = NameWidth;
        block.HorizontalAlignment = HorizontalAlignment.Left;
        block.TextReadingOrder = TextReadingOrder.DetectFromContent;
        ToolTipService.SetToolTip(block, text);
        return block;
    }

    private static StackPanel TwoLines(string first, string second)
    {
        var stack = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Left, Children = { Name(first, 14, FontWeights.Medium) } };
        if (second.Length > 0) stack.Children.Add(Name(second, 11, muted: true));
        return stack;
    }

    private static FrameworkElement Empty(string message)
    {
        var line = A.Text(message, 14, A.Muted, trim: false);
        line.TextAlignment = TextAlignment.Center;
        line.HorizontalAlignment = HorizontalAlignment.Center;
        return new Border { Padding = new(0, 40, 0, 40), Child = line };
    }

    private FrameworkElement RecentCard(AdminInsightsProblems data, string empty)
    {
        var card = new AdminInsightsCard(I("web.admin.insights.problems.recentProblems"), null, null, () =>
        {
            if (data.Problems.Count == 0) return Empty(empty);
            var content = new StackPanel { Spacing = 12, Children = { RecentTable(data.Problems) } };
            if (data.ProblemsTruncated) content.Children.Add(Line(P.Truncated(groups: false, data.Problems.Count)));
            return content;
        });
        AutomationProperties.SetAutomationId(card, "AdminInsightsProblemsRecent");
        return card;
    }

    private FrameworkElement RecentTable(IReadOnlyList<AdminInsightsProblemSession> problems)
    {
        var table = Table();
        Header(table, Column("when"), Column("problem"), Column("title"), Column("who"), Column("clientDevice"),
            AdminPlaybackAuditText.T("web.admin.history.column.method"), Column("evidence"));
        foreach (var problem in problems)
        {
            var id = problem.SessionId;
            var (title, detail) = P.RowTitle(problem.Title, problem.SeriesTitle, problem.SeasonNumber, problem.EpisodeNumber, problem.MediaItemId);
            var open = A.TextRoom(A.Plain(TwoLines(title, detail), detail.Length > 0 ? title + " · " + detail : title));
            open.HorizontalAlignment = HorizontalAlignment.Left;
            open.HorizontalContentAlignment = HorizontalAlignment.Left;
            AutomationProperties.SetAutomationId(open, $"AdminInsightsProblemsSession_{id}_{problem.Kind}");
            void OpenSession() => _ = NavigateFromResultAsync((lease, result) =>
            {
                // Keep the clicked id even if it disappeared; a failed or empty result has no neighbors.
                var order = new AdminProblemSessionOrder(lease, result?.Problems.Select(row => row.SessionId) ?? []);
                AdminShellPage.Open(new AdminRouteRequest(AdminRoute.PlaybackHistory) { ProblemSessions = order }.WithQuery("session", id));
            });
            open.Click += (_, _) => OpenSession();

            var tone = P.KindTone(problem.Kind);
            var badge = A.Badge(P.KindLabel(problem.Kind), A.ToneColor(tone), fontSize: 12, backgroundAlpha: 0.10, borderAlpha: 0.25,
                foreground: A.LabelColor(tone), radius: 6);
            badge.HorizontalAlignment = HorizontalAlignment.Left;
            badge.Padding = new(8, 2, 8, 2);

            var evidence = Cell(P.Evidence(problem));
            evidence.MinWidth = 224;
            var row = table.AddRow([
                Cell(AdminInsightsRules.FormatShortTimestamp(problem.StartedAt)), badge, open,
                TwoLines(problem.UserName, P.ProfileLine(problem.UserName, problem.ProfileName)),
                TwoLines(P.DisplayName(problem.ClientName), P.DeviceLine(problem.DeviceModel)),
                Cell(P.Method(problem.PlayMethod)), evidence]);
            Clickable(row, OpenSession);
        }
        return table;
    }

    private FrameworkElement RefusedCard(AdminInsightsProblems data)
    {
        var card = new AdminInsightsCard(I("web.admin.insights.problems.refusedStarts"), null, null, () =>
        {
            var table = Table();
            table.Align(3, HorizontalAlignment.Right);
            Header(table, Column("last"), Column("reason"), Column("kind"), Column("times"), Column("title"), Column("who"), Column("clientDevice"));
            foreach (var refusal in data.Refusals)
            {
                var (title, detail) = P.RowTitle(refusal.Title, null, null, null, refusal.MediaItemId);
                table.AddRow([
                    Cell(AdminInsightsRules.FormatShortTimestamp(refusal.LastAt)),
                    Cell(P.RefusalReasonLabel(refusal.Reason)), Cell(P.RefusalKindLabel(refusal.Kind)), Figure(refusal.Count),
                    TwoLines(title, detail),
                    TwoLines(refusal.UserName, P.ProfileLine(refusal.UserName, refusal.ProfileName)),
                    TwoLines(P.DisplayName(refusal.ClientName), P.DeviceLine(refusal.DeviceModel))]);
            }
            var content = new StackPanel { Spacing = 12, Children = { table } };
            if (data.RefusalsTruncated) content.Children.Add(Line(P.Truncated(groups: false, data.Refusals.Count)));
            return content;
        });
        AutomationProperties.SetAutomationId(card, "AdminInsightsProblemsRefused");
        return card;
    }

    /// <summary>The whole row opens the session (<c>TableRow onClick</c>); the title is its button for the keyboard.</summary>
    private static void Clickable(Grid row, Action open)
    {
        var rest = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var hover = A.Solid(A.Foreground, 0.04);
        row.Background = rest;
        row.PointerEntered += (_, _) => row.Background = hover;
        row.PointerExited += (_, _) => row.Background = rest;
        row.Tapped += (_, args) =>
        {
            // The title's button opens the session itself.
            for (var node = args.OriginalSource as DependencyObject; node != null && !ReferenceEquals(node, row); node = VisualTreeHelper.GetParent(node))
                if (node is ButtonBase) return;
            args.Handled = true;
            open();
        };
    }
}
