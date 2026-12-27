using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Controls;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;
using static SiloPlayer.Views.Admin.AdminUsersUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminUsersPage
{
    /// <summary>The words an admin sees when a write may or may not have happened and must not be sent again.</summary>
    private static string UnconfirmedWriteText(bool created) => created
        ? "We couldn't confirm that the account was created. Close this window and check the Users list before trying again."
        : "We couldn't confirm that this change was saved. Close this window and check the account before trying again.";

    private static TextBlock AlertText()
    {
        var text = Text("", 14); text.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive); text.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Assertive);
        return text;
    }

    private static void Show(TextBlock block, string? message)
    {
        block.Text = message ?? ""; block.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The server's own words for a refused write, else the page's plain fallback (never a status code or developer text).</summary>
    private static string RefusalText(Exception error, string fallback) =>
        error is ApiException { Message: { Length: > 0 } message } && !message.StartsWith("HTTP ", StringComparison.OrdinalIgnoreCase) && !message.Contains("Exception", StringComparison.Ordinal) ? message : fallback;

    private ContentDialog NewFormDialog(string title, FrameworkElement content, string primary, string close, double maxWidth = 672)
    {
        var maxHeight = Math.Max(320, (XamlRoot?.Size.Height ?? 800) - 240);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = title, Content = new ScrollViewer { Content = content, MaxHeight = maxHeight, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new(0, 0, 12, 0) },
            PrimaryButtonText = primary, CloseButtonText = close, DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Resources["ContentDialogMaxWidth"] = maxWidth;
        dialog.Resources["ContentDialogMinWidth"] = 320.0;
        return dialog;
    }

    /// <summary>
    /// Whether the server has live stream limits: a server that does names them on its access groups, or, with no group to look at, on its policy defaults.
    /// A server without them refuses them, so the Create user form offers nothing for them there; so does a failed read of the defaults.
    /// </summary>
    private async Task<bool> LiveStreamLimitsSupportedAsync(IReadOnlyList<JsonObject> groups, long generation)
    {
        if (groups.Count > 0) return groups.Any(group => group.ContainsKey(AdminLiveStreamLimits.Standard));
        if (!Feature("policy_defaults")) return false;
        try
        {
            var defaults = (await _workspace.ReadAsync(generation, (lease, token) => _api.ReadAsync(lease, "/api/v2/admin/users/policy-defaults", token))).Body;
            return (defaults?["ungrouped"] as JsonObject)?.ContainsKey(AdminLiveStreamLimits.Standard) == true;
        }
        // IsCurrent also checks the workspace token: only a request-local timeout is optional.
        catch (Exception error) when (error is not (MonitorAuthorityRetiredException or ApiException { StatusCode: 401 or 403 }) && _workspace.IsCurrent(generation)) { return false; }
    }

    /// <summary>
    /// Create user (official <c>CreateUserForm</c>): the default-profile box over Account, Access and Limits tabs, Save and Cancel. A write that was refused
    /// can be corrected and saved again; one whose outcome is unknown cannot be sent a second time from this window.
    /// </summary>
    private async Task CreateUserAsync()
    {
        const AdminUsersOperation operation = AdminUsersOperation.CreateUser;
        const string reloadBeforeRetry = "Close this window and reload Users before trying again.";
        var generation = _generation;
        RequireGeneration(generation);
        if (_dialog != null) { _notice.Text = "Close the active editor before creating a user."; return; }
        if (_workspace.NeedsReloadReview) { _notice.Text = "Review the pending change before creating a user."; return; }
        var review = await FreshReviewAsync(generation);
        var groupsSupported = Feature("access_groups");
        if (groupsSupported)
        {
            if (!_rows.ContainsKey("groups")) await RowsAsync("groups", "/api/v2/admin/access-groups", generation);
            RequireGeneration(generation);
            if (!_rows.ContainsKey("groups")) throw new InvalidOperationException("Access-group choices failed to load. Reload before creating a user.");
        }
        if (!_rows.ContainsKey("library-choices")) await RowsAsync("library-choices", "/api/v2/libraries", generation, true);
        RequireGeneration(generation);
        if (!_rows.ContainsKey("library-choices")) throw new InvalidOperationException("Library choices failed to load. Reload before creating a user.");
        var policy = await ReadPasswordPolicyAsync(generation);
        RequireGeneration(generation);
        var liveStreams = await LiveStreamLimitsSupportedAsync(groupsSupported ? Rows("groups") : [], generation);
        RequireGeneration(generation);
        if (_dialog != null || !_workspace.IsCurrent(generation) || XamlRoot == null) return;

        var form = new AdminUsersCreateForm(new(review.Viewer.Flag("is_owner"), Feature("default_profile"), groupsSupported, Feature("profile_limits"),
            groupsSupported ? Rows("groups") : [], Rows("library-choices"), policy, liveStreams));
        var error = AlertText();
        // Wide enough to use the room a window has (the dialog is as wide as its content), at most the official sm:max-w-2xl.
        var content = new StackPanel { Spacing = 12 };
        // The scroll area is 14 px narrower than the dialog (its own padding and border): a form as wide as the dialog would be cut off at the right.
        double DialogWidth() => Math.Max(280, Math.Min(624, (XamlRoot?.Size.Width ?? 800) - 96) - 14);
        content.MinWidth = DialogWidth();
        var root = XamlRoot;
        void Resized(XamlRoot sender, XamlRootChangedEventArgs args) => content.MinWidth = DialogWidth();
        if (root != null) root.Changed += Resized;
        content.Children.Add(error); content.Children.Add(form.Content);
        var dialog = NewFormDialog(T("web.admin.users.list.createDialogTitle"),
            content, AppStrings.Get("common.save", fallback: "Save"), AppStrings.Get("common.cancel", fallback: "Cancel"));
        AutomationProperties.SetAutomationId(content, "CreateUserForm");
        _dialog = dialog; _dialogDirty = true;
        var busy = false;
        var dialogCompleted = false;
        var blocked = false;
        bool NeedsReview() => _workspace.NeedsReviewFor(null, operation);
        string ReviewMessage() => _workspace.OutcomeUnknownFor(null, operation) ? UnconfirmedWriteText(true) : reloadBeforeRetry;
        void SyncSave() => dialog.IsPrimaryButtonEnabled = ReferenceEquals(_dialog, dialog) && !busy && !blocked && !form.SaveBlocked;
        form.Changed += SyncSave;
        SyncSave();
        dialog.Closing += (_, args) => { if (busy && ReferenceEquals(_dialog, dialog)) args.Cancel = true; };
        AdminUsersDocument? result = null;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (busy || blocked || !ReferenceEquals(_dialog, dialog)) return;
            Show(error, null); form.ShowPasswordError(null);
            if (!form.HasUsername) { Show(error, AppStrings.Get("error.required", fallback: "Fill in the username.")); form.FocusUsername(); return; }
            if (!form.EmailIsValid) { Show(error, AppStrings.Get("web.auth.invalidEmail", fallback: "Enter a valid email address.")); form.FocusEmail(); return; }
            if (form.PasswordProblem() is { } passwordProblem) { form.ShowPasswordError(passwordProblem); return; }
            // A cleared or half-typed limit is not in the policy, which keeps the last valid value: saving now would send that instead.
            if (form.RevealInvalidLimit()) return;
            JsonObject body;
            try
            {
                body = form.Build();
                AdminUsersContract.Validate(AdminUsersContract.Schema("AdminAccountCreateBody"), body);
            }
            catch (ArgumentException exception) { Show(error, exception.Message); return; }
            var submittedPassword = form.PasswordValue;
            var deferral = args.GetDeferral();
            busy = true; SyncSave();
            dialog.PrimaryButtonText = T("web.admin.users.list.create.saving");
            content.IsHitTestVisible = false;
            try
            {
                if (!_workspace.IsCurrent(generation)) return;
                result = await _workspace.WriteAsync(generation, _api, review, new(operation, body));
                if (dialogCompleted || !ReferenceEquals(_dialog, dialog) || !_workspace.IsCurrent(generation)) { await result.DiscardViewAsAsync(); result = null; return; }
                busy = false;
                dialog.Hide();
            }
            catch (OperationCanceledException)
            {
                if (!_workspace.IsCurrent(generation)) { busy = false; dialog.Hide(); }
                else { blocked = NeedsReview(); Show(error, blocked ? ReviewMessage() : "The request didn't finish. Check your connection and try again."); }
            }
            catch (AdminUsersReviewRequiredException) { blocked = true; Show(error, ReviewMessage()); }
            catch (ApiException exception) when (AdminUsersApi.RefusedReadPath(exception) == null && NewPassword.FieldProblem(exception, "body.password") is { } fieldProblem)
            {
                // A policy that changed since the form opened: the server's rule goes at the field, unless the admin has already changed the password it refused.
                blocked = NeedsReview();
                if (!dialogCompleted && _workspace.IsCurrent(generation))
                {
                    if (submittedPassword == form.PasswordValue) form.ShowPasswordError(fieldProblem);
                    try { var fresh = await ReadPasswordPolicyAsync(generation); if (!dialogCompleted && _workspace.IsCurrent(generation)) form.ShowPasswordPolicy(fresh); }
                    catch (OperationCanceledException) { }
                }
            }
            catch (Exception exception)
            {
                if (_workspace.IsCurrent(generation))
                {
                    // The refusal handler hides the editor while evicting the review; let that close proceed.
                    busy = false;
                    if (HandlePreflightRefusal(generation, exception)) { blocked = true; return; }
                    blocked = NeedsReview();
                    Show(error, blocked ? ReviewMessage() : RefusalText(exception, T("web.admin.users.list.create.saveFailed")));
                }
            }
            finally
            {
                content.IsHitTestVisible = true;
                busy = false;
                if (!dialogCompleted && ReferenceEquals(_dialog, dialog)) { dialog.PrimaryButtonText = AppStrings.Get("common.save", fallback: "Save"); SyncSave(); }
                deferral.Complete();
            }
        };
        var handedOff = false;
        try
        {
            await dialog.ShowAsync();
            if (!ReferenceEquals(_dialog, dialog) || !_workspace.IsCurrent(generation)) return;
            handedOff = true;
            if (result != null) { RequireGeneration(generation); await LoadAsync(_location); }
        }
        finally
        {
            dialogCompleted = true;
            if (root != null) root.Changed -= Resized;
            if (ReferenceEquals(_dialog, dialog))
            {
                _dialog = null; _dialogDirty = false;
                if (CanPublish(generation) && NeedsReview()) RenderAt();
            }
            if (!handedOff && result != null) await result.DiscardViewAsAsync();
        }
    }
}
