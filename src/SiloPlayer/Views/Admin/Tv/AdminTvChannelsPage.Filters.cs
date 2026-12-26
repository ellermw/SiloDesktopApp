using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// What the list is searched, ordered and narrowed by (WebUI <c>ChannelListFilters.tsx</c>, <c>SourceGroupPicker.tsx</c>). Every choice is sent to the
/// server; none is applied to the rows on the page.
/// </summary>
public sealed partial class AdminTvChannelsPage
{
    /// <summary>From this width the kinds stand before the search; under it they take a line of their own.</summary>
    private const double OneLineFrom = 608;
    private const string AllChoices = "__all", VirtualOrigin = "__scheduled", LiveOrigin = "__live", NoCollection = "__none";

    private static readonly (AdminTvChannelSort Value, string Key)[] Sorts =
    [
        (AdminTvChannelSort.Number, "channels.sort.number"), (AdminTvChannelSort.Name, "channels.sort.name"),
        (AdminTvChannelSort.Newest, "channels.sort.newest"), (AdminTvChannelSort.Oldest, "channels.sort.oldest"),
    ];
    private static readonly (AdminTvChannelState Value, string Key)[] States =
    [
        (AdminTvChannelState.All, "builder.list.stateAll"), (AdminTvChannelState.On, "builder.list.stateOn"), (AdminTvChannelState.Off, "builder.list.stateOff"),
        (AdminTvChannelState.NoRule, "builder.list.stateNoRule"), (AdminTvChannelState.SourceOff, "channels.live.sourceOff"), (AdminTvChannelState.Shared, "builder.list.stateShared"),
    ];
    private static readonly (AdminTvChannelOrigin Value, string Key, string Id)[] Kinds =
    [
        (AdminTvChannelOrigin.All, "builder.list.stateAll", "All"), (AdminTvChannelOrigin.Virtual, "setup.library", "Virtual"), (AdminTvChannelOrigin.Live, "setup.live", "Live"),
    ];

