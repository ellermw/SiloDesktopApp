using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;
using TvUi = SiloPlayer.Views.Admin.Tv.AdminTvCollectionsUi;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// "Add channels or groups" (WebUI <c>CollectionAddDialog.tsx</c>, <c>CollectionChannelPicker.tsx</c>, <c>CollectionGroupPicker.tsx</c>). It keeps its size
/// whatever is shown in it, and stays open for more.
/// </summary>
public sealed partial class AdminTvCollectionsPage
{
    private OpenDialog AddDialog(AdminTvCollectionAdd add)
    {
        var window = XamlRoot?.Size ?? new(1440, 900);
        var width = Math.Min(672, window.Width - 32) - 50;
        var channels = new AdminTvCollectionChannelsView(add.Channels, _touch, () => _logos, () => _editor?.HasLivePart == true, width);
        var groups = new AdminTvCollectionGroupsView(add.Groups, _touch, width);
        var channelsPane = Pane(channels.Root);
        var groupsPane = Pane(groups.Root);
        var tabs = new AdminTvCollectionTabs("TvCollectionAddTab", _touch, [("Channels", Text.T("collections.contents.tabChannels")), ("Groups", Text.T("collections.contents.tabGroups"))], at =>
        {
            Kit.Show(channelsPane, at == 0);
            Kit.Show(groupsPane, at == 1);
        });
        var added = Kit.Polite(Kit.Named(Kit.Text("", muted: true), "TvCollectionAdded"));
        var done = _touch.Add(Kit.Action(Text.T("common.done"), "TvCollectionAddDone", height: 36));
        done.Click += (_, _) => _editor?.CloseAdd();
        var content = new Grid { RowSpacing = 16 };
        var parts = new FrameworkElement[] { Kit.Text(Text.T("collections.contents.addHelp"), muted: true), tabs.Root, new Grid { Children = { channelsPane, groupsPane } }, Footer(added, done) };
        for (var at = 0; at < parts.Length; at++)
        {
            content.RowDefinitions.Add(new() { Height = at == 2 ? new(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetRow(parts[at], at);
            content.Children.Add(parts[at]);
        }
        // Up to the window's height, less the dialog's own title and padding.
        content.Height = Math.Clamp(window.Height - 32 - 120, 240, 680);
        var dialog = NewDialog(add.Title, content, 672, "TvCollectionAddDialog");
        dialog.Resources["ContentDialogMaxHeight"] = Math.Max(320, window.Height - 32);
        dialog.Closed += (_, _) => channels.Close();
        return new()
        {
            Question = Question.Add, Dialog = dialog,
            Follow = () =>
            {
                Kit.Show(tabs.Root, add.HasGroups);
                if (!add.HasGroups) tabs.Choose(0);
                done.IsEnabled = !add.IsAdding;
                AdminSettingsUi.UpdateLiveText(added, add.Added);
                channels.Draw();
                groups.Draw();
            },
            Refuse = () =>
            {
                if (add.IsAdding) return false;
                _editor?.CloseAdd();
                return true;
            },
        };

        // The bar of a pane that scrolls stands beside what it holds.
        static ScrollViewer Pane(FrameworkElement view) => new()
        {
            Content = view, Padding = new(0, 0, 14, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
    }
}

/// <summary>Tabs in one frame (WebUI <c>TabsList</c>): the arrow keys go from one to the other.</summary>
internal sealed class AdminTvCollectionTabs
{
    private readonly Action<int> _shown;
    private readonly Button[] _tabs;
    private int _at = -1;

    internal Border Root { get; }

    internal AdminTvCollectionTabs(string id, AdminTvCollectionTouch touch, IReadOnlyList<(string Id, string Label)> tabs, Action<int> shown)
    {
        _shown = shown;
        var row = new StackPanel { Orientation = Orientation.Horizontal, XYFocusKeyboardNavigation = Microsoft.UI.Xaml.Input.XYFocusKeyboardNavigationMode.Enabled };
        _tabs = new Button[tabs.Count];
        for (var at = 0; at < tabs.Count; at++)
        {
            var mine = at;
            var tab = _tabs[at] = touch.Add(Kit.Action(tabs[at].Label, id + tabs[at].Id, style: "GhostButtonStyle", height: 28));
            tab.CornerRadius = new(Kit.RadiusMd);
            tab.Click += (_, _) => Choose(mine);
            row.Children.Add(tab);
        }
        Root = new Border { Child = row, Padding = new(3), CornerRadius = new(Kit.RadiusLg), Background = Ui.Brush("MutedBrush"), HorizontalAlignment = HorizontalAlignment.Left };
        Choose(0);
    }

    internal void Choose(int at)
    {
        if (_at == at) return;
        _at = at;
        for (var other = 0; other < _tabs.Length; other++)
        {
            var chosen = other == at;
            _tabs[other].Background = chosen ? Ui.Brush("AccentBackgroundBrush") : Kit.Clear;
            _tabs[other].Foreground = chosen ? Kit.Ink : Kit.Muted;
            AutomationProperties.SetItemStatus(_tabs[other], chosen ? "selected" : "");
        }
        _shown(at);
    }
}

/// <summary>The channels to add: the filters of the lineup, what they keep a page at a time, and the two buttons that add.</summary>
internal sealed class AdminTvCollectionChannelsView
{
    /// <summary>From this width the kinds stand before the search.</summary>
    private const double OneLineFrom = 608;
    /// <summary>From this width the search has the menus beside it.</summary>
    private const double MenusBesideFrom = 430;
    private const double ListHeight = 320;
    private const string AllChoices = "__all", VirtualOrigin = "__scheduled", LiveOrigin = "__live", NoCollection = "__none";

    private static readonly (AdminTvChannelOrigin Value, string Key, string Id)[] Kinds =
    [
        (AdminTvChannelOrigin.All, "builder.list.stateAll", "All"), (AdminTvChannelOrigin.Virtual, "setup.library", "Virtual"), (AdminTvChannelOrigin.Live, "setup.live", "Live"),
    ];
    private static readonly (AdminTvChannelState Value, string Key)[] States =
    [
        (AdminTvChannelState.All, "builder.list.stateAll"), (AdminTvChannelState.On, "builder.list.stateOn"), (AdminTvChannelState.Off, "builder.list.stateOff"),
        (AdminTvChannelState.NoRule, "builder.list.stateNoRule"), (AdminTvChannelState.SourceOff, "channels.live.sourceOff"), (AdminTvChannelState.Shared, "builder.list.stateShared"),
    ];

    private readonly AdminTvCollectionChannelPicker _picker;
    private readonly Func<bool> _hasLivePart;
    private readonly TextBlock _title = TvUi.Heading("", 14.5, AutomationHeadingLevel.Level3);
    private readonly Grid _kinds = new();
    private readonly Border _kindGroup;
    private readonly LogsWrapPanel _states = new() { Spacing = 2 };
    private readonly AdminTvSelect _mostly, _origin, _collection;
    private readonly StackPanel _originField, _groupField;
    private readonly AdminTvCollectionGroupFilter _group;
    private readonly Button _filters, _addSelected, _addAll;
    private readonly Border _filterDot, _panel, _bar, _frame;
    private readonly TextBlock _mostlyHelp = Kit.Text(Text.T("collections.contents.mostlyHelp"), 12, muted: true), _none = Kit.Polite(Kit.Text(Text.T("channels.noMatches"), muted: true));
    private readonly TextBlock _limit = TvUi.Problem("TvCollectionAddLimit"), _hint = Kit.Text("", muted: true), _error = TvUi.Problem("TvCollectionAddError");
    private readonly AdminTvCollectionRetry _failed;
    private readonly AdminTvCollectionList<AdminTvCollectionChannelChoiceRow> _list;
    private readonly ScrollViewer _scroll;
    private readonly AdminTvCollectionPager _pager;
    private bool _expanded;
    private int _page = 1;

    internal StackPanel Root { get; }
    internal TextBox Search { get; }

    internal AdminTvCollectionChannelsView(AdminTvCollectionChannelPicker picker, AdminTvCollectionTouch touch, Func<AdminTvLogos?> logos, Func<bool> hasLivePart, double width)
    {
        (_picker, _hasLivePart) = (picker, hasLivePart);
        Kit.Named(_title, "TvCollectionAddTitle");

        foreach (var (value, key, id) in Kinds)
        {
            var button = touch.Add(Kit.Action(Text.T(key), "TvCollectionAddKind" + id, style: "GhostButtonStyle"));
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Click += (_, _) => picker.SetOrigin(value);
            _kinds.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            Grid.SetColumn(button, _kinds.Children.Count);
            _kinds.Children.Add(button);
        }
        AutomationProperties.SetName(_kinds, Text.T("channels.live.source"));
        _kindGroup = new Border { Child = _kinds, Padding = new(4), CornerRadius = new(Kit.RadiusXl), Background = Ui.Solid(Ui.ColorOf("MutedBrush", Ui.Surface), .6) };
        Search = touch.Add(TvUi.SearchBox("TvCollectionAddSearch", Text.T("builder.collection.addSearch"), AdminTvChannelFilter.MaxSearchLength, picker.SetTyped));
        _mostly = new("TvCollectionAddMostly", Text.T("collections.contents.mostly"), 172);
        // Its words go up to the arrow: there is little room beside the search.
        _mostly.Box.Padding = new(12, 5, 0, 5);
        touch.Add(_mostly.Box);
        _mostly.Set([(AllChoices, AdminTvCollectionChannelPicker.KindText(null)), .. AdminTvCollectionChannelPicker.Kinds.Select(kind => (kind, AdminTvCollectionChannelPicker.KindText(kind)))], AllChoices);
        _mostly.Chosen += value => picker.SetMostly(value == AllChoices ? null : value);
        _filterDot = Kit.Decorative(new Border { Width = 6, Height = 6, CornerRadius = new(3), Background = Ui.Brush("AccentBrush"), VerticalAlignment = VerticalAlignment.Center });
        _filters = touch.Add(Kit.Action("", "TvCollectionAddFilters", height: 36));
        _filters.Padding = new(12, 0, 6, 0);
        // The dot has its place when it is not shown.
        _filterDot.Margin = new(-2, 0, 0, 0);
        _filters.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { TvUi.Icon("sliders-horizontal", 16), Kit.Text(Text.T("setup.filters"), wrap: false, medium: true), _filterDot } };
        AutomationProperties.SetName(_filters, Text.T("setup.filters"));
        _filters.Click += (_, _) => { _expanded = !_expanded; Draw(); };

        _origin = new("TvCollectionAddSource", Text.T("channels.live.source"), 184);
        _origin.Chosen += value => picker.SetOrigin(value switch
        {
            AllChoices => AdminTvChannelOrigin.All,
            VirtualOrigin => AdminTvChannelOrigin.Virtual,
            LiveOrigin => AdminTvChannelOrigin.Live,
            _ => AdminTvChannelOrigin.Source(value),
        });
        _collection = new("TvCollectionAddCollection", Text.T("builder.list.filterCollection"), 216);
        _collection.Chosen += value => picker.SetCollection(value switch
        {
            AllChoices => AdminTvChannelCollection.All,
            NoCollection => AdminTvChannelCollection.None,
            _ => AdminTvChannelCollection.One(value),
        });
        touch.Add(_origin.Box);
        touch.Add(_collection.Box);
        _group = new("TvCollectionAddGroup", touch, () => picker.Groups, picker.SetGroup);
        _originField = TvUi.Field(Text.T("channels.live.source"), _origin.Box);
        _groupField = TvUi.Field(Text.T("live.channels.group"), _group.Box);
        foreach (var (value, key) in States)
        {
            var button = touch.Add(Kit.Action(Text.T(key), "TvCollectionAddShow" + value, style: "GhostButtonStyle"));
            button.Click += (_, _) => picker.SetState(value);
            _states.Children.Add(button);
        }
        AutomationProperties.SetName(_states, Text.T("builder.list.filterState"));
        var states = new Border { Child = _states, Padding = new(2), CornerRadius = new(Kit.RadiusLg), BorderThickness = new(1), BorderBrush = Kit.Line };
        _panel = Kit.Named(Kit.Panel(new LogsWrapPanel { Spacing = 12, Children = { _originField, _groupField, TvUi.Field(Text.T("builder.list.filterCollection"), _collection.Box), states } }, Kit.RadiusXl, 12), "TvCollectionAddFilterPanel");

        _addSelected = touch.Add(Kit.Action("", "TvCollectionAddSelected", style: "AccentButtonStyle"));
        _addSelected.Click += (_, _) => picker.AddSelected();
        _addAll = touch.Add(Kit.Action("", "TvCollectionAddAll"));
        _addAll.Click += (_, _) => _ = picker.AddAllAsync();
        Kit.Named(_hint, "TvCollectionAddHint");

        _failed = new("TvCollectionAddFailed", touch, picker.Retry);
        _bar = Kit.Decorative(AdminSettingsUi.Skeleton(ListHeight));
        _bar.CornerRadius = new(Kit.RadiusXl);
        _list = new(() => new AdminTvCollectionChannelChoiceRow(logos, picker.Tick));
        _scroll = TvUi.ListScroll(_list.Root, ListHeight);
        _frame = Kit.Named(TvUi.ListFrame(_scroll), "TvCollectionAddList", Text.T("builder.collection.addList"));
        _pager = new("TvCollectionAddPager", Text.T("builder.collection.addPager"), touch, picker.PreviousPage, picker.NextPage);

        Root = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                _title, FirstRow(width - 14), _panel, _mostlyHelp, new LogsWrapPanel { Spacing = 8, Children = { _addSelected, _addAll } }, _limit, _hint, _error, _failed.Root, _none, _bar,
                _frame, _pager.Root,
            },
        };
    }

    /// <summary>The kinds, the search, the type and the Filters button; where they do not fit on one line, the kinds and then the menus go under the search.</summary>
    private Grid FirstRow(double room)
    {
        var search = TvUi.Searched(Search);
        var row = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        if (room >= MenusBesideFrom)
        {
            var wide = room >= OneLineFrom;
            // Each as wide as its word: the search has the rest.
            if (wide) foreach (var kind in _kinds.ColumnDefinitions) kind.Width = GridLength.Auto;
            var parts = wide ? new FrameworkElement[] { _kindGroup, search, _mostly.Box, _filters } : [search, _mostly.Box, _filters];
            for (var at = 0; at < parts.Length; at++)
            {
                row.ColumnDefinitions.Add(new() { Width = ReferenceEquals(parts[at], search) ? new(1, GridUnitType.Star) : GridLength.Auto });
                parts[at].VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(parts[at], at);
                row.Children.Add(parts[at]);
            }
            if (wide) return row;
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(_kindGroup, 1);
            Grid.SetColumnSpan(_kindGroup, parts.Length);
            row.Children.Add(_kindGroup);
            return row;
        }
        var stacked = new FrameworkElement[] { search, new LogsWrapPanel { Spacing = 8, Children = { _mostly.Box, _filters } }, _kindGroup };
        for (var at = 0; at < stacked.Length; at++)
        {
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(stacked[at], at);
            row.Children.Add(stacked[at]);
        }
        return row;
    }

    internal void Close() => _group.Close();

    internal void Draw()
    {
        var picker = _picker;
        var choice = picker.Choice;
        var live = _hasLivePart();
        Kit.SetText(_title, picker.Title);
        if (Search.Text != picker.Typed) Search.Text = picker.Typed;
        for (var at = 0; at < Kinds.Length; at++) Kit.SetPressed((Button)_kinds.Children[at], choice.Origin == Kinds[at].Value);
        for (var at = 0; at < States.Length; at++) Kit.SetPressed((Button)_states.Children[at], choice.State == States[at].Value);
        Kit.Show(_kindGroup, live);
        // The longest of them is wider than the box.
        Kit.SetTip(_mostly.Box, picker.Mostly == null ? null : AdminTvCollectionChannelPicker.KindText(picker.Mostly));
        _filterDot.Opacity = picker.IsLimited ? 1 : 0;
        _filters.Background = picker.IsLimited ? Ui.Brush("SecondaryBackgroundBrush") : Kit.Clear;
        AutomationProperties.SetItemStatus(_filters, _expanded ? "expanded" : "collapsed");
        Kit.Show(_panel, _expanded);
        TvUi.ShowPart(_originField, live);
        TvUi.ShowPart(_groupField, picker.Groups != null);
        if (_expanded) DrawChoices(choice);
        Kit.Show(_mostlyHelp, picker.Mostly != null);

        TvUi.Relabel(_addSelected, picker.AddSelectedLabel);
        _addSelected.IsEnabled = picker.CanAddSelected;
        // The number is of the search on screen, and is not said before there is one.
        TvUi.Relabel(_addAll, picker.AddAllLabel);
        _addAll.IsEnabled = picker.CanAddAll;
        TvUi.Say(_limit, picker.Limit);
        Kit.Show(_hint, picker.AddAllHint != null);
        Kit.SetText(_hint, picker.AddAllHint ?? "");
        TvUi.Say(_error, picker.AddAllError);

        var rows = picker.Rows;
        _failed.Show(picker.Failed != null, picker.Failed);
        Kit.Show(_bar, rows == null && picker.Failed == null);
        Kit.Show(_none, rows is { Count: 0 });
        Kit.Show(_frame, rows is { Count: > 0 });
        AutomationProperties.SetItemStatus(_frame, picker.Settled ? "" : Text.T("channels.loading"));
        if (rows != null) _list.Show([.. rows.Select(row => row.Channel.Id)], (view, at) => view.Show(rows[at], first: at == 0));
        if (picker.Settled && _page != picker.PageNumber)
        {
            _page = picker.PageNumber;
            _scroll.ChangeView(null, 0, null, disableAnimation: true);
        }
        _pager.Show(picker.HasPager, picker.PageNumber, picker.PageCount, picker.CanGoBack, picker.CanGoNext, picker.Settled);
    }

    private void DrawChoices(AdminTvChannelChoice choice)
    {
        var sources = _picker.Sources;
        List<(string, string)> origins =
        [
            (AllChoices, Text.T("channels.all")), (VirtualOrigin, Text.T("channels.origin.scheduled")), (LiveOrigin, Text.T("channels.origin.live")), .. sources.Select(source => (source.Id, source.Name)),
        ];
        _origin.Set(origins, choice.Origin.SourceId ?? (choice.Origin == AdminTvChannelOrigin.Virtual ? VirtualOrigin : choice.Origin == AdminTvChannelOrigin.Live ? LiveOrigin : AllChoices));
        _collection.Set([(AllChoices, Text.T("builder.list.allCollections")), .. (_picker.Collections ?? []).Select(row => (row.Id, row.Name)), (NoCollection, Text.T("builder.list.noCollection"))],
            choice.Collection.IsNone ? NoCollection : choice.Collection.Id ?? AllChoices);
        _group.Draw(choice.Group);
    }
}

/// <summary>One channel that can be added: ticked and off when the collection holds it.</summary>
internal sealed class AdminTvCollectionChannelChoiceRow : Grid
{
    private readonly AdminTvChannelTile _tile;
    private readonly TextBlock _number = Kit.Text("", 12, muted: true, wrap: false);
    private readonly TextBlock _name = TvUi.FromContent(Kit.Text("", wrap: false, medium: true));
    private readonly TextBlock _badge = Kit.Text("", 12, wrap: false), _badgeOn = Kit.Text("", 12, wrap: false);
    private readonly Border _outline, _filled;
    private readonly AdminTvCollectionTick _tick;
    private AdminTvCollectionChannelChoice? _choice;

    internal AdminTvCollectionChannelChoiceRow(Func<AdminTvLogos?> logos, Action<string, bool> tick)
    {
        BorderBrush = Ui.Solid(Ui.Border, .6);
        _tile = new(28, 28, Kit.RadiusMd, 10, logos);
        TvUi.Tabular(_number);
        _outline = Kit.Badge(_badge);
        _filled = Kit.Badge(_badgeOn, "secondary");
        var row = new Grid { ColumnSpacing = 12 };
        var parts = new FrameworkElement[] { _tile, _number, _name, new Grid { Children = { _outline, _filled } } };
        for (var at = 0; at < parts.Length; at++)
        {
            row.ColumnDefinitions.Add(new() { Width = at == 1 ? new(36) : at == 2 ? new(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetColumn(parts[at], at);
            row.Children.Add(parts[at]);
        }
        _tick = new(row);
        _tick.Turned += on => { if (_choice != null) tick(_choice.Channel.Id, on); };
        Children.Add(_tick);
    }

    internal void Show(AdminTvCollectionChannelChoice choice, bool first)
    {
        BorderThickness = new(0, first ? 0 : 1, 0, 0);
        if (_choice == choice) return;
        _choice = choice;
        _tile.Show(choice.Channel);
        Kit.SetText(_number, choice.Number);
        Kit.SetText(_name, choice.Channel.Name);
        Kit.SetTip(_name, choice.Channel.Name);
        var held = choice.State == AdminTvCollectionChannelState.Held;
        var on = choice.State == AdminTvCollectionChannelState.On;
        _badge.Text = _badgeOn.Text = choice.Badge;
        Kit.Show(_filled, on);
        Kit.Show(_outline, !on);
        _tick.Show("TvCollectionPick_" + choice.Channel.Id, choice.Channel.Name, choice.IsTicked, enabled: !held, faint: held);
        _tick.Fact = choice.Number + Text.Separator + choice.Badge;
    }
}

/// <summary>The source group the list is narrowed to, of a source that can have thousands: searched and paged on the server (WebUI <c>SourceGroupPicker</c>).</summary>
internal sealed class AdminTvCollectionGroupFilter
{
    private readonly Func<AdminTvGroupBrowser?> _groups;
    private readonly Action<string?> _pick;
    private readonly TextBlock _value = TvUi.FromContent(Kit.Text("", wrap: false));
    private readonly TextBox _search;
    private readonly StackPanel _options = new();
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _none = Kit.Polite(Kit.Text(Text.T("live.field.followedGroupsNoMatch"), muted: true));
    private readonly AdminTvCollectionPager _pager;
    private readonly Button _retry;
    private readonly Flyout _flyout;

    internal Button Box { get; }

    internal AdminTvCollectionGroupFilter(string id, AdminTvCollectionTouch touch, Func<AdminTvGroupBrowser?> groups, Action<string?> pick)
    {
        (_groups, _pick) = (groups, pick);
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(_value);
        var arrow = Kit.Icon("chevron-down", 16);
        arrow.Opacity = .5;
        Grid.SetColumn(arrow, 1);
        row.Children.Add(arrow);
        Box = touch.Add(Kit.Action("", id, height: 36));
        Box.Content = row;
        Box.Width = 200;
        Box.Padding = new(12, 0, 12, 0);
        Box.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        Box.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Box.Background = Ui.Brush("AppBackgroundBrush");
        Box.BorderBrush = Ui.Brush("InputBorderBrush");
        AutomationProperties.SetName(Box, Text.T("live.channels.group"));

        _search = touch.Add(LogsNativeUi.Input(Text.T("live.field.followedGroupsFind"), id + "Search", double.NaN));
        _search.BorderBrush = Ui.Brush("InputBorderBrush");
        _search.TextChanging += (box, args) => { if (args.IsContentChanging) _ = _groups()?.SearchAsync(box.Text); };
        _scroll = TvUi.ListScroll(_options, 288);
        AutomationProperties.SetName(_options, Text.T("live.channels.group"));
        _none.Margin = new(8, 0, 8, 0);
        _pager = new(id + "Pager", Text.T("live.channels.group"), touch, () => _ = _groups()?.PreviousAsync(), () => _ = _groups()?.NextAsync());
        _retry = Kit.Action(Text.T("common.retry"), id + "Retry");
        _retry.Click += (_, _) => _ = _groups()?.RetryAsync();
        _flyout = Kit.Popover(new StackPanel { Width = 302, Spacing = 8, Children = { _search, _scroll, _none, _retry, _pager.Root } }, 8, 320);
        _flyout.Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft;
        Box.Click += (_, _) => _flyout.ShowAt(Box);
    }

    internal void Close() => _flyout.Hide();

    internal void Draw(string? chosen)
    {
        Kit.SetText(_value, chosen ?? Text.T("live.channels.allGroups"));
        Kit.SetTip(_value, chosen);
        AutomationProperties.SetItemStatus(Box, _value.Text);
        if (_groups() is not { } groups) { _flyout.Hide(); return; }
        if (_search.Text != groups.Typed) _search.Text = groups.Typed;
        Kit.Show(_search, groups.Searchable);
        _scroll.Opacity = groups.Loading ? .6 : 1;
        var names = new List<string?> { null };
        // The one chosen, when it is on another page or outside the search.
        if (chosen != null && !groups.Names.Contains(chosen)) names.Add(chosen);
        names.AddRange(groups.Names);
        for (var at = 0; at < names.Count; at++)
        {
            if (at == _options.Children.Count) _options.Children.Add(new AdminTvGroupOption(group => { _flyout.Hide(); _pick(group); }));
            ((AdminTvGroupOption)_options.Children[at]).Show(names[at], names[at] == chosen);
        }
        while (_options.Children.Count > names.Count) _options.Children.RemoveAt(_options.Children.Count - 1);
        Kit.Show(_retry, groups.Failed);
        Kit.Show(_none, groups is { Loading: false, Failed: false, Searchable: true, Names.Count: 0 });
        _pager.Show(groups.HasPages, groups.Page, null, groups.HasPrevious, groups.CanGoNext, settled: !groups.Loading);
    }
}

/// <summary>The source groups to add: ticks over a search, and whether they stay in sync or are added once.</summary>
internal sealed class AdminTvCollectionGroupsView
{
    private const double ListHeight = 288;

    private readonly AdminTvCollectionGroupPicker _picker;
    private readonly TextBlock _noSources = Kit.Text(Text.T("collections.contents.noSources"), muted: true), _none = Kit.Polite(Kit.Text(Text.T("live.field.followedGroupsNoMatch"), muted: true));
    private readonly StackPanel _parts;
    private readonly TextBox _search;
    private readonly AdminTvSelect _source;
    private readonly AdminTvCollectionRetry _failed;
    private readonly AdminTvCollectionList<AdminTvCollectionGroupChoiceRow> _list;
    private readonly ScrollViewer _scroll;
    private readonly Border _bar, _frame;
    private readonly StackPanel _more;
    private readonly Button _moreButton, _add;
    private readonly TextBlock _moreFailed = TvUi.Problem("TvCollectionAddMoreFailed", 12), _warningText = Kit.Text(""), _error = TvUi.Problem("TvCollectionAddGroupsError");
    private readonly AdminTvCollectionRadioCards _how;
    private readonly Grid _warning;
    private string? _shownSource;

    internal Grid Root { get; }

    internal AdminTvCollectionGroupsView(AdminTvCollectionGroupPicker picker, AdminTvCollectionTouch touch, double width)
    {
        _picker = picker;
        _search = touch.Add(TvUi.SearchBox("TvCollectionAddGroupSearch", Text.T("collections.contents.findGroup"), 200, picker.Search.SetTyped));
        _source = new("TvCollectionAddGroupSource", Text.T("channels.live.source"), 200);
        touch.Add(_source.Box);
        _source.Chosen += picker.SetSource;
        Panel first = new StackPanel { Spacing = 8 };
        // The source goes under the search where the search would have no room beside it.
        if (width - 14 >= 380)
        {
            var line = new Grid { ColumnSpacing = 8 };
            line.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumn(_source.Box, 1);
            first = line;
        }
        first.Children.Add(TvUi.Searched(_search));
        first.Children.Add(_source.Box);

        _failed = new("TvCollectionAddGroupsFailed", touch, () => _ = picker.RetryAsync(), Text.T("collections.contents.groupsFailed"));
        _bar = Kit.Decorative(AdminSettingsUi.Skeleton(ListHeight));
        _bar.CornerRadius = new(Kit.RadiusXl);
        _list = new(() => new AdminTvCollectionGroupChoiceRow(picker.Tick));
        _moreButton = touch.Add(Kit.Action(Text.T("collections.contents.moreGroups"), "TvCollectionAddMoreGroups", style: "GhostButtonStyle"));
        _moreButton.HorizontalAlignment = HorizontalAlignment.Left;
        _moreButton.Click += (_, _) => _ = picker.Search.ReadMoreAsync();
        _more = new StackPanel { Padding = new(8), Spacing = 4, Children = { _moreFailed, _moreButton } };
        _scroll = TvUi.ListScroll(new StackPanel { Children = { _list.Root, _more } }, ListHeight);
        _frame = Kit.Named(TvUi.ListFrame(_scroll), "TvCollectionAddGroupList", Text.T("collections.contents.groupList"));

        _how = new("TvCollectionAddHow", Text.T("collections.contents.how"), ("sync", Text.T("collections.contents.sync"), Text.T("collections.contents.syncHelp")),
            ("once", Text.T("collections.contents.once"), Text.T("collections.contents.onceHelp")), picker.SetKeepsInSync);
        _how.SetBeside(width >= 480);
        var mark = Kit.Icon("triangle-alert", 16, Ui.Solid(Ui.Amber500));
        mark.VerticalAlignment = VerticalAlignment.Top;
        mark.Margin = new(0, 2, 0, 0);
        _warning = new Grid { ColumnSpacing = 8 };
        _warning.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _warning.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        _warning.Children.Add(mark);
        Kit.Polite(Kit.Named(_warningText, "TvCollectionAddWarning"));
        Grid.SetColumn(_warningText, 1);
        _warning.Children.Add(_warningText);
        _add = touch.Add(Kit.Action("", "TvCollectionAddGroups", style: "AccentButtonStyle", height: 36));
        _add.HorizontalAlignment = HorizontalAlignment.Left;
        _add.Click += (_, _) => _ = picker.AddAsync();
        _parts = new StackPanel { Spacing = 12, Children = { first, _failed.Root, _none, _bar, _frame, _how, _warning, _error, _add } };
        _noSources.VerticalAlignment = VerticalAlignment.Top;
        Root = new Grid { Children = { _parts, _noSources } };
    }

    internal void Draw()
    {
        var picker = _picker;
        Kit.Show(_noSources, picker.HasNoSources);
        Kit.Show(_parts, !picker.HasNoSources);
        if (picker.HasNoSources) return;
        var search = picker.Search;
        if (_search.Text != search.Typed) _search.Text = search.Typed;
        var sources = picker.Sources ?? [];
        Kit.Show(_source.Box, sources.Count > 1);
        _source.Set([.. sources.Select(source => (source.Id, source.Name))], search.SourceId);

        var rows = picker.Rows;
        _failed.Show(picker.Failed);
        Kit.Show(_bar, rows == null && !picker.Failed);
        Kit.Show(_none, !picker.Failed && search.IsEmpty);
        Kit.Show(_frame, !picker.Failed && rows != null && !search.IsEmpty);
        AutomationProperties.SetItemStatus(_frame, search.IsSearching ? Text.T("common.loading") : "");
        if (rows != null)
        {
            var enabled = !picker.IsAdding;
            _list.Show([.. rows.Select(row => row.Offer.Key.SourceId + "\n" + row.Offer.Name)], (view, at) => view.Show(rows[at], first: at == 0, enabled));
        }
        if (_shownSource != search.SourceId)
        {
            _shownSource = search.SourceId;
            _scroll.ChangeView(null, 0, null, disableAnimation: true);
        }
        Kit.Show(_more, search.HasMore || search.IsReadingMore || search.MoreFailed);
        _moreButton.IsEnabled = !search.IsReadingMore;
        TvUi.Say(_moreFailed, search.MoreFailed ? Text.T("access.picker.moreFailed") : null);

        _how.Show(picker.KeepsInSync, enabled: true, noHint: picker.OnceHint);
        Kit.Show(_warning, picker.Warning != null);
        AdminSettingsUi.UpdateLiveText(_warningText, picker.Warning ?? "");
        TvUi.Say(_error, picker.Error);
        TvUi.Relabel(_add, picker.AddLabel);
        _add.IsEnabled = picker.CanAdd;
    }
}

/// <summary>One source group that can be added: ticked and off when the collection keeps it in sync already.</summary>
internal sealed class AdminTvCollectionGroupChoiceRow : Grid
{
    private readonly TextBlock _name = TvUi.FromContent(Kit.Text("", wrap: false, medium: true));
    private readonly TextBlock _fact = Kit.Text("", 12, muted: true, wrap: false);
    private readonly AdminTvCollectionTick _tick;
    private AdminTvCollectionGroupChoice? _choice;

    internal AdminTvCollectionGroupChoiceRow(Action<AdminTvCollectionOffer, bool> tick)
    {
        BorderBrush = Ui.Solid(Ui.Border, .6);
        var row = new Grid { ColumnSpacing = 12 };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) row.ColumnDefinitions.Add(new() { Width = width });
        row.Children.Add(TvUi.Icon("folder", 16, Kit.Muted));
        Grid.SetColumn(_name, 1);
        row.Children.Add(_name);
        Grid.SetColumn(_fact, 2);
        row.Children.Add(_fact);
        _tick = new(row);
        _tick.Turned += on => { if (_choice != null) tick(_choice.Offer, on); };
        Children.Add(_tick);
    }

    internal void Show(AdminTvCollectionGroupChoice choice, bool first, bool enabled)
    {
        BorderThickness = new(0, first ? 0 : 1, 0, 0);
        _choice = choice;
        Kit.SetText(_name, choice.Offer.Name);
        Kit.SetTip(_name, choice.Offer.Name);
        Kit.SetText(_fact, choice.Fact);
        _tick.Show("TvCollectionPickGroup_" + choice.Offer.Name, choice.Offer.Name, choice.IsTicked, enabled && !choice.IsHeld, choice.IsHeld);
        _tick.Fact = choice.Fact;
    }
}
