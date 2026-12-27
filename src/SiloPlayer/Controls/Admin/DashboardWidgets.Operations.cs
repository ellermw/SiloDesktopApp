using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Windows.UI;
using static SiloPlayer.Controls.Admin.DashboardUi;

namespace SiloPlayer.Controls.Admin;

internal static class DashboardSessionBadges
{
    public static (Color Background, Color Foreground, Color Border) Tone(string tone) => tone switch
    {
        "success" => (Alpha(Success, 0.1), Success, Alpha(Success, 0.15)),
        "info" => (Alpha(Info, 0.1), Info, Alpha(Info, 0.15)),
        "warning" => (Alpha(DashboardUi.Warning, 0.1), DashboardUi.Warning, Alpha(DashboardUi.Warning, 0.15)),
        "destructive" => (Alpha(Destructive, 0.1), Destructive, Alpha(Destructive, 0.15)),
        _ => (Surface, MutedForeground, BorderColor),
    };

    /// <summary>
    /// Now Playing's tag row is one line high (WebUI #4401 <c>max-h-[18px]</c>):
    /// the pills inherit its 12px line height, which with their 2px vertical
    /// padding and 1px border makes 18px. The profile pill keeps its own
    /// <c>leading-[1.1]</c>.
    /// </summary>
    public const double TagLineHeight = 12;

    private static Border Tag(Border pill)
    {
        var text = (TextBlock)pill.Child;
        text.LineHeight = TagLineHeight;
        text.MaxLines = 1;
        ToolTipService.SetToolTip(pill, text.Text);
        return pill;
    }

    /// <summary>Method, JF, client, route and profile badges in the WebUI's order.</summary>
    public static IEnumerable<FrameworkElement> For(DashboardSession session)
    {
        yield return MethodPill(DashboardPresentation.ClassifyMethod(session));
        if (session.IsJellyfinClient == true)
        {
            var jf = Tag(Pill(DashboardText.T("web.player.jellyfinSession.label"), Alpha(Jellyfin, 0.15), Jellyfin, Alpha(Jellyfin, 0.3)));
            ToolTipService.SetToolTip(jf, DashboardText.T("web.player.jellyfinSession.title"));
            yield return jf;
        }
        if (AdminActivityPresentation.IsTvOrigin(session.Origin)) yield return LivePill();
        // Ahead of the client, so a narrow card's one line keeps it; the network badge below is then left out.
        var direct = AdminActivityPresentation.IsSiloDirect(session.MediaTransport);
        if (direct)
        {
            var silo = Tag(Pill(DashboardText.T("web.player.routeBadge.siloDirect"), Alpha(Primary, 0.1), PrimaryText, Alpha(Primary, 0.2)));
            ToolTipService.SetToolTip(silo, DashboardText.T("web.player.routeBadge.siloDirectTitle"));
            AutomationProperties.SetAutomationId(silo, "SiloDirectBadge");
            yield return silo;
        }
        var client = DashboardPresentation.ClientLabel(session);
        if (client != "") yield return ClientPill(client, !string.IsNullOrEmpty(session.ClientUserAgent) ? session.ClientUserAgent : client);
        if (!string.IsNullOrEmpty(session.StreamLocation))
        {
            var location = Tag(Pill(session.StreamLocation == "local" ? DashboardText.T("web.player.routeBadge.local") : DashboardText.T("web.player.routeBadge.remote"),
                Alpha(Primary, 0.1), PrimaryText, Alpha(Primary, 0.2)));
            ToolTipService.SetToolTip(location, DashboardText.T("web.player.routeBadge.locationTitle", ("location", session.StreamLocation)));
            yield return location;
        }
        var provider = session.RoutingNetworkProvider;
        var networkName = !string.IsNullOrEmpty(provider) ? provider
            : provider == "" ? DashboardText.T("web.player.routeBadge.defaultNetwork") : DashboardText.T("web.player.routeBadge.unknownNetwork");
        var network = RoutePill(DashboardText.T("web.player.routeBadge.network"), networkName, Alpha(Primary, 0.1), PrimaryText, Alpha(Primary, 0.2));
        ToolTipService.SetToolTip(network, !string.IsNullOrEmpty(provider) ? DashboardText.T("web.player.routeBadge.networkTitle", ("name", provider))
            : provider == "" ? DashboardText.T("web.player.routeBadge.defaultNetworkTitle") : DashboardText.T("web.player.routeBadge.unknownNetworkTitle"));
        AutomationProperties.SetName(network, DashboardText.T("web.player.routeBadge.networkAria", ("name", networkName)));
        if (!direct) yield return network;
        foreach (var node in DashboardPresentation.RouteNodes(session))
        {
            var (nbg, nfg, nborder) = node.Kind switch
            {
                "transcode" => (Alpha(DashboardUi.Warning, 0.1), DashboardUi.Warning, Alpha(DashboardUi.Warning, 0.25)),
                "proxy" => (Alpha(Info, 0.1), Info, Alpha(Info, 0.25)),
                _ => (Alpha(Primary, 0.05), PrimaryText, Alpha(Primary, 0.1)),
            };
            var text = node.Kind is "transcode" or "proxy" ? $"{node.Label} · {node.Name}" : node.Kind == "server" ? DashboardText.T("web.player.routeBadge.apiServer") : node.Name;
            var badge = node.Kind is "transcode" or "proxy" ? RoutePill(node.Label, node.Name, nbg, nfg, nborder) : Tag(Pill(text, nbg, nfg, nborder));
            var serves = session.RoutingEgress == "api" ? "yes" : "no";
            ToolTipService.SetToolTip(badge, node.Kind != "server"
                ? DashboardText.T("web.player.routeBadge.nodeTitle", ("label", node.Label), ("name", node.Name))
                : !string.IsNullOrEmpty(session.ReportingNode)
                    ? DashboardText.T("web.player.routeBadge.apiServerNodeTitle", ("serves", serves), ("node", session.ReportingNode))
                    : DashboardText.T("web.player.routeBadge.apiServerTitle", ("serves", serves)));
            yield return badge;
        }
        var profile = !string.IsNullOrEmpty(session.ProfileName) ? session.ProfileName : session.ProfileId;
        if (!string.IsNullOrEmpty(profile)) yield return ProfilePill(profile);
    }

    /// <summary>Method, Live, client and profile of somebody watching a live channel (WebUI <c>LiveStreamCard</c>).</summary>
    public static IEnumerable<FrameworkElement> For(AdminLiveEntry entry)
    {
        yield return MethodPill(entry.Method);
        yield return LivePill();
        if (AdminLiveActivityPresentation.Client(entry.Viewer) is { Length: > 0 } client) yield return ClientPill(client, client);
        if (!string.IsNullOrEmpty(entry.Viewer.ProfileName)) yield return ProfilePill(entry.Viewer.ProfileName);
    }

    private static Border MethodPill(string method)
    {
        var (label, tone) = DashboardPresentation.MethodMeta(method);
        var (bg, fg, border) = Tone(tone);
        return Tag(Pill(label, bg, fg, border));
    }

    private static Border LivePill()
    {
        var live = Tag(Pill(AdminActivityPresentation.TvOriginLabel, Res("SecondaryBackgroundColor", "#232328"), Res("SecondaryForegroundColor", "#D0D0D6"), BorderColor));
        ToolTipService.SetToolTip(live, AdminActivityPresentation.TvOriginTitle);
        AutomationProperties.SetAutomationId(live, "TvOriginPill");
        return live;
    }

    private static Border ClientPill(string label, string tip)
    {
        var pill = Tag(Pill(label, Alpha(Muted, 0.3), MutedForeground, Alpha(BorderColor, 0.6)));
        pill.MaxWidth = 144;
        ToolTipService.SetToolTip(pill, tip);
        return pill;
    }

    private static Border RoutePill(string label, string name, Color background, Color foreground, Color border)
    {
        var pill = Pill(label + " · " + name, background, foreground, border);
        var row = new Grid { ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var prefix = Text(label, 9, Semibold, foreground, lineHeight: TagLineHeight);
        prefix.MaxLines = 1;
        row.Children.Add(prefix);
        var separator = Text("·", 9, Semibold, foreground, lineHeight: TagLineHeight);
        separator.MaxLines = 1;
        Grid.SetColumn(separator, 1); row.Children.Add(separator);
        var value = Text(name, 9, Semibold, foreground, trim: true, lineHeight: TagLineHeight);
        value.MaxLines = 1;
        Grid.SetColumn(value, 2); row.Children.Add(value);
        pill.Child = row;
        return pill;
    }

    public static Border ProfilePill(string label)
    {
        var pill = Tag(Pill(label, Alpha(Primary, 0.15), PrimaryText, Alpha(Primary, 0.3)));
        ((TextBlock)pill.Child).LineHeight = 9.9;
        return pill;
    }
}

/// <summary>One complete tag row at the current native/system typography size.</summary>
internal sealed class DashboardTagViewport : Panel
{
    private readonly WrapPanel _wrap = new() { HorizontalSpacing = 4, VerticalSpacing = 4 };

    public DashboardTagViewport(IEnumerable<FrameworkElement> badges)
    {
        foreach (var badge in badges) _wrap.Children.Add(badge);
        Children.Add(_wrap);
    }

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        // Measure without a height cap: both Windows text scaling and the app's
        // accessibility typography must leave the first row's pills whole.
        _wrap.Measure(new Windows.Foundation.Size(availableSize.Width, double.PositiveInfinity));
        return new Windows.Foundation.Size(_wrap.DesiredSize.Width, FirstRowHeight(availableSize.Width));
    }

    private double FirstRowHeight(double width)
    {
        // Match WrapPanel's row break rule; a taller pill on a later row must
        // not enlarge the viewport and expose that row above the clip.
        double rowWidth = 0, rowHeight = 0;
        var first = true;
        foreach (var child in _wrap.Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            var desired = child.DesiredSize;
            var withGap = desired.Width + (first ? 0 : _wrap.HorizontalSpacing);
            if (!first && rowWidth + withGap > width + LayoutTolerance.Fit) break;
            rowWidth += withGap;
            rowHeight = Math.Max(rowHeight, desired.Height);
            first = false;
        }
        return rowHeight;
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
    {
        // Keep wrapped rows laid out below the clip, not squeezed into it.
        _wrap.Arrange(new Windows.Foundation.Rect(0, 0, finalSize.Width, Math.Max(finalSize.Height, _wrap.DesiredSize.Height)));
        Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, finalSize.Width, Math.Min(finalSize.Height, FirstRowHeight(finalSize.Width))) };
        return finalSize;
    }
}

