using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>The rows of the page of channels shown, what stands in their place, and the pager under them.</summary>
public sealed partial class AdminTvChannelsPage : IAdminTvRowHost
{
    /// <summary>Rows made at once: more than a window shows. The rest follow while nothing else is to be done.</summary>
    private const int FirstRows = 14, MoreRows = 9;
    private const int Placeholders = 12;

    private readonly AdminTvChannelTable _table = new();
    private readonly List<AdminTvChannelRow> _rows = [];
    private readonly List<AdminTvSkeletonRow> _placeholders = [];
    private readonly Border _tablePanel = new() { BorderThickness = new(1), CornerRadius = new(AdminTvChannelsUi.Radius2Xl) };
    private readonly StackPanel _failed = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly StackPanel _none = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock _noneText = AdminTvChannelsUi.Text("", muted: true);
    private readonly StackPanel _pager = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock _pageText = AdminTvChannelsUi.Text("", muted: true, wrap: false);
    private readonly TextBlock _foot = AdminTvChannelsUi.Text(Text.T("setup.checkGuide"), 12, muted: true);
    private Button _previous = null!, _next = null!, _showAll = null!;
    private MenuFlyout? _menu;
    private Flyout? _rest;
    private int _rowsMissing;
    private bool _rowsQueued;

    AdminTvLogos? IAdminTvRowHost.Logos => _logos;

