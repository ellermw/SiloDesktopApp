using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Tv;
using Ui = SiloPlayer.Controls.AdminMonitorUi;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using PageUi = SiloPlayer.Views.Admin.Tv.AdminTvChannelPageUi;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelPageText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The page's confirmation dialogs. The controller holds each question, and closing the dialog answers no.
/// </summary>
public sealed partial class AdminTvChannelPage
{
    private enum Question { None, Off, Delete, OnAir }

    private sealed class OpenDialog
    {
        public required Question Question { get; init; }
        public required ContentDialog Dialog { get; init; }
        public required Action Follow { get; init; }
        /// <summary>Answers no. False when it cannot be closed now, while its write runs.</summary>
        public required Func<bool> Refuse { get; init; }
        /// <summary>The page closes it: it was answered, or its question is gone.</summary>
        public bool Leaving { get; set; }
    }

    private OpenDialog? _dialog;

    private void SyncDialog()
    {
        if (!_active || _controller is not { } controller || XamlRoot == null || !IsLoaded) return;
        var asked = controller.AskingOff ? Question.Off : controller.AskingDelete ? Question.Delete
            : controller.OnAir != null ? Question.OnAir : Question.None;
        if (_dialog is { } open)
        {
            if (open.Question == asked && !open.Leaving) { open.Follow(); return; }
            if (!open.Leaving) { open.Leaving = true; open.Dialog.Hide(); }
            return; // The next one opens once this one is gone.
        }
        var dialog = _dialog = asked switch
        {
            Question.Off => OffDialog(controller),
            Question.Delete => DeleteDialog(controller),
            Question.OnAir => OnAirDialog(controller),
            _ => null,
        };
        if (dialog == null) return;
        _ = ShowAsync(dialog);
    }

    private async Task ShowAsync(OpenDialog open)
    {
        open.Dialog.Closing += (_, args) =>
        {
            if (open.Leaving) return;
            // Escape. What asked for the write stays until it is answered.
            if (!open.Refuse()) { args.Cancel = true; return; }
            open.Leaving = true;
        };
        try
        {
            open.Follow();
            await open.Dialog.ShowAsync();
        }
        catch (Exception error)
        {
            // Another dialog of the app is open, or this one could not be drawn: its question is not asked.
            LocalLog.AppendException("admin_monitor.txt", error, "tv channel page dialog");
            if (!open.Leaving) open.Refuse();
        }
        if (ReferenceEquals(_dialog, open)) _dialog = null;
        Queue();
    }

    private void CloseDialog()
    {
        _discarding?.Hide();
        if (_dialog is not { } open) return;
        open.Leaving = true;
        _dialog = null;
        open.Dialog.Hide();
    }