/// <summary>
/// Active streams as cards. An idle server collapses to a one-row strip; a
/// fixed-height widget shows only whole cards within its full height, and the
/// header's "View all" counts every stream (WebUI #4401 dropped "+N more").
/// Tags are capped at one line so every card, and so every row, is even.
/// Cards pair up only when the widget's own content box is wide enough
/// (WebUI #3726 <c>@container</c> / <c>@2xl:grid-cols-2</c>), independent of the
/// viewport and the grid mode.
/// </summary>
internal sealed class NowPlayingWidget : DashboardWidgetView
{
    private const int MaxRenderedStreams = 40;
    private const int StackedStreamLimit = 4;
    private readonly Dictionary<string, StreamCardView> _streamCards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DashboardLiveStreamCard> _liveCards = new(StringComparer.Ordinal);
    /// <summary>Every card in the order shown: library sessions, then people watching live channels.</summary>
    private readonly List<(FrameworkElement Element, Action<bool> SetShown)> _shownCards = [];
    private readonly List<Action<DateTimeOffset>> _livePositions = [];
    private readonly DispatcherTimer _positionTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Grid? _liveRoot;
    private Grid? _liveHeader;
    private TextBlock? _liveUnread;
    private Grid? _cards;
    private Grid? _viewport;
    private int _visible = int.MaxValue;
    private int _headerCount;
    private bool _fitQueued;
    /// <summary>Library sessions and live viewers in the last reads; the header's "View all" is the only count of them.</summary>
    public int SessionCount { get; private set; }
    private double _contentWidth;
    private bool _widthRenderQueued;

    public NowPlayingWidget(DashboardWidgetContext c) : base(c)
    {
        // The widget has no padding of its own, so its arranged width is the
        // card container's width. The slot width comes from the grid span, never
        // from the cards, so re-rendering on a threshold crossing cannot feed back.
        SizeChanged += OnWidthChanged;
        _positionTimer.Tick += (_, _) =>
        {
            if (!CanTickPositions) { _positionTimer.Stop(); return; }
            var now = Now;
            foreach (var update in _livePositions) update(now);
        };
        Loaded += (_, _) =>
        {
            Store.SessionPosterUrlsChanged += UpdatePosters;
            SyncPositionTimer();
        };
        Unloaded += (_, _) =>
        {
            _positionTimer.Stop();
            Store.SessionPosterUrlsChanged -= UpdatePosters;
        };
    }

    private bool CanTickPositions => IsLoaded && Store.IsCurrent && Store.CanApplyRealtimeUpdates && _livePositions.Count > 0;

    internal void SyncPositionTimer()
    {
        if (!CanTickPositions) _positionTimer.Stop();
        else if (!_positionTimer.IsEnabled) _positionTimer.Start();
    }

    private void UpdatePosters(IReadOnlyList<DashboardSession> sessions)
    {
        foreach (var session in sessions)
            if (_streamCards.TryGetValue(session.SessionId, out var card)) card.SetPoster(session.PosterUrl);
    }

    /// <summary>Card columns the last render used.</summary>
    public int Columns { get; private set; } = 1;

    /// <summary>The measured content width the column count follows.</summary>
    public double ContentWidth => _contentWidth;

    private static int ColumnsFor(double contentWidth) => DashboardGridPlacement.NowPlayingColumns(contentWidth);

