using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;
using TvUi = SiloPlayer.Views.Admin.Tv.AdminTvCollectionsUi;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// "What's in it": the source groups kept in sync, the collection's own channels in their order and the channels left out, fifty at a time (WebUI
/// <c>CollectionContentsPanel.tsx</c>, <c>CollectionChannelList.tsx</c>, <c>SyncedGroupChannels.tsx</c>).
/// </summary>
public sealed partial class AdminTvCollectionsPage
{
    private const double OwnGap = 6;

    internal AdminTvLogos? Logos => _logos;

    private AdminTvCollectionCard _contents = null!;
    private Button _add = null!, _addFirst = null!;
    private StackPanel _empty = null!, _missing = null!, _waiting = null!;
    private Border _shelved = null!;
    private TextBlock _missingText = null!, _overflow = null!;
    private Button _useShelved = null!, _discardShelved = null!, _removeMissing = null!;
    private AdminTvCollectionPart _syncedPart = null!, _ownPart = null!, _leftOutPart = null!;
    private AdminTvCollectionPool<AdminTvCollectionGroupView> _groups = null!;
    private AdminTvCollectionPool<AdminTvCollectionOwnRow> _own = null!;
    private AdminTvCollectionPool<AdminTvCollectionLeftOutRow> _leftOut = null!;
    private AdminTvCollectionRetry _ownFailed = null!, _leftOutFailed = null!;
    private AdminTvCollectionPager _ownPager = null!, _leftOutPager = null!;
    private Border _leftOutFrame = null!;
    private Flyout? _menu;
    /// <summary>A move by a button: the keyboard goes on with the same button of the row at its new place.</summary>
    private (string Id, bool Up, FocusState How)? _movedBy;

    /// <summary>The height of a row of the collection's own channels: its buttons, and 6 over and under them.</summary>
    private double OwnRowHeight => (_window < TvUi.Wide ? 44 : 32) + 14;

    /// <summary>The height of a synced group: its name and source or the buttons beside them, and below 640 the menu button on a line of its own.</summary>
    private double GroupRowHeight => _window >= TvUi.Wide ? 57 : _window >= TvUi.Small ? 65 : 117;

