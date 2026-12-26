using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls.Admin;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using A = SiloPlayer.Controls.AdminMonitorUi;
using L = SiloPlayer.Core.Services.Admin.AdminInsightsProblemsList;
using P = SiloPlayer.Core.Services.Admin.AdminInsightsProblemsPresentation;
using Timeline = SiloPlayer.Core.Services.Admin.AdminInsightsProblemsTimeline;
using V = SiloPlayer.Core.Services.Admin.AdminInsightsProblemsView;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// Insights › Problems (official <c>ProblemsTab.tsx</c>, e0fef3293; paging, kind filters and distributions #6431): playback that failed
/// to start, buffered heavily or ended before a picture, and the starts the server refused. Its grouping and filters live in the page's
/// location. A recent problem opens that session's detail over the tab, with Playback History's sheet.
/// <para>
/// A server that reports <c>problems_page</c> is read a page at a time; any other is read, and drawn, as before. Each part of the tab is
/// rebuilt only when what it shows changes, so turning one list's page leaves the cards and the other lists in place.
/// </para>
/// </summary>
internal sealed class AdminInsightsProblemsTab(AdminInsightsPage page) : AdminInsightsTabBase<AdminInsightsProblemsReport>(page)
{
    private const double NameWidth = 256;
    /// <summary>Official indigo-400 and indigo-300: the tint and text of "ended before picture" and of a policy refusal.</summary>
    private static readonly Windows.UI.Color Indigo = Windows.UI.Color.FromArgb(255, 0x81, 0x8C, 0xF8);
    private static readonly Windows.UI.Color IndigoLabel = Windows.UI.Color.FromArgb(255, 0xA5, 0xB4, 0xFC);

    /// <summary>The pages of the three lists: a visit returned to through history takes up the ones it left.</summary>
    internal AdminInsightsProblemsCursors Cursors { get; } = page.TakeProblemsReturn() ?? new();
    private readonly StackPanel _body = new() { Spacing = 20 };
    private readonly Dictionary<string, (string Key, FrameworkElement? View)> _parts = new(StringComparer.Ordinal);
    private readonly AccessibilityService? _accessibility = App.Services.GetService<AccessibilityService>();
    private ListCard? _groupsCard, _problemsCard, _refusalsCard;
    private AdminInsightsProblemSessionSheet? _session;
    /// <summary>The control a choice was made from: it gets the focus back if the result rebuilds it.</summary>
    private string? _focusId;
    /// <summary>A card or refused count was pressed: scroll to its list once the answer for that filter is here.</summary>
    private (AdminRouteRequest Location, AdminInsightsProblemsJump Target)? _jump;
    /// <summary>A part was built since the last layout and text size pass.</summary>
    private bool _rebuilt;
    /// <summary>The result on screen is the paged one.</summary>
    private bool _paged;
    private bool _awaitingLoad;

    private V View => V.Parse(Page.Location.Query);
    private AdminInsightsProblemsSaved Saved => Page.ProblemsSaved;

    protected override object? OwnState => (View, Saved.Groups, Saved.Problems, Saved.Refusals);
    protected override bool ShowsFetching => true;
    /// <summary>Official <c>updating</c>: a read on its way, whether or not the rows on screen are the ones asked for.</summary>
    private bool Updating => IsPlaceholder || IsFetching;

    private AdminInsightsProblemsPageRequest Pages(AdminInsightsWindow window, V view) =>
        Cursors.Request(AdminInsightsApi.ProblemsPath(window, view), view, Saved.Groups, Saved.Problems, Saved.Refusals);

    protected override string KeyFor(AdminInsightsFilterState filters)
    {
        var window = filters.ToWindow();
        var view = View;
        return Page.HasProblemPages ? AdminInsightsApi.ProblemsPagePath(window, view, Pages(window, view)) : AdminInsightsApi.ProblemsPath(window, view);
    }

    protected override Task<AdminInsightsProblemsReport> LoadAsync(MonitorAuthorityLease lease, AdminInsightsFilterState filters, bool refresh, CancellationToken ct)
        => CreateLoad(lease, filters, refresh)(ct);

    protected override Func<CancellationToken, Task<AdminInsightsProblemsReport>> CreateLoad(MonitorAuthorityLease lease, AdminInsightsFilterState filters, bool refresh)
    {
        // The view and the pages the key was made from: the read may start after they have moved on.
        var window = filters.ToWindow();
        var view = View;
        var pages = Page.HasProblemPages ? Pages(window, view) : null;
        var api = Page.Insights;
        return async ct =>
        {
            if (pages != null)
            {
                // A rolling upgrade can send the page read to an older node, which does not have the route.
                try { return await api.GetProblemsPageAsync(lease, window, view, pages, refresh, ct); }
                catch (AdminInsightsUnsupportedException) { }
            }
            return await api.GetProblemsAsync(lease, window, view, refresh, ct);
        };
    }