    private void OnWidthChanged(object sender, SizeChangedEventArgs e)
    {
        _contentWidth = e.NewSize.Width;
        if (ColumnsFor(_contentWidth) == Columns || _widthRenderQueued) return;
        // Coalesce a drag's burst of sizes into one render that reads the latest
        // width, outside the layout pass that reported it.
        _widthRenderQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _widthRenderQueued = false;
            if (ColumnsFor(_contentWidth) != Columns) Refresh();
        });
    }

    protected override IEnumerable<string> Keys => [DashboardDataStore.Sessions];
    protected override bool ShowsLive => true;

    protected override void UpdateClock()
    {
        var now = Now;
        foreach (var card in _streamCards.Values) card.UpdateElapsed(now);
        foreach (var card in _liveCards.Values) card.UpdateElapsed(now);
    }

    protected override FrameworkElement Render()
    {
        var state = Store.Get(DashboardDataStore.Sessions);
        // A failed refetch leaves stale library data in the query cache. Do not count it as current.
        IReadOnlyList<DashboardSession> sessions = state.Error == null ? state.As<IReadOnlyList<DashboardSession>>() ?? [] : [];
        var live = Live;
        var count = SessionCount = sessions.Count + live.Entries.Count;
        // Library streams show as soon as they are read, whatever the live list does.
        var loading = state.IsLoading || live.Pending && count == 0 && state.Error == null;
        // Width, not grid mode, picks the columns of cards and skeleton alike;
        // the fixed-rows rule below still follows the viewport (min-width 1024px).
        Columns = ColumnsFor(_contentWidth > 0 ? _contentWidth : ActualWidth);
        // Only a successful, genuinely empty read earns the strip; loading and errors keep full height.
        var idle = !loading && state.Error == null && !live.Failed && count == 0;
        C.SetCollapsed(idle);
        var activity = C.Navigate(DashboardDestination.Activity);
        _livePositions.Clear();
        if (count > 0) return RenderStreams(sessions, live, activity, StreamsTile.LibraryNotice(state));
        _positionTimer.Stop();
        _streamCards.Clear();
        _liveCards.Clear();
        _shownCards.Clear();
        _liveUnread = null;
        _liveRoot = _liveHeader = _cards = _viewport = null;
        if (idle)
        {
            var strip = new Grid { ColumnSpacing = 12, VerticalAlignment = VerticalAlignment.Center };
            strip.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            strip.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            strip.Children.Add(Text(T("web.admin.dashboard.widgets.nowPlaying.title"), 16, Bold));
            var idleText = Text(T("web.admin.dashboard.widgets.nowPlaying.idle"), 14, color: MutedForeground, trim: true);
            idleText.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(idleText, 1);
            strip.Children.Add(idleText);
            var link = Destination(T("web.admin.dashboard.widgets.nowPlaying.viewActivity"), 11, activity);
            link.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(link, 2);
            strip.Children.Add(link);
            return strip;
        }
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = Fixed ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var head = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        head.Children.Add(Text(T("web.admin.dashboard.widgets.nowPlaying.title"), 16, Bold));
        root.Children.Add(head);
        if (live.Failed) root.Children.Add(LiveUnread());
        var columns = Columns;
        FrameworkElement body;
        if (loading)
        {
            var skeletons = new Grid { ColumnSpacing = 14 };
            for (var i = 0; i < columns; i++) skeletons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var i = 0; i < (columns == 2 ? 2 : 1); i++)
            {
                var skeleton = Skeleton(120, 20);
                Grid.SetColumn(skeleton, i);
                skeletons.Children.Add(skeleton);
            }
            body = columns == 2 ? skeletons : Column(14, Skeleton(120, 20), Skeleton(120, 20));
        }
        // Nobody plays from the library, and the live list could not be read: the line above says so.
        else if (state.Error == null) return root;
        else body = SectionError(T("web.admin.dashboard.widgets.nowPlaying.loadFailed"));
        Grid.SetRow(body, 2);
        root.Children.Add(body);
        return root;
    }

    private static void AddViewAll(Grid header, int count, Action? activity)
    {
        var all = Destination(T("web.admin.dashboard.widgets.nowPlaying.viewAll", ("count", (long)count), ("count_text", (long)count)), 11, activity);
        all.HorizontalAlignment = HorizontalAlignment.Right;
        all.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(all);
    }

    /// <summary>The line that says the live viewers could not be read (WebUI <c>mb-2 text-xs</c>, a status).</summary>
    private static TextBlock LiveUnread()
    {
        var line = Text(AdminLiveActivityText.T("web.admin.dashboard.widgets.liveUnread"), 12, color: MutedForeground, wrap: true);
        line.Margin = new Thickness(0, 0, 0, 8);
        AutomationProperties.SetAutomationId(line, "DashboardLiveUnread");
        AutomationProperties.SetLiveSetting(line, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        Grid.SetRow(line, 1);
        return line;
    }

    private FrameworkElement RenderStreams(IReadOnlyList<DashboardSession> sessions, AdminLiveViewersSnapshot live, Action? activity, string? libraryNotice)
    {
        var count = sessions.Count + live.Entries.Count;
        if (_liveRoot == null)
        {
            _liveRoot = new Grid();
            _liveRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _liveRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _liveRoot.RowDefinitions.Add(new RowDefinition());
            _liveHeader = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            _liveHeader.Children.Add(Text(T("web.admin.dashboard.widgets.nowPlaying.title"), 16, Bold));
            _liveRoot.Children.Add(_liveHeader);
            _liveUnread = LiveUnread();
            _liveRoot.Children.Add(_liveUnread);
            _headerCount = 0;
            _cards = new Grid { ColumnSpacing = 14, RowSpacing = 14, VerticalAlignment = VerticalAlignment.Top };
            _viewport = new Grid { Children = { _cards } };
            Grid.SetRow(_viewport, 2);
            _liveRoot.Children.Add(_viewport);
            _viewport.SizeChanged += (_, _) => Fit();
            _cards.SizeChanged += (_, _) => Fit();
        }
        var grid = _cards!;
        var header = _liveHeader!;
        var notice = live.Failed ? AdminLiveActivityText.T("web.admin.dashboard.widgets.liveUnread") : "";
        if (libraryNotice != null) notice = notice.Length == 0 ? libraryNotice : libraryNotice + " · " + notice;
        _liveUnread!.Text = notice;
        _liveUnread.Visibility = notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _liveRoot.RowDefinitions[2].Height = Fixed ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        if (_headerCount != count)
        {
            if (header.Children.Count > 1) header.Children.RemoveAt(1);
            AddViewAll(header, count, activity);
            _headerCount = count;
        }

        var limit = Fixed ? MaxRenderedStreams : StackedStreamLimit;
        var rendered = sessions.DistinctBy(session => session.SessionId).Take(limit).ToArray();
        var watching = live.Entries.Take(limit - rendered.Length).ToArray();
        var visibleIds = rendered.Select(session => session.SessionId).ToHashSet(StringComparer.Ordinal);
        var watchingIds = watching.Select(entry => entry.SessionId).ToHashSet(StringComparer.Ordinal);
        var layoutChanged = grid.ColumnDefinitions.Count != Columns || _streamCards.Count != rendered.Length || _liveCards.Count != watching.Length;
        foreach (var id in _liveCards.Keys.Where(id => !watchingIds.Contains(id)).ToArray())
        {
            grid.Children.Remove(_liveCards[id].Element);
            _liveCards.Remove(id);
            layoutChanged = true;
        }
        foreach (var id in _streamCards.Keys.Where(id => !visibleIds.Contains(id)).ToArray())
        {
            grid.Children.Remove(_streamCards[id].Element);
            _streamCards.Remove(id);
            layoutChanged = true;
        }
        while (grid.ColumnDefinitions.Count > Columns) grid.ColumnDefinitions.RemoveAt(grid.ColumnDefinitions.Count - 1);
        while (grid.ColumnDefinitions.Count < Columns) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var rows = (rendered.Length + watching.Length + Columns - 1) / Columns;
        while (grid.RowDefinitions.Count > rows) grid.RowDefinitions.RemoveAt(grid.RowDefinitions.Count - 1);
        while (grid.RowDefinitions.Count < rows) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var now = Now;
        _shownCards.Clear();
        void Place(FrameworkElement element, Action<bool> setShown)
        {
            var i = _shownCards.Count;
            _shownCards.Add((element, setShown));
            // The keyboard and screen readers follow the children, so they stand in the order shown.
            var at = grid.Children.IndexOf(element);
            if (at != i) grid.Children.Move((uint)at, (uint)i);
            if (Grid.GetColumn(element) == i % Columns && Grid.GetRow(element) == i / Columns) return;
            Grid.SetColumn(element, i % Columns);
            Grid.SetRow(element, i / Columns);
            layoutChanged = true;
        }
        for (var i = 0; i < rendered.Length; i++)
        {
            var session = rendered[i];
            if (!_streamCards.TryGetValue(session.SessionId, out var card))
            {
                _streamCards[session.SessionId] = card = CreateStreamCard();
                grid.Children.Add(card.Element);
                layoutChanged = true;
            }
            card.Update(session);
            card.UpdateElapsed(now);
            card.UpdatePosition(now);
            if (AdminActivityPresentation.GetLivePositionObservation(session.IsPaused, session.PositionUpdatedAt) != null)
                _livePositions.Add(card.UpdatePosition);
            Place(card.Element, card.SetShown);
        }
        foreach (var entry in watching)
        {
            if (!_liveCards.TryGetValue(entry.SessionId, out var card))
            {
                _liveCards[entry.SessionId] = card = new DashboardLiveStreamCard(C);
                grid.Children.Add(card.Element);
                layoutChanged = true;
            }
            card.Update(entry);
            card.UpdateElapsed(now);
            Place(card.Element, card.SetShown);
        }
        SyncPositionTimer();
        if (layoutChanged) _visible = int.MaxValue;
        if (!_fitQueued)
        {
            _fitQueued = true;
            DispatcherQueue.TryEnqueue(() =>
            {
                _fitQueued = false;
                if (!ReferenceEquals(grid, _cards) || !Store.IsCurrent) return;
                grid.UpdateLayout();
                Fit();
            });
        }
        return _liveRoot;
    }

    /// <summary>Shows as many whole cards as fit; keeps hidden ones laid out so a taller widget can re-measure.</summary>
    private void Fit()
    {
        if (_cards == null || _viewport == null) return;
        var height = _viewport.ActualHeight;
        var cards = _shownCards;
        if (cards.Count == 0 || height <= 0) return;
        double Bottom(FrameworkElement card)
        {
            var row = Grid.GetRow(card);
            double offset = 0;
            for (var r = 0; r < row; r++) offset += _cards.RowDefinitions[r].ActualHeight + _cards.RowSpacing;
            return offset + _cards.RowDefinitions[row].ActualHeight;
        }
        var next = int.MaxValue;
        if (Fixed && Bottom(cards[^1].Element) > height)
        {
            // Keep one card even in a widget too short for it: an empty widget
            // reads as an error, and the card clips cleanly at the edge.
            next = Math.Max(1, cards.FindIndex(card => Bottom(card.Element) > height));
        }
        var visible = Math.Min(next, cards.Count);
        if (visible == _visible) return;
        _visible = visible;
        for (var i = 0; i < cards.Count; i++)
            cards[i].SetShown(i < visible);
    }

    private sealed record StreamCardView(Border Element, Action<DashboardSession> Update, Action<string?> SetPoster,
        Action<DateTimeOffset> UpdateElapsed, Action<DateTimeOffset> UpdatePosition, Action<bool> SetShown);

    private StreamCardView CreateStreamCard()
    {
        const string prefix = "web.admin.dashboard.widgets.nowPlaying.";
        var poster = new Grid { Width = 60, Height = 90, VerticalAlignment = VerticalAlignment.Top };
        var frame = new Border { Background = B(Surface), BorderBrush = B(BorderColor), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12) };
        var (image, artwork) = CreatePoster(60, 90);
        var play = Icon("play", 20, Alpha(PrimaryText, 0.4));
        play.HorizontalAlignment = HorizontalAlignment.Center;
        play.VerticalAlignment = VerticalAlignment.Center;
        frame.Child = new Grid { Children = { image, play } };
        poster.Children.Add(frame);

        var shade = new Border { Background = B(Hex("#59000000")), CornerRadius = new CornerRadius(12), IsHitTestVisible = false };
        var paused = new Border
        {
            Background = B(BackgroundColor, 0.9), BorderBrush = B(BorderColor, 0.4), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(999),
            Padding = new Thickness(8, 4, 8, 4), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = Row(4, Icon("pause", 12, Foreground), Text(T(prefix + "paused"), 10, Semibold)),
        };
        Stadium(paused);
        // Measure the badge outside the 60px poster so WinUI leaves both ends visible.
        paused.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var overlay = new Canvas { Width = 60, Height = 90, IsHitTestVisible = false };
        Canvas.SetLeft(paused, (60 - paused.DesiredSize.Width) / 2);
        Canvas.SetTop(paused, (90 - paused.DesiredSize.Height) / 2);
        overlay.Children.Add(paused);
        poster.Children.Add(shade);
        poster.Children.Add(overlay);

        var info = new Grid();
        info.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        info.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        info.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        info.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        info.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var titleText = Text("", 14, Bold, trim: true);
        FrameworkElement titleView = titleText;
        info.Children.Add(titleView);
        var sub = Text("", 12, color: MutedForeground, trim: true);
        sub.Margin = new Thickness(0, 0, 0, 6);
        Grid.SetRow(sub, 1);
        var tags = new Border { Margin = new Thickness(0, 0, 0, 6) };
        Grid.SetRow(tags, 2);
        info.Children.Add(tags);

        var userRow = new Grid { ColumnSpacing = 6 };
        userRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        userRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        userRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var avatarSlot = new Border { VerticalAlignment = VerticalAlignment.Center };
        userRow.Children.Add(avatarSlot);
        var userSlot = new Border { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(userSlot, 1);
        userRow.Children.Add(userSlot);
        // The name truncates before the times.
        var time = Text("", 10, color: MutedForeground);
        var position = new Microsoft.UI.Xaml.Documents.Run();
        var elapsed = new Microsoft.UI.Xaml.Documents.Run();
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(position, FontNumeralAlignment.Tabular);
        time.Inlines.Add(position);
        time.Inlines.Add(elapsed);
        time.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(time, 2);
        userRow.Children.Add(time);
        Grid.SetRow(userRow, 4);
        info.Children.Add(userRow);
        var content = new Grid { ColumnSpacing = 14 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(poster);
        Grid.SetColumn(info, 1);
        content.Children.Add(info);
        var card = new Border { Background = SurfacePanel, CornerRadius = new CornerRadius(20), Padding = new Thickness(14), Child = content };

        void SetLinkFocus()
        {
            foreach (var link in new[] { titleView, avatarSlot.Child, userSlot.Child }.OfType<Button>())
                link.IsTabStop = link.IsEnabled = card.IsHitTestVisible;
        }

        void SetShown(bool shown)
        {
            card.Opacity = shown ? 1 : 0;
            card.IsHitTestVisible = shown;
            AutomationProperties.SetAccessibilityView(card, shown ? Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content : Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            SetLinkFocus();
        }

        void SetPoster(string? source)
        {
            var url = SiloPlayer.Helpers.AdminPosterArtwork.WebUrl(C.ResolveImage(source));
            artwork.SetUrl(url);
            image.Visibility = url == null ? Visibility.Collapsed : Visibility.Visible;
            play.Visibility = url == null ? Visibility.Visible : Visibility.Collapsed;
        }

        DashboardSession? previous = null;
        var justNow = T(prefix + "justNow");
        void UpdatePosition(DateTimeOffset now)
        {
            if (previous is not { } session) return;
            var playback = AdminActivityPresentation.FormatPlaybackPosition(session, now);
            if (position.Text == playback) return;
            position.Text = playback;
            AutomationProperties.SetName(time, playback + elapsed.Text);
        }
        void UpdateElapsed(DateTimeOffset now)
        {
            var label = " · " + (DashboardFormat.RelativeTime(previous?.StartedAt, now, floor: true, justNow) ?? "");
            if (elapsed.Text == label) return;
            elapsed.Text = label;
            AutomationProperties.SetName(time, position.Text + label);
        }

        void Update(DashboardSession session)
        {
            if (previous == session) return;
            if (previous == null || previous.PosterUrl != session.PosterUrl) SetPoster(session.PosterUrl);
            var dim = session.IsPaused ? 0.45 : 1;
            image.Opacity = play.Opacity = dim;
            shade.Visibility = overlay.Visibility = session.IsPaused ? Visibility.Visible : Visibility.Collapsed;

            var title = DashboardPresentation.NowPlayingTitle(session);
            titleText.Text = title;
            if (previous?.MediaItemId != session.MediaItemId)
            {
                info.Children.Remove(titleView);
                if (titleView is Button oldLink) oldLink.Content = null;
                titleView = titleText;
                if (!string.IsNullOrEmpty(session.MediaItemId) && C.OpenItem?.Invoke(session.MediaItemId) is { } openItem)
                {
                    var titleLink = SiloPlayer.Controls.AdminMonitorUi.LinkButton(titleText, title, Foreground);
                    titleLink.HorizontalAlignment = HorizontalAlignment.Left;
                    titleLink.Click += (_, _) => openItem();
                    titleView = titleLink;
                }
                info.Children.Insert(0, titleView);
            }
            if (titleView is Button) AutomationProperties.SetName(titleView, title);
            // The title and subtitle keep the same gap to the tag row.
            var subtitle = AdminActivityPresentation.GetPlaybackSessionSubtitle(session);
            if (subtitle != null)
            {
                sub.Text = subtitle;
                if (!info.Children.Contains(sub)) info.Children.Insert(1, sub);
            }
            else info.Children.Remove(sub);
            titleView.Margin = subtitle == null ? new Thickness(0, 0, 0, 6) : new Thickness(0);

            if (previous == null || !SameBadges(previous, session))
                tags.Child = new DashboardTagViewport(DashboardSessionBadges.For(session));

            if (previous == null || previous.UserId != session.UserId || previous.Username != session.Username)
            {
                (avatarSlot.Child, userSlot.Child) = UserViews(C, session.UserId, DashboardPresentation.SessionUser(session, "nowPlaying"));
            }
            SetLinkFocus();
            previous = session;
        }

        return new StreamCardView(card, Update, SetPoster, UpdateElapsed, UpdatePosition, SetShown);
    }

    /// <summary>The account's initial and name, each a link to the account when that page can open.</summary>
    internal static (FrameworkElement Avatar, FrameworkElement Name) UserViews(DashboardWidgetContext context, string? userId, string user)
    {
        var avatar = Avatar(user, 22, 9);
        var name = Text(user, 12, Medium, trim: true);
        name.VerticalAlignment = VerticalAlignment.Center;
        if (string.IsNullOrEmpty(userId) || context.OpenHref?.Invoke("/admin/users/" + Uri.EscapeDataString(userId)) is not { } openUser) return (avatar, name);
        var avatarLink = SiloPlayer.Controls.AdminMonitorUi.Plain(avatar, user);
        avatarLink.Width = avatarLink.Height = 22;
        avatarLink.CornerRadius = new CornerRadius(11);
        avatarLink.Click += (_, _) => openUser();
        var nameLink = SiloPlayer.Controls.AdminMonitorUi.LinkButton(name, user, Foreground);
        nameLink.Click += (_, _) => openUser();
        return (avatarLink, nameLink);
    }

    private static bool SameBadges(DashboardSession before, DashboardSession after)
        => DashboardPresentation.ClassifyMethod(before) == DashboardPresentation.ClassifyMethod(after)
            && before.IsJellyfinClient == after.IsJellyfinClient
            && before.Origin == after.Origin
            && DashboardPresentation.ClientLabel(before) == DashboardPresentation.ClientLabel(after)
            && before.ClientUserAgent == after.ClientUserAgent
            && before.StreamLocation == after.StreamLocation
            && before.MediaTransport == after.MediaTransport
            && before.RoutingNetworkProvider == after.RoutingNetworkProvider
            && before.ProfileId == after.ProfileId && before.ProfileName == after.ProfileName
            && DashboardPresentation.RouteNodes(before).SequenceEqual(DashboardPresentation.RouteNodes(after));

    internal static FrameworkElement Avatar(string name, double size, double fontSize)
        => new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = B(Primary), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = name.Length > 0 ? name[..1].ToUpperInvariant() : "", FontSize = fontSize, FontWeight = Bold, Foreground = B(PrimaryForeground), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
}

/// <summary>Stream nodes grouped by deployment group, worst first; columns follow the card width.</summary>
internal sealed class TranscodeNodesWidget(DashboardWidgetContext c) : DashboardWidgetView(c)
{
    private double _width;
    private Grid? _table;
    protected override IEnumerable<string> Keys => [DashboardDataStore.Nodes, DashboardDataStore.Build];

    /// <summary>
    /// Sample staleness, the attention order and the "checked" age all follow the clock, but only inside the table. A tick refills
    /// that grid and leaves the card, its scroller and the header's Manage link alone, so keyboard focus stays where it was.
    /// </summary>
    protected override void UpdateClock()
    {
        if (_table == null) return;
        var state = Store.Get(DashboardDataStore.Nodes);
        var nodes = state.As<IReadOnlyList<DashboardNode>>() ?? [];
        // Anything but a loaded list has a render queued that replaces the table.
        if (state.IsLoading || state.Error != null || nodes.Count == 0) return;
        Table(nodes, Revision(), _table);
        ApplyTextSize(_table);
    }

    private string? Revision()
    {
        var revision = Store.Get(DashboardDataStore.Build).As<DashboardBuildInfo>()?.Revision;
        return string.IsNullOrEmpty(revision) ? null : revision;
    }

    protected override FrameworkElement Render()
    {
        _table = null;
        var state = Store.Get(DashboardDataStore.Nodes);
        var revision = Revision();
        var nodes = state.As<IReadOnlyList<DashboardNode>>() ?? [];
        var title = new Grid { ColumnSpacing = 10 };
        title.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        title.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        title.Children.Add(Text(T("web.admin.dashboard.widgets.transcodeNodes.title"), 14, Bold));
        if (nodes.Count > 0)
        {
            var summary = Text(DashboardPresentation.FleetSummary(nodes), 11, color: MutedForeground, trim: true);
            summary.VerticalAlignment = VerticalAlignment.Bottom;
            Grid.SetColumn(summary, 1);
            title.Children.Add(summary);
        }
        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.Children.Add(title);
        var manage = Link(T("web.admin.dashboard.widgets.transcodeNodes.manage"), "/admin/nodes");
        manage.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(manage, 1);
        header.Children.Add(manage);
        FrameworkElement body;
        if (state.IsLoading) body = Column(6, Skeleton(24, 6), Skeleton(24, 6), Skeleton(24, 6));
        else if (state.Error != null) body = SectionError(T("web.admin.dashboard.widgets.transcodeNodes.loadFailed"));
        else if (nodes.Count == 0) body = EmptyLine(T("web.admin.dashboard.widgets.transcodeNodes.empty"));
        else body = _table = Table(nodes, revision);
        var card = Card(header, body, paddingBottom: 12, gap: 0);
        SizeChanged -= OnResize;
        SizeChanged += OnResize;
        return card;
    }

    private void OnResize(object sender, SizeChangedEventArgs e)
    {
        var content = e.NewSize.Width - 48;
        static int Band(double w) => w < 360 ? 0 : w < 440 ? 1 : w < 620 ? 2 : w < 720 ? 3 : w < 1000 ? 4 : w < 1200 ? 5 : 6;
        if (Band(content) != Band(_width)) { _width = content; RenderNow(); }
        _width = content;
    }

    /// <summary>Builds the node table, or refills <paramref name="reuse"/> with the current readings.</summary>
    private Grid Table(IReadOnlyList<DashboardNode> nodes, string? revision, Grid? reuse = null)
    {
        var w = _width <= 0 ? ActualWidth - 48 : _width;
        var wide = w >= 620;
        var widest = w >= 1200;
        var showsGpu = nodes.Any(DashboardPresentation.NodeReportsAcceleration);
        var columns = new List<(string Id, string Label, double Width, bool Start)>
        {
            ("active", T("web.admin.dashboard.widgets.transcodeNodes.column.active"), 72, false),
            ("mbps", T("web.admin.dashboard.widgets.transcodeNodes.column.mbps"), wide ? 88 : 60, false),
        };
        if (w >= 360) columns.Add(("cpu", T("web.admin.nodes.metric.cpu"), widest ? 150 : wide ? 92 : 62, true));
        if (w >= 440) columns.Add(("ram", T("web.admin.nodes.metric.memory"), widest ? 150 : wide ? 92 : 62, true));
        if (showsGpu && wide) columns.Add(("gpu", T("web.admin.nodes.metric.gpu"), widest ? 150 : 92, true));
        if (widest) columns.Add(("checked", T("web.admin.nodes.unit.checked"), 86, false));
        if (widest) columns.Add(("build", T("web.admin.dashboard.widgets.transcodeNodes.column.build"), 150, false));
        var groups = DashboardPresentation.NodeGroups(nodes, revision, Now);
        var headings = groups.Any(group => group.Name != "");
        var grid = reuse ?? new Grid();
        grid.Children.Clear();
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foreach (var column in columns) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(column.Width) });
        var row = 0;
        void AddRow(double height = 24) => grid.RowDefinitions.Add(new RowDefinition { Height = height <= 0 ? GridLength.Auto : new GridLength(height) });
        void Put(FrameworkElement element, int column, bool start)
        {
            element.HorizontalAlignment = start || column == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            element.VerticalAlignment = VerticalAlignment.Center;
            if (column > 0) element.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            grid.Children.Add(element);
        }
        AddRow(0);
        var headingBorder = new Border { BorderBrush = B(BorderColor), BorderThickness = new Thickness(0, 0, 0, 1) };
        Grid.SetColumnSpan(headingBorder, columns.Count + 1);
        grid.Children.Add(headingBorder);
        var nodeHeading = Text(T("web.admin.dashboard.widgets.transcodeNodes.column.node"), 11, Medium, MutedForeground);
        nodeHeading.Margin = new Thickness(0, 0, 0, 4);
        Put(nodeHeading, 0, true);
        for (var i = 0; i < columns.Count; i++)
        {
            var heading = Text(columns[i].Label, 11, Medium, MutedForeground);
            Put(heading, i + 1, columns[i].Start);
            heading.Margin = new Thickness(10, 0, 0, 4);
        }
        row++;
        foreach (var group in groups)
        {
            if (headings)
            {
                AddRow(0);
                var groupTitle = Row(6, StatusIcon(group.State, null), Text(group.Label, 11, Bold, trim: true));
                groupTitle.Margin = new Thickness(0, 6, 0, 2);
                if (group.Name != "") ToolTipService.SetToolTip(groupTitle, group.Name);
                Put(groupTitle, 0, true);
                row++;
            }
            foreach (var node in group.Nodes)
            {
                AddRow();
                var state = DashboardPresentation.NodeState(node);
                var disabled = state == DashboardNodeState.Disabled;
                var drain = state is DashboardNodeState.Draining or DashboardNodeState.Drained ? DashboardPresentation.NodeDrain(node) : null;
                var storage = DashboardPresentation.TranscodeDirectoryWarning(node, Now);
                var nameCell = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(headings ? 20 : 0, 0, 0, 0) };
                nameCell.Children.Add(StatusIcon(state, drain?.Label));
                var name = Text(node.Name, 12, Semibold, disabled ? MutedForeground : Foreground, trim: true);
                name.MaxWidth = Math.Max(60, w - columns.Sum(c => c.Width + 10) - 80);
                ToolTipService.SetToolTip(name, node.Name);
                nameCell.Children.Add(name);
                if (storage != null)
                    nameCell.Children.Add(Flag("hard-drive", w >= 720 ? T("web.admin.dashboard.widgets.transcodeNodes.storageFlag", ("fill", (long)(storage.Fill ?? 0))) : null,
                        T("web.admin.dashboard.widgets.transcodeNodes.storageTitle", ("fill", (long)(storage.Fill ?? 0)), ("detail", storage.Title))));
                if (DashboardPresentation.BuildDiffers(node, revision))
                    nameCell.Children.Add(Flag("triangle-alert", (storage != null ? w >= 1000 : w >= 720) ? T("web.admin.dashboard.widgets.transcodeNodes.buildDiffersFlag") : null,
                        T("web.admin.dashboard.widgets.transcodeNodes.buildDiffersTitle", ("detail", BuildTitle(node) ?? ""))));
                Put(nameCell, 0, true);
                var stale = state == DashboardNodeState.Unhealthy ? T("web.admin.dashboard.widgets.transcodeNodes.staleUnreachableTitle")
                    : disabled ? T("web.admin.dashboard.widgets.transcodeNodes.staleDisabledTitle") : null;
                var system = DashboardPresentation.NodeSystem(node, Now);
                for (var i = 0; i < columns.Count; i++)
                {
                    FrameworkElement cell = columns[i].Id switch
                    {
                        "active" => stale != null ? NoReading(stale) : ActiveCount(node),
                        "mbps" => stale != null ? NoReading(stale) : Egress(node, wide),
                        "cpu" => Load(system.Reported ? system.Cpu : null, system.Reported ? null : system.Title, wide),
                        "ram" => Load(system.Reported ? system.Memory : null, system.Reported ? null : system.Title, wide),
                        "gpu" => DashboardPresentation.NodeReportsAcceleration(node) ? Load(DashboardPresentation.NodeGpuBusy(node, Now), system.Reported ? null : system.Title, wide) : new Grid(),
                        "checked" => Text(DashboardFormat.RelativeTime(node.LastHealthCheck, Now, floor: true, T("web.admin.dashboard.widgets.transcodeNodes.justNow")) ?? T("web.admin.nodes.unit.never"), 11, color: MutedForeground),
                        _ => BuildCell(node),
                    };
                    if (disabled && cell is TextBlock text) text.Foreground = B(MutedForeground);
                    Put(cell, i + 1, columns[i].Start);
                }
                row++;
            }
        }
        return grid;
    }

    private static FrameworkElement StatusIcon(DashboardNodeState state, string? title)
    {
        var (icon, color) = state switch
        {
            DashboardNodeState.Healthy => ("circle-check", Emerald500),
            DashboardNodeState.Draining => ("circle-pause", DashboardUi.Warning),
            DashboardNodeState.Drained => ("circle-pause", Info),
            DashboardNodeState.Unhealthy => ("circle-x", Destructive),
            _ => ("circle-slash", MutedForeground),
        };
        var element = Icon(icon, 14, color);
        var name = title ?? DashboardPresentation.NodeStateLabel(state);
        AutomationProperties.SetName(element, name);
        AutomationProperties.SetAccessibilityView(element, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content);
        ToolTipService.SetToolTip(element, name);
        element.IsHitTestVisible = true;
        return element;
    }

    private static FrameworkElement Flag(string icon, string? label, string title)
    {
        var flag = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        flag.Children.Add(Icon(icon, 14, DashboardUi.Warning));
        if (label != null) flag.Children.Add(Text(label, 11, Medium, DashboardUi.Warning));
        ToolTipService.SetToolTip(flag, title);
        AutomationProperties.SetName(flag, title);
        return flag;
    }

    private static FrameworkElement NoReading(string title)
    {
        var text = Text(DashboardFormat.EnDash, 12, color: MutedForeground);
        ToolTipService.SetToolTip(text, title);
        return text;
    }

    private FrameworkElement ActiveCount(DashboardNode node)
    {
        var jobs = DashboardPresentation.NodeJobs(node);
        var block = new TextBlock { FontSize = 12 };
        block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = N(node.ActiveJobs), Foreground = B(jobs.Warning ? DashboardUi.Warning : Foreground), FontWeight = jobs.Warning ? Semibold : new Windows.UI.Text.FontWeight { Weight = 400 } });
        if (DashboardPresentation.PositiveCap(node.MaxJobs) is { } cap)
            block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = " " + T("web.admin.dashboard.widgets.transcodeNodes.capSeparator", ("max", N(cap))), Foreground = B(MutedForeground) });
        var proxy = node.Type == "proxy";
        block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
        {
            Text = " " + T(proxy ? "web.admin.dashboard.widgets.transcodeNodes.streamsAbbr" : "web.admin.dashboard.widgets.transcodeNodes.transcodesAbbr"),
            FontSize = 10,
            Foreground = B(MutedForeground),
        });
        ToolTipService.SetToolTip(block, jobs.Title);
        return block;
    }

    private static FrameworkElement Egress(DashboardNode node, bool wide)
    {
        var metric = DashboardPresentation.NodeEgress(node);
        var block = new TextBlock { FontSize = 12 };
        block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
        {
            Text = DashboardFormat.MbpsValue(node.EgressKbps / 1000d),
            Foreground = B(metric.Warning ? DashboardUi.Warning : node.EgressKbps == 0 ? MutedForeground : Foreground),
            FontWeight = metric.Warning ? Semibold : new Windows.UI.Text.FontWeight { Weight = 400 },
        });
        if (wide && DashboardPresentation.PositiveCap(node.MaxBandwidthKbps) is { } cap)
            block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = " " + T("web.admin.dashboard.widgets.transcodeNodes.capSeparator", ("max", DashboardFormat.MbpsValue(cap / 1000d))), Foreground = B(MutedForeground) });
        ToolTipService.SetToolTip(block, metric.Title);
        return block;
    }

    private static FrameworkElement Load(DashboardMetric? metric, string? missing, bool wide)
    {
        if (metric?.Fill is not { } fill)
        {
            var dash = Text(DashboardFormat.EnDash, 12, color: MutedForeground);
            dash.Width = 32;
            dash.TextAlignment = TextAlignment.Right;
            if ((metric?.Title ?? missing) is { } title) ToolTipService.SetToolTip(dash, title);
            return dash;
        }
        var high = fill >= 90;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var percent = Text(T("web.admin.dashboard.widgets.transcodeNodes.loadPercent", ("percent", (long)fill)), 12, high ? Semibold : null, high ? DashboardUi.Warning : Foreground);
        percent.Width = 32;
        percent.TextAlignment = TextAlignment.Right;
        row.Children.Add(percent);
        if (wide)
        {
            var track = new Grid { Width = 60, Height = 4, VerticalAlignment = VerticalAlignment.Center };
            track.Children.Add(new Border { Background = B(Foreground, 0.15), CornerRadius = new CornerRadius(2) });
            track.Children.Add(new Border { Background = B(high ? DashboardUi.Warning : Chart(0)), CornerRadius = new CornerRadius(2), Width = 60 * fill / 100.0, HorizontalAlignment = HorizontalAlignment.Left });
            row.Children.Add(track);
        }
        ToolTipService.SetToolTip(row, metric.Title);
        return row;
    }

    private static string? BuildTitle(DashboardNode node)
    {
        var build = node.LastStats?.Build;
        if (build == null) return null;
        var parts = new List<string>
        {
            !string.IsNullOrEmpty(build.Revision) ? T("web.admin.dashboard.widgets.transcodeNodes.revision", ("revision", build.Revision))
                : T("web.admin.dashboard.widgets.transcodeNodes.revisionUnavailable"),
        };
        if (!string.IsNullOrEmpty(build.BuiltAt)) parts.Add(T("web.admin.dashboard.widgets.transcodeNodes.builtAt", ("date", build.BuiltAt)));
        return string.Join(" · ", parts);
    }

    private static FrameworkElement BuildCell(DashboardNode node)
    {
        var build = node.LastStats?.Build;
        if (build == null) return new Grid();
        var display = !string.IsNullOrEmpty(build.Display) ? build.Display : T("web.admin.dashboard.widgets.transcodeNodes.buildUnavailable");
        var text = Text(build.BuildNumber is > 0 ? $"{build.BuildNumber} · {display}" : display, 11, color: MutedForeground, trim: true);
        if (BuildTitle(node) is { } title) ToolTipService.SetToolTip(text, title);
        return text;
    }
}

