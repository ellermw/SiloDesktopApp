using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using static SiloPlayer.Views.Admin.LogsNativeUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminIssuesPage
{
    private readonly Dictionary<string, Control> _queueButtons = new(StringComparer.Ordinal);
    private readonly ToastService? _toast = App.Services.GetService<ToastService>();
    private string? _openIssueId;
    private string _replyDraft = "";
    private string? _replyTo;
    private ComboBox? _replyPicker;
    private TextBox? _replyInput;
    private Button? _replySend;
    private ContentDialog? _issueActionDialog;
    public bool IssueActionDialogOpen => _issueActionDialog != null;

    private FrameworkElement IssueFooter(AdminIssueSheet model, AdminIssueDetail detail)
    {
        var footer = WithId(Stack(8), "AdminIssueCommands");
        footer.Padding = new(16, 8, 16, 12);
        var actions = new LogsWrapPanel { Spacing = 8, RowSpacing = 4 };
        if (detail.Status == "open")
        {
            actions.Children.Add(Command("sheet.resolve", "AdminIssueResolve",
                () => ShowIssuePromptAsync(model, detail, AdminIssueCommand.Resolve), style: "AccentButtonStyle"));
            actions.Children.Add(Command("sheet.dismiss", "AdminIssueDismiss", () => ShowIssuePromptAsync(model, detail, AdminIssueCommand.Dismiss)));
        }
        else if (detail.Status is "resolved" or "dismissed")
            actions.Children.Add(Command("sheet.reopen", "AdminIssueReopen", () => RunIssueActionAsync(model, detail, AdminIssueCommand.Reopen)));
        if (AdminIssueSheet.CanForward(detail))
            actions.Children.Add(Command("sheet.forward", "AdminIssueForward",
                () => RunIssueActionAsync(model, detail, AdminIssueCommand.Forward), icon: "send"));
        var delete = Command("sheet.delete", "AdminIssueDelete", () => ShowIssuePromptAsync(model, detail, AdminIssueCommand.Delete), style: "GhostButtonStyle");
        delete.Foreground = ErrorText("").Foreground;
        actions.Children.Add(delete);
        footer.Children.Add(actions);
        footer.Children.Add(ReplyEditor(model, detail));
        return new Border { BorderBrush = Brush("BorderBrush"), BorderThickness = new(0, 1, 0, 0), Child = footer };
    }

    private FrameworkElement ReplyEditor(AdminIssueSheet model, AdminIssueDetail detail)
    {
        var panel = Stack(5);
        var heading = Text(T("reply.label"), 13);
        heading.FontWeight = FontWeights.SemiBold;
        panel.Children.Add(heading);
        var recipient = _replyPicker = Select("AdminIssueReplyRecipient", new[] { ("", T("reply.everyone")) }
            .Concat(detail.Reports.Select(report => (report.Id, T("reply.onlyReporter", new { name = report.ReporterName })))));
        recipient.Width = recipient.Height = double.NaN;
        recipient.MinHeight = 32;
        recipient.HorizontalAlignment = HorizontalAlignment.Stretch;
        recipient.IsEnabled = !model.Busy;
        AutomationProperties.SetName(recipient, T("reply.to"));
        if (!detail.Reports.Any(report => report.Id == _replyTo)) _replyTo = null;
        SetSelected(recipient, _replyTo ?? "");
        recipient.SelectionChanged += (_, _) =>
        {
            if (ReferenceEquals(_replyPicker, recipient)) _replyTo = AdminIssueQueue.NonEmpty(Selected(recipient));
        };
        var to = new Grid { ColumnSpacing = 8 };
        to.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        to.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        to.Children.Add(Text(T("reply.to"), 12, true));
        Grid.SetColumn(recipient, 1);
        to.Children.Add(recipient);
        panel.Children.Add(to);
        var reply = _replyInput = IssueTextBox("AdminIssueReplyBody", T("reply.label"), T("reply.placeholder"), _replyDraft);
        reply.IsEnabled = !model.Busy;
        panel.Children.Add(reply);
        var validation = WithId(ErrorText(TooLongText()), "AdminIssueReplyValidation");
        panel.Children.Add(validation);
        var send = _replySend = Command("reply.send", "AdminIssueSendReply", async () =>
        {
            if (!ReferenceEquals(_replyInput, reply)) return;
            var body = _replyDraft = reply.Text;
            var reportId = _replyTo = AdminIssueQueue.NonEmpty(Selected(recipient));
            if (await RunIssueActionAsync(model, detail, AdminIssueCommand.Reply, body, reportId) && ReferenceEquals(_issue, model))
            {
                _replyDraft = "";
                if (_replyInput != null) _replyInput.Text = "";
                if (_replySend != null) _replySend.IsEnabled = false;
            }
        }, style: "AccentButtonStyle");
        panel.Children.Add(send);
        reply.TextChanged += (_, _) =>
        {
            if (!ReferenceEquals(_replyInput, reply)) return;
            _replyDraft = reply.Text;
            Validate();
        };
        Validate();
        return panel;

        void Validate()
        {
            var tooLong = reply.Text.Length > AdminIssueSheet.NoteLimit;
            validation.Visibility = Visible(tooLong);
            send.IsEnabled = !model.Busy && !tooLong && !string.IsNullOrWhiteSpace(reply.Text);
        }
    }

    private static TextBox IssueTextBox(string id, string name, string placeholder, string text = "")
    {
        var box = WithId(new TextBox
        {
            AcceptsReturn = true, MinHeight = 60, MaxHeight = 150, MinWidth = 0,
            TextWrapping = TextWrapping.Wrap, PlaceholderText = placeholder, Text = text,
        }, id);
        AutomationProperties.SetName(box, name);
        return box;
    }

    private Button Command(string key, string id, Func<Task> action, string style = "OutlineButtonStyle", string? icon = null)
    {
        var button = Button(T(key), id, style, icon);
        button.IsEnabled = _issue?.Busy != true;
        button.Click += async (_, _) => await action();
        return button;
    }

    private async Task ShowIssuePromptAsync(AdminIssueSheet model, AdminIssueDetail reviewed, AdminIssueCommand command)
    {
        var root = XamlRoot;
        if (_issueActionDialog != null || root == null || model.Busy || !model.IsCurrent) return;
        var deleting = command == AdminIssueCommand.Delete;
        var resolving = command == AdminIssueCommand.Resolve;
        var content = Stack(10);
        content.Children.Add(Text(T(deleting ? "sheet.deleteConfirm.description" : "statusDialog.description")));
        TextBox? note = null;
        TextBlock? validation = null;
        if (deleting)
            content.Children.Add(Text(AppStrings.Get("web.shell.confirmDialog.irreversible"), 13, true));
        else
        {
            var label = T("statusDialog.noteLabel");
            content.Children.Add(Text(label, 13));
            note = IssueTextBox("AdminIssueStatusNote", label, "");
            content.Children.Add(note);
            validation = WithId(ErrorText(TooLongText()), "AdminIssueNoteValidation");
            validation.Visibility = Visibility.Collapsed;
            content.Children.Add(validation);
        }
        var dialog = WithId(new ContentDialog
        {
            XamlRoot = root,
            Title = T(deleting ? "sheet.deleteConfirm.title" : resolving ? "statusDialog.resolveTitle" : "statusDialog.dismissTitle"),
            Content = content,
            PrimaryButtonText = T(deleting ? "sheet.delete" : resolving ? "sheet.resolve" : "sheet.dismiss"),
            CloseButtonText = AppStrings.Get("common.cancel"),
            DefaultButton = deleting ? ContentDialogButton.Close : ContentDialogButton.Primary,
        }, "AdminIssueActionDialog");
        if (deleting) dialog.PrimaryButtonStyle = AdminLibrariesUi.ButtonStyle("DestructiveButtonStyle");
        if (note != null)
            note.TextChanged += (_, _) =>
            {
                var tooLong = note.Text.Length > AdminIssueSheet.NoteLimit;
                validation!.Visibility = Visible(tooLong);
                dialog.IsPrimaryButtonEnabled = !model.Busy && !tooLong;
            };
        dialog.Opened += (_, _) => _accessibility?.ApplySaved(dialog);
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            dialog.IsPrimaryButtonEnabled = false;
            if (note != null) note.IsEnabled = false;
            try { args.Cancel = !await RunIssueActionAsync(model, reviewed, command, note?.Text) && model.IsCurrent; }
            finally
            {
                if (note != null) note.IsEnabled = true;
                dialog.IsPrimaryButtonEnabled = (note?.Text.Length ?? 0) <= AdminIssueSheet.NoteLimit;
                deferral.Complete();
            }
        };
        dialog.Closing += (_, args) => { if (model.Busy && model.IsCurrent) args.Cancel = true; };
        _issueActionDialog = dialog;
        try { await dialog.ShowAsync(); }
        catch (System.Runtime.InteropServices.COMException) { }
        finally
        {
            if (ReferenceEquals(_issueActionDialog, dialog)) _issueActionDialog = null;
            if (_issue is { IsCurrent: true, Detail: not null })
                _replyInput?.Focus(FocusState.Programmatic);
            else if (deleting && IsLoaded)
                _search.Focus(FocusState.Programmatic);
        }
    }

    private async Task<bool> RunIssueActionAsync(AdminIssueSheet model, AdminIssueDetail reviewed, AdminIssueCommand command,
        string? text = null, string? reportId = null)
    {
        if (!ReferenceEquals(_issue, model) || _queue is not { } queue || _lifetime?.Owner is not { } owner) return false;
        var result = await model.ActAsync(command, reviewed, text, reportId,
            () => Task.WhenAll(queue.RefreshAsync(), ReadCountsAfterActionAsync(owner)));
        if (!ReferenceEquals(_queue, queue) || !owner.IsCurrent) return result.Accepted;
        if (result.Message != null) _toast?.Error(result.Message);
        if (result.Deleted)
        {
            _toast?.Success(T("toast.deleted"));
            if (ReferenceEquals(_issue, model)) _sheet?.Close();
        }
        return result.Accepted;
    }

    private async Task ReadCountsAfterActionAsync(SiloPlayer.Core.Services.MonitorAuthorityLease owner)
    {
        try { await _counts.RefreshAfterWriteAsync(owner); }
        catch (Exception) { } // A failed count read does not change the action result.
    }

    private static string TooLongText() => T("reply.tooLong", new { max = AdminIssueSheet.NoteLimit });
}
