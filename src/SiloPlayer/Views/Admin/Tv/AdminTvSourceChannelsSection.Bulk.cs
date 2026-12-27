using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Parts = SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsUi;
using Shared = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>What is chosen of the list, and what can be done with all of it at once (WebUI <c>ChannelBulkBar.tsx</c>).</summary>
internal sealed partial class AdminTvSourceChannelsSection
{
    /// <summary>The bar and, in a wide list, the room it takes once something is chosen: ticking the first row leaves the list where it is.</summary>
    private readonly Grid _barPlace = new();
    private readonly LogsWrapPanel _bar = new() { Spacing = 8, MinHeight = 36, CenterItemsVertically = true, VerticalAlignment = VerticalAlignment.Top };
    private readonly LogsWrapPanel _barRoom = new() { Spacing = 8, MinHeight = 36, CenterItemsVertically = true, Opacity = 0, IsHitTestVisible = false };
    private readonly LogsWrapPanel _commands = new() { Spacing = 8, CenterItemsVertically = true };
    private readonly LogsWrapPanel _chosenTexts = new() { Spacing = 8, RowSpacing = 0, MinWidth = 96 };
    private readonly TextBlock _chosen = Kit.Polite(Kit.Named(Kit.Text("", muted: true), "TvSourceChannelsChosen"));
    /// <summary>The longest the count gets on any page of the list, so that paging does not push what is after it.</summary>
    private readonly TextBlock _shownRoom = Kit.Decorative(Kit.Text(""));
    private readonly TextBlock _elsewhere = Kit.Text("", muted: true);
    /// <summary>What a whole choice covers: the group, the state and the search.</summary>
    private readonly Border[] _wholeParts = [.. Enumerable.Range(0, 3).Select(_ => Kit.Badge(AdminTvSourceChannelsUi.Name(12)))];
    private CheckBox _choosePage = null!;
    private Button _whole = null!, _wholeRoom = null!, _enable = null!, _disable = null!, _collect = null!;

    private static CheckBox PageChoice() =>
        new() { Content = Kit.Text(Text.T("channels.bulk.selectAll")), MinWidth = 0, Padding = new(8, 6, 0, 0), IsThreeState = false };

    private void BuildBar()
    {
        _choosePage = Kit.Named(PageChoice(), "TvSourceChannelsSelectAll", Text.T("channels.bulk.selectAll"));
        _choosePage.Click += (_, _) =>
        {
            _controller.ChoosePage(_controller.ChosenOnPage < _controller.Rows.Count);
            QueueDraw();
        };
        _shownRoom.Opacity = 0;
        _shownRoom.IsHitTestVisible = false;
        _chosen.HorizontalAlignment = HorizontalAlignment.Left;
        _chosenTexts.Children.Add(new Grid { Children = { _shownRoom, _chosen } });
        _chosenTexts.Children.Add(_elsewhere);

        _whole = Kit.Action("", "TvSourceChannelsSelectWhole", style: "GhostButtonStyle");
        _whole.Click += (_, _) => _controller.ChooseWhole();
        _enable = Command("channels.bulk.turnOn", "TvSourceChannelsEnable", () => _ = _controller.EnableAsync());
        _disable = Command("channels.bulk.turnOff", "TvSourceChannelsDisable", () => _ = _controller.DisableAsync());
        _collect = Command("live.channels.addToCollection", "TvSourceChannelsCollect", _controller.AskCollect);
        Command("live.channels.clear", "TvSourceChannelsClear", _controller.ClearChosen, "GhostButtonStyle");
        _bar.Children.Add(_choosePage);
        _bar.Children.Add(_chosenTexts);
        foreach (var part in _wholeParts) _bar.Children.Add(part);
        // A search can be long.
        _wholeParts[2].MaxWidth = 192;
        _bar.Children.Add(_whole);
        _bar.Children.Add(_commands);
        Kit.Named(_bar, "TvSourceChannelsBar", Text.T("live.channels.bulkLabel"));

        // --- What the bar holds with channels chosen, drawn by nobody: only its size counts.
        _wholeRoom = Kit.Action("", "", style: "GhostButtonStyle");
        var commands = new LogsWrapPanel { Spacing = 8, CenterItemsVertically = true };
        foreach (var key in new[] { "channels.bulk.turnOn", "channels.bulk.turnOff", "live.channels.addToCollection" }) commands.Children.Add(Kit.Action(Text.T(key), ""));
        commands.Children.Add(Kit.Action(Text.T("live.channels.clear"), "", style: "GhostButtonStyle"));
        foreach (var part in new FrameworkElement[] { PageChoice(), new Border { Width = 96 }, _wholeRoom, commands }) _barRoom.Children.Add(part);
        foreach (var part in _barRoom.Children.Concat(commands.Children).OfType<Control>())
        {
            part.IsEnabled = part.IsTabStop = false;
            Kit.Decorative(part);
        }
        Kit.Decorative(_barRoom);
        _barPlace.Children.Add(_barRoom);
        _barPlace.Children.Add(_bar);

        Button Command(string key, string id, Action press, string style = "OutlineButtonStyle")
        {
            var button = Kit.Action(Text.T(key), id, style: style);
            button.Click += (_, _) => { if (_controller.OffersActions) press(); };
            _commands.Children.Add(button);
            return button;
        }
    }