    private void BuildContents(AdminTvCollectionRecord? known)
    {
        _add = _touch.Add(Kit.Action(Text.T("collections.contents.add"), "TvCollectionAdd", "plus", "AccentButtonStyle"));
        _add.Click += (_, _) => _editor?.OpenAdd();
        _contents = new(Text.T("collections.contents.title"), "TvCollectionContents", _add);

        _useShelved = Small("collections.channels.shelved.use", "TvCollectionUseShelved", () => _editor?.UseShelved());
        _discardShelved = Small("collections.channels.shelved.discard", "TvCollectionDiscardShelved", () => _editor?.DiscardShelved(), "GhostButtonStyle");
        _shelved = Kit.Polite(Kit.Named(Kit.Subtle(new StackPanel
        {
            Spacing = 8, Children = { Kit.Text(Text.T("collections.channels.shelved.message")), new LogsWrapPanel { Spacing = 8, Children = { _useShelved, _discardShelved } } },
        }), "TvCollectionShelved"));
        _missingText = Kit.Named(Kit.Text(""), "TvCollectionMissing");
        AutomationProperties.SetLiveSetting(_missingText, AutomationLiveSetting.Assertive);
        _removeMissing = Small("collections.channels.removeMissing", "TvCollectionRemoveMissing", () => _editor?.RemoveMissing());
        _removeMissing.HorizontalAlignment = HorizontalAlignment.Left;
        _missing = new StackPanel { Spacing = 8, Children = { _missingText, _removeMissing } };
        _overflow = TvUi.Problem("TvCollectionOverflow");

        _addFirst = _touch.Add(Kit.Action(Text.T("collections.contents.addLong"), "TvCollectionAddFirst", "plus", "AccentButtonStyle", 36));
        _addFirst.HorizontalAlignment = HorizontalAlignment.Left;
        _addFirst.Click += (_, _) => _editor?.OpenAdd();
        _empty = new StackPanel { Spacing = 12, Children = { Kit.Text(Text.T("collections.contents.empty"), muted: true), _addFirst } };

        _groups = new(() => new AdminTvCollectionGroupView(this, _touch), () => GroupRowHeight);
        _syncedPart = new(Text.T("collections.contents.synced"), "TvCollectionSynced", TvUi.ListFrame(_groups.Root));

        _own = new(() => new AdminTvCollectionOwnRow(this, _touch), () => OwnRowHeight, OwnGap);
        Kit.Named(_own.Root, "TvCollectionOwnList", Text.T("collections.channels.listLabel"));
        _ownFailed = new("TvCollectionOwnFailed", _touch, () => _ = _editor?.Own.RetryAsync());
        _ownPager = new("TvCollectionOwn", Text.T("collections.channels.pager"), _touch, () => _editor?.Own.Previous(), () => _editor?.Own.Next());
        _dropLine.Background = Ui.Brush("AccentBrush");
        _ownPart = new(Text.T("collections.contents.own"), "TvCollectionOwn", new StackPanel
        {
            Spacing = 12, Children = { _ownFailed.Root, new Grid { Children = { _own.Root, Detached(_dropLine) } }, _ownPager.Root },
        });

        _leftOut = new(() => new AdminTvCollectionLeftOutRow(() => _logos, row => _editor?.PutBack(row), _touch), () => _window < TvUi.Wide ? 61 : 53);
        _leftOutFailed = new("TvCollectionLeftOutFailed", _touch, () => _ = _editor?.LeftOut.RetryAsync());
        _leftOutPager = new("TvCollectionLeftOut", Text.T("collections.contents.leftOutPager"), _touch, () => _editor?.LeftOut.Previous(), () => _editor?.LeftOut.Next());
        _leftOutFrame = Kit.Named(TvUi.ListFrame(_leftOut.Root), "TvCollectionLeftOutList", Text.T("collections.contents.leftOut"));
        _leftOutPart = new(Text.T("collections.contents.leftOut"), "TvCollectionLeftOutPart", new StackPanel { Spacing = 12, Children = { _leftOutFailed.Root, _leftOutFrame, _leftOutPager.Root } });

        _waiting = Waiting(known);
        foreach (var part in new FrameworkElement[] { _waiting, _shelved, _missing, _overflow, _empty, _syncedPart.Root, _ownPart.Root, _leftOutPart.Root })
        {
            Kit.Show(part, ReferenceEquals(part, _waiting));
            _contents.Parts.Add(part);
        }
        _editorParts.Children.Add(_contents.Root);

        Button Small(string key, string id, Action press, string style = "OutlineButtonStyle")
        {
            var button = _touch.Add(Kit.Action(Text.T(key), id, style: style));
            button.Click += (_, _) => press();
            return button;
        }
    }

    private static T Detached<T>(T element) where T : FrameworkElement
    {
        (element.Parent as Panel)?.Children.Remove(element);
        return element;
    }

    /// <summary>What stands for the contents before they are read: as many rows as the list says there are, or a few.</summary>
    private StackPanel Waiting(AdminTvCollectionRecord? known)
    {
        static Border Row(double height, double radius)
        {
            var row = AdminSettingsUi.Skeleton(height);
            row.CornerRadius = new(radius);
            return row;
        }
        // What is said of a group that is gone takes two lines on a phone's width.
        double MissingLine(AdminTvCollectionGroup group) => !group.IsMissing ? 0 : group.IsSourceMissing || _window >= 500 ? 20 : 36;
        var waiting = new StackPanel { Spacing = 20 };
        var groups = known?.Groups.Count ?? 0;
        var own = known == null ? 6 : (int)Math.Clamp(known.ChannelCount - known.Groups.Sum(group => group.ChannelCount), 0, AdminTvCollectionRows.PageSize);
        if (groups > 0) waiting.Children.Add(new StackPanel { Spacing = 8, Children = { Row(20, 6), Row(Math.Min(groups, 20) * GroupRowHeight + known!.Groups.Take(20).Sum(group => MissingLine(group)) + 1, Kit.RadiusXl) } });
        if (own > 0)
        {
            var rows = new StackPanel { Spacing = OwnGap };
            for (var at = 0; at < Math.Min(own, 12); at++) rows.Children.Add(Row(OwnRowHeight, Kit.RadiusXl));
            waiting.Children.Add(new StackPanel { Spacing = 8, Children = { Row(20, 6), rows } });
        }
        if (groups + own == 0) waiting.Children.Add(Row(68, Kit.RadiusXl));
        foreach (var part in waiting.Children.OfType<StackPanel>()) if (part.Children[0] is Border head) { head.Width = 180; head.HorizontalAlignment = HorizontalAlignment.Left; }
        return Kit.Decorative(waiting);
    }

