using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>What is chosen of the list, and what can be done with all of it at once (WebUI <c>ChannelBulkBar.tsx</c>).</summary>
public sealed partial class AdminTvChannelsPage
{
    private readonly LogsWrapPanel _bar = new() { Spacing = 8, MinHeight = 36, CenterItemsVertically = true };
    private readonly LogsWrapPanel _commands = new() { Spacing = 8, CenterItemsVertically = true };
    private readonly LogsWrapPanel _chosenTexts = new() { Spacing = 8, RowSpacing = 0, MinWidth = 96 };
    private readonly TextBlock _chosen = AdminTvChannelsUi.Text("", muted: true);
    private readonly TextBlock _elsewhere = AdminTvChannelsUi.Text("", muted: true);
    private readonly TextBlock _atLimit = AdminTvChannelsUi.Text("", muted: true);
    private readonly Border _arrangeHelp;
    private CheckBox _choosePage = null!;
    private Button _arrange = null!, _whole = null!, _enable = null!, _disable = null!, _collect = null!, _move = null!, _delete = null!, _moreCommands = null!, _clear = null!;
    private bool _barWide = true;

    private void BuildBar()
    {
        _choosePage = new CheckBox { Content = AdminTvChannelsUi.Text(Text.T("channels.bulk.selectAll")), MinWidth = 0, Padding = new(8, 6, 0, 0), IsThreeState = false };
        AdminTvChannelsUi.Named(_choosePage, "TvChannelsSelectAll", Text.T("channels.bulk.selectAll"));
        _choosePage.Click += (_, _) =>
        {
            if (_controller is not { } controller) return;
            controller.ChoosePage(controller.ChosenOnPage < controller.Rows.Count);
            OnChanged(AdminTvListChange.Selection);
        };
        AdminTvChannelsUi.Polite(AdminTvChannelsUi.Named(_chosen, "TvChannelsChosen"));
        foreach (var text in new[] { _chosen, _elsewhere, _atLimit }) _chosenTexts.Children.Add(text);

        _arrange = AdminTvChannelsUi.Action(Text.T("channels.arrange.toggle"), "TvChannelsArrange", "arrow-up-down");
        _arrange.Click += (_, _) => _controller?.ToggleArranging();
        _whole = AdminTvChannelsUi.Action("", "TvChannelsSelectWhole", style: "GhostButtonStyle");
        _whole.Click += (_, _) => _controller?.ChooseWhole();
        _enable = Command(Text.T("channels.bulk.turnOn"), "TvChannelsEnable", controller => _ = controller.EnableAsync());
        _disable = Command(Text.T("channels.bulk.turnOff"), "TvChannelsDisable", controller => _ = controller.DisableAsync());
        _collect = Command(Text.T("live.channels.addToCollection"), "TvChannelsCollect", controller => controller.AskCollect());
        _move = Command(Text.Counted("channels.arrange.move", 1), "TvChannelsMove", controller => _ = controller.StartMovingChosenAsync());
        _delete = Command(Text.T("channels.bulk.delete"), "TvChannelsDelete", controller => controller.AskDelete());
        _moreCommands = AdminTvChannelsUi.IconAction("ellipsis", Text.T("channels.bulk.more"), "TvChannelsMoreCommands", "OutlineButtonStyle");
        _moreCommands.Click += (_, _) =>
        {
            if (_controller is not { OffersActions: true } controller) return;
            var menu = NewMenu();
            Item(menu, "channels.arrange.source", "rotate-ccw", "ChosenSourceNumbers", () => _ = controller.AskSourceNumbersOfChosenAsync());
            ShowMenu(menu, _moreCommands);
        };
        _clear = Command(Text.T("live.channels.clear"), "TvChannelsClear", controller => controller.ClearChosen(), "GhostButtonStyle");
        foreach (var command in new[] { _enable, _disable, _collect, _move, _delete, _moreCommands, _clear }) _commands.Children.Add(command);
        foreach (var part in new FrameworkElement[] { _choosePage, _chosenTexts, _arrange, _whole, _commands }) _bar.Children.Add(part);
        AdminTvChannelsUi.Named(_bar, "TvChannelsBar", Text.T("channels.bulk.label"));
        // The commands come and go with what is chosen. On a wide page the bar has their room from the start, so the rows under it stay.
        _bar.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width != args.PreviousSize.Width || !_barWide) _bar.MinHeight = 36;
            else if (args.NewSize.Height > _bar.MinHeight) _bar.MinHeight = args.NewSize.Height;
        };

        Button Command(string label, string id, Action<AdminTvChannelsController> press, string style = "OutlineButtonStyle")
        {
            var button = AdminTvChannelsUi.Action(label, id, style: style);
            button.Click += (_, _) => { if (_controller is { OffersActions: true } controller) press(controller); };
            return button;
        }
    }

    private void LayOutBar(double width)
    {
        _barWide = width >= AdminTvChannelTable.WideFrom;
        _bar.MinHeight = 36;
        if (_revealed && _controller is { } controller) DrawBar(controller);
    }

    private void DrawBar(AdminTvChannelsController controller)
    {
        AdminTvChannelsUi.Show(_bar, controller.Placing == null);
        if (controller.Placing != null) return;
        var rows = controller.Rows.Count;
        var here = controller.ChosenOnPage;
        var chosen = controller.ChosenCount;
        bool? all = rows > 0 && here == rows ? true : here > 0 ? null : false;
        if (_choosePage.IsChecked != all) _choosePage.IsChecked = all;
        _choosePage.IsEnabled = rows > 0 && controller is { Settled: true, Working: false };

        // Nothing is said of a list that is still on its way: what was said stays until it is there.
        if (controller.Settled || controller.Selection.IsWhole || chosen > 0)
            AdminSettingsUi.UpdateLiveText(_chosen, controller.Failed ? "" : chosen > 0
                ? Text.Counted("channels.bulk.selected", chosen) : Presentation.ShownText(controller.RowsBefore, rows, controller.Matching));
        AdminTvChannelsUi.Show(_elsewhere, controller.ChosenElsewhere > 0);
        AdminTvChannelsUi.SetText(_elsewhere, Text.Counted("channels.bulk.selectedElsewhere", controller.ChosenElsewhere));
        AdminTvChannelsUi.Show(_atLimit, controller.Selection.AtLimit);
        AdminTvChannelsUi.SetText(_atLimit, Text.T("channels.bulk.limit", ("limit", Text.Number(AdminTvChannelSelection.Limit))));

        _arrange.Background = controller.Arranging ? Ui.Brush("SecondaryBackgroundBrush") : AdminTvChannelsUi.Clear;
        AutomationProperties.SetItemStatus(_arrange, controller.Arranging ? "pressed" : "");

        // More channels than the page shows: all of them can be chosen as one, by the filter.
        AdminTvChannelsUi.Show(_whole, !controller.Selection.IsWhole && rows > 0 && controller.Matching > rows);
        if (controller.Settled) AdminTvChannelsUi.Relabel(_whole, Text.Counted("live.channels.chooseAll", controller.Matching));
        _whole.IsEnabled = !controller.Working;

        var offered = chosen > 0;
        AdminTvChannelsUi.Show(_commands, offered || _barWide);
        _commands.Opacity = offered ? 1 : 0;
        // Acted on only when the list on screen is the one that was asked for.
        _commands.IsHitTestVisible = offered && controller.OffersActions;
        foreach (var command in _commands.Children.OfType<Button>())
        {
            command.IsEnabled = offered && !controller.Working;
            // One that is only holding its place is not there for a screen reader.
            AutomationProperties.SetAccessibilityView(command, offered ? AccessibilityView.Content : AccessibilityView.Raw);
        }
        AdminTvChannelsUi.Show(_collect, !controller.Selection.IsWhole);
        AdminTvChannelsUi.Relabel(_move, Text.Counted("channels.arrange.move", Math.Max(1, chosen)));
        AdminTvChannelsUi.Show(_delete, !offered || controller.Selection.CanDelete);
        AdminTvChannelsUi.Show(_moreCommands, !offered || controller.Selection.MayHoldLive);
    }
}