    private void FitBar(double width) => Parts.Show(_barRoom, width >= AdminTvSourceChannelTable.WideFrom);

    /// <summary>The bar before the list is read: at the size it has for a list of more than one page.</summary>
    private void HoldBar()
    {
        foreach (var part in new FrameworkElement[] { _commands, _elsewhere }) Parts.Show(part, false);
        foreach (var part in _wholeParts) Parts.Show(part, false);
        _choosePage.IsChecked = false;
        _chosen.Text = "";
        const int two = 2 * AdminTvSourceChannelsController.PageSize;
        RoomForShown(two);
        foreach (var button in new[] { _whole, _wholeRoom }) Kit.Relabel(button, Text.Counted("live.channels.chooseAll", two));
        _whole.Opacity = 0;
        _choosePage.IsEnabled = _whole.IsEnabled = false;
    }

    private void RoomForShown(long matching)
    {
        Parts.Show(_shownRoom, matching > 0);
        Kit.SetText(_shownRoom, matching > AdminTvSourceChannelsController.PageSize ? Shared.ShownText(matching - 1, 1, matching) : "");
    }

    private void DrawBar()
    {
        var rows = _controller.Rows.Count;
        var here = _controller.ChosenOnPage;
        var whole = _controller.Choice.IsWhole;
        var total = _controller.Total;
        bool? all = rows > 0 && here == rows ? true : here > 0 ? null : false;
        if (_choosePage.IsChecked != all) _choosePage.IsChecked = all;
        // It stays on while another page is on its way, and does nothing then: off and on again would be seen as a flash.
        if (_controller.Settled) _choosePage.IsEnabled = rows > 0;
        else if (rows == 0) _choosePage.IsEnabled = false;

        // Nothing is said of a list that is still on its way: what was said stays until it is there.
        if (_controller.CountText is { } count)
        {
            RoomForShown(_controller.ChosenCount > 0 || _controller.Failed ? 0 : total ?? 0);
            AdminSettingsUi.UpdateLiveText(_chosen, _controller.Failed && _controller.ChosenCount == 0 ? "" : count);
        }
        Parts.Show(_elsewhere, _controller.ChosenElsewhere > 0);
        Kit.SetText(_elsewhere, Text.Counted("channels.bulk.selectedElsewhere", _controller.ChosenElsewhere));
        var parts = _controller.WholeParts;
        for (var at = 0; at < _wholeParts.Length; at++)
        {
            Parts.Show(_wholeParts[at], at < parts.Count);
            if (at >= parts.Count) continue;
            Kit.SetText((TextBlock)_wholeParts[at].Child, parts[at]);
            Kit.SetTip(_wholeParts[at], parts[at]);
        }

        // More channels than the page shows: all of them can be chosen as one, by the filter.
        if (_controller.Settled)
        {
            var more = rows > 0 && total > rows;
            _whole.Opacity = 1;
            Parts.Show(_whole, more && !whole);
            Parts.Show(_wholeRoom, more);
            if (more) foreach (var button in new[] { _whole, _wholeRoom }) Kit.Relabel(button, Text.Counted("live.channels.chooseAll", total!.Value));
            _whole.IsEnabled = true;
        }
        else if (whole || rows == 0) Parts.Show(_whole, false);

        Parts.Show(_commands, whole || _controller.ChosenCount > 0);
        // Acted on only when the list on screen is the one that was asked for.
        _commands.IsHitTestVisible = _controller.OffersActions;
        Parts.Show(_collect, !whole);
        // What is chosen can be let go of while a switch runs.
        _enable.IsEnabled = _disable.IsEnabled = _collect.IsEnabled = !_controller.Working;
    }
}