    private void FitContents(double window)
    {
        _contents.Fit(window);
        foreach (var row in _groups.Rows) row.Fit(window);
        foreach (var row in _own.Rows) row.Fit(window);
    }

    private void DrawContents(AdminTvCollectionEditorController editor)
    {
        var ready = editor.State == AdminTvCollectionState.Ready;
        Kit.Show(_waiting, !ready);
        var contents = editor.Contents;
        // The button has its place in the head of the card from the start.
        Kit.Show(_add, !ready || !contents.IsEmpty);
        _add.IsEnabled = _addFirst.IsEnabled = editor.CanEdit;
        if (!ready) return;
        Kit.Show(_shelved, editor.HasShelved);
        _useShelved.IsEnabled = _discardShelved.IsEnabled = _removeMissing.IsEnabled = editor.CanEdit;
        var missing = editor.MissingNotice;
        Kit.Show(_missing, missing != null);
        AdminSettingsUi.UpdateLiveText(_missingText, missing ?? "");
        TvUi.Say(_overflow, editor.Overflow && editor.Add == null ? AdminTvCollectionEditorController.OverflowText : null);
        Kit.Show(_empty, contents.IsEmpty);

        // As they are now: rows that are made later must not find fewer.
        var groups = editor.Groups.ToArray();
        _syncedPart.Show(groups.Length > 0, editor.SyncedFacts);
        _groups.Show(groups.Length, (view, at) => view.Show(groups[at], first: at == 0, _window));

        var own = editor.Own;
        _ownPart.Show(contents.ChannelIds.Count > 0, editor.OwnFacts);
        var rows = contents.ChannelIds.Count == 0 || own.Failed ? [] : own.Rows;
        if (_drag != null && !_drag.IsOf(rows)) CancelDrag();
        _ownFailed.Show(own.Error != null, own.Error);
        var (start, total, enabled) = (own.Start, contents.ChannelIds.Count, editor.CanEdit);
        _own.Show(rows.Count, (view, at) => view.Show(rows[at], start + at, total, enabled, lifted: _drag is { Moving: true } drag && drag.From == at, _window));
        AutomationProperties.SetItemStatus(_own.Root, own.Settled ? "" : Text.T("channels.loading"));
        _ownPager.Show(own.HasPager, own.Page + 1, own.Pages, own.Page > 0, own.Page < own.Pages - 1, own.Settled || own.Failed);
        FollowMoved(rows);

        var left = editor.LeftOut;
        _leftOutPart.Show(contents.LeftOut.Count > 0, editor.LeftOutFacts);
        var out_ = contents.LeftOut.Count == 0 || left.Failed ? [] : left.Rows;
        _leftOutFailed.Show(left.Error != null, left.Error);
        Kit.Show(_leftOutFrame, out_.Count > 0);
        _leftOut.Show(out_.Count, (view, at) => view.Show(out_[at], first: at == 0, enabled));
        _leftOutPager.Show(left.HasPager, left.Page + 1, left.Pages, left.Page > 0, left.Page < left.Pages - 1, left.Settled || left.Failed);
    }

    // --- Moving by a button --------------------------------------------------------------------

    internal void MoveOwn(AdminTvCollectionOwnRow row, bool up, FocusState how)
    {
        if (_editor is not { CanEdit: true } editor || row.Channel is not { } channel) return;
        _movedBy = (channel.Id, up, how);
        editor.MoveChannel(row.Place, row.Place + (up ? -1 : 1));
    }

    internal void RemoveOwn(AdminTvCollectionOwnRow row)
    {
        if (row.Channel is { } channel) _editor?.RemoveChannel(channel.Id);
    }

