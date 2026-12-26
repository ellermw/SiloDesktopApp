using Microsoft.UI.Dispatching;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Parts = SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsUi;
using Shared = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>A dialog of the section: how it follows its state, and how it is answered with no.</summary>
internal sealed class AdminTvSourceChannelsDialog
{
    internal required ContentDialog Dialog { get; init; }
    internal required Action Follow { get; init; }
    /// <summary>Answers no. False when it cannot be closed now, while its write runs.</summary>
    internal required Func<bool> Refuse { get; init; }
    /// <summary>Lets go of what it listens to.</summary>
    internal Action Leave { get; init; } = () => { };
    /// <summary>The section closes it: it was answered, or its question is gone.</summary>
    internal bool Leaving { get; set; }

    internal static Windows.Foundation.Size WindowOf(Page page) => page.XamlRoot?.Size ?? new(1024, 768);

    /// <summary>A dialog of the WebUI's width, with its content filling it.</summary>
    internal static ContentDialog New(Page page, string title, FrameworkElement content, double width, string id)
    {
        var dialog = new ContentDialog { XamlRoot = page.XamlRoot, Title = title, Content = content };
        var window = WindowOf(page);
        // Never wider than the window leaves: a long title wraps then, over its content.
        width = Math.Max(290, Math.Min(width, window.Width - 32));
        dialog.Resources["ContentDialogMaxWidth"] = width;
        dialog.Resources["ContentDialogMaxHeight"] = Math.Max(320, window.Height - 32);
        // The template's own padding (24) and edge.
        content.Width = width - 50;
        return Kit.Named(dialog, id);
    }

    /// <summary>The buttons at a dialog's end, with something at its start when there is.</summary>
    internal static Grid Footer(FrameworkElement? start, params Button[] buttons)
    {
        var footer = new Grid { ColumnSpacing = 8, Margin = new(0, 8, 0, 0) };
        footer.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        if (start != null) footer.Children.Add(start);
        var end = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var button in buttons) end.Children.Add(button);
        Grid.SetColumn(end, 1);
        footer.Children.Add(end);
        return footer;
    }

    internal static Button Cancel(string id, Action press)
    {
        var button = Kit.Action(Text.T("common.cancel"), id, height: 36);
        button.Click += (_, _) => press();
        return button;
    }

    internal static Button Submit(string label, string id, Func<Task> press, string style = "AccentButtonStyle")
    {
        var button = Kit.Action(label, id, style: style, height: 36);
        button.Click += (_, _) => _ = press();
        return button;
    }

    /// <summary>Enter in a box sends the dialog, as it does in a form.</summary>
    internal static void SendOnEnter(AdminTvSourceChannelInput input, Func<Task> press) => input.Box.KeyDown += (_, args) =>
    {
        if (args.Key != Windows.System.VirtualKey.Enter) return;
        args.Handled = true;
        _ = press();
    };

    /// <summary>The question before channels are turned off (WebUI <c>ChannelsOffConfirm</c>).</summary>
    internal static AdminTvSourceChannelsDialog Off(Page page, AdminTvSourceChannelsController controller)
    {
        var description = new AdminTvReservedText(Kit.Polite(Kit.Named(Kit.Text("", muted: true), "TvSourceChannelsOffDescription")));
        var problem = Parts.Problem("TvSourceChannelsOffError");
        var cancel = Cancel("TvSourceChannelsOffCancel", controller.CloseOff);
        var confirm = Submit(Text.T("live.switch.offConfirm"), "TvSourceChannelsOffConfirm", controller.ConfirmOffAsync, "DestructiveButtonStyle");
        var dialog = New(page, controller.AskingOffTitle, new StackPanel { Spacing = 16, Children = { description, problem, Footer(null, cancel, confirm) } }, 512, "TvSourceChannelsOffDialog");
        dialog.Opened += (_, _) => cancel.Focus(FocusState.Programmatic);
        long? reserved = null;
        var destructive = true;
        return new()
        {
            Dialog = dialog,
            Follow = () =>
            {
                if (controller.AskingOff is not { } question) return;
                var count = controller.AskingOffCount;
                // While a whole list is counted again its old count stays.
                if (count > 0)
                {
                    dialog.Title = controller.AskingOffTitle;
                    if (reserved != count)
                    {
                        reserved = count;
                        // Every answer to who is watching has its room: the dialog keeps its size when it comes.
                        description.Reserve([Shared.OffDescription(count, AdminTvWatchingState.Checking, 0), Shared.OffDescription(count, AdminTvWatchingState.Unknown, 0),
                            Shared.OffDescription(count, AdminTvWatchingState.Known, 0), Shared.OffDescription(count, AdminTvWatchingState.Known, 1000)]);
                    }
                    description.Say(controller.AskingOffDescription);
                }
                Parts.Say(problem, question.Error);
                if (destructive != controller.IsOffDestructive)
                {
                    destructive = controller.IsOffDestructive;
                    confirm.Style = (Style)Application.Current.Resources[destructive ? "DestructiveButtonStyle" : "AccentButtonStyle"];
                }
                confirm.IsEnabled = controller.CanConfirmOff;
                cancel.IsEnabled = !controller.IsSwitching;
            },
            Refuse = () =>
            {
                if (controller.IsSwitching) return false;
                controller.CloseOff();
                return true;
            },
        };
    }
}

