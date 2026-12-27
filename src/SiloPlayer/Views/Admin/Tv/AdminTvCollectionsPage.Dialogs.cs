using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;
using TvUi = SiloPlayer.Views.Admin.Tv.AdminTvCollectionsUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// What is asked over the page. The models hold it: a dialog is open exactly while its question is asked, and closing it answers no.
/// </summary>
public sealed partial class AdminTvCollectionsPage
{
    private enum Question { None, Choose, Manual, PickGroup, FromGroup, Add, Delete }

    /// <summary>The dialog on screen: which question it is, how it follows its state, and how it is answered with no.</summary>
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

    private Question Asked => _list?.Creating is { } creating ? creating.Step switch
    {
        AdminTvNewCollectionStep.Manual => Question.Manual,
        AdminTvNewCollectionStep.PickGroup => Question.PickGroup,
        AdminTvNewCollectionStep.FromGroup => Question.FromGroup,
        _ => Question.Choose,
    } : _editor?.Add != null ? Question.Add : _editor?.AskingDelete == true ? Question.Delete : Question.None;

    /// <summary>Opens the dialog of the question asked, lets the open one follow it, or closes one that is answered.</summary>
    private void SyncDialog()
    {
        if (!_active || XamlRoot == null) return;
        var asked = Asked;
        if (_dialog is { } open)
        {
            if (open.Question == asked && !open.Leaving) { open.Follow(); return; }
            if (!open.Leaving) { open.Leaving = true; open.Dialog.Hide(); }
            return; // The next one opens once this one is gone.
        }
        if (asked == Question.None) return;
        _dialog = asked switch
        {
            Question.Choose => ChooseDialog(_list!.Creating!),
            Question.PickGroup => PickGroupDialog(_list!.Creating!),
            Question.Manual or Question.FromGroup => MakeDialog(_list!.Creating!, asked),
            Question.Add => AddDialog(_editor!.Add!),
            _ => DeleteDialog(_editor!),
        };
        _ = ShowAsync(_dialog);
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
        open.Follow();
        try { await open.Dialog.ShowAsync(); }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            // Another dialog of the app is open: this question is not asked over it.
            if (!open.Leaving) open.Refuse();
        }
        if (ReferenceEquals(_dialog, open)) _dialog = null;
        var focus = _focusAfterDialog;
        _focusAfterDialog = null;
        if (!_active) return;
        Queue();
        if (focus != null) OnFocusAsked(focus.Value);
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
    private ContentDialog NewDialog(string title, FrameworkElement content, double width, string id)
    {
        // The dialog's own title ends after two lines, without a sign that there is more: the name of a collection can be longer.
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = TvUi.FromContent(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap }), Content = content };
        // Never wider than the window leaves: a long title wraps then, over its content.
        width = Math.Max(290, Math.Min(width, (XamlRoot?.Size.Width ?? width) - 32));
        dialog.Resources["ContentDialogMaxWidth"] = width;
        // The template's own padding (24) and edge.
        content.Width = width - 50;
        return Kit.Named(dialog, id, title);
    }

    /// <summary>The buttons of a dialog at its end, with something at its start when there is.</summary>
    private static Grid Footer(FrameworkElement? start, params Button[] buttons)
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

    private Button CancelButton(string id, Action press)
    {
        var button = _touch.Add(Kit.Action(Text.T("common.cancel"), id, height: 36));
        button.Click += (_, _) => press();
        return button;
    }

    // --- Delete ----------------------------------------------------------------------------------

    private OpenDialog DeleteDialog(AdminTvCollectionEditorController editor)
    {
        var problem = TvUi.Problem("TvCollectionDeleteError");
        problem.FontWeight = Microsoft.UI.Text.FontWeights.Medium;
        var cancel = CancelButton("TvCollectionDeleteCancel", editor.CloseDelete);
        var confirm = _touch.Add(Kit.Action(Text.T("collections.delete"), "TvCollectionDeleteConfirm", style: "DestructiveButtonStyle", height: 36));
        confirm.Click += (_, _) => _ = editor.ConfirmDeleteAsync();
        var content = new StackPanel
        {
            Spacing = 16,
            Children = { Kit.Text(Text.T("collections.deleteDescription"), muted: true), problem, Footer(Kit.Text(Text.T("web.shell.confirmDialog.irreversible"), muted: true), cancel, confirm) },
        };
        var dialog = NewDialog(editor.DeleteTitle, content, 512, "TvCollectionDeleteDialog");
        dialog.Opened += (_, _) => cancel.Focus(FocusState.Programmatic);
        return new()
        {
            Question = Question.Delete, Dialog = dialog,
            Follow = () =>
            {
                TvUi.Say(problem, editor.DeleteError);
                confirm.IsEnabled = cancel.IsEnabled = !editor.IsDeleting;
            },
            Refuse = () =>
            {
                if (editor.IsDeleting) return false;
                editor.CloseDelete();
                return true;
            },
        };
    }
}