/// <summary>Queue counters, autoscan state and the libraries scanning right now (from the scans channel).</summary>
internal sealed class ScannerWidget(DashboardWidgetContext c) : DashboardWidgetView(c)
{
    protected override IEnumerable<string> Keys => [DashboardDataStore.Autoscan, DashboardDataStore.Libraries];
    protected override IEnumerable<string> RenderTriggers => ["scans"];
    protected override void UpdateClock() => UpdateClockLabels();

    // What a scan update can change without a new draw: each listed library's progress line.
    private string? _scanShape;
    private readonly List<TextBlock> _scanProgress = new();

    private static string ScanShape(DashboardQueryState statusState, IReadOnlyList<DashboardScanGroup> groups) =>
        $"{statusState.IsLoading}|{statusState.Error != null}|{groups.Count}|{string.Join(",", groups.Take(4).Select(group => group.LibraryId))}";

    protected override bool TryUpdateInPlace()
    {
        if (_scanShape == null) return false;
        var groups = DashboardPresentation.GroupActiveScans(Store.ActiveScans);
        if (ScanShape(Store.Get(DashboardDataStore.Autoscan), groups) != _scanShape) return false;
        var shown = groups.Take(4).ToList();
        for (var i = 0; i < shown.Count && i < _scanProgress.Count; i++)
        {
            var progress = DashboardPresentation.LibraryScanProgress(shown[i].Primary, shown[i].Count);
            if (_scanProgress[i].Text != progress) _scanProgress[i].Text = progress;
        }
        return true;
    }