    private void FollowMoved(IReadOnlyList<AdminTvCollectionRow> rows)
    {
        if (_movedBy is not { } moved) return;
        _movedBy = null;
        var at = rows.ToList().FindIndex(row => row.Id == moved.Id);
        if (at < 0) return;
        AfterDraw(() => _own.Rows.ElementAtOrDefault(at)?.FocusMove(moved.Up, moved.How == FocusState.Unfocused ? FocusState.Programmatic : moved.How));
    }

    // --- The menu of a synced group ----------------------------------------------------------------

    internal void ShowGroupMenu(AdminTvCollectionGroupRow row, FrameworkElement at)
    {
        if (_editor is not { } editor || !row.CanChange) return;
        var list = new StackPanel { Width = 280, XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled };
        var flyout = Kit.Popover(list, 4, 296);
        flyout.Placement = FlyoutPlacementMode.BottomEdgeAlignedRight;
        void Item(string label, string id, Action press, string? help = null)
        {
            var words = new StackPanel { Children = { Kit.Text(label) } };
            if (help != null) words.Children.Add(Kit.Text(help, 12, muted: true));
            var item = TvUi.AsRow(new Button { Content = words, MinHeight = 0 }, new(8, 6, 8, 6), Kit.RadiusLg);
            item.MinHeight = _touch.IsNarrow ? 44 : 32;
            item.Click += (_, _) => { flyout.Hide(); press(); };
            if (help != null) AutomationProperties.SetHelpText(item, help);
            list.Children.Add(Kit.Named(item, "TvCollectionGroupMenu" + id, label));
        }
        if (row.HasChannels)
        {
            Item(row.ToggleLabel, "Toggle", row.Toggle);
            Item(Text.T("collections.contents.stop"), "Stop", () => _ = row.StopSyncingAsync(), Text.T("collections.contents.stopHelp"));
        }
        if (row.SourceHref is not { } href) Item(Text.T("collections.contents.removeGroup"), "Remove", () => _ = row.RemoveAsync());
        else if (CanOpen(href)) Item(Text.T("collections.link.openSource"), "Source", () => Go(href));
        // Nothing is left to choose: the group is gone from its source, whose page is not in this build.
        if (list.Children.Count == 0) Item(Text.T("collections.contents.removeGroup"), "Remove", () => _ = row.RemoveAsync());
        _menu = flyout;
        editor.HoldsNews = true;
        flyout.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_menu, flyout)) return;
            _menu = null;
            HoldNews();
        };
        flyout.ShowAt(at);
    }

    /// <summary>News from the server waits while a row is dragged or a menu is open.</summary>
    private void HoldNews()
    {
        if (_editor is { } editor) editor.HoldsNews = _drag != null || _menu != null;
    }
}

/// <summary>A part of the panel: its name, how much is in it and a line on what it is, and the list under them.</summary>
internal sealed class AdminTvCollectionPart
{
    private readonly TextBlock _facts;

    internal StackPanel Root { get; }

    internal AdminTvCollectionPart(string title, string id, FrameworkElement content)
    {
        _facts = Kit.Named(Kit.Text("", muted: true), id + "Facts");
        var head = new LogsWrapPanel { Spacing = 10, RowSpacing = 0, Children = { TvUi.Heading(title, 14, AutomationHeadingLevel.Level3), _facts } };
        Root = Kit.Named(new StackPanel { Spacing = 8, Children = { head, content } }, id, title);
    }

    internal void Show(bool shown, string facts)
    {
        Kit.Show(Root, shown);
        if (shown) Kit.SetText(_facts, facts);
    }
}

/// <summary>One synced group: where it comes from, how much it gives, and what can be done with it (WebUI <c>GroupRow</c>).</summary>
internal sealed class AdminTvCollectionGroupView : Grid
{
    /// <summary>What is under the row starts where its name does.</summary>
    private const double Indent = 40, MostHeight = 320;