    /// <summary>A dialog of the WebUI's width, with its content filling it.</summary>
    private ContentDialog NewDialog(string title, FrameworkElement content, string id)
    {
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = content };
        var room = XamlRoot?.Size ?? new(1440, 900);
        // Never wider than the window leaves: a long title wraps then, over its content.
        var width = Math.Max(290, Math.Min(512, room.Width - 32));
        dialog.Resources["ContentDialogMaxWidth"] = width;
        dialog.Resources["ContentDialogMaxHeight"] = Math.Max(320, room.Height - 32);
        // The template's own padding (24) and edge.
        content.Width = width - 50;
        return Kit.Named(dialog, id);
    }

    private static (FrameworkElement Row, Button Cancel) Footer(string? note, string id, Action close, Button confirm)
    {
        var cancel = Kit.Action(Text.T("common.cancel"), id + "Cancel", height: 36);
        cancel.Click += (_, _) => close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, confirm } };
        if (note != null) return (new AdminTvChannelPageEnds(Kit.Text(note, muted: true), buttons, 8, 8) { Margin = new(0, 8, 0, 0) }, cancel);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new(0, 8, 0, 0);
        return (buttons, cancel);
    }

    private OpenDialog OffDialog(AdminTvChannelPageController controller)
    {
        const string id = "TvChannelPageOff";
        var description = new AdminTvReservedText(Kit.Polite(Kit.Named(Kit.Text("", muted: true), id + "Description")));
        // Every answer to who is watching has its room: the dialog keeps its size when it comes.
        description.Reserve([Presentation.OffDescription(1, AdminTvWatchingState.Checking, 0), Presentation.OffDescription(1, AdminTvWatchingState.Unknown, 0),
            Presentation.OffDescription(1, AdminTvWatchingState.Known, 0), Presentation.OffDescription(1, AdminTvWatchingState.Known, 1000)]);
        var confirm = Kit.Action(controller.OffConfirm, id + "Confirm", style: "DestructiveButtonStyle", height: 36);
        confirm.Click += (_, _) => _ = controller.ConfirmOffAsync();
        var (footer, cancel) = Footer(null, id, controller.CloseOff, confirm);
        var dialog = NewDialog(controller.OffTitle, new StackPanel { Spacing = 16, Children = { description, footer } }, id);
        dialog.Opened += (_, _) => cancel.Focus(FocusState.Programmatic);
        var ends = true;
        return new()
        {
            Question = Question.Off, Dialog = dialog,
            Follow = () =>
            {
                description.Say(controller.OffText);
                // Red, unless it is known that it cuts nobody off.
                if (ends == controller.OffEndsStreams) return;
                ends = controller.OffEndsStreams;
                confirm.Style = (Style)Application.Current.Resources[ends ? "DestructiveButtonStyle" : "AccentButtonStyle"];
            },
            Refuse = () => { controller.CloseOff(); return true; },
        };
    }

    private OpenDialog OnAirDialog(AdminTvChannelPageController controller)
    {
        const string id = "TvChannelPageOnAir";
        var now = controller.OnAir!;
        var program = now.Program!;
        var end = program.EndAt!.Value;
        var time = (controller.Schedule as AdminTvChannelPageSchedule)?.Section.FormatTime(end)
            ?? new LiveTimeText(TvTimeZones.DeviceZone, null).Time(end);
        var playing = Kit.Named(Kit.Text(Text.T("builder.onAir.playing", ("title", program.Title),
            ("time", time)), muted: true), id + "Playing");
        var count = now.ViewerCount.GetValueOrDefault();
        var viewers = Kit.Named(Kit.Text(count > 0 ? Text.Counted("builder.onAir.viewers", count)
            : Text.T("builder.onAir.noViewers"), muted: true), id + "Viewers");
        if (count > 0)
        {
            viewers.Foreground = Ui.Solid(Ui.Destructive);
            viewers.FontWeight = FontWeights.Medium;
        }

        var cancel = Kit.Action(Text.T("common.cancel"), id + "Cancel", height: 36);
        var replace = Kit.Action(Text.T("builder.onAir.replace"), id + "Replace", style: "DestructiveButtonStyle", height: 36);
        var keep = Kit.Action(Text.T("builder.onAir.keep"), id + "Keep", style: "AccentButtonStyle", height: 36);
        cancel.Click += (_, _) => controller.CloseOnAir();
        replace.Click += (_, _) => _ = controller.ConfirmOnAirAsync(replace: true);
        keep.Click += (_, _) => _ = controller.ConfirmOnAirAsync(replace: false);
        var buttons = new LogsWrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 8, 0, 0),
            Children = { cancel, replace, keep },
        };
        var title = Text.T("builder.onAir.title");
        var heading = Kit.Named(Kit.Text(title, 20), id + "Title");
        heading.FontWeight = FontWeights.SemiBold;
        heading.LineHeight = 26;
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        var dialog = NewDialog(title, new StackPanel { Spacing = 12, Children = { playing, viewers, buttons } }, id + "Dialog");
        dialog.Title = heading;
        AutomationProperties.SetName(dialog, title);
        dialog.Opened += (_, _) => cancel.Focus(FocusState.Programmatic);
        return new()
        {
            Question = Question.OnAir, Dialog = dialog, Follow = () => { },
            Refuse = () => { controller.CloseOnAir(); return true; },
        };
    }

    private OpenDialog DeleteDialog(AdminTvChannelPageController controller)
    {
        const string id = "TvChannelPageDelete";
        var problem = PageUi.Problem(id + "Error", 14);
        problem.FontWeight = FontWeights.Medium;
        var confirm = Kit.Action(Text.T("channels.delete"), id + "Confirm", style: "DestructiveButtonStyle", height: 36);
        confirm.Click += (_, _) => _ = controller.ConfirmDeleteAsync();
        var (footer, cancel) = Footer(Text.T("web.shell.confirmDialog.irreversible"), id, controller.CloseDelete, confirm);
        var content = new StackPanel { Spacing = 16, Children = { Kit.Text(Text.T("builder.deleteDescription"), muted: true), problem, footer } };
        var dialog = NewDialog(controller.DeleteTitle, content, id + "Dialog");
        dialog.Opened += (_, _) => cancel.Focus(FocusState.Programmatic);
        return new()
        {
            Question = Question.Delete, Dialog = dialog,
            Follow = () =>
            {
                PageUi.Say(problem, controller.DeleteError);
                confirm.IsEnabled = controller is { IsDeleting: false, IsDeleted: false };
                cancel.IsEnabled = !controller.IsDeleting;
            },
            Refuse = () =>
            {
                if (controller.IsDeleting) return false;
                controller.CloseDelete();
                return true;
            },
        };
    }
}