    protected override FrameworkElement Render()
    {
        var statusState = Store.Get(DashboardDataStore.Autoscan);
        var status = statusState.As<DashboardAutoscanStatus>();
        var names = (Store.Get(DashboardDataStore.Libraries).As<IReadOnlyList<DashboardLibrary>>() ?? []).ToDictionary(l => l.Id, l => l.Name);
        var groups = DashboardPresentation.GroupActiveScans(Store.ActiveScans);
        _scanShape = null;
        _scanProgress.Clear();
        var header = Header(T("web.admin.dashboard.widgets.scanner.title"), Link(T("web.admin.dashboard.widgets.scanner.activity"), "/admin/autoscan"));
        FrameworkElement body;
        if (statusState.IsLoading && groups.Count == 0) body = Skeleton(92, 10);
        else if (statusState.Error != null && groups.Count == 0) body = SectionError(T("web.admin.dashboard.widgets.scanner.loadFailed"));
        else
        {
            var stack = new StackPanel { Spacing = 12 };
            var counts = new Grid { ColumnSpacing = 8 };
            for (var i = 0; i < 3; i++) counts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            void Count(string label, long? value, int column)
            {
                var cell = Column(4, Text(value is { } v ? N(v) : DashboardFormat.Dash, 18, ExtraBold, lineHeight: 18), Text(label, 11, Medium, MutedForeground));
                Grid.SetColumn(cell, column);
                counts.Children.Add(cell);
            }
            Count(T("web.admin.dashboard.widgets.scanner.running"), status?.RunningScans, 0);
            Count(T("web.admin.dashboard.widgets.scanner.queued"), status?.AcceptedScans, 1);
            Count(T("web.admin.dashboard.widgets.scanner.polling"), status?.RunningPolls?.Count ?? 0, 2);
            stack.Children.Add(counts);
            var state = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (status?.Enabled is not { } enabled) state.Children.Add(Muted11(T("web.admin.dashboard.widgets.scanner.autoscanUnknown")));
            else
            {
                state.Children.Add(Row(4, Icon(enabled ? "circle-check" : "circle-slash", 14, enabled ? Emerald500 : MutedForeground),
                    Muted11(enabled ? T("web.admin.dashboard.widgets.scanner.autoscanEnabled") : T("web.admin.dashboard.widgets.scanner.autoscanDisabled"))));
                if (enabled)
                {
                    state.Children.Add(Text("·", 11, color: Alpha(BorderColor, 0.7)));
                    var latest = status.LatestEventAt;
                    state.Children.Add(Clocked(Muted11(""), now => DashboardFormat.RelativeTime(latest, now, floor: true) is { } last
                        ? T("web.admin.dashboard.widgets.scanner.lastEvent", ("time", last))
                        : T("web.admin.dashboard.widgets.scanner.lastEventNever")));
                }
            }
            stack.Children.Add(state);
            var list = new StackPanel { Spacing = 8 };
            if (groups.Count == 0)
                list.Children.Add(Row(8, Icon("scan-line", 16, MutedForeground), Text(T("web.admin.dashboard.widgets.scanner.noScans"), 14, color: MutedForeground)));
            else
            {
                foreach (var group in groups.Take(4))
                {
                    var progress = Text(DashboardPresentation.LibraryScanProgress(group.Primary, group.Count), 11, color: MutedForeground, trim: true);
                    _scanProgress.Add(progress);
                    list.Children.Add(new Border
                    {
                        Background = B(Surface), BorderBrush = B(BorderColor), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(10),
                        Child = Column(2,
                            Text(names.TryGetValue(group.LibraryId, out var name) ? name : T("web.admin.dashboard.widgets.scanner.libraryFallback", ("id", group.LibraryId)), 13, Semibold, trim: true),
                            progress),
                    });
                }
                if (groups.Count > 4)
                    list.Children.Add(Muted11(T("web.admin.dashboard.widgets.scanner.moreLibraries", DashboardText.Count(groups.Count - 4))));
            }
            stack.Children.Add(new Border { BorderBrush = B(BorderColor, 0.6), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 12, 0, 0), Child = list });
            body = stack;
            _scanShape = ScanShape(statusState, groups);
        }
        return Card(header, body);
    }
}