    private readonly AdminTvCollectionTouch _touch;
    private double ChannelHeight => _touch.IsNarrow ? 53 : 45;
    private readonly Viewbox _folder = TvUi.Icon("folder", 16, Kit.Muted), _alert = Kit.Icon("triangle-alert", 16, Kit.Muted);
    private readonly TextBlock _name = TvUi.FromContent(Kit.Text("", wrap: false, medium: true));
    private readonly TextBlock _facts = TvUi.FromContent(Kit.Text("", 12, muted: true));
    private readonly Button _sync, _remove;
    private readonly Grid _row = new() { ColumnSpacing = 12, RowSpacing = 8 };
    private readonly TextBlock _gone = TvUi.Problem("", 12), _error = TvUi.Problem("", 12);
    private readonly Grid _channels = new() { Margin = new(Indent, 8, 0, 0), Visibility = Visibility.Collapsed };
    private AdminTvCollectionRetry? _failed;
    private AdminTvCollectionList<AdminTvCollectionGroupChannelRow>? _list;
    private ScrollViewer? _scroll;
    private StackPanel? _shown;
    private Border? _bar;
    private TextBlock? _none;
    private AdminTvCollectionPager? _pager;
    private AdminTvCollectionGroupRow? _group;
    private int _page;
    private bool? _beside;

    internal AdminTvCollectionGroupView(AdminTvCollectionsPage page, AdminTvCollectionTouch touch)
    {
        _touch = touch;
        Padding = new(12, 10, 12, 10);
        BorderBrush = Ui.Solid(Ui.Border, .6);
        _sync = touch.Add(Kit.Action("", "", style: "OutlineButtonStyle"));
        _sync.Padding = new(10, 0, 10, 0);
        _sync.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { Kit.Icon("refresh-cw", 16), Kit.Text(Text.T("collections.contents.keptInSync"), wrap: false, medium: true), Kit.Icon("chevron-down", 16) },
        };
        _sync.HorizontalAlignment = HorizontalAlignment.Left;
        _sync.Click += (_, _) => { if (_group != null) page.ShowGroupMenu(_group, _sync); };
        _remove = touch.Add(Kit.IconAction("x", "", ""));
        _remove.Click += (_, _) => _ = _group?.RemoveAsync();
        var mark = Kit.Decorative(new Grid { Width = 28, Height = 28, VerticalAlignment = VerticalAlignment.Center, Children = { _folder, _alert } });
        _folder.HorizontalAlignment = _alert.HorizontalAlignment = HorizontalAlignment.Center;
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _name, _facts } };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) _row.ColumnDefinitions.Add(new() { Width = width });
        _row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetColumn(names, 1);
        Grid.SetColumn(_remove, 3);
        foreach (var part in new FrameworkElement[] { mark, names, _sync, _remove }) _row.Children.Add(part);
        _gone.Margin = _error.Margin = new(Indent, 4, 0, 0);
        Children.Add(new StackPanel { Children = { _row, _gone, _error, _channels } });
    }

    internal void Fit(double window)
    {
        var beside = window >= TvUi.Small;
        if (_beside == beside) return;
        _beside = beside;
        // Under the name where there is no room beside it.
        Grid.SetColumn(_sync, beside ? 2 : 1);
        Grid.SetRow(_sync, beside ? 0 : 1);
        _row.RowSpacing = beside ? 0 : 8;
    }

    internal void Show(AdminTvCollectionGroupRow group, bool first, double window)
    {
        Fit(window);
        if (!ReferenceEquals(_group, group))
        {
            _group = group;
            _page = 0;
            var id = "TvCollectionGroup_" + group.Name;
            Kit.Named(this, id, group.Name);
            Kit.Named(_sync, id + "Sync", Text.T("collections.contents.syncMenu", ("group", group.Name)));
            Kit.Named(_remove, id + "Remove", Text.T("collections.contents.removeNamed", ("group", group.Name)));
            Kit.SetText(_name, group.Name);
            Kit.SetTip(_name, group.Name);
        }
        BorderThickness = new(0, first ? 0 : 1, 0, 0);
        Kit.Show(_folder, group.Missing == null);
        Kit.Show(_alert, group.Missing != null);
        Kit.SetText(_facts, group.Source + Text.Separator + group.Facts);
        TvUi.Say(_gone, group.Missing);
        TvUi.Say(_error, group.Error);
        _sync.IsEnabled = _remove.IsEnabled = group.CanChange;
        ShowChannels(group);
    }

    private void ShowChannels(AdminTvCollectionGroupRow group)
    {
        var open = group is { IsOpen: true, HasChannels: true };
        Kit.Show(_channels, open);
        if (!open) return;
        if (_list == null)
        {
            _list = new(() => new AdminTvCollectionGroupChannelRow((id, out_) => _group?.LeaveOut(id, out_), _touch));
            _scroll = TvUi.ListScroll(_list.Root, MostHeight);
            _pager = new("TvCollectionGroupChannels", "", _touch, () => _group?.PreviousChannels(), () => _group?.NextChannels());
            _shown = new StackPanel { Spacing = 8, Children = { _scroll, _pager.Root } };
            _bar = Kit.Decorative(AdminSettingsUi.Skeleton(ChannelHeight));
            _none = Kit.Polite(Kit.Text(Text.T("collections.contents.groupEmpty"), muted: true));
            _failed = new("TvCollectionGroupChannelsFailed", _touch, () => _ = _group?.RetryChannelsAsync(), Text.T("channels.loadFailed"));
            foreach (var part in new FrameworkElement[] { _shown, _bar, _none, _failed.Root }) _channels.Children.Add(part);
        }
        var channels = group.Channels;
        _failed!.Show(group.ChannelsFailed);
        // Until they are read they have the room that their number needs.
        Kit.Show(_bar!, channels == null && !group.ChannelsFailed);
        _bar!.Height = Math.Clamp(group.Group.ChannelCount * ChannelHeight, ChannelHeight, MostHeight);
        Kit.Show(_none!, channels is { Count: 0 });
        Kit.Show(_shown!, channels is { Count: > 0 });
        AutomationProperties.SetItemStatus(_channels, group.ChannelsSettled ? "" : Text.T("channels.loading"));
        if (channels is not { Count: > 0 }) return;
        AutomationProperties.SetName(_scroll!, Text.T("collections.contents.groupChannels", ("group", group.Name)));
        var enabled = group.CanChange;
        _list.Show([.. channels.Select(channel => channel.Id)], (row, at) => row.Show(channels[at], first: at == 0, enabled));
        if (group.ChannelsSettled && _page != group.ChannelsPage)
        {
            // Another page is read from its top.
            if (_page != 0) _scroll!.ChangeView(null, 0, null, disableAnimation: true);
            _page = group.ChannelsPage;
        }
        _pager!.Label = Text.T("collections.contents.groupPager", ("group", group.Name));
        _pager.Show(group.HasPager, group.ChannelsPage, null, group.CanGoBack, group.CanGoNext, group.ChannelsSettled);
    }
}

