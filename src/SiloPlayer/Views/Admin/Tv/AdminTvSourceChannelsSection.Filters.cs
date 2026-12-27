using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Parts = SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsUi;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// What the list is searched and narrowed by (WebUI <c>SourceChannelsPanel</c>, <c>SourceGroupPicker</c>). Every choice is sent to the server; none is
/// applied to the rows on the page.
/// </summary>
internal sealed partial class AdminTvSourceChannelsSection
{
    /// <summary>A list this narrow is on a phone-sized window: the menus are as narrow as the WebUI's are there.</summary>
    private const double SmallUnder = 608;

    private readonly Grid _filters = new();
    private AdminTvSourceChannelsFlow _filterRow = null!;
    private readonly Border _filterCover = new() { CornerRadius = new(Kit.RadiusMd), IsHitTestVisible = false, Background = Ui.Solid(Ui.Muted, .12) };
    private AdminTvSourceChannelInput _search = null!;
    private AdminTvSelect _state = null!;
    private Button _group = null!, _makeCollection = null!;
    private readonly TextBlock _groupValue = Parts.Name();
    private Flyout _groupFlyout = null!;
    private AdminTvSourceChannelInput _groupSearch = null!;
    private readonly StackPanel _groupOptions = new();
    private readonly ScrollViewer _groupScroll = new() { MaxHeight = 288, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock _groupNone = Kit.Polite(Kit.Text(Text.T("live.field.followedGroupsNoMatch"), muted: true));
    private readonly TextBlock _groupPage = Kit.Polite(Kit.Text("", muted: true, wrap: false));
    private Button _groupPrevious = null!, _groupNext = null!;
    private FrameworkElement _groupPager = null!;
    private readonly StackPanel _groupsFailed = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private bool _groupsKnown;
    /// <summary>Whether the source last seen has groups: the filters have the size for it before the groups of this one are read.</summary>
    private static bool s_hadGroups = true;

    private void BuildFilters()
    {
        _search = new(Text.T("live.channels.search"), "TvSourceChannelsSearch", AdminTvSourceChannelFilter.MaxSearchLength, _controller.SetTyped, Text.T("live.channels.searchPlaceholder"));
        _state = new("TvSourceChannelsState", Text.T("live.channels.show"), 176);
        _state.Chosen += value => _controller.SetState(Enum.Parse<AdminTvSourceChannelState>(value));
        _state.Set([.. Enum.GetValues<AdminTvSourceChannelState>().Select(state => (state.ToString(), Presentation.StateText(state)))], nameof(AdminTvSourceChannelState.All));
        BuildGroupPicker();
        // It is there without a group too, and off: one that comes with the choice would push the menu the choice was made in.
        _makeCollection = Kit.Action(Text.T("live.groupCollection.open"), "TvSourceChannelsMakeCollection", "list-video", height: 36);
        _makeCollection.Click += (_, _) => _controller.AskGroupCollection();
        var search = Parts.Search(_search);
        _filterRow = new() { Grows = search, Basis = 192, Children = { search, _state.Box, _group, _makeCollection } };
        _filters.Children.Add(_filterRow);
        _filters.Children.Add(_filterCover);

        _groupsFailed.Children.Add(Kit.Text(Text.T("live.field.followedGroupsLoadFailed")));
        var retry = Kit.Action(Text.T("common.retry"), "TvSourceChannelsGroupsRetry");
        retry.Click += (_, _) => _ = _controller.RetryGroupsAsync();
        _groupsFailed.Children.Add(retry);
        AutomationProperties.SetLiveSetting(_groupsFailed, AutomationLiveSetting.Assertive);
        Kit.Named(_groupsFailed, "TvSourceChannelsGroupsFailed", Text.T("live.field.followedGroupsLoadFailed"));
    }

    private void FitFilters(double width)
    {
        var small = width < SmallUnder;
        _state.Box.Width = small ? 144 : 176;
        _group.Width = small ? 176 : 224;
    }

    /// <summary>Before the list is read the filters have their place, and a bar over it.</summary>
    private void CoverFilters(bool covered)
    {
        _filterRow.Opacity = covered ? 0 : 1;
        _filterRow.IsHitTestVisible = !covered;
        // Nothing under the bar is reached with the keyboard either.
        _search.Box.IsEnabled = _state.Box.IsEnabled = !covered;
        Parts.Show(_filterCover, covered);
        if (!covered) return;
        _group.IsEnabled = _makeCollection.IsEnabled = false;
        ShowGroupPicker(s_hadGroups);
    }

    private void ShowGroupPicker(bool shown)
    {
        Parts.Show(_group, shown);
        Parts.Show(_makeCollection, shown);
    }

    private void DrawFilters()
    {
        _search.Show(_controller.Typed);
        _state.Set([.. Enum.GetValues<AdminTvSourceChannelState>().Select(state => (state.ToString(), Presentation.StateText(state)))], _controller.State.ToString());

        var groups = _controller.Groups;
        _groupsKnown |= !groups.Loading;
        if (_groupsKnown && !groups.Failed) s_hadGroups = _controller.OffersGroups;
        // Until the groups are read, and while they cannot be, the menu keeps its place.
        ShowGroupPicker(_controller.OffersGroups || s_hadGroups && (!_groupsKnown || groups.Failed));
        _group.IsEnabled = _controller.OffersGroups;
        _makeCollection.IsEnabled = _controller.Group != null;
        Kit.SetText(_groupValue, _controller.Group ?? Text.T("live.channels.allGroups"));
        Kit.SetTip(_groupValue, _controller.Group);
        AutomationProperties.SetItemStatus(_group, _groupValue.Text);
        Parts.Show(_groupsFailed, _controller.GroupsFailed);
        DrawGroups();
    }

    // --- The source group ----------------------------------------------------------------

    private void BuildGroupPicker()
    {
        var value = new Grid { ColumnSpacing = 8 };
        value.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        value.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        value.Children.Add(_groupValue);
        var arrow = Kit.Icon("chevron-down", 16);
        arrow.Opacity = .5;
        Grid.SetColumn(arrow, 1);
        value.Children.Add(arrow);
        _group = Kit.Action("", "TvSourceChannelsGroup", height: 36);
        AutomationProperties.SetName(_group, Text.T("live.channels.group"));
        _group.Width = 224;
        _group.Padding = new(12, 0, 12, 0);
        _group.FontWeight = FontWeights.Normal;
        _group.Background = Ui.Brush("AppBackgroundBrush");
        _group.BorderBrush = Ui.Brush("InputBorderBrush");
        _group.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _group.Content = value;

        _groupSearch = new(Text.T("live.field.followedGroupsFind"), "TvSourceChannelsGroupSearch", AdminTvSourceChannelFilter.MaxSearchLength,
            text => _ = _controller.Groups.SearchAsync(text), Text.T("live.field.followedGroupsFind"));
        _groupScroll.Content = _groupOptions;
        AutomationProperties.SetName(_groupOptions, Text.T("live.channels.group"));
        _groupNone.Margin = new(8, 0, 8, 0);
        _groupPrevious = Kit.IconAction("chevron-left", Text.T("web.ui.pagination.previous"), "TvSourceChannelsGroupPrevious", "OutlineButtonStyle");
        _groupNext = Kit.IconAction("chevron-right", Text.T("web.ui.pagination.next"), "TvSourceChannelsGroupNext", "OutlineButtonStyle");
        _groupPrevious.Click += (_, _) => _ = _controller.Groups.PreviousAsync();
        _groupNext.Click += (_, _) => _ = _controller.Groups.NextAsync();
        _groupPager = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _groupPage, _groupPrevious, _groupNext },
        };
        var content = new StackPanel { Width = 302, Spacing = 8, Children = { _groupSearch.Box, _groupScroll, _groupNone, _groupPager } };
        _groupFlyout = Kit.Popover(content, 8, 320);
        _groupFlyout.Placement = FlyoutPlacementMode.BottomEdgeAlignedRight;
        _group.Click += (_, _) => _groupFlyout.ShowAt(_group);
    }

    private void DrawGroups()
    {
        var groups = _controller.Groups;
        if (!_controller.OffersGroups) { _groupFlyout.Hide(); return; }
        _groupSearch.Show(groups.Typed);
        Parts.Show(_groupSearch.Box, groups.Searchable);
        _groupScroll.Opacity = groups.Loading ? .6 : 1;
        var chosen = _controller.Group;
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
        Parts.Show(_groupNone, groups is { Loading: false, Failed: false, Searchable: true, Names.Count: 0 });
        Parts.Show(_groupPager, groups.HasPages);
        if (!groups.Loading) Kit.SetText(_groupPage, Text.T("web.ui.pagination.page", ("page", Text.Number(groups.Page))));
        Parts.HoldPager(_groupPrevious, _groupNext, groups.HasPrevious, groups.CanGoNext, settled: !groups.Loading);
    }

    private void PickGroup(string? group)
    {
        _groupFlyout.Hide();
        _controller.SetGroup(group);
    }
}