    protected override void OnRefreshing()
    {
        _jump = null;
        Page.CancelProblemsScroll();
        Cursors.Clear();
    }

    protected override void OnDisposed()
    {
        _jump = null;
        Page.ClearProblemsReturn();
        _session?.Dispose();
        _session = null;
    }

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

    // ── Body ─────────────────────────────────────────────────

    /// <summary>The part's view, built again only when <paramref name="inputs"/>, everything it shows, differ from the last build.</summary>
    private FrameworkElement? Part(string name, object?[] inputs, Func<FrameworkElement?> build)
    {
        var key = JsonSerializer.Serialize(inputs);
        if (_parts.TryGetValue(name, out var kept) && kept.Key == key) return kept.View;
        var view = build();
        _rebuilt = true;
        _parts[name] = (key, view);
        return view;
    }

    protected override FrameworkElement BuildBody(AdminInsightsProblemsReport data, AdminInsightsFilterState filters)
    {
        var view = View;
        var page = data as AdminInsightsProblemsPage;
        var fixedLists = data as AdminInsightsProblems;
        var empty = P.EmptyText(data.Coverage);
        var sections = new List<UIElement>();
        void Add(FrameworkElement? section) { if (section != null) sections.Add(section); }

        Add(Part("status", [page == null, view.ProblemKind, view.RefusalKind], () => page == null && (view.ProblemKind ?? view.RefusalKind) != null ? Unsupported() : null));
        Add(Part("filters", [view.PlayMethod, view.AdaptationReason, P.Chips(view)], () => FilterRow(view)));
        // Keyed by what each shows, so a response that differs only in its timestamps leaves them alone.
        Add(Part("cards", [page != null, data.Totals, data.Coverage.Sessions, data.Coverage.UnverifiedWebSessions, data.NotSupportedReasons], () => Cards(data, page != null)));
        Add(Part("notes", [page != null, data.Totals.RefusedStarts.Policy, P.Notes(data)], () => Notes(data, page != null)));

        _groupsCard ??= new ListCard("AdminInsightsProblemsGroups", null, FocusHeading);
        _groupsCard.Set(
            Part("groupsHead", [view.GroupBy], () => GroupHeader(view)),
            Part("groups", [data.GroupBy, data.Groups, data.Groups.Count == 0 ? empty : null, fixedLists?.GroupsTruncated], () => GroupList(data, empty, fixedLists?.GroupsTruncated == true)),
            page == null ? null : Pager(L.Groups, page.GroupsPage, page.GroupsTotal, page.GroupsBefore, page.Groups.Count, Saved.Groups));
        Add(_groupsCard.Root);

        var noProblems = page != null && view.ProblemKind != null ? AppStrings.Get("web.search.noMatches", fallback: "No matches") : empty;
        _problemsCard ??= new ListCard("AdminInsightsProblemsRecent", I("web.admin.insights.problems.recentProblems"), FocusHeading);
        _problemsCard.Set(
            page == null ? null : Part("problemsChart", [Timeline.Build(page, refused: false), view.ProblemKind], () => Distribution(page, refused: false, view.ProblemKind)),
            Part("problems", [data.Problems, data.Problems.Count == 0 ? noProblems : null, fixedLists?.ProblemsTruncated], () => ProblemList(data.Problems, noProblems, fixedLists?.ProblemsTruncated == true)),
            page == null ? null : Pager(L.Problems, page.ProblemsPage, page.ProblemsTotal, page.ProblemsBefore, page.Problems.Count, Saved.Problems));
        Add(_problemsCard.Root);

        var refused = data.Totals.RefusedStarts;
        var anyRefused = page != null && (view.RefusalKind != null || refused.Fault + refused.NotSupported + refused.Policy > 0);
        if (data.Refusals.Count > 0 || anyRefused)
        {
            _refusalsCard ??= new ListCard("AdminInsightsProblemsRefused", I("web.admin.insights.problems.refusedStarts"), FocusHeading);
            _refusalsCard.Set(
                !anyRefused || page == null ? null : Part("refusalsChart", [Timeline.Build(page, refused: true), view.RefusalKind], () => Distribution(page, refused: true, view.RefusalKind)),
                Part("refusals", [data.Refusals, fixedLists?.RefusalsTruncated], () => RefusalList(data.Refusals, fixedLists?.RefusalsTruncated == true)),
                page == null ? null : Pager(L.Refusals, page.RefusalsPage, page.RefusalsTotal, page.RefusalsBefore, page.Refusals.Count, Saved.Refusals));
            Add(_refusalsCard.Root);
        }

        AutoscanUi.SetChildren(_body, sections);
        foreach (var card in new[] { _groupsCard, _problemsCard, _refusalsCard }) card?.SetUpdating(Updating);
        if (page != null && !Updating) LeaveEmptyPages(page);
        _paged = page != null;
        _body.DispatcherQueue.TryEnqueue(AfterRender);
        // The first body of a visit can be built before it is in the tree: what waits for it runs when it gets there.
        if (!_body.IsLoaded && !_awaitingLoad)
        {
            _awaitingLoad = true;
            _body.Loaded += (_, _) => _body.DispatcherQueue.TryEnqueue(AfterRender);
        }
        return _body;
    }