/// <summary>Library rows with per-library scan/stop controls and live progress.</summary>
internal sealed class LibrariesWidget(DashboardWidgetContext c) : DashboardWidgetView(c)
{
    protected override IEnumerable<string> Keys => [DashboardDataStore.Libraries];
    protected override IEnumerable<string> RenderTriggers => ["scans", "actions"];

    // What a scan update can change without a new draw: the progress text of a library that keeps scanning.
    private string? _rowsShape;
    private readonly Dictionary<string, TextBlock> _rowProgress = new(StringComparer.Ordinal);

    private Dictionary<string, List<DashboardActiveScan>> ActiveByLibrary() =>
        Store.ActiveScans.Where(scan => scan.IsActive).GroupBy(scan => scan.LibraryId)
            .ToDictionary(group => group.Key, group => group.OrderBy(scan => scan, Comparer<DashboardActiveScan>.Create(DashboardPresentation.CompareActiveScans)).ToList());

    private (bool HasActive, bool Starting, bool Cancelling, string Progress) RowState(DashboardLibrary library, IReadOnlyList<DashboardActiveScan> scans)
    {
        var hasActive = scans.Count > 0;
        var starting = Store.IsStartingLibraryScan(library.Id);
        var cancelling = Store.IsCancellingLibraryScans(library.Id);
        var progress = hasActive ? DashboardPresentation.LibraryScanProgress(scans[0], scans.Count)
            : starting ? T("web.admin.dashboard.widgets.libraries.startingScan") : "";
        return (hasActive, starting, cancelling, progress);
    }

    private string RowsShape(IReadOnlyList<DashboardLibrary> libraries, Dictionary<string, List<DashboardActiveScan>> active) =>
        string.Join(",", libraries.Select(library => RowState(library, active.GetValueOrDefault(library.Id) ?? []) is var row
            ? $"{library.Id}:{row.HasActive}:{row.Starting}:{row.Cancelling}:{row.Progress != ""}" : ""));

    protected override bool TryUpdateInPlace()
    {
        if (_rowsShape == null || Store.Get(DashboardDataStore.Libraries).As<IReadOnlyList<DashboardLibrary>>() is not { } libraries) return false;
        var active = ActiveByLibrary();
        if (RowsShape(libraries, active) != _rowsShape) return false;
        foreach (var library in libraries)
        {
            if (!_rowProgress.TryGetValue(library.Id, out var text)) continue;
            var progress = RowState(library, active.GetValueOrDefault(library.Id) ?? []).Progress;
            if (text.Text != progress) text.Text = progress;
        }
        return true;
    }

    protected override FrameworkElement Render()
    {
        var state = Store.Get(DashboardDataStore.Libraries);
        var libraries = state.As<IReadOnlyList<DashboardLibrary>>() ?? [];
        var header = Header(T("web.admin.dashboard.widgets.libraries.title"), Link(T("web.admin.dashboard.widgets.libraries.manage"), "/admin/libraries"));
        _rowsShape = null;
        _rowProgress.Clear();
        FrameworkElement body;
        if (state.IsLoading) body = Column(8, Skeleton(60, 10), Skeleton(60, 10), Skeleton(60, 10));
        else if (state.Error != null) body = SectionError(T("web.admin.dashboard.widgets.libraries.loadFailed"));
        else if (libraries.Count == 0) body = EmptyLine(T("web.admin.dashboard.widgets.libraries.empty"));
        else
        {
            var active = ActiveByLibrary();
            var list = new StackPanel { Spacing = 8 };
            foreach (var library in libraries) list.Children.Add(LibraryRow(library, active.GetValueOrDefault(library.Id) ?? []));
            body = list;
            _rowsShape = RowsShape(libraries, active);
        }
        return Card(header, body);
    }

    private FrameworkElement LibraryRow(DashboardLibrary library, IReadOnlyList<DashboardActiveScan> scans)
    {
        var (hasActive, starting, cancelling, progress) = RowState(library, scans);
        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        FrameworkElement art = Poster(library.PosterUrl, 56, 32) is { } image
            ? new Border { Width = 56, Height = 32, CornerRadius = new CornerRadius(6), BorderBrush = B(BorderColor), BorderThickness = new Thickness(1), Child = image }
            : new Border
            {
                Width = 40, Height = 40, CornerRadius = new CornerRadius(12), Background = B(Primary, 0.05), BorderBrush = B(Primary, 0.1), BorderThickness = new Thickness(1),
                Child = new Grid { Children = { Center(Icon("library", 16, PrimaryText)) } },
            };
        art.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(art);
        var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var paths = library.Paths?.Count ?? 0;
        meta.Children.Add(Muted11(T("web.admin.dashboard.widgets.libraries.typeAndPaths", ("count", (long)paths), ("count_text", (long)paths), ("type", DashboardPresentation.LibraryTypeLabel(library.Type)))));
        if (progress != "")
        {
            meta.Children.Add(Text("·", 11, color: Alpha(BorderColor, 0.7)));
            var progressText = Text(progress, 11, color: Amber300, trim: true);
            progressText.MaxWidth = 352;
            meta.Children.Add(progressText);
            _rowProgress[library.Id] = progressText;
        }
        var info = Column(0, Text(library.Name, 14, Bold, trim: true), meta);
        info.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var button = hasActive
            ? IconButton("square", 28, 12, T("web.admin.dashboard.widgets.libraries.stopScansLabel", ("name", library.Name)), Microsoft.UI.Colors.White, Microsoft.UI.Colors.White,
                Destructive, Alpha(Destructive, 0.9), async (_, _) => await Store.CancelLibraryScansAsync(library.Id), 10)
            : IconButton("scan-line", 28, 12, T("web.admin.dashboard.widgets.libraries.scanLabel", ("name", library.Name)), Foreground, Res("ThemeAccentForegroundColor", "#E8E8EC"),
                Microsoft.UI.Colors.Transparent, Accent, async (_, _) => await Store.StartLibraryScanAsync(library.Id), 10);
        if (hasActive) button.Content = Icon("square", 12, Microsoft.UI.Colors.White, fill: true);
        ToolTipService.SetToolTip(button, hasActive ? T("web.admin.dashboard.widgets.libraries.stopScansTitle") : T("web.admin.dashboard.widgets.libraries.scanTitle"));
        button.IsEnabled = hasActive ? !cancelling : !starting;
        controls.Children.Add(button);
        var dotColor = hasActive || starting ? Amber400 : library.Enabled ? Green500 : Alpha(MutedForeground, 0.3);
        var dot = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 8, Height = 8, Fill = B(dotColor), VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(dot, hasActive ? T("web.admin.dashboard.widgets.libraries.scanInProgress")
            : library.Enabled ? T("web.admin.dashboard.widgets.libraries.enabled") : T("web.admin.dashboard.widgets.libraries.disabled"));
        controls.Children.Add(dot);
        Grid.SetColumn(controls, 2);
        grid.Children.Add(controls);
        var row = new Border { Background = B(Surface), BorderBrush = B(BorderColor), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Child = grid };
        row.PointerEntered += (_, _) => row.Background = B(SurfaceHover);
        row.PointerExited += (_, _) => row.Background = B(Surface);
        return row;
    }