    private readonly Grid _filters = new();
    private readonly StackPanel _filterRows = new() { Spacing = 12 };
    private readonly Grid _filterCover = new() { RowSpacing = 12, IsHitTestVisible = false };
    private readonly Grid _firstRow = new() { ColumnSpacing = 8, RowSpacing = 8 };
    private readonly Grid _kindButtons = new();
    private readonly Border _kindGroup = new() { Padding = new(4), CornerRadius = new(AdminTvChannelsUi.RadiusXl) };
    private TextBox _search = null!;
    private readonly Grid _searchBox = new();
    private readonly LogsWrapPanel _choices = new() { Spacing = 12 };
    private readonly LogsWrapPanel _stateButtons = new() { Spacing = 2 };
    private AdminTvSelect _sort = null!, _origin = null!, _collection = null!;
    private FrameworkElement _sortField = null!, _originField = null!, _groupField = null!;
    private Button _group = null!;
    private readonly TextBlock _groupValue = AdminTvChannelsUi.Text("", wrap: false);
    private Flyout _groupFlyout = null!;
    private TextBox _groupSearch = null!;
    private readonly StackPanel _groupOptions = new();
    private readonly ScrollViewer _groupScroll = new() { MaxHeight = 288, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock _groupNone = AdminTvChannelsUi.Text(Text.T("live.field.followedGroupsNoMatch"), muted: true);
    private readonly TextBlock _groupPage = AdminTvChannelsUi.Text("", muted: true, wrap: false);
    private Button _groupPrevious = null!, _groupNext = null!, _groupRetry = null!;
    private FrameworkElement _groupPager = null!;
    /// <summary>What the search box said last, by its own hand or by ours: it is written again only for something else.</summary>
    private string _typed = "";
    private bool _firstRowWide = true;
    /// <summary>Whether the server last seen has live channels: the filters have the size for it before its sources are asked for again.</summary>
    private static bool _hadLivePart = true;

    private void BuildFilters()
    {
        _kindGroup.Child = _kindButtons;
        _kindGroup.Background = Ui.Solid(Ui.ColorOf("MutedBrush", Ui.Surface), .6);
        AutomationProperties.SetName(_kindButtons, Text.T("channels.live.source"));
        _search = SearchInput(Text.T("channels.search"), "TvChannelsSearch");
        _search.Padding = new(36, 6, 12, 6);
        _search.TextChanged += (_, _) =>
        {
            if (_search.Text == _typed) return;
            _typed = _search.Text;
            _controller?.SetTyped(_typed);
        };
        _sort = new("TvChannelsSort", Text.T("channels.sort.label"), 176);
        _origin = new("TvChannelsSource", Text.T("channels.live.source"), 184);
        _collection = new("TvChannelsCollection", Text.T("builder.list.filterCollection"), 216);
        BuildGroupPicker();
        _sortField = Field(Text.T("channels.sort.label"), _sort.Box);
        _originField = Field(Text.T("channels.live.source"), _origin.Box);
        _groupField = Field(Text.T("live.channels.group"), _group);

        foreach (var (value, key, id) in Kinds)
        {
            var button = AdminTvChannelsUi.Action(Text.T(key), "TvChannelsKind" + id, style: "GhostButtonStyle");
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Click += (_, _) => _controller?.SetOrigin(value);
            _kindButtons.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            Grid.SetColumn(button, _kindButtons.Children.Count);
            _kindButtons.Children.Add(button);
        }
        _searchBox.Children.Add(_search);
        var glass = AdminTvChannelsUi.Icon("search", 16, AdminTvChannelsUi.Muted);
        glass.HorizontalAlignment = HorizontalAlignment.Left;
        glass.Margin = new(12, 0, 0, 0);
        _searchBox.Children.Add(glass);
        _firstRow.Children.Add(_kindGroup);
        _firstRow.Children.Add(_searchBox);

        foreach (var (value, key) in States)
        {
            var button = AdminTvChannelsUi.Action(Text.T(key), "TvChannelsShow" + value, style: "GhostButtonStyle");
            button.Click += (_, _) => _controller?.SetState(value);
            _stateButtons.Children.Add(button);
        }
        AutomationProperties.SetName(_stateButtons, Text.T("builder.list.filterState"));
        var states = new Border
        {
            Child = _stateButtons, Padding = new(2), CornerRadius = new(AdminTvChannelsUi.RadiusLg), BorderThickness = new(1), BorderBrush = AdminTvChannelsUi.Line,
        };
        foreach (var field in new[] { _sortField, _originField, _groupField, Field(Text.T("builder.list.filterCollection"), _collection.Box), states }) _choices.Children.Add(field);
        _filterRows.Children.Add(_firstRow);
        _filterRows.Children.Add(AdminTvChannelsUi.Panel(_choices, AdminTvChannelsUi.RadiusXl, 12));

        // The bars fill the filters' own room and take none themselves.
        _filterCover.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _filterCover.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        _filterCover.Children.Add(AdminSettingsUi.Skeleton(44));
        var panel = AdminSettingsUi.Skeleton(double.NaN);
        panel.CornerRadius = new(AdminTvChannelsUi.RadiusXl);
        Grid.SetRow(panel, 1);
        _filterCover.Children.Add(panel);
        _filters.Children.Add(_filterRows);
        _filters.Children.Add(_filterCover);

        _sort.Set([.. Sorts.Select(sort => (sort.Value.ToString(), Text.T(sort.Key)))], nameof(AdminTvChannelSort.Number));
        _sort.Chosen += value => _controller?.SetSort(Enum.Parse<AdminTvChannelSort>(value));
        _origin.Chosen += value => _controller?.SetOrigin(value switch
        {
            AllChoices => AdminTvChannelOrigin.All,
            VirtualOrigin => AdminTvChannelOrigin.Virtual,
            LiveOrigin => AdminTvChannelOrigin.Live,
            _ => AdminTvChannelOrigin.Source(value),
        });
        _collection.Chosen += value => _controller?.SetCollection(value switch
        {
            AllChoices => AdminTvChannelCollection.All,
            NoCollection => AdminTvChannelCollection.None,
            _ => AdminTvChannelCollection.One(value),
        });
        LayOutFirstRow(true);
    }

    private static StackPanel Field(string label, FrameworkElement control)
    {
        var name = AdminTvChannelsUi.Decorative(AdminTvChannelsUi.Text(label, medium: true));
        name.LineHeight = 14;
        return new StackPanel { Spacing = 6, Children = { name, control } };
    }

    private static TextBox SearchInput(string placeholder, string id)
    {
        var input = LogsNativeUi.Input(placeholder, id, double.NaN);
        input.MaxLength = AdminTvChannelFilter.MaxSearchLength;
        input.BorderBrush = Ui.Brush("InputBorderBrush");
        return input;
    }

    private void LayOutFilters(double width)
    {
        if (width >= OneLineFrom != _firstRowWide) LayOutFirstRow(width >= OneLineFrom);
    }

    private void LayOutFirstRow(bool wide)
    {
        _firstRowWide = wide;
        _firstRow.ColumnDefinitions.Clear();
        _firstRow.RowDefinitions.Clear();
        if (wide)
        {
            _firstRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            _firstRow.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        }
        else
        {
            _firstRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _firstRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
        }
        Grid.SetColumn(_searchBox, wide ? 1 : 0);
        Grid.SetRow(_kindGroup, wide ? 0 : 1);
    }

    /// <summary>Before the list is read the filters have their place, and bars over it.</summary>
    private void CoverFilters(bool covered)
    {
        _filterRows.Opacity = covered ? 0 : 1;
        _filterRows.IsHitTestVisible = !covered;
        AdminTvChannelsUi.Show(_filterCover, covered);
        if (!covered) return;
        ShowLivePart(_hadLivePart);
        AdminTvChannelsUi.Show(_groupField, _hadLivePart);
    }

    /// <summary>What kind of channel and which source: nothing to choose on a server without live channels.</summary>
    private void ShowLivePart(bool shown)
    {
        AdminTvChannelsUi.Show(_kindGroup, shown);
        AdminTvChannelsUi.Show(_originField, shown);
        // The space beside the kinds goes with them.
        _firstRow.ColumnSpacing = _firstRow.RowSpacing = shown ? 8 : 0;
    }

    private void DrawFilters(AdminTvChannelsController controller)
    {
        if (controller.Typed != _typed)
        {
            _typed = controller.Typed;
            _search.Text = _typed;
        }
        var choice = controller.Choice;
        for (var at = 0; at < Kinds.Length; at++) AdminTvChannelsUi.SetPressed((Button)_kindButtons.Children[at], choice.Origin == Kinds[at].Value);
        for (var at = 0; at < States.Length; at++) AdminTvChannelsUi.SetPressed((Button)_stateButtons.Children[at], choice.State == States[at].Value);

        // A place is picked in the order of the numbers.
        AdminTvChannelsUi.Show(_sortField, controller.Placing == null);
        _sort.Set([.. Sorts.Select(sort => (sort.Value.ToString(), Text.T(sort.Key)))], controller.Sort.ToString());

        if (controller.Sources != null || !controller.HasLivePart) _hadLivePart = controller.HasLivePart;
        ShowLivePart(_hadLivePart);
        var sources = controller.HasLivePart ? controller.Sources ?? [] : [];
        List<(string, string)> origins =
        [
            (AllChoices, Text.T("channels.all")), (VirtualOrigin, Text.T("channels.origin.scheduled")), (LiveOrigin, Text.T("channels.origin.live")),
            .. sources.Select(source => (source.Id, source.Name)),
        ];
        // A source named by the address is shown as it is until the sources are read.
        if (choice.Origin.SourceId is { } one && sources.All(source => source.Id != one)) origins.Add((one, one));
        _origin.Set(origins, choice.Origin.SourceId ?? (choice.Origin == AdminTvChannelOrigin.Virtual ? VirtualOrigin : choice.Origin == AdminTvChannelOrigin.Live ? LiveOrigin : AllChoices));

        var collections = controller.Collections ?? [];
        List<(string, string)> offered = [(AllChoices, Text.T("builder.list.allCollections")), .. collections.Select(row => (row.Id, row.Name))];
        if (choice.Collection.Id is { } picked && collections.All(row => row.Id != picked)) offered.Add((picked, Text.T("channels.collectionFallback", ("id", picked))));
        offered.Add((NoCollection, Text.T("builder.list.noCollection")));
        _collection.Set(offered, choice.Collection.IsNone ? NoCollection : choice.Collection.Id ?? AllChoices);

        // Until the sources are read their groups have their place.
        AdminTvChannelsUi.Show(_groupField, controller.Groups != null || controller.IsOpening && _hadLivePart && choice.Origin != AdminTvChannelOrigin.Virtual);
        _group.IsEnabled = controller.Groups != null;
        AdminTvChannelsUi.SetText(_groupValue, choice.Group ?? Text.T("live.channels.allGroups"));
        AdminTvChannelsUi.SetTip(_groupValue, choice.Group);
        AutomationProperties.SetItemStatus(_group, _groupValue.Text);
    }

    // --- The source group ----------------------------------------------------------------

    private void BuildGroupPicker()
    {
        var value = new Grid { ColumnSpacing = 8 };
        value.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        value.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _groupValue.TextReadingOrder = TextReadingOrder.DetectFromContent;
        value.Children.Add(_groupValue);
        var arrow = AdminTvChannelsUi.Icon("chevron-down", 16);
        arrow.Opacity = .5;
        Grid.SetColumn(arrow, 1);
        value.Children.Add(arrow);
        _group = AdminTvChannelsUi.Action("", "TvChannelsGroup", height: 36);
        AutomationProperties.SetName(_group, Text.T("live.channels.group"));
        _group.Width = 224;
        _group.Padding = new(12, 0, 12, 0);
        _group.FontWeight = FontWeights.Normal;
        _group.Background = Ui.Brush("AppBackgroundBrush");
        _group.BorderBrush = Ui.Brush("InputBorderBrush");
        _group.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _group.Content = value;

        _groupSearch = SearchInput(Text.T("live.field.followedGroupsFind"), "TvChannelsGroupSearch");
        _groupSearch.TextChanged += (_, _) => { if (_controller?.Groups is { } groups && _groupSearch.Text != groups.Typed) _ = groups.SearchAsync(_groupSearch.Text); };
        _groupScroll.Content = _groupOptions;
        AutomationProperties.SetName(_groupOptions, Text.T("live.channels.group"));
        _groupNone.Margin = new(8, 0, 8, 0);
        AdminTvChannelsUi.Polite(_groupNone);
        AdminTvChannelsUi.Polite(_groupPage);
        _groupPrevious = AdminTvChannelsUi.IconAction("chevron-left", Text.T("web.ui.pagination.previous"), "TvChannelsGroupPrevious", "OutlineButtonStyle");
        _groupNext = AdminTvChannelsUi.IconAction("chevron-right", Text.T("web.ui.pagination.next"), "TvChannelsGroupNext", "OutlineButtonStyle");
        _groupPrevious.Click += (_, _) => _ = _controller?.Groups?.PreviousAsync();
        _groupNext.Click += (_, _) => _ = _controller?.Groups?.NextAsync();
        _groupPager = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _groupPage, _groupPrevious, _groupNext },
        };
        _groupRetry = AdminTvChannelsUi.Action(Text.T("common.retry"), "TvChannelsGroupRetry");
        _groupRetry.Click += (_, _) => _ = _controller?.Groups?.RetryAsync();
        var content = new StackPanel { Width = 302, Spacing = 8, Children = { _groupSearch, _groupScroll, _groupNone, _groupRetry, _groupPager } };
        _groupFlyout = AdminTvChannelsUi.Popover(content, 8, 320);
        _groupFlyout.Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight;
        _groupFlyout.Opened += (_, _) => HoldNews();
        _groupFlyout.Closed += (_, _) => HoldNews();
        _group.Click += (_, _) => _groupFlyout.ShowAt(_group);
    }

    private void DrawGroups(AdminTvChannelsController controller)
    {
        if (controller.Groups is not { } groups) { _groupFlyout.Hide(); return; }
        if (_groupSearch.Text != groups.Typed && !_groupFlyout.IsOpen) _groupSearch.Text = groups.Typed;
        AdminTvChannelsUi.Show(_groupSearch, groups.Searchable);
        _groupScroll.Opacity = groups.Loading ? .6 : 1;
        var chosen = controller.Choice.Group;
        var names = new List<string?> { null };
        // The one chosen, when it is on another page or outside the search.
        if (chosen != null && !groups.Names.Contains(chosen)) names.Add(chosen);
        names.AddRange(groups.Names);
        for (var at = 0; at < names.Count; at++)
        {
            if (at == _groupOptions.Children.Count) _groupOptions.Children.Add(new AdminTvGroupOption(PickGroup));
            ((AdminTvGroupOption)_groupOptions.Children[at]).Show(names[at], names[at] == chosen);
        }
        while (_groupOptions.Children.Count > names.Count) _groupOptions.Children.RemoveAt(_groupOptions.Children.Count - 1);
        AdminTvChannelsUi.Show(_groupRetry, groups.Failed);
        AdminTvChannelsUi.Show(_groupNone, groups is { Loading: false, Failed: false, Searchable: true, Names.Count: 0 });
        AdminTvChannelsUi.Show(_groupPager, groups.HasPages);
        if (!groups.Loading) AdminTvChannelsUi.SetText(_groupPage, Text.T("web.ui.pagination.page", ("page", Text.Number(groups.Page))));
        HoldPagerFocus(_groupPrevious, _groupNext, groups.HasPrevious, groups.CanGoNext, settled: !groups.Loading);
    }

    private void PickGroup(string? group)
    {
        _groupFlyout.Hide();
        _controller?.SetGroup(group);
    }

    /// <summary>
    /// Turns the buttons of a pager on and off. The one pressed goes off when there is no further page: the keyboard goes to the other then. While a
    /// page is on its way both stay as they were, and a press does nothing.
    /// </summary>
    private void HoldPagerFocus(Button previous, Button next, bool canGoBack, bool canGoNext, bool settled)
    {
        if (!settled) return;
        foreach (var (mine, other, on, otherOn) in new[] { (previous, next, canGoBack, canGoNext), (next, previous, canGoNext, canGoBack) })
        {
            if (on || !mine.IsEnabled || !otherOn || mine.FocusState == FocusState.Unfocused) continue;
            var how = mine.FocusState;
            other.IsEnabled = true;
            other.Focus(how);
        }
        previous.IsEnabled = canGoBack;
        next.IsEnabled = canGoNext;
    }
}

