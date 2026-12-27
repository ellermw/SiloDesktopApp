using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>A dialog of these pages: how it follows its state, and how it is answered with no.</summary>
internal sealed class AdminTvSourcesDialog
{
    internal required ContentDialog Dialog { get; init; }
    internal Action Follow { get; init; } = () => { };
    /// <summary>Answers no. False when it cannot be closed now, while its write runs.</summary>
    internal required Func<bool> Refuse { get; init; }
    internal string Question { get; set; } = "";
    /// <summary>The page closes it: it was answered, or its question is gone.</summary>
    internal bool Leaving { get; set; }

    /// <summary>A dialog of the WebUI's width, with its content filling it.</summary>
    internal static ContentDialog New(AdminTvSourcesHost host, string title, FrameworkElement content, double width, string id)
    {
        var dialog = new ContentDialog { XamlRoot = host.Page.XamlRoot, Title = title, Content = content };
        // Never wider than the window leaves: a long title wraps then, over its content.
        width = Math.Max(290, Math.Min(width, host.Window.Width - 32));
        dialog.Resources["ContentDialogMaxWidth"] = width;
        dialog.Resources["ContentDialogMaxHeight"] = Math.Max(320, host.Window.Height - 32);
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
        Grid.SetColumn(end, start == null ? 0 : 1);
        if (start == null) Grid.SetColumnSpan(end, 2);
        footer.Children.Add(end);
        return footer;
    }

    /// <summary>A question before a write (WebUI <c>ConfirmDialog</c>). It stays open while the write runs, and says why it failed.</summary>
    /// <param name="question">The question as it reads now; null once it is not asked any more.</param>
    /// <param name="texts">Everything the description can turn into while it is open: it has the room of the longest.</param>
    internal static AdminTvSourcesDialog Confirm(AdminTvSourcesHost host, string id, Func<AdminTvSourceQuestion?> question, Func<Task> confirm, Action close,
        Func<bool>? working = null, Func<string?>? error = null, IEnumerable<string>? texts = null, bool irreversible = false)
    {
        var description = new AdminTvReservedText(Kit.Named(Kit.Text("", muted: true), id + "Description"));
        if (texts != null) description.Reserve(texts);
        var problem = AdminTvSourcesUi.Problem(id + "Error");
        var cancel = Kit.Action(Text.T("common.cancel"), id + "Cancel", height: 36);
        cancel.Click += (_, _) => close();
        var asked = question();
        var yes = Kit.Action(asked?.Confirm ?? "", id + "Confirm", style: asked?.Destructive == false ? "AccentButtonStyle" : "DestructiveButtonStyle", height: 36);
        var destructive = asked?.Destructive != false;
        yes.Click += (_, _) => _ = confirm();
        var note = irreversible ? Kit.Text(Text.T("web.shell.confirmDialog.irreversible"), muted: true) : null;
        var content = new StackPanel { Spacing = 16, Children = { description, problem, Footer(note, cancel, yes) } };
        var dialog = New(host, asked?.Title ?? "", content, 512, id);
        dialog.Opened += (_, _) => cancel.Focus(FocusState.Programmatic);
        AutomationProperties.SetLiveSetting(description, AutomationLiveSetting.Polite);
        return new()
        {
            Dialog = dialog,
            Follow = () =>
            {
                if (question() is not { } now) return;
                description.Say(now.Description);
                if (now.Destructive != destructive)
                {
                    destructive = now.Destructive;
                    yes.Style = (Style)Application.Current.Resources[destructive ? "DestructiveButtonStyle" : "AccentButtonStyle"];
                }
                AdminTvSourcesUi.Say(problem, error?.Invoke());
                cancel.IsEnabled = yes.IsEnabled = working?.Invoke() != true;
            },
            Refuse = () =>
            {
                if (working?.Invoke() == true) return false;
                close();
                return true;
            },
        };
    }

    /// <summary>The question before a channel source is turned on or off. Who is watching is counted while it is open.</summary>
    internal static AdminTvSourcesDialog Switch(AdminTvSourcesHost host, Func<AdminTvSourceSwitch?> asking, Func<Task> confirm, Action close) =>
        Confirm(host, "TvSourcesSwitchDialog", () => asking()?.Question, confirm, close, () => asking()?.Working == true,
            texts: asking() is { Enable: false }
                ? [Text.T("live.switch.offPending"), Text.T("live.switch.offUnknown"), Text.T("live.switch.offNone"), Text.Counted("live.switch.offBody", 1000)] : null);
}

/// <summary>One dialog at a time, open exactly while its question is asked.</summary>
internal sealed class AdminTvSourcesDialogs(Page page, Action changed)
{
    private AdminTvSourcesDialog? _open;

    internal void Sync(string? asked, Func<string, AdminTvSourcesDialog> create)
    {
        // An address can ask for a dialog before the page is on screen: it opens once it is.
        if (page.XamlRoot == null || !page.IsLoaded) return;
        if (_open is { } open)
        {
            if (open.Question == asked && !open.Leaving) { open.Follow(); return; }
            if (!open.Leaving) { open.Leaving = true; open.Dialog.Hide(); }
            return; // The next one opens once this one is gone.
        }
        if (asked == null) return;
        var dialog = _open = create(asked);
        dialog.Question = asked;
        _ = ShowAsync(dialog);
    }

    private async Task ShowAsync(AdminTvSourcesDialog open)
    {
        open.Dialog.Closing += (_, args) =>
        {
            if (open.Leaving) return;
            // Escape. What asked for a write stays until it is answered.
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
            LocalLog.AppendException("admin_monitor.txt", error, "tv sources dialog");
            if (!open.Leaving) open.Refuse();
        }
        if (ReferenceEquals(_open, open)) _open = null;
        changed();
    }

    internal void Close()
    {
        if (_open is not { } open) return;
        open.Leaving = true;
        _open = null;
        open.Dialog.Hide();
    }
}