    private static FrameworkElement Center(FrameworkElement element)
    {
        element.HorizontalAlignment = HorizontalAlignment.Center;
        element.VerticalAlignment = VerticalAlignment.Center;
        return element;
    }
}

internal abstract class DashboardTableWidget(DashboardWidgetContext c) : DashboardWidgetView(c)
{
    /// <summary>shadcn Table: 40px muted header row with bottom border, padded cells, bordered rows.</summary>
    protected Grid Table(IReadOnlyList<(string Header, GridLength Width, bool End)> columns, IReadOnlyList<FrameworkElement[]> rows, bool contentWidths = false)
    {
        var padding = C.ViewportWidth() >= 640 ? 12 : 8;
        var grid = new Grid();
        foreach (var column in columns) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = column.Width });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) });
        var headBorder = new Border { BorderBrush = B(BorderColor), BorderThickness = new Thickness(0, 0, 0, 1) };
        Grid.SetColumnSpan(headBorder, columns.Count);
        grid.Children.Add(headBorder);
        for (var i = 0; i < columns.Count; i++)
        {
            var head = Text(columns[i].Header, 14, Medium, Foreground);
            head.Margin = new Thickness(padding, 0, padding, 0);
            head.VerticalAlignment = VerticalAlignment.Center;
            head.HorizontalAlignment = columns[i].End ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            Grid.SetColumn(head, i);
            grid.Children.Add(head);
        }
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (r < rows.Count - 1)
            {
                var line = new Border { BorderBrush = B(BorderColor), BorderThickness = new Thickness(0, 0, 0, 1) };
                Grid.SetRow(line, r + 1);
                Grid.SetColumnSpan(line, columns.Count);
                grid.Children.Add(line);
            }
            for (var i = 0; i < rows[r].Length && i < columns.Count; i++)
            {
                var cell = rows[r][i];
                cell.Margin = new Thickness(padding, 8, padding, 8);
                cell.VerticalAlignment = VerticalAlignment.Center;
                if (columns[i].End) cell.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetRow(cell, r + 1);
                Grid.SetColumn(cell, i);
                grid.Children.Add(cell);
            }
        }
        if (contentWidths) FitContentWidths(grid);
        return grid;
    }

    /// <summary>
    /// HTML's automatic table layout shares spare width in proportion to the
    /// columns' preferred content widths rather than equally. Run again after
    /// a cell's text changes in place.
    /// </summary>
    protected static void FitContentWidths(Grid grid)
    {
        for (var column = 0; column < grid.ColumnDefinitions.Count; column++)
        {
            var preferred = 1d;
            foreach (var child in grid.Children.OfType<FrameworkElement>().Where(child => Grid.GetColumn(child) == column && Grid.GetColumnSpan(child) == 1))
            {
                child.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                preferred = Math.Max(preferred, child.DesiredSize.Width);
            }
            grid.ColumnDefinitions[column].Width = new GridLength(preferred, GridUnitType.Star);
        }
        // The cells were measured unconstrained; the next pass measures them in their columns again.
        grid.InvalidateMeasure();
    }

    protected static FrameworkElement UserSkeletons() => Column(8, Skeleton(40, 10), Skeleton(40, 10), Skeleton(40, 10), Skeleton(40, 10));
}

/// <summary>The eight most recently active accounts with role and status.</summary>
internal sealed class UsersWidget(DashboardWidgetContext c) : DashboardTableWidget(c)
{
    protected override IEnumerable<string> Keys => [DashboardDataStore.Users];

    /// <summary>Only the "last active" ages follow the clock (the column is absent in Single mode).</summary>
    protected override void UpdateClock() => UpdateClockLabels();

    protected override FrameworkElement Render()
    {
        var state = Store.Get(DashboardDataStore.Users);
        var header = Header(T("web.admin.dashboard.widgets.users.title"), Link(T("web.admin.dashboard.widgets.users.manage"), "/admin/users"));
        FrameworkElement body;
        var users = DashboardPresentation.SortUsersByLastActive(state.As<IReadOnlyList<DashboardUser>>() ?? []);
        if (state.IsLoading) body = UserSkeletons();
        else if (state.Error != null) body = SectionError(T("web.admin.dashboard.widgets.users.loadFailed"));
        else if (users.Count == 0) body = EmptyLine(T("web.admin.dashboard.widgets.users.empty"));
        else
        {
            var small = C.Mode() == DashboardGridMode.Single;
            var columns = new List<(string, GridLength, bool)> { (T("web.admin.dashboard.widgets.users.user"), new GridLength(1, GridUnitType.Star), false) };
            if (!small) columns.Add((T("web.admin.dashboard.widgets.users.lastActive"), GridLength.Auto, false));
            columns.Add((T("web.admin.dashboard.widgets.users.status"), GridLength.Auto, false));
            var justNow = T("web.admin.dashboard.widgets.users.justNow");
            var rows = users.Take(8).Select(user =>
            {
                var nameLine = new Grid { ColumnSpacing = 6 };
                nameLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                nameLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                nameLine.Children.Add(Text(user.Username, 13, Semibold, trim: true));
                if (user.Role == "admin")
                {
                    var role = Pill(DashboardPresentation.AccountRole(user), Primary, PrimaryForeground, Microsoft.UI.Colors.Transparent, 9, 10, Medium, new Thickness(6, 0, 6, 0));
                    Grid.SetColumn(role, 1);
                    nameLine.Children.Add(role);
                }
                var identity = Column(0, nameLine);
                if (!small) identity.Children.Add(Text(user.Email, 10, color: MutedForeground, trim: true));
                var who = new Grid { ColumnSpacing = 10 };
                who.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                who.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                who.Children.Add(NowPlayingWidget.Avatar(user.Username, 28, 10));
                Grid.SetColumn(identity, 1);
                who.Children.Add(identity);
                var cells = new List<FrameworkElement> { who };
                if (!small) cells.Add(Clocked(Text("", 12, color: MutedForeground),
                    now => DashboardFormat.RelativeTime(user.LastActiveAt, now, floor: true, justNow) ?? DashboardFormat.Dash));
                cells.Add(user.Enabled
                    ? Pill(T("web.admin.dashboard.widgets.users.active"), Microsoft.UI.Colors.Transparent, Foreground, BorderColor, 12, 10, Medium, new Thickness(8, 2, 8, 2))
                    : Pill(T("web.admin.dashboard.widgets.users.disabled"), DestructiveFill, Microsoft.UI.Colors.White, Microsoft.UI.Colors.Transparent, 12, 10, Medium, new Thickness(8, 2, 8, 2)));
                return cells.ToArray();
            }).ToList();
            body = Table(columns, rows);
        }
        return Card(header, body);
    }
}

/// <summary>Recent and in-flight scan runs with a derived duration.</summary>
internal sealed class ScanActivityWidget(DashboardWidgetContext c) : DashboardTableWidget(c)
{
    private Grid? _table;
    protected override IEnumerable<string> Keys => [DashboardDataStore.ScanHistory, DashboardDataStore.Libraries];

    /// <summary>A running scan's duration follows the clock; its column is shared out again when the text changes.</summary>
    protected override void UpdateClock()
    {
        if (UpdateClockLabels() && _table != null) FitContentWidths(_table);
    }

    protected override FrameworkElement Render()
    {
        _table = null;
        var state = Store.Get(DashboardDataStore.ScanHistory);
        var names = (Store.Get(DashboardDataStore.Libraries).As<IReadOnlyList<DashboardLibrary>>() ?? []).ToDictionary(l => l.Id, l => l.Name);
        var scans = state.As<DashboardScanHistoryPage>()?.Items ?? [];
        var header = Header(T("web.admin.dashboard.widgets.scanActivity.title"), Link(T("web.admin.dashboard.widgets.scanActivity.allScans"), "/admin/autoscan"));
        FrameworkElement body;
        if (state.IsLoading) body = UserSkeletons();
        else if (state.Error != null) body = SectionError(T("web.admin.dashboard.widgets.scanActivity.loadFailed"));
        else if (scans.Count == 0) body = EmptyLine(T("web.admin.dashboard.widgets.scanActivity.empty"));
        else
        {
            var mode = C.Mode();
            var columns = new List<(string, GridLength, bool)> { (T("web.admin.dashboard.widgets.scanActivity.library"), new GridLength(1, GridUnitType.Star), false) };
            if (mode != DashboardGridMode.Single) columns.Add((T("web.admin.dashboard.widgets.scanActivity.mode"), new GridLength(1, GridUnitType.Star), false));
            if (C.ViewportWidth() >= 768) columns.Add((T("web.admin.dashboard.widgets.scanActivity.trigger"), new GridLength(1, GridUnitType.Star), false));
            columns.Add((T("web.admin.dashboard.widgets.scanActivity.status"), new GridLength(1, GridUnitType.Star), false));
            columns.Add((T("web.admin.dashboard.widgets.scanActivity.duration"), new GridLength(1, GridUnitType.Star), true));
            var rows = scans.Take(8).Select(scan =>
            {
                var library = Text(names.TryGetValue(scan.LibraryId, out var name) ? name : T("web.admin.dashboard.widgets.scanActivity.libraryFallback", ("id", scan.LibraryId)), 13, Semibold, trim: true);
                library.MaxWidth = 224;
                library.HorizontalAlignment = HorizontalAlignment.Left;
                var cells = new List<FrameworkElement> { library };
                if (mode != DashboardGridMode.Single) cells.Add(Muted11(DashboardPresentation.ScanMode(scan.Mode)));
                if (C.ViewportWidth() >= 768) cells.Add(Muted11(DashboardPresentation.ScanTrigger(scan.Trigger)));
                cells.Add(Status(scan.Status));
                cells.Add(Clocked(Muted11(""), now => DashboardFormat.ScanDuration(scan.StartedAt, scan.CompletedAt, now)));
                return cells.ToArray();
            }).ToList();
            body = _table = Table(columns, rows, contentWidths: true);
        }
        return Card(header, body);
    }

    private static FrameworkElement Status(string status)
    {
        var (key, icon, color) = status switch
        {
            "completed" => ("completed", "circle-check", Emerald500),
            "failed" => ("failed", "triangle-alert", Destructive),
            "running" => ("running", "loader-circle", Sky500),
            "cancelled" => ("cancelled", "circle-slash", Amber500),
            _ => ("queued", "clock", MutedForeground),
        };
        return Row(4, Icon(icon, 14, color), Text(DashboardText.T("web.admin.dashboard.widgets.scanActivity." + key), 11, Medium, color));
    }
}