/// <summary>One group of the picker: a tick on the one chosen, and its name.</summary>
internal sealed class AdminTvGroupOption : Button
{
    private readonly TextBlock _label = AdminTvChannelsUi.Text("", wrap: false);
    private readonly Viewbox _tick = AdminTvChannelsUi.Icon("check", 16);
    private string? _group;

    internal AdminTvGroupOption(Action<string?> pick)
    {
        Style = (Style)Application.Current.Resources["GhostButtonStyle"];
        MinHeight = 0;
        Height = 32;
        Padding = new(8, 0, 8, 0);
        CornerRadius = new(AdminTvChannelsUi.RadiusLg);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.Children.Add(_tick);
        Grid.SetColumn(_label, 1);
        _label.TextReadingOrder = TextReadingOrder.DetectFromContent;
        row.Children.Add(_label);
        Content = row;
        Click += (_, _) => pick(_group);
    }

    internal void Show(string? group, bool chosen)
    {
        _group = group;
        var text = group ?? Text.T("live.channels.allGroups");
        AdminTvChannelsUi.SetText(_label, text);
        AdminTvChannelsUi.SetTip(this, text);
        _label.FontWeight = chosen ? FontWeights.Medium : FontWeights.Normal;
        _tick.Opacity = chosen ? 1 : 0;
        AutomationProperties.SetName(this, text);
        AutomationProperties.SetItemStatus(this, chosen ? "selected" : "");
        AutomationProperties.SetAutomationId(this, group == null ? "TvChannelsGroupAll" : "TvChannelsGroup_" + group);
    }
}