/// <summary>A channel a synced group has now, to leave out of the collection or put back.</summary>
internal sealed class AdminTvCollectionGroupChannelRow : Grid
{
    private readonly TextBlock _number = Kit.Text("", 12, muted: true, wrap: false);
    private readonly TextBlock _name = TvUi.FromContent(Kit.Text("", wrap: false));
    private readonly Border _own;
    private readonly Button _turn;
    private AdminTvCollectionGroupChannel? _channel;

    internal AdminTvCollectionGroupChannelRow(Action<string, bool> leaveOut, AdminTvCollectionTouch touch)
    {
        BorderBrush = Ui.Solid(Ui.Border, .6);
        MinHeight = 45;
        TvUi.Tabular(_number);
        _own = Kit.Badge(Kit.Text(Text.T("collections.contents.own")));
        _turn = touch.Add(Kit.Action("", "", style: "GhostButtonStyle"));
        _turn.Click += (_, _) => { if (_channel != null) leaveOut(_channel.Id, !_channel.IsLeftOut); };
        var row = new Grid { ColumnSpacing = 8, Padding = new(0, 4, 8, 4), VerticalAlignment = VerticalAlignment.Center };
        foreach (var width in new[] { new GridLength(40), new GridLength(1, GridUnitType.Star), GridLength.Auto }) row.ColumnDefinitions.Add(new() { Width = width });
        row.Children.Add(_number);
        Grid.SetColumn(_name, 1);
        row.Children.Add(_name);
        var end = new Grid { VerticalAlignment = VerticalAlignment.Center, Children = { _own, _turn } };
        Grid.SetColumn(end, 2);
        row.Children.Add(end);
        Children.Add(row);
    }