/// <summary>The newest error and warning lines from the operational log.</summary>
internal sealed class RecentErrorsWidget(DashboardWidgetContext c) : DashboardTableWidget(c)
{
    protected override IEnumerable<string> Keys => [DashboardDataStore.RecentErrors];
    protected override void UpdateClock() => UpdateClockLabels();

    protected override FrameworkElement Render()
    {
        var state = Store.Get(DashboardDataStore.RecentErrors);
        var entries = state.As<IReadOnlyList<DashboardLogEntry>>() ?? [];
        var header = Header(T("web.admin.dashboard.widgets.recentErrors.title"), Link(T("web.admin.dashboard.widgets.recentErrors.allLogs"), DashboardDestination.Logs));
        FrameworkElement body;
        if (state.IsLoading) body = UserSkeletons();
        else if (state.Error != null) body = SectionError(T("web.admin.dashboard.widgets.recentErrors.loadFailed"));
        else if (entries.Count == 0) body = EmptyLine(T("web.admin.dashboard.widgets.recentErrors.empty"));
        else
        {
            var list = new StackPanel();
            var justNow = T("web.admin.dashboard.widgets.recentErrors.justNow");
            foreach (var entry in entries.Take(8))
            {
                var (label, icon, color) = entry.Level.ToLowerInvariant() switch
                {
                    "error" or "fatal" => (T("web.admin.dashboard.widgets.recentErrors.levelError"), "circle-x", Destructive),
                    "warn" or "warning" => (T("web.admin.dashboard.widgets.recentErrors.levelWarn"), "triangle-alert", Amber500),
                    _ => (string.IsNullOrEmpty(entry.Level) ? T("web.admin.dashboard.widgets.recentErrors.levelFallback") : entry.Level, "info", MutedForeground),
                };
                var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 8, 0, 8) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var level = Row(4, Icon(icon, 14, color), Text(label.ToUpperInvariant(), 10, Bold, color));
                level.VerticalAlignment = VerticalAlignment.Top;
                level.Margin = new Thickness(0, 2, 0, 0);
                grid.Children.Add(level);
                var component = string.IsNullOrEmpty(entry.Component) ? T("web.admin.dashboard.widgets.recentErrors.componentFallback") : entry.Component;
                var timestamp = entry.Timestamp;
                var meta = Clocked(Text("", 10, color: MutedForeground), now => component + " · "
                    + (DashboardFormat.RelativeTime(timestamp, now, floor: true, justNow) ?? timestamp?.ToString("O") ?? ""));
                var text = Column(2, Text(entry.Message, 12, trim: true), meta);
                Grid.SetColumn(text, 1);
                grid.Children.Add(text);
                list.Children.Add(new Border { BorderBrush = B(BorderColor, 0.3), BorderThickness = new Thickness(0, 0, 0, 1), Child = grid });
            }
            body = list;
        }
        return Card(header, body);
    }
}

/// <summary>Feed of recently started sessions with the optional compact session controls.</summary>
internal sealed class RecentActivityWidget(DashboardWidgetContext c) : DashboardTableWidget(c)
{
    private sealed record ActivityRow(Border View, Border Sentence, TextBlock Meta, DashboardSession Session);

    private readonly Dictionary<string, ActivityRow> _rows = new(StringComparer.Ordinal);
    private StackPanel _list = new();
    private FrameworkElement? _liveCard;

    protected override IEnumerable<string> Keys => [DashboardDataStore.Sessions];

    protected override void UpdateClock()
    {
        var now = Now;
        foreach (var row in _rows.Values) UpdateMeta(row, now);
    }

    protected override FrameworkElement Render()
    {
        var state = Store.Get(DashboardDataStore.Sessions);
        var sessions = state.As<IReadOnlyList<DashboardSession>>() ?? [];
        if (state.Error == null && sessions.Count > 0)
        {
            var visible = sessions.DistinctBy(session => session.SessionId).Take(10).ToArray();
            var keys = visible.Select(session => session.SessionId).ToHashSet(StringComparer.Ordinal);
            foreach (var key in _rows.Keys.Where(id => !keys.Contains(id)).ToArray())
            {
                _list.Children.Remove(_rows[key].View);
                _rows.Remove(key);
            }
            var now = Now;
            for (var i = 0; i < visible.Length; i++)
            {
                var session = visible[i];
                if (!_rows.TryGetValue(session.SessionId, out var row))
                {
                    row = CreateActivityRow(session);
                    _list.Children.Insert(i, row.View);
                }
                else
                {
                    if (!SameSentence(row.Session, session)) row.Sentence.Child = ActivitySentence(session);
                    row = row with { Session = session };
                }
                UpdateMeta(row, now);
                _rows[session.SessionId] = row;
                // Only a real reorder moves a row; progress and pause updates leave the menu anchor in place.
                if (!ReferenceEquals(_list.Children[i], row.View))
                {
                    _list.Children.Remove(row.View);
                    _list.Children.Insert(i, row.View);
                }
            }
            _liveCard ??= Card(ActivityHeader(), _list);
            _liveCard.VerticalAlignment = Fixed ? VerticalAlignment.Stretch : VerticalAlignment.Top;
            return _liveCard;
        }

        _rows.Clear();
        _list.Children.Clear();
        _liveCard = null;
        // Let the detached card release the list before the next loaded state reuses it.
        _list = new StackPanel();
        FrameworkElement body;
        if (state.IsLoading) body = Column(0, Enumerable.Range(0, 4).Select(_ => (UIElement)ActivitySkeletonRow()).ToArray());
        else if (state.Error != null) body = SectionError(T("web.admin.dashboard.widgets.recentActivity.loadFailed"));
        else body = EmptyLine(T("web.admin.dashboard.widgets.recentActivity.empty"));
        return Card(ActivityHeader(), body);
    }

    private FrameworkElement ActivityHeader()
        => Header(T("web.admin.dashboard.widgets.recentActivity.title"), Link(T("web.admin.dashboard.widgets.recentActivity.viewAll"), DashboardDestination.Activity));

    private static bool SameSentence(DashboardSession before, DashboardSession after)
        => before.UserId == after.UserId && before.Username == after.Username && before.ProfileId == after.ProfileId &&
            before.ProfileName == after.ProfileName &&
            DashboardPresentation.SessionTitle(before, "recentActivity") == DashboardPresentation.SessionTitle(after, "recentActivity");

    private static FrameworkElement ActivitySkeletonRow()
    {
        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 10, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(Skeleton(30, 12, 30));
        var lines = Column(6, Skeleton(12, 4), Skeleton(8, 4));
        ((FrameworkElement)lines.Children[0]).HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(lines, 1);
        grid.Children.Add(lines);
        return new Border { BorderBrush = B(BorderColor, 0.3), BorderThickness = new Thickness(0, 0, 0, 1), Child = grid };
    }

    private static void UpdateMeta(ActivityRow row, DateTimeOffset now)
    {
        var age = DashboardFormat.RelativeTime(row.Session.StartedAt, now, floor: true, T("web.admin.dashboard.widgets.recentActivity.justNow"));
        var client = DashboardPresentation.ClientLabel(row.Session);
        var meta = string.Join(" · ", new[] { age, client }.Where(part => !string.IsNullOrEmpty(part)));
        if (row.Meta.Text != meta) row.Meta.Text = meta;
    }

    private FrameworkElement ActivitySentence(DashboardSession session)
    {
        var title = DashboardPresentation.SessionTitle(session, "recentActivity");
        var user = DashboardPresentation.SessionUser(session, "recentActivity");
        var profile = !string.IsNullOrEmpty(session.ProfileName) ? session.ProfileName : session.ProfileId ?? "";
        var runs = DashboardText.Rich(profile != "" ? "web.admin.dashboard.widgets.recentActivity.startedWatchingWithProfile" : "web.admin.dashboard.widgets.recentActivity.startedWatching",
            ("username", user), ("profile", profile), ("title", title));
        var sentence = new WrapPanel { HorizontalSpacing = 0, VerticalSpacing = 2 };
        var pendingSpace = false;
        foreach (var run in runs)
        {
            var runText = run.Text.Trim();
            if (runText.Length == 0) { pendingSpace |= run.Text.Length > 0; continue; }
            FrameworkElement part = run.Tag == "pill"
                ? DashboardSessionBadges.ProfilePill(runText)
                : Text(runText, 12, run.Tag is "user" or "link" ? Semibold : null, run.Tag is "user" or "link" ? Foreground : MutedForeground, lineHeight: 19.5);
            // The "link" chunk (the title) opens that account's history (e130f262d: /admin/history?user_id=…&profile_id=…) whenever History is registered here.
            if (run.Tag == "link" && part is TextBlock linkText
                && C.OpenHref?.Invoke("/admin/history?user_id=" + Uri.EscapeDataString(session.UserId)
                    + (string.IsNullOrEmpty(session.ProfileId) ? "" : "&profile_id=" + Uri.EscapeDataString(session.ProfileId))) is { } openHistory)
            {
                var historyLink = SiloPlayer.Controls.AdminMonitorUi.LinkButton(linkText, runText, Foreground, underlineOnHover: false);
                historyLink.Click += (_, _) => openHistory();
                part = historyLink;
            }
            // Inline whitespace is measured explicitly: TextBlock discards trailing spaces.
            if (sentence.Children.Count > 0 && (pendingSpace || char.IsWhiteSpace(run.Text[0])))
                part.Margin = new Thickness(3, 0, 0, 0);
            sentence.Children.Add(part);
            pendingSpace = char.IsWhiteSpace(run.Text[^1]);
        }
        return sentence;
    }

    private ActivityRow CreateActivityRow(DashboardSession session)
    {
        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 10, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new Border
        {
            Width = 30, Height = 30, CornerRadius = new CornerRadius(12), Background = B(Primary, 0.05), BorderBrush = B(Primary, 0.1), BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new Grid { Children = { Center(Icon("play", 14, PrimaryText)) } },
        };
        grid.Children.Add(icon);
        var sentence = new Border { Child = ActivitySentence(session) };
        var meta = Text("", 10, color: MutedForeground);
        var text = Column(2, sentence, meta);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        if (C.SessionActions?.Invoke(session) is { } actions)
        {
            Grid.SetColumn(actions, 2);
            grid.Children.Add(actions);
        }
        return new(new Border { BorderBrush = B(BorderColor, 0.3), BorderThickness = new Thickness(0, 0, 0, 1), Child = grid }, sentence, meta, session);
    }

    private static FrameworkElement Center(FrameworkElement element)
    {
        element.HorizontalAlignment = HorizontalAlignment.Center;
        element.VerticalAlignment = VerticalAlignment.Center;
        return element;
    }
}