    private void BuildRows()
    {
        var look = AdminTvChannelsUi.Panel(new Border(), AdminTvChannelsUi.Radius2Xl, 0);
        (_tablePanel.Background, _tablePanel.BorderBrush) = (look.Background, look.BorderBrush);
        _tablePanel.Child = _table;
        _table.WideChanged += () => { if (_active) OnChanged(AdminTvListChange.Rows); };
        for (var at = 0; at < Placeholders; at++)
        {
            var row = new AdminTvSkeletonRow { HasLine = at < Placeholders - 1 };
            _placeholders.Add(row);
            _table.Children.Add(row);
        }

        _failed.Children.Add(AdminTvChannelsUi.Text(Text.T("channels.loadFailed")));
        var retry = AdminTvChannelsUi.Action(Text.T("common.retry"), "TvChannelsRetry");
        retry.Click += (_, _) => _controller?.Retry();
        _failed.Children.Add(retry);
        AutomationProperties.SetLiveSetting(_failed, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        AdminTvChannelsUi.Named(_failed, "TvChannelsFailed", Text.T("channels.loadFailed"));

        _showAll = AdminTvChannelsUi.Action(Text.T("channels.showAll"), "TvChannelsShowAllChannels");
        _showAll.Click += (_, _) => _controller?.SetState(AdminTvChannelState.All);
        AdminTvChannelsUi.Named(_noneText, "TvChannelsNone");
        _none.Children.Add(_noneText);
        _none.Children.Add(_showAll);

        _previous = AdminTvChannelsUi.IconAction("chevron-left", Text.T("web.ui.pagination.previous"), "TvChannelsPrevious", "OutlineButtonStyle");
        _next = AdminTvChannelsUi.IconAction("chevron-right", Text.T("web.ui.pagination.next"), "TvChannelsNext", "OutlineButtonStyle");
        _previous.Click += (_, _) => _controller?.PreviousPage();
        _next.Click += (_, _) => _controller?.NextPage();
        AdminTvChannelsUi.Polite(AdminTvChannelsUi.Named(_pageText, "TvChannelsPage"));
        foreach (var part in new FrameworkElement[] { _pageText, _previous, _next }) _pager.Children.Add(part);
        AutomationProperties.SetName(_pager, Text.T("web.ui.pagination.label"));
    }

    /// <summary>No row of a list that is gone stays in memory with its channel; the views are kept for the next.</summary>
    private void ClearRows()
    {
        _table.ShowDrop(null);
        foreach (var row in _rows) AdminTvChannelsUi.Show(row, false);
        var buttons = CanOpen(AdminTvChannelRow.ChannelHref("one")) ? 2 : 1;
        foreach (var row in _placeholders)
        {
            row.Buttons = buttons;
            AdminTvChannelsUi.Show(row, true);
        }
        _table.SetNumbers("", false);
        _rowsMissing = 0;
        AdminTvChannelsUi.Show(_tablePanel, true);
        AutomationProperties.SetItemStatus(_table, Text.T("channels.loading"));
    }

    private void DrawRows(AdminTvChannelsController controller)
    {
        var rows = controller.Rows;
        if (_drag != null && !ReferenceEquals(_drag.Rows, rows)) CancelDrag();
        var first = controller.IsFirstLoad;
        AdminTvChannelsUi.Show(_failed, controller.Failed);
        var none = !first && !controller.Failed && rows.Count == 0;
        AdminTvChannelsUi.Show(_none, none);
        if (none)
        {
            AdminSettingsUi.UpdateLiveText(_noneText, Text.T(controller.Filter.IsOpening ? "channels.noneEnabled" : "channels.noMatches"));
            AdminTvChannelsUi.Show(_showAll, controller.Filter.Available);
        }
        AdminTvChannelsUi.Show(_tablePanel, !controller.Failed && (first || rows.Count > 0));
        foreach (var row in _placeholders) AdminTvChannelsUi.Show(row, first);
        AutomationProperties.SetItemStatus(_table, controller.Settled ? "" : Text.T("channels.loading"));

        var shown = controller.Failed ? 0 : rows.Count;
        // Rows there are views for are drawn at once; views that are missing are made a few at a time, from the top.
        var made = Math.Max(_rows.Count, Math.Min(FirstRows, shown));
        while (_rows.Count < Math.Min(made, shown)) AddRow();
        _rowsMissing = Math.Max(0, shown - _rows.Count);
        if (_rowsMissing > 0) QueueRows();
        var arranging = controller is { Arranging: true, Placing: null };
        _table.SetNumbers(rows.Select(row => row.Number ?? "").DefaultIfEmpty("").MaxBy(number => number.Length)!, arranging);
        for (var at = 0; at < _rows.Count; at++)
        {
            var row = _rows[at];
            AdminTvChannelsUi.Show(row, at < shown);
            if (at >= shown) continue;
            row.HasLine = at < shown - 1;
            row.Update(StateOf(controller, rows[at], arranging));
        }
        AdminTvChannelsUi.Show(_foot, shown > 0 && _rowsMissing == 0);
    }

    private AdminTvRowState StateOf(AdminTvChannelsController controller, AdminTvListChannel channel, bool arranging) => new(channel)
    {
        Settings = controller.Settings,
        CollectionNames = controller.CollectionNames,
        Now = controller.AiringOf(channel),
        Selected = controller.Selection.Contains(channel),
        Selectable = controller.CanToggle(channel),
        Busy = controller.Working,
        Settled = controller.Settled,
        Arranging = arranging,
        Placing = controller.Placing != null,
        Moving = controller.IsMoving(channel),
        CanPlace = controller.CanPlaceAfter(channel),
        Wide = _table.Wide,
        Lifted = _drag is { Moving: true } drag && (channel.Id == drag.Channel.Id || drag.Together && controller.Selection.Contains(channel)),
    };

    private void AddRow()
    {
        var row = new AdminTvChannelRow(this);
        _rows.Add(row);
        _table.Children.Add(row);
    }

    private void QueueRows()
    {
        if (_rowsQueued) return;
        _rowsQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _rowsQueued = false;
            if (!_active || !_revealed || _controller is not { } controller || controller.Failed) return;
            for (var more = 0; more < MoreRows && _rows.Count < controller.Rows.Count; more++) AddRow();
            Draw();
        });
    }

    private void DrawPager(AdminTvChannelsController controller)
    {
        AdminTvChannelsUi.Show(_pager, controller is { HasPager: true, Failed: false } && _rowsMissing == 0);
        // The page is said once it is the page shown, never while the rows of the last one are still up.
        if (controller.Settled)
            AdminTvChannelsUi.SetText(_pageText, Text.T("web.ui.pagination.compact", ("page", Text.Number(controller.PageNumber)), ("pages", Text.Number(controller.PageCount))));
        HoldPagerFocus(_previous, _next, controller.CanGoBack, controller.CanGoNext, controller.Settled);
    }

    // --- What a row asks for ------------------------------------------------------------

    void IAdminTvRowHost.Choose(AdminTvListChannel channel, bool on, bool extend)
    {
        _controller?.ChooseRow(channel, on, extend);
        OnChanged(AdminTvListChange.Rows);
    }

    void IAdminTvRowHost.Move(AdminTvListChannel channel) => _controller?.StartMoving(channel);
    void IAdminTvRowHost.PlaceAfter(AdminTvListChannel channel) => _controller?.PlaceAfter(channel);

    void IAdminTvRowHost.ShowMenu(AdminTvListChannel channel, FrameworkElement at)
    {
        if (_controller is not { } controller) return;
        var menu = NewMenu();
        var href = AdminTvChannelRow.ChannelHref(channel);
        if (CanOpen(href)) Item(menu, "channels.settings", "settings", "Settings", () => Open(href));
        Item(menu, "channels.arrange.moveOne", "arrow-up-down", "Move", () => controller.StartMoving(channel));
        if (channel.Live is { NumberOverridden: true }) Item(menu, "channels.arrange.source", "rotate-ccw", "SourceNumber", () => controller.AskSourceNumber(channel));
        // A live channel plays its source: there is no schedule to copy.
        if (channel.Live == null) Item(menu, "builder.list.duplicate", "copy", "Duplicate", () => _ = DuplicateAsync(controller, channel));
        ShowMenu(menu, at);
    }

    private static MenuFlyout NewMenu() => new()
    {
        Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight, AreOpenCloseAnimationsEnabled = false,
    };

    private static void Item(MenuFlyout menu, string key, string icon, string id, Action press)
    {
        var item = new MenuFlyoutItem { Text = Text.T(key), Icon = WebUiIcon.Navigation(icon, 16) };
        item.Click += (_, _) => press();
        AutomationProperties.SetAutomationId(item, "TvChannelMenu" + id);
        menu.Items.Add(item);
    }

    private void ShowMenu(MenuFlyout menu, FrameworkElement at)
    {
        _menu = menu;
        menu.Opened += (_, _) => HoldNews();
        menu.Closed += (_, _) => { if (ReferenceEquals(_menu, menu)) _menu = null; HoldNews(); };
        menu.ShowAt(at);
    }

    /// <summary>The collections of a channel past those its row names.</summary>
    void IAdminTvRowHost.ShowRest(AdminTvListChannel channel, FrameworkElement at)
    {
        var list = new StackPanel { Spacing = 4 };
        foreach (var id in channel.Collections.Skip(Presentation.ShownCollections))
            list.Children.Add(AdminTvChannelRow.Chip(this, id, Presentation.CollectionName(id, _controller?.CollectionNames)));
        var flyout = _rest = AdminTvChannelsUi.Popover(new ScrollViewer { Content = list, MaxHeight = 320 }, 8, 288);
        flyout.Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom;
        flyout.Opened += (_, _) => HoldNews();
        flyout.Closed += (_, _) => { if (ReferenceEquals(_rest, flyout)) _rest = null; HoldNews(); };
        flyout.ShowAt(at);
    }

    /// <summary>News from the server waits while a row is dragged or something is open over the list.</summary>
    private void HoldNews()
    {
        if (_controller is { } controller) controller.HoldsNews = _drag != null || _menu != null || _rest != null || _groupFlyout.IsOpen || _setup != SetupStep.None;
    }

    private async Task DuplicateAsync(AdminTvChannelsController controller, AdminTvListChannel channel)
    {
        if (await controller.DuplicateAsync(channel) is not { } made || !_active || !ReferenceEquals(controller, _controller)) return;
        var href = AdminTvChannelRow.ChannelHref(made);
        if (CanOpen(href)) { Open(href); return; }
        // Its page is not in this build: the copy is off, so the list goes to where it can be seen.
        controller.SetState(AdminTvChannelState.All);
        controller.ClearChosen();
    }

    void IAdminTvRowHost.GripPressed(AdminTvChannelRow row, PointerRoutedEventArgs args) => PressGrip(row, args);
    void IAdminTvRowHost.GripMoved(PointerRoutedEventArgs args) => MoveGrip(args);
    void IAdminTvRowHost.GripReleased(PointerRoutedEventArgs args) => ReleaseGrip(args);
    void IAdminTvRowHost.GripLost(AdminTvChannelRow row, bool byKeyboard)
    {
        // Another handle that loses the keyboard to the one just pressed must not end the new drag.
        if (_drag is { } drag && drag.Keyboard == byKeyboard && _rows.IndexOf(row) == drag.From) CancelDrag();
    }
    void IAdminTvRowHost.GripKey(AdminTvChannelRow row, KeyRoutedEventArgs args) => PressGripKey(row, args);
}