    internal void Show(AdminTvCollectionGroupChannel channel, bool first, bool enabled)
    {
        BorderThickness = new(0, first ? 0 : 1, 0, 0);
        _turn.IsEnabled = enabled;
        if (_channel == channel) return;
        _channel = channel;
        Kit.SetText(_number, channel.Number);
        Kit.SetText(_name, channel.Name);
        Kit.SetTip(_name, channel.Name);
        _name.Foreground = channel.IsLeftOut ? Kit.Muted : Kit.Ink;
        Kit.Show(_own, channel.IsOwn);
        Kit.Show(_turn, !channel.IsOwn);
        Kit.Relabel(_turn, Text.T(channel.IsLeftOut ? "collections.contents.putBack" : "collections.contents.leaveOut"));
        Kit.Named(_turn, "TvCollectionLeaveOut_" + channel.Id, Text.T(channel.IsLeftOut ? "collections.contents.putBackNamed" : "collections.contents.leaveOutNamed", ("name", channel.Name)));
    }
}

/// <summary>One of the collection's own channels: a handle, its tile, its number and name, and its buttons (WebUI <c>SortableRow</c>).</summary>
internal sealed class AdminTvCollectionOwnRow : Grid
{
    private readonly AdminTvChannelTile _tile;
    private readonly TextBlock _number = Kit.Text("", 12, muted: true, wrap: false);
    private readonly TextBlock _name = TvUi.FromContent(Kit.Text("", wrap: false, medium: true));
    private readonly Grid _words = new();
    private readonly Button _up, _down, _remove;
    private bool? _beside;
    private bool _last;

    internal AdminTvGrip Grip { get; } = new();
    internal AdminTvCollectionRow? Channel { get; private set; }
    /// <summary>Its place in the whole list.</summary>
    internal int Place { get; private set; }

    internal AdminTvCollectionOwnRow(AdminTvCollectionsPage page, AdminTvCollectionTouch touch)
    {
        Background = Ui.Brush("CardBackgroundBrush");
        BorderBrush = Kit.Line;
        BorderThickness = new(1);
        CornerRadius = new(Kit.RadiusXl);
        Padding = new(8, 6, 8, 6);
        _tile = new(28, 28, Kit.RadiusMd, 10, () => page.Logos);
        TvUi.Tabular(_number);
        _up = Make("arrow-up", () => page.MoveOwn(this, true, _up!.FocusState));
        _down = Make("arrow-down", () => page.MoveOwn(this, false, _down!.FocusState));
        _remove = Make("x", () => page.RemoveOwn(this));
        _words.VerticalAlignment = VerticalAlignment.Center;
        _words.Children.Add(_number);
        _words.Children.Add(_name);
        var row = new Grid { ColumnSpacing = 8 };
        var parts = new FrameworkElement[] { Grip, _tile, _words, _up, _down, _remove };
        for (var at = 0; at < parts.Length; at++)
        {
            row.ColumnDefinitions.Add(new() { Width = at == 2 ? new(1, GridUnitType.Star) : GridLength.Auto });
            parts[at].VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(parts[at], at);
            row.Children.Add(parts[at]);
        }
        Children.Add(row);
        Grip.PointerPressed += (_, args) => page.PressGrip(this, args);
        Grip.PointerMoved += (_, args) => page.MoveGrip(args);
        Grip.PointerReleased += (_, args) => page.ReleaseGrip(args);
        Grip.PointerCaptureLost += (_, _) => page.LoseGrip(this, byKeyboard: false);
        Grip.KeyDown += (_, args) => page.PressGripKey(this, args);
        Grip.LostFocus += (_, _) => page.LoseGrip(this, byKeyboard: true);

        Button Make(string icon, Action press)
        {
            var button = touch.Add(Kit.IconAction(icon, "", ""));
            button.Click += (_, _) => press();
            return button;
        }
    }

    internal void Fit(double window)
    {
        var beside = window >= TvUi.Small;
        if (_beside == beside) return;
        _beside = beside;
        _words.ColumnDefinitions.Clear();
        _words.RowDefinitions.Clear();
        _words.ColumnSpacing = beside ? 8 : 0;
        if (beside)
        {
            _words.ColumnDefinitions.Add(new() { Width = new(40) });
            _words.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        }
        else for (var at = 0; at < 2; at++) _words.RowDefinitions.Add(new() { Height = GridLength.Auto });
        // The number goes under the name where they do not fit beside each other.
        Grid.SetColumn(_name, beside ? 1 : 0);
        Grid.SetRow(_number, beside ? 0 : 1);
    }