/// <summary>The dialogs of the section, one at a time. The controller holds them: one is open exactly while its question is asked, and closing it answers no.</summary>
internal sealed class AdminTvSourceChannelsDialogs(Page page, AdminTvSourceChannelsController controller, Action changed) : IDisposable
{
    /// <summary>The guide channels suggested are waited for this long, so that the editor opens as it will stay.</summary>
    private static readonly TimeSpan SuggestedWait = TimeSpan.FromMilliseconds(300);

    private (object Question, AdminTvSourceChannelsDialog Dialog)? _open;
    private AdminTvSourceChannelEditor? _waitsFor;
    private DispatcherQueueTimer? _wait;
    private bool _waited;
    private bool _disposed;

    /// <summary>What is asked: a draft of its own, or the one question of the controller.</summary>
    private object? Asked => controller.AskingOff != null ? controller : controller.Editing ?? controller.Making ?? (object?)controller.Collecting;

    /// <summary>Opens the dialog of the question asked, lets the open one follow it, or closes one that is answered.</summary>
    internal void Sync()
    {
        if (_disposed || page.XamlRoot == null || !page.IsLoaded) return;
        var asked = Asked;
        if (_open is { } open)
        {
            if (ReferenceEquals(open.Question, asked) && !open.Dialog.Leaving) { open.Dialog.Follow(); return; }
            if (!open.Dialog.Leaving) { open.Dialog.Leaving = true; open.Dialog.Dialog.Hide(); }
            return; // The next one opens once this one is gone.
        }
        if (asked == null || (asked is AdminTvSourceChannelEditor editor && !Ready(editor))) return;
        var dialog = asked switch
        {
            AdminTvSourceChannelEditor edited => AdminTvSourceChannelDialog.Create(page, edited, controller.CloseEdit),
            AdminTvGroupCollection making => AdminTvGroupCollectionDialog.Create(page, making, controller.CloseGroupCollection),
            AdminTvSourceCollect collecting => AdminTvSourceAddToCollection.Create(page, collecting, controller.CloseCollect),
            _ => AdminTvSourceChannelsDialog.Off(page, controller),
        };
        _open = (asked, dialog);
        _ = ShowAsync(dialog);
    }

    /// <summary>False while the suggestions of the editor are on their way and were not waited for long enough.</summary>
    private bool Ready(AdminTvSourceChannelEditor editor)
    {
        if (!ReferenceEquals(_waitsFor, editor)) StopWaiting();
        if (_waited || !editor.OffersSuggestions || !editor.Suggested.IsPending)
        {
            StopWaiting();
            return true;
        }
        if (_waitsFor != null) return false;
        _waitsFor = editor;
        editor.Changed += changed;
        _wait = page.DispatcherQueue.CreateTimer();
        _wait.Interval = SuggestedWait;
        _wait.IsRepeating = false;
        _wait.Tick += (_, _) => { _waited = true; changed(); };
        _wait.Start();
        return false;
    }

    private void StopWaiting()
    {
        _wait?.Stop();
        if (_waitsFor != null) _waitsFor.Changed -= changed;
        (_wait, _waitsFor, _waited) = (null, null, false);
    }

    private async Task ShowAsync(AdminTvSourceChannelsDialog open)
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
            LocalLog.AppendException("admin_monitor.txt", error, "tv source channels dialog");
            if (!open.Leaving) open.Refuse();
        }
        open.Leave();
        if (_open is { } now && ReferenceEquals(now.Dialog, open)) _open = null;
        if (!_disposed) changed();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWaiting();
        if (_open is not { } open) return;
        open.Dialog.Leaving = true;
        open.Dialog.Dialog.Hide();
    }
}