    /// <summary>The read asked for failed, or the server's last answer is an old one: nothing to jump to.</summary>
    protected override void OnReadFailed() => _jump = null;

    /// <summary>
    /// What waits for the new controls to be in the tree: the app's text size, the focus, a jump to a list, and the scroll position
    /// of a visit returned to. A jump and the scroll wait for the read on its way, a re-read of cached rows included.
    /// </summary>
    private void AfterRender()
    {
        if (!_body.IsLoaded) return;
        if (_rebuilt)
        {
            _rebuilt = false;
            _body.UpdateLayout();
            _accessibility?.ApplySaved(_body);
        }
        RestoreFocus();
        if (Updating) return;
        Page.RestoreProblemsScroll(this);
        if (_jump is not { } pending) return;
        _jump = null;
        if (!_paged || !ReferenceEquals(pending.Location, Page.Location)) return;
        (pending.Target.Refused ? _refusalsCard : _problemsCard)?.Reveal();
    }

    private void RestoreFocus()
    {
        if (_focusId is not { } id) return;
        var control = Descendants(_body).OfType<Control>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id);
        // A page button that has nothing left to do hands the focus to its neighbour.
        if (control is { IsEnabled: false } && id.StartsWith("AdminInsightsProblemsPage_", StringComparison.Ordinal))
            control = Descendants(_body).OfType<Button>().FirstOrDefault(button => button.IsEnabled &&
                AutomationProperties.GetAutomationId(button).StartsWith(id[..(id.LastIndexOf('_') + 1)], StringComparison.Ordinal));
        if (control is { IsEnabled: true }) control.Focus(FocusState.Programmatic);
        if (!Updating) _focusId = null;
    }

    private static void FocusHeading(ContentControl heading) => heading.Focus(FocusState.Programmatic);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    /// <summary>A retention sweep can remove every row after a saved cursor: the list returns to its first page (official <c>ProblemPagination</c>).</summary>
    private void LeaveEmptyPages(AdminInsightsProblemsPage page)
    {
        var moved = false;
        foreach (var (list, rows) in new[] { (L.Groups, page.Groups.Count), (L.Problems, page.Problems.Count), (L.Refusals, page.Refusals.Count) })
            if (rows == 0 && Cursors.Page(list) > 0) moved |= Cursors.Go(list, 0);
        if (moved) _body.DispatcherQueue.TryEnqueue(Reload);
    }

    // ── Filters ──────────────────────────────────────────────

    /// <summary>A shadcn <c>Select</c> of the official tab: the page's own filter menu under the control's accessible name.</summary>
    private Button Menu(string key, string name, string parameter, string selected, IReadOnlyList<(string Label, string Value)> items)
    {
        var id = "problems" + key;
        var label = items.FirstOrDefault(item => item.Value == selected).Label ?? selected;
        var button = Page.OptionMenu(id, label, items, selected, value =>
        {
            _focusId = "AdminInsightsFilter_" + id;
            return V.With(Page.Location, parameter, value.Length == 0 ? null : value);
        });
        AutomationProperties.SetName(button, name);
        AutomationProperties.SetItemStatus(button, label);
        button.MinWidth = 136;
        button.MaxWidth = 224;
        button.MinHeight = 32;
        return button;
    }

    private static FrameworkElement Unsupported()
    {
        var line = A.Text("", 14, A.Muted, trim: false);
        line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = AppStrings.Get("web.catalog.filters.heading", fallback: "Filters"), FontWeight = FontWeights.Bold });
        line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = " " + AppStrings.Get("error.capability_unsupported", fallback: "The server doesn't support this feature.") });
        AutomationProperties.SetLiveSetting(line, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(line, "AdminInsightsProblemsUnsupported");
        return line;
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

    /// <summary>A card's jump or a refused count: set the list's kind filter, or return to its first page when it is already set.</summary>
    private void Show(AdminInsightsProblemsJump jump)
    {
        Page.CancelProblemsScroll();
        _focusId = null;
        var view = View;
        if ((jump.Refused ? view.RefusalKind : view.ProblemKind) == jump.Kind)
        {
            _jump = (Page.Location, jump);
            Cursors.Go(jump.Refused ? L.Refusals : L.Problems, 0);
            Reload();
        }
        else
        {
            var target = V.With(Page.Location, jump.Refused ? V.RefusalKindParameter : V.ProblemKindParameter, jump.Kind);
            _jump = (target, jump);
            Page.ReplaceLocation(target);
        }
    }

    /// <summary>A line that counts refused starts; with the paged lists it is a link to them.</summary>
    private FrameworkElement RefusedLine(string text, string kind, long count, string card, bool paged)
    {
        var line = Line(text);
        if (!paged || count <= 0) return line;
        line.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
        var link = A.TextRoom(A.Plain(line, text));
        link.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetAutomationId(link, $"AdminInsightsProblemsRefusedLink_{card}_{kind}");
        link.Click += (_, _) => Show(new(true, kind));
        return link;
    }

    private FrameworkElement Card(string id, string label, long value, UIElement subtext, AdminInsightsProblemsJump? jump, ActivityTone? accent = null)
    {
        var card = (Border)AdminInsightsUi.KpiCard(label, P.Number(value), subtext, accent);
        AutomationProperties.SetAutomationId(card, "AdminInsightsProblemsCard_" + id);
        AutomationProperties.SetName(card, label);
        if (jump == null) return card;
        // Official InsightKpiCard: the whole card is one button under its text, so the links and the info button keep their own presses.
        var content = (StackPanel)card.Child;
        card.Child = null;
        LetPressesThrough(content);
        ((TextBlock)content.Children[0]).Padding = new(0, 0, 20, 0);
        content.Margin = card.Padding;
        var arrow = A.Icon("arrow-down", 14, A.Muted);
        arrow.HorizontalAlignment = HorizontalAlignment.Right;
        arrow.VerticalAlignment = VerticalAlignment.Top;
        var press = A.Plain(arrow, label, card.Padding);
        press.HorizontalAlignment = HorizontalAlignment.Stretch;
        press.VerticalAlignment = VerticalAlignment.Stretch;
        press.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        press.VerticalContentAlignment = VerticalAlignment.Stretch;
        press.CornerRadius = card.CornerRadius;
        AutomationProperties.SetAutomationId(press, "AdminInsightsProblemsJump_" + id);
        press.Click += (_, _) => Show(jump);
        var rest = card.Background;
        press.PointerEntered += (_, _) => card.Background = A.Solid(A.Mix(A.Surface, A.Foreground, 0.05));
        press.PointerExited += (_, _) => card.Background = rest;
        card.Padding = new(0);
        card.Child = new Grid { Children = { press, content } };
        return card;
    }

    /// <summary>Plain text over the card's button must not take its presses.</summary>
    private static void LetPressesThrough(UIElement element)
    {
        switch (element)
        {
            case TextBlock text: text.IsHitTestVisible = false; break;
            case Panel panel: foreach (var child in panel.Children) LetPressesThrough(child); break;
            case Border { Child: { } child }: LetPressesThrough(child); break;
        }
    }

    private FrameworkElement Cards(AdminInsightsProblemsReport data, bool paged)
    {
        var totals = data.Totals;
        var fault = totals.RefusedStarts.Fault;
        AdminInsightsProblemsJump? Jump(string card) => paged ? Timeline.Card(data, card) : null;
        // The fifth card takes the whole second row at two columns (sm:col-span-2 xl:col-span-1).
        var grid = new AdminInsightsGrid(12, (AdminInsightsGrid.Sm, 2), (AdminInsightsGrid.Xl, 5)) { FillLastRow = true };
        var problems = P.ProblemsCardLines(data);
        grid.Add(Card("problems", I("web.admin.insights.problems.card.problems"), totals.Problems,
            new StackPanel { Children = { Line(problems[0]), RefusedLine(problems[1], "fault", fault, "problems", paged) } },
            Jump("problems"), totals.Problems > 0 ? ActivityTone.Warning : null));
        var failed = P.FailedStartsCardLines(data);
        grid.Add(Card("failed", I("web.admin.insights.problems.card.failedStarts"), P.FailedStartsValue(data),
            new StackPanel { Children = { Line(failed[0]), RefusedLine(failed[1], "fault", fault, "failed", paged) } }, Jump("failed")));
        grid.Add(Card("buffering", I("web.admin.insights.problems.kind.heavyBuffering"), totals.HeavyBuffering, Unverified(data.Coverage), Jump("buffering")));
        grid.Add(Card("ended", I("web.admin.insights.problems.kind.endedBeforePicture"), totals.EndedBeforePicture,
            Line(I("web.admin.insights.problems.card.notCounted")), Jump("ended")));
        grid.Add(Card("unsupported", I("web.admin.insights.problems.kind.notSupported"), totals.RefusedStarts.NotSupported,
            NotSupported(data.NotSupportedReasons), Jump("unsupported")));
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

    private FrameworkElement? Notes(AdminInsightsProblemsReport data, bool paged)
    {
        var coverage = data.Coverage;
        var notes = P.Notes(data);
        if (notes.Count == 0) return null;
        var stack = new StackPanel { Spacing = 4 };
        var policy = data.Totals.RefusedStarts.Policy;
        var policyNote = policy > 0 ? I("web.admin.insights.problems.policyRefusals", ("policy", P.Number(policy))) : null;
        foreach (var note in notes) stack.Children.Add(note == policyNote ? RefusedLine(note, "policy", policy, "notes", paged) : Line(note));
        AutomationProperties.SetAutomationId(stack, "AdminInsightsProblemsNotes");
        return stack;
    }

    // ── Distribution ─────────────────────────────────────────

    private static Windows.UI.Color SeriesColor(int index) => index switch
    {
        0 => A.LabelColor(ActivityTone.Destructive),
        1 => A.LabelColor(ActivityTone.Warning),
        _ => IndigoLabel,
    };

    private static string Date(DateOnly day, bool year) => day.ToString(year ? "d MMM yyyy" : "d MMM", AppStrings.FormatCulture);

    /// <summary>Official <c>ProblemDistribution</c>: the columns and their legend when there is anything to count, then the total and the kind menu.</summary>
    private FrameworkElement Distribution(AdminInsightsProblemsPage data, bool refused, string? selected)
    {
        var id = refused ? "Refusals" : "Problems";
        var kinds = refused ? V.RefusalKinds : V.ProblemKinds;
        var labels = kinds.Select(kind => refused ? P.RefusalKindLabel(kind) : P.KindLabel(kind)).ToArray();
        var buckets = Timeline.Build(data, refused);
        var counts = Enumerable.Range(0, 3).Select(index => buckets.Sum(bucket => bucket.Counts[index])).ToArray();
        var total = counts.Sum();
        var title = I(refused ? "web.admin.insights.problems.refusedStarts" : "web.admin.insights.problems.recentProblems");
        var stack = new StackPanel { Spacing = 12 };
        if (total > 0)
        {
            static DateTimeOffset Instant(DateOnly day) => new(day.ToDateTime(default), TimeSpan.Zero);
            var ranges = buckets.ToDictionary(bucket => Instant(bucket.First),
                bucket => bucket.Last == bucket.First ? Date(bucket.First, year: true) : Date(bucket.First, year: true) + " – " + Date(bucket.Last, year: true));
            var chart = new DashboardStackedColumnChart
            {
                Columns = buckets.Select(bucket => new DashboardChartColumn(Instant(bucket.First), bucket.Counts.Select(count => (double)count).ToArray())).ToArray(),
                SeriesLabels = labels, AccessibleLabel = title, Histogram = true, HideLegend = true,
                ScaleMaximum = Timeline.ScaleMax(buckets), HighlightedSeries = Timeline.Highlighted(selected, kinds), SeriesColor = SeriesColor,
                FormatBucket = at => ranges.TryGetValue(at, out var range) ? range : Date(DateOnly.FromDateTime(at.UtcDateTime), year: true),
                FormatTick = at => Date(DateOnly.FromDateTime(at.UtcDateTime), year: false),
            };
            chart.Build();
            AutomationProperties.SetAutomationId(chart, "AdminInsightsProblemsChart_" + id);
            stack.Children.Add(chart);
            stack.Children.Add(Legend(id, refused, kinds, labels, counts, total, selected));
        }
        var unit = refused ? AdminTasksText.Message("web.admin.tasks.detail.columns.attempts") : I("web.admin.insights.devices.versions.sessionsColumn");
        var sum = A.Text("", 12, A.Muted, trim: false);
        sum.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = unit + "  " });
        sum.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = P.Number(total), FontWeight = FontWeights.Bold, Foreground = A.Solid(A.Foreground) });
        sum.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(sum, "AdminInsightsProblemsTotal_" + id);
        var parameter = refused ? V.RefusalKindParameter : V.ProblemKindParameter;
        var items = kinds.Select((kind, index) => (labels[index], kind)).ToList();
        if (!refused) items.Insert(0, (I("web.admin.insights.problems.card.problems"), V.BothProblemKinds));
        items.Insert(0, (LogsText.T("web.admin.diagnostics.filters.allTypes"), ""));
        var menu = Menu(refused ? "RefusalKind" : "ProblemKind", Column(refused ? "kind" : "problem"), parameter, selected ?? "", items);
        var row = new LogsWrapPanel { Spacing = 8, RowSpacing = 8, CenterItemsVertically = true };
        row.Children.Add(sum);
        row.Children.Add(menu);
        row.TrailingActions = menu;
        stack.Children.Add(new Border { BorderBrush = A.Solid(A.Border), BorderThickness = new(0, 1, 0, 0), Padding = new(0, 16, 0, 0), Child = row });
        return stack;
    }

    /// <summary>One button per kind with its count and share; a press filters the list to it, a second press clears the filter.</summary>
    private FrameworkElement Legend(string id, bool refused, IReadOnlyList<string> kinds, IReadOnlyList<string> labels, IReadOnlyList<long> counts, long total, string? selected)
    {
        var legend = new LogsWrapPanel { Spacing = 12, RowSpacing = 1, CenterItemsVertically = true };
        for (var index = 0; index < kinds.Count; index++)
        {
            var kind = kinds[index];
            var share = (counts[index] / (double)total).ToString("0.#%", AppStrings.FormatCulture);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new Border { Width = 9, Height = 9, CornerRadius = new(3), Background = A.Solid(SeriesColor(index)), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(A.Text(labels[index], 12, A.Foreground, FontWeights.SemiBold, trim: false));
            row.Children.Add(A.Text(P.Number(counts[index]), 14, A.Foreground, FontWeights.Bold, trim: false));
            row.Children.Add(A.Text(share, 12, A.Muted, FontWeights.Medium, trim: false));
            var pressed = kind == selected;
            var button = A.Plain(row, $"{labels[index]}, {P.Number(counts[index])}, {share}", new Thickness(10, 4, 10, 4));
            button.MinHeight = 32;
            button.CornerRadius = new(8);
            button.BorderThickness = new(1);
            button.BorderBrush = A.Solid(A.Border, pressed ? 1 : 0);
            button.Background = A.Solid(A.Foreground, pressed ? 0.08 : 0);
            button.HorizontalAlignment = HorizontalAlignment.Center;
            AutomationProperties.SetItemStatus(button, pressed ? "pressed" : "");
            var automation = $"AdminInsightsProblemsLegend_{id}_{kind}";
            AutomationProperties.SetAutomationId(button, automation);
            button.Click += (_, _) =>
            {
                _focusId = automation;
                Page.ReplaceLocation(V.With(Page.Location, refused ? V.RefusalKindParameter : V.ProblemKindParameter, pressed ? null : kind));
            };
            legend.Children.Add(button);
        }
        // Official: one under another below 730px.
        legend.SizeChanged += (_, args) =>
        {
            var stacked = args.NewSize.Width < 730;
            if (legend.Stacked == stacked) return;
            legend.Stacked = stacked;
            legend.InvalidateMeasure();
        };
        return legend;
    }

    // ── Pagination ───────────────────────────────────────────

    private FrameworkElement? Pager(L list, AdminInsightsPageInfo info, long? total, long? before, int rows, int size)
    {
        var page = Cursors.Page(list);
        return Part("pager" + list, [total, before, rows, size, page, info.HasMore, info.NextCursor], () =>
        {
            if (total is not > 0 || rows == 0) return null;
            var id = $"AdminInsightsProblemsPage_{list}_";
            var next = info.NextCursor;
            var pager = AutoscanUi.Pagination(id, total.Value, page, size, target =>
                {
                    if (Updating || !Cursors.Go(list, target, next)) return;
                    Page.CancelProblemsScroll();
                    _focusId = id + (target == 0 ? "First" : target > page ? "Next" : "Previous");
                    Reload();
                },
                chosen =>
                {
                    if (Updating) return;
                    _focusId = id + "Size";
                    Page.SetProblemsPageSize(list, chosen);
                },
                AdminInsightsProblemsPreferences.Sizes, summaryKey: null,
                cursor: (before ?? 0, rows, info.HasMore && !string.IsNullOrEmpty(next)));
            AutomationProperties.SetAutomationId(pager, "AdminInsightsProblemsPager_" + list);
            return pager;
        });
    }

    // ── Groups ───────────────────────────────────────────────

    private FrameworkElement GroupHeader(V view)
    {
        var header = new LogsWrapPanel { Spacing = 12, RowSpacing = 8, CenterItemsVertically = true };
        header.Children.Add(A.Text(I("web.admin.insights.problems.groupBy.label"), 12, A.Muted, FontWeights.Medium, trim: false));
        header.Children.Add(Menu("GroupBy", I("web.admin.insights.problems.groupBy.label"), V.GroupByParameter, view.GroupBy,
            V.GroupByValues.Select(value => (P.GroupByLabel(value), value)).ToArray()));
        header.Children.Add(Line(I("web.admin.insights.problems.groupBy.hint")));
        return header;
    }

    private FrameworkElement GroupList(AdminInsightsProblemsReport data, string empty, bool truncated)
    {
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(data.Groups.Count == 0 ? Empty(empty) : GroupTable(data));
        if (truncated) content.Children.Add(Line(P.Truncated(groups: true, data.Groups.Count)));
        return content;
    }

    private FrameworkElement GroupTable(AdminInsightsProblemsReport data)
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

    /// <summary>The client, the app version with its build where reported, and the device (official <c>ClientCell</c>).</summary>
    private static StackPanel Client(string name, string version, string build, string device)
    {
        var stack = TwoLines(P.DisplayName(name), AdminAppVersion.Format(version, build));
        if (P.DeviceLine(device) is { Length: > 0 } line) stack.Children.Add(Name(line, 11, muted: true));
        return stack;
    }

    private static FrameworkElement Empty(string message)
    {
        var line = A.Text(message, 14, A.Muted, trim: false);
        line.TextAlignment = TextAlignment.Center;
        line.HorizontalAlignment = HorizontalAlignment.Center;
        return new Border { Padding = new(0, 40, 0, 40), Child = line };
    }

    private static Border KindBadge(string text, string kind)
    {
        var (tone, label) = kind switch
        {
            "failed_start" or "fault" => (A.ToneColor(ActivityTone.Destructive), A.LabelColor(ActivityTone.Destructive)),
            "heavy_buffering" or "not_supported" => (A.ToneColor(ActivityTone.Warning), A.LabelColor(ActivityTone.Warning)),
            "ended_before_picture" or "policy" => (Indigo, IndigoLabel),
            _ => (A.ToneColor(ActivityTone.Muted), A.LabelColor(ActivityTone.Muted)),
        };
        var badge = A.Badge(text, tone, fontSize: 12, backgroundAlpha: 0.10, borderAlpha: 0.25, foreground: label, radius: 6);
        badge.HorizontalAlignment = HorizontalAlignment.Left;
        badge.Padding = new(8, 2, 8, 2);
        return badge;
    }

    private FrameworkElement ProblemList(IReadOnlyList<AdminInsightsProblemSession> problems, string empty, bool truncated)
    {
        if (problems.Count == 0) return Empty(empty);
        var content = new StackPanel { Spacing = 12, Children = { RecentTable(problems) } };
        if (truncated) content.Children.Add(Line(P.Truncated(groups: false, problems.Count)));
        return content;
    }

    /// <summary>The app's date and time format, as the other Insights tabs show instants.</summary>
    private static string Timestamp(string? iso) => AdminInsightsRules.FormatShortTimestamp(iso, format: DateTimeDisplay.FormatInsightsTimestamp);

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
            // Keep the clicked id even if it disappeared; a failed or empty result has no neighbors.
            void OpenSession() => _ = NavigateFromResultAsync((lease, result) =>
                (_session ??= new(Page)).Open(lease, result?.Problems.Select(row => row.SessionId) ?? [], id, open));
            open.Click += (_, _) => OpenSession();

            var evidence = Cell(P.Evidence(problem));
            evidence.MinWidth = 224;
            var row = table.AddRow([
                Cell(Timestamp(problem.StartedAt)), KindBadge(P.KindLabel(problem.Kind), problem.Kind), open,
                TwoLines(problem.UserName, P.ProfileLine(problem.UserName, problem.ProfileName)),
                Client(problem.ClientName, problem.ClientVersion, problem.ClientBuild, problem.DeviceModel),
                Cell(P.Method(problem.PlayMethod)), evidence]);
            Clickable(row, OpenSession);
        }
        return table;
    }

    private FrameworkElement RefusalList(IReadOnlyList<AdminInsightsProblemRefusal> refusals, bool truncated)
    {
        if (refusals.Count == 0) return Empty(AppStrings.Get("web.search.noMatches", fallback: "No matches"));
        var table = Table();
        table.Align(3, HorizontalAlignment.Right);
        Header(table, Column("last"), Column("reason"), Column("kind"), Column("times"), Column("title"), Column("who"), Column("clientDevice"));
        foreach (var refusal in refusals)
        {
            var (title, detail) = P.RowTitle(refusal.Title, null, null, null, refusal.MediaItemId);
            table.AddRow([
                Cell(Timestamp(refusal.LastAt)),
                Cell(P.RefusalReasonLabel(refusal.Reason)), KindBadge(P.RefusalKindLabel(refusal.Kind), refusal.Kind), Figure(refusal.Count),
                TwoLines(title, detail),
                TwoLines(refusal.UserName, P.ProfileLine(refusal.UserName, refusal.ProfileName)),
                Client(refusal.ClientName, refusal.ClientVersion, refusal.ClientBuild, refusal.DeviceModel)]);
        }
        var content = new StackPanel { Spacing = 12, Children = { table } };
        if (truncated) content.Children.Add(Line(P.Truncated(groups: false, refusals.Count)));
        return content;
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

    /// <summary>
    /// One list's card: its heading, what sits above the rows (the grouping, or the distribution), the rows and the pager. The card stays
    /// while its parts are replaced, so a page turn redraws only what changed.
    /// </summary>
    private sealed class ListCard
    {
        private readonly ContentControl? _heading;
        private readonly ContentControl _controls = Host(), _table = Host(), _pager = Host();
        private readonly Action<ContentControl> _focus;

        internal Border Root { get; }

        internal ListCard(string id, string? title, Action<ContentControl> focus)
        {
            _focus = focus;
            var stack = new StackPanel { Spacing = 0 };
            if (title != null)
            {
                _heading = new ContentControl
                {
                    Content = A.Text(title, 14, A.Foreground, FontWeights.Bold, trim: false), IsTabStop = false, UseSystemFocusVisuals = true,
                    HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 0, 0, 24),
                };
                AutomationProperties.SetName(_heading, title);
                AutomationProperties.SetHeadingLevel(_heading, AutomationHeadingLevel.Level2);
                AutomationProperties.SetAutomationId(_heading, id + "Heading");
                _heading.LostFocus += (_, _) => _heading.IsTabStop = false;
                stack.Children.Add(_heading);
            }
            stack.Children.Add(_controls);
            stack.Children.Add(_table);
            stack.Children.Add(_pager);
            Root = new Border { CornerRadius = new(16), Padding = new(24), Background = A.Solid(A.Surface), Child = stack };
            AutomationProperties.SetAutomationId(Root, id);
        }

        private static ContentControl Host() => new() { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch };

        internal void Set(FrameworkElement? controls, FrameworkElement? table, FrameworkElement? pager)
        {
            Fill(_controls, controls, new Thickness(0, 0, 0, _heading == null ? 24 : 12));
            Fill(_table, table, new Thickness(0));
            Fill(_pager, pager, new Thickness(0, 16, 0, 0));
        }

        private static void Fill(ContentControl host, FrameworkElement? content, Thickness margin)
        {
            if (!ReferenceEquals(host.Content, content)) host.Content = content;
            host.Margin = margin;
            host.Visibility = content == null ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>While a new answer loads, the pager is dimmed and takes no press (official <c>fieldset disabled</c>).</summary>
        internal void SetUpdating(bool updating)
        {
            _pager.IsEnabled = !updating;
            _pager.Opacity = updating ? 0.6 : 1;
        }

        /// <summary>Scrolls the card to the top and puts the focus on its heading (official <c>heading.focus</c> and <c>scrollIntoView</c>).</summary>
        internal void Reveal()
        {
            if (_heading == null) return;
            Root.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0 });
            _heading.IsTabStop = true;
            _focus(_heading);
        }
    }
}
