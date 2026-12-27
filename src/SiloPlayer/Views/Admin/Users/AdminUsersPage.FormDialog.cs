using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Controls;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Admin.Users;
using static SiloPlayer.Views.Admin.AdminUsersUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminUsersPage
{
    private const string VerifyReceiptNotice = "The outcome is unknown. Verify it separately before choosing this action again.";
    private const string VerifyReceiptInWindow = "We couldn't confirm the outcome. Close this window and verify it separately before choosing this action again.";

    private const string LiveDraftNotice = "Resolve the pending Live permissions first. Reload if needed, then save or discard your changes.";

    private bool LiveFormBlocked()
    {
        if (!LiveDirty) return false;
        _notice.Text = LiveDraftNotice;
        _notice.StartBringIntoView();
        return true;
    }

    private bool FormBlocked(AdminUsersOperation operation, string? accountId = null)
    {
        if (_dialog != null || LiveFormBlocked()) return true;
        var account = accountId ?? _location.Segment(0);
        if (!_workspace.NeedsReviewFor(account, operation)) return false;
        RenderAt();
        _notice.Text = _workspace.ReceiptReview(account, operation) != null
            ? VerifyReceiptNotice : "Review the pending change before choosing this action again.";
        return true;
    }

    /// <summary>What one Users form or confirmation dialog needs from the page: its content, how to build the write, and what to say when the server answers otherwise.</summary>
    private sealed class FormDialogSpec
    {
        internal required string Title { get; init; }
        /// <summary>The form (or the confirmation text), shown under the error line.</summary>
        internal required FrameworkElement Body { get; init; }
        internal string Primary { get; init; } = AppStrings.Get("common.save", fallback: "Save");
        internal string Saving { get; init; } = T("web.admin.users.detail.access.card.saving");
        internal string Cancel { get; init; } = AppStrings.Get("common.cancel", fallback: "Cancel");
        /// <summary>Red primary button: the action cannot be undone (delete, revoke, sign out).</summary>
        internal bool Destructive { get; init; }
        /// <summary>The account read when the window opened; a conflict replaces it after "Reload and review".</summary>
        internal required AdminUserReview Review { get; set; }
        /// <summary>Checks the form (showing each problem at its field) and builds the write; null means there is nothing to send yet.</summary>
        internal required Func<AdminUserReview, AdminUsersWrite?> Build { get; init; }
        /// <summary>False keeps Save off: nothing changed, or a row has nothing valid to replace a saved value.</summary>
        internal Func<bool>? CanSave { get; init; }
        /// <summary>Called with a callback to run whenever the form changes.</summary>
        internal Action<Action>? OnChanged { get; init; }
        internal Action<bool>? PendingChanged { get; init; }
        /// <summary>The line under the form ("2 unsaved changes · Role, Can sign in"); empty hides it.</summary>
        internal Func<string>? Footnote { get; init; }
        /// <summary>After "Reload and review": reads the account (and any record the write checks) again; the form keeps what the admin changed.</summary>
        internal Func<Task<AdminUserReview>>? Reload { get; init; }
        internal Action<AdminUserReview>? Rebase { get; init; }
        /// <summary>Wording of the unconfirmed-write message: an account that may or may not exist yet, or a change that may or may not be saved.</summary>
        internal bool Created { get; init; }
        /// <summary>Puts a refusal at its field (true), or leaves it for the error line (false).</summary>
        internal Func<ApiException, Task<bool>>? PlaceFieldError { get; init; }
        /// <summary>The widest the dialog may be (the official <c>sm:max-w-lg</c> is 512, <c>sm:max-w-2xl</c> 672).</summary>
        internal double MaxWidth { get; init; } = 512;
        internal string? AutomationId { get; init; }
        internal string FailureText { get; init; } = T("web.admin.users.detail.access.card.saveFailed");
        /// <summary>Runs once the dialog is on screen (focus, a first measure).</summary>
        internal Action? Opened { get; init; }
        /// <summary>A Save label that follows the form (Create link / Send invite) and the matching "working" label.</summary>
        internal Func<string>? PrimaryLabel { get; init; }
        internal Func<string>? SavingLabel { get; init; }
        /// <summary>What the window says when the outcome cannot be confirmed; the account wording by default.</summary>
        internal string? UnconfirmedText { get; init; }
        /// <summary>A second action beside Save (Delete account offers "Disable instead"): its own write, sent the same guarded way.</summary>
        internal string? SecondaryText { get; init; }
        internal Func<AdminUserReview, AdminUsersWrite?>? SecondaryBuild { get; init; }
        /// <summary>The operation of the write that succeeded: with a second action, the caller must know which of the two was sent.</summary>
        internal AdminUsersOperation? Completed { get; set; }
        /// <summary>After a successful write: the content that replaces the form (the invitation link), shown under Done; null closes the window as usual.</summary>
        internal Func<AdminUsersDocument, FrameworkElement?>? ShowResult { get; init; }
    }

    /// <summary>
    /// The official form dialog: a title, the form, Cancel and Save (Save is red for a destructive action and reads "Saving…" while it runs). A refused write can be
    /// corrected and sent again; one whose outcome is unknown cannot be sent a second time from this window, and one the account changed under (another admin) keeps
    /// the admin's edits and offers "Reload and review" before it can be saved. Returns the server's answer, or null when nothing was saved.
    /// </summary>
    private async Task<AdminUsersDocument?> FormDialogAsync(FormDialogSpec spec, long generation)
    {
        RequireGeneration(generation);
        if (_dialog != null || LiveFormBlocked() || !_workspace.IsCurrent(generation) || XamlRoot == null) return null;
        var error = AlertText();
        var conflict = new StackPanel { Spacing = 8 };
        var conflictText = Text(T("web.admin.users.detail.access.card.conflict"), 13);
        var reloadButton = ActionButton(T("web.admin.users.detail.access.card.reloadAndReview"), height: 28);
        conflict.Children.Add(conflictText);
        if (spec.Reload != null) conflict.Children.Add(reloadButton);
        var conflictBox = new Border
        {
            Child = conflict, Padding = new(12, 8, 12, 8), CornerRadius = new(8), BorderThickness = new(1), Visibility = Visibility.Collapsed,
            Background = AdminMonitorUi.Solid(AdminMonitorUi.Amber500, 0.05), BorderBrush = AdminMonitorUi.Solid(AdminMonitorUi.Amber500, 0.3),
        };
        AutomationProperties.SetLiveSetting(conflictBox, AutomationLiveSetting.Assertive);
        var footnote = Text("", 12, true); footnote.Visibility = Visibility.Collapsed;
        var content = new StackPanel { Spacing = 12 };
        // The scroll area is 14 px narrower than the dialog (its own padding and border): a form as wide as the dialog would be cut off at the right.
        double ContentWidth() => Math.Max(280, Math.Min(spec.MaxWidth - 48, (XamlRoot?.Size.Width ?? 800) - 96) - 14);
        content.MinWidth = ContentWidth();
        var root = XamlRoot;
        void Resized(XamlRoot sender, XamlRootChangedEventArgs args) => content.MinWidth = ContentWidth();
        if (root != null) root.Changed += Resized;
        content.Children.Add(error); content.Children.Add(conflictBox); content.Children.Add(spec.Body); content.Children.Add(footnote);
        if (spec.AutomationId != null) AutomationProperties.SetAutomationId(content, spec.AutomationId);
        var dialog = NewFormDialog(spec.Title, content, spec.Primary, spec.Cancel, spec.MaxWidth);
        if (spec.Destructive) dialog.PrimaryButtonStyle = (Style)Application.Current.Resources["DestructiveButtonStyle"];
        dialog.DefaultButton = spec.Destructive ? ContentDialogButton.Close : ContentDialogButton.Primary;
        _dialog = dialog; _dialogDirty = true;
        var busy = false;
        var dialogCompleted = false;
        var blocked = false;
        var needsReload = false;
        var resultShown = false;
        bool IsActive() => !dialogCompleted && ReferenceEquals(_dialog, dialog) && _workspace.IsCurrent(generation);
        void SyncSave()
        {
            if (!IsActive() || resultShown) return;
            spec.PendingChanged?.Invoke(busy || blocked);
            dialog.IsPrimaryButtonEnabled = !busy && !blocked && (spec.CanSave?.Invoke() ?? true);
            dialog.IsSecondaryButtonEnabled = !busy && !blocked;
            if (!busy) dialog.PrimaryButtonText = spec.PrimaryLabel?.Invoke() ?? spec.Primary;
            var note = spec.Footnote?.Invoke() ?? "";
            footnote.Text = note; footnote.Visibility = note.Length == 0 || blocked ? Visibility.Collapsed : Visibility.Visible;
        }
        spec.OnChanged?.Invoke(SyncSave);
        SyncSave();
        dialog.Closing += (_, args) => { if (busy && ReferenceEquals(_dialog, dialog)) args.Cancel = true; };
        AdminUsersDocument? result = null;
        AdminUsersOperation? submittedOperation = null;
        reloadButton.Click += async (_, _) =>
        {
            var account = spec.Review.User.Text("id");
            if (!IsActive() || busy || !blocked || spec.Reload == null || submittedOperation is not { } operation ||
                _workspace.OutcomeUnknownFor(account, operation)) return;
            busy = true; reloadButton.IsEnabled = false;
            try
            {
                var fresh = await spec.Reload();
                if (!IsActive() || _workspace.OutcomeUnknownFor(account, operation)) return;
                spec.Rebase?.Invoke(fresh);
                _workspace.AcceptReviewedReadback(generation);
                spec.Review = fresh;
                blocked = false; needsReload = false; conflictBox.Visibility = Visibility.Collapsed; Show(error, null);
            }
            catch (OperationCanceledException)
            {
                if (!_workspace.IsCurrent(generation)) { busy = false; dialog.Hide(); }
                else if (IsActive()) Show(error, T("web.admin.users.detail.access.card.reloadFailed"));
            }
            catch (Exception) { if (IsActive()) Show(error, T("web.admin.users.detail.access.card.reloadFailed")); }
            finally { busy = false; if (IsActive()) { reloadButton.IsEnabled = true; SyncSave(); } }
        };
        dialog.PrimaryButtonClick += async (_, args) => await Submit(args, spec.Build);
        if (spec.SecondaryBuild != null)
        {
            dialog.SecondaryButtonText = spec.SecondaryText ?? "";
            dialog.SecondaryButtonClick += async (_, args) => await Submit(args, spec.SecondaryBuild);
        }
        async Task Submit(ContentDialogButtonClickEventArgs args, Func<AdminUserReview, AdminUsersWrite?> build)
        {
            if (resultShown) return;
            args.Cancel = true;
            if (!IsActive() || busy || blocked) return;
            Show(error, null);
            AdminUsersWrite? write;
            try { write = build(spec.Review); }
            catch (ArgumentException exception) { Show(error, exception.Message); return; }
            if (write == null) return;
            var account = spec.Review.User.Text("id");
            var operation = write.Operation;
            submittedOperation = operation;
            bool OutcomeUnknown() => _workspace.OutcomeUnknownFor(account, operation);
            bool NeedsReview() => _workspace.NeedsReviewFor(account, operation);
            var deferral = args.GetDeferral();
            busy = true; SyncSave();
            dialog.PrimaryButtonText = spec.SavingLabel?.Invoke() ?? spec.Saving;
            spec.Body.IsHitTestVisible = false;
            try
            {
                if (!IsActive()) return;
                result = await _workspace.WriteAsync(generation, _api, spec.Review, write);
                if (!IsActive()) { await result.DiscardViewAsAsync(); result = null; return; }
                spec.Completed = operation;
                blocked = true;
                busy = false;
                if (spec.ShowResult?.Invoke(result) is { } view)
                {
                    content.Children.Clear(); content.Children.Add(view);
                    resultShown = true; dialog.PrimaryButtonText = AppStrings.Get("common.done", fallback: "Done"); dialog.CloseButtonText = ""; dialog.IsPrimaryButtonEnabled = true;
                    return;
                }
                dialog.Hide();
            }
            catch (OperationCanceledException)
            {
                if (!_workspace.IsCurrent(generation)) { busy = false; dialog.Hide(); }
                else if (IsActive()) HandleReviewOrFailure("The request didn't finish. Check your connection and try again.");
            }
            catch (AdminUsersReviewRequiredException)
            {
                if (IsActive()) HandleReviewOrFailure();
            }
            catch (Exception exception)
            {
                if (HandlePreflightRefusal(generation, exception)) return;
                if (IsActive())
                {
                    if (OutcomeUnknown() || NeedsReview()) HandleReviewOrFailure();
                    else if (exception is not ApiException refused || AdminUsersApi.RefusedReadPath(refused) != null || spec.PlaceFieldError == null || !await spec.PlaceFieldError(refused))
                    {
                        if (IsActive()) Show(error, RefusalText(exception, spec.FailureText));
                    }
                }
            }
            finally
            {
                spec.Body.IsHitTestVisible = true;
                busy = false;
                SyncSave();
                deferral.Complete();
            }

            // An outcome nobody can confirm blocks Save for good; an account another admin changed first keeps the edits and waits for "Reload and review".
            void HandleReviewOrFailure(string? plain = null)
            {
                if (OutcomeUnknown())
                {
                    blocked = true; needsReload = true;
                    // A lost answer to View as cannot be read back from the account: say so, as the page does.
                    Show(error, _workspace.ReceiptReview(account, operation) != null ? VerifyReceiptInWindow : spec.UnconfirmedText ?? UnconfirmedWriteText(spec.Created));
                }
                else if (NeedsReview())
                {
                    blocked = true; needsReload = true; conflictBox.Visibility = Visibility.Visible;
                    if (spec.Reload == null) Show(error, "Close this window and reload Users before trying again.");
                }
                else Show(error, plain ?? spec.FailureText);
            }
        }
        var handedOff = false;
        try
        {
            spec.Opened?.Invoke();
            await dialog.ShowAsync();
            if (!IsActive()) return null;
            handedOff = true;
            if (result == null && needsReload && _workspace.NeedsReloadReview) { RequireGeneration(generation); await LoadAsync(_location); }
            // An action left blocked by a lost answer is drawn blocked, with the way to clear it.
            else if (result == null && submittedOperation is { } sent && _workspace.ReceiptReview(spec.Review.User.Text("id"), sent) != null && CanPublish(generation)) RenderAt();
            return result;
        }
        finally
        {
            dialogCompleted = true;
            if (root != null) root.Changed -= Resized;
            if (ReferenceEquals(_dialog, dialog)) { _dialog = null; _dialogDirty = false; }
            if (!handedOff && result != null) await result.DiscardViewAsAsync();
        }
    }
}