    internal void Show(AdminTvCollectionRow row, int place, int total, bool enabled, bool lifted, double window)
    {
        Fit(window);
        Opacity = lifted ? .4 : 1;
        (Place, _last) = (place, place == total - 1);
        Grip.IsEnabled = _remove.IsEnabled = enabled;
        _up.IsEnabled = enabled && place > 0;
        _down.IsEnabled = enabled && !_last;
        if (Channel == row) return;
        var renamed = Channel?.Name != row.Name || Channel.Id != row.Id;
        Channel = row;
        Kit.Show(_tile, !row.IsMissing);
        _tile.Show(row.Channel ?? new() { Name = row.Name });
        Kit.SetText(_number, row.Number);
        Kit.SetText(_name, row.Name);
        Kit.SetTip(_name, row.Name);
        _name.Foreground = row.IsMissing ? Ui.Solid(Ui.Destructive) : Kit.Ink;
        if (!renamed) return;
        Kit.Named(this, "TvCollectionOwn_" + row.Id, row.Name);
        Kit.Named(Grip, "TvCollectionGrip_" + row.Id, Text.T("collections.channels.drag", ("name", row.Name)));
        Kit.Named(_up, "TvCollectionUp_" + row.Id, Text.T("collections.channels.moveUp", ("name", row.Name)));
        Kit.Named(_down, "TvCollectionDown_" + row.Id, Text.T("collections.channels.moveDown", ("name", row.Name)));
        Kit.Named(_remove, "TvCollectionRemove_" + row.Id, Text.T("collections.channels.remove", ("name", row.Name)));
    }

    /// <summary>The button pressed may be off at the first or the last place: the other one has the keyboard then.</summary>
    internal void FocusMove(bool up, FocusState how)
    {
        var (same, other) = up ? (_up, _down) : (_down, _up);
        (same.IsEnabled ? same : other).Focus(how);
    }
}

/// <summary>A channel left out of the groups, to put back.</summary>
internal sealed class AdminTvCollectionLeftOutRow : Grid
{
    private readonly AdminTvChannelTile _tile;
    private readonly TextBlock _name = TvUi.FromContent(Kit.Text("", wrap: false, medium: true));
    private readonly TextBlock _from = TvUi.FromContent(Kit.Text("", 12, muted: true, wrap: false));
    private readonly Button _back;
    private AdminTvCollectionRow? _row;

    internal AdminTvCollectionLeftOutRow(Func<AdminTvLogos?> logos, Action<AdminTvCollectionRow> putBack, AdminTvCollectionTouch touch)
    {
        BorderBrush = Ui.Solid(Ui.Border, .6);
        _tile = new(28, 28, Kit.RadiusMd, 10, logos);
        _back = touch.Add(Kit.Action(Text.T("collections.contents.putBack"), ""));
        _back.Click += (_, _) => { if (_row != null) putBack(_row); };
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MinHeight = 36, Children = { _name, _from } };
        var row = new Grid { ColumnSpacing = 12, Padding = new(12, 8, 12, 8) };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) row.ColumnDefinitions.Add(new() { Width = width });
        row.Children.Add(_tile);
        Grid.SetColumn(words, 1);
        row.Children.Add(words);
        Grid.SetColumn(_back, 2);
        row.Children.Add(_back);
        Children.Add(row);
    }

    internal void Show(AdminTvCollectionRow row, bool first, bool enabled)
    {
        BorderThickness = new(0, first ? 0 : 1, 0, 0);
        _back.IsEnabled = enabled;
        if (_row == row) return;
        _row = row;
        Kit.Show(_tile, !row.IsMissing);
        _tile.Show(row.Channel ?? new() { Name = row.Name });
        Kit.SetText(_name, row.Name);
        Kit.SetTip(_name, row.Name);
        Kit.SetText(_from, row.From ?? "");
        Kit.Named(_back, "TvCollectionPutBack_" + row.Id, Text.T("collections.contents.putBackNamed", ("name", row.Name)));
    }
}
