using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;
using static SiloPlayer.Views.Admin.AdminUsersUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// Under an account's access group (official <c>AccessGroupManagement</c>, Silo Server #5824): who sets the group, a sign-in provider's group rules or an
/// administrator, with the link that switches between the two. A server without the feature (no plugin capability <c>group_mapping</c>) shows nothing and is
/// never asked for the account's state.
/// </summary>
public sealed partial class AdminUsersPage
{
    private const string GroupText = "web.admin.users.detail.access.groupManagement.";
    private const string GroupRecoveryText = "admin.native.users.groupManagement.";
    private sealed record GroupManagementView(AdminUserReview Review, JsonObject? State, string Provider = "", string ExpectedGroup = "",
        bool AccountValidatorUnavailable = false);
    private sealed record GroupManagementError(long Epoch, string Account, string Message, bool CapabilityRefusal = false, bool ValidatorUnavailable = false);
    private (string Id, string Name)? _assignedGroup;
    private GroupManagementView? _groupView;
    private GroupManagementError? _groupError;
    private (AdminUsersReconciliation Receipt, string Message)? _groupMismatch;
    private readonly AdminUsersGroupManagementReader _groupReader = new();

    private async Task<bool> ReadGroupManagementAsync(long generation, Task groups, bool reprobeUnsupported)
    {
        if (!CanPublish(generation) || _review is not { } review) return false;
        var account = review.User.Text("id");
        GroupManagementRead read;
        var figuresHandled = false;
        try
        {
            var result = await _workspace.ReadGroupManagementAsync(generation, _api, _groupReader, account,
                review.User.Text("role") == "admin", reprobeUnsupported);
            if (!CanPublish(generation)) return false;
            read = result.Management;
            var reviewedReceipt = false;
            if (result.Account is { } fresh)
            {
                if (!AdminUsersRules.Available(fresh.Capabilities))
                {
                    InvalidateGeneralCapability();
                    throw new InvalidOperationException("Admin Users capability is unavailable. Reload to review current access.");
                }
                _data.Review = _review = review = fresh;
                _data.ReviewedAt = Environment.TickCount64;
                AlignVisibleQueries();
                if (result.RequestDefaults != null)
                {
                    // The account-limit record can be reviewed even when effective terms and usage were withheld.
                    InstallFigure("quota", result.AccountQuotaBaseline ?? result.AccountQuota);
                    InstallFigure("request-defaults", result.RequestDefaults);
                    InstallFigure("group-quota", result.GroupQuota);
                    InstallFigure("usage", result.Usage);
                    _workspace.AcceptGroupFiguresReadback(generation, result);
                    figuresHandled = true;
                }
                if (result.Receipt is { } receipt && read.State is { } state)
                {
                    var mismatch = AdminUsersGroupManagement.OutcomeMismatch(receipt, state, fresh.User);
                    if (mismatch == null) reviewedReceipt = _workspace.AcceptGroupReadback(generation, receipt);
                    else if (_workspace.PresentGroupMismatch(generation, receipt) is { } observed)
                    {
                        _groupMismatch = (observed, T(GroupRecoveryText + mismatch));
                        reviewedReceipt = true;
                    }
                }
            }
            if (_groupError is { } error && error.Epoch == review.Epoch && error.Account == account &&
                (error.ValidatorUnavailable && (AdminUsersApi.HasStrongValidator(review.ETag) || read.Unsupported ||
                    read.Kind == GroupManagementReadKind.Ready && read.State?["provider"] is not JsonObject) || read.Kind == GroupManagementReadKind.Ready &&
                    (reprobeUnsupported && error.CapabilityRefusal || reviewedReceipt && error.Message == UnconfirmedPageText)))
                _groupError = null;
        }
        catch (Exception error) when (CanPublish(generation) && AdminUsersApi.CanRetainAfterReadFailure(error))
        {
            _data.ReviewedAt = null;
            read = new(GroupManagementReadKind.Failed);
        }
        catch (Exception error) when (CanPublish(generation) && AdminUsersApi.RefusedReadPath(error) != null)
        {
            InvalidateReview();
            throw;
        }

        _groupView = read.Kind == GroupManagementReadKind.Unavailable && !_workspace.NeedsGroupReadback(account)
            ? null : new(review, read.State, AccountValidatorUnavailable: read.Kind == GroupManagementReadKind.AccountValidatorUnavailable);
        if (_loading) QueueReadRender(generation);
        var assignedId = review.User.Text("access_group_id");
        var assigned = review.User.Text("role") != "admin" && !GroupAssignmentUnconfirmed(account) ? ResolveGroupNameAsync(assignedId) : Task.FromResult("");
        if (read.State?["provider"] is JsonObject provider && review.User.Text("role") != "admin")
        {
            var providerLabel = _workspace.ReadAsync(generation, (lease, token) =>
                _api.ReadProviderLabelAsync(lease, provider.Text("installation_id"), provider.Text("plugin_id"), token));
            var expectedId = provider.Text("expected_access_group_id");
            var expected = read.State.Flag("pinned") || !provider.Flag("managed") || provider.Text("reason") == "source_changed" ? Task.FromResult("") :
                expectedId == assignedId ? assigned : ResolveGroupNameAsync(expectedId);
            await Task.WhenAll(providerLabel, expected, assigned);
            if (CanPublish(generation)) _groupView = new(review, read.State, providerLabel.Result, expected.Result);
        }
        var assignedName = await assigned;
        if (CanPublish(generation)) _assignedGroup = (assignedId, assignedName);
        return figuresHandled;

        void InstallFigure(string key, GroupManagementFigureRead? figure)
        {
            EvictRead(_data, key);
            _loadErrors.Remove(key);
            if (figure == null) return;
            if (figure.Document?.Body is not { } body)
            {
                _loadErrors[key] = T(GroupRecoveryText + "figuresLoadFailed");
                return;
            }
            _data.Scopes[key] = new(figure.Path);
            _data.Fresh[key] = Environment.TickCount64;
            _documents[key] = body;
            AcceptReloadReadback(generation, figure.Path);
        }

        async Task<string> ResolveGroupNameAsync(string id)
        {
            if (id.Length == 0) return "";
            await groups;
            if (!CanPublish(generation)) return "";
            var name = Rows("groups").FirstOrDefault(group => group.Text("id") == id).Text("name");
            return !string.IsNullOrWhiteSpace(name) ? name : await _workspace.ReadAsync(generation,
                (lease, token) => _api.ReadGroupNameAsync(lease, id, token));
        }
    }

    private bool GroupAssignmentUnconfirmed(string account) =>
        _workspace.ReceiptReview(account, AdminUsersOperation.SetGroupManagement) is { } receipt &&
        !ReferenceEquals(receipt, _groupMismatch?.Receipt);

    private string AssignedAccessGroup(JsonObject user)
    {
        if (GroupAssignmentUnconfirmed(user.Text("id"))) return T(GroupRecoveryText + "assignmentUnconfirmed");
        if (user.Text("role") == "admin") return T("web.admin.users.list.adminGroupNone");
        var id = user.Text("access_group_id");
        if (id.Length == 0) return T("web.admin.users.detail.access.library.noGroup");
        var name = _assignedGroup is { } assigned && assigned.Id == id ? assigned.Name :
            Rows("groups").FirstOrDefault(group => group.Text("id") == id).Text("name");
        return AdminNameText.SingleLine(string.IsNullOrWhiteSpace(name) ? id : name);
    }

    private async Task RetryGroupManagementAsync(bool refreshAccount = false)
    {
        var generation = _generation;
        RequireGeneration(generation);
        if (refreshAccount || _location.Segment(0) is { } account &&
            (_workspace.NeedsGroupReadback(account) || _workspace.NeedsGroupFiguresRefresh(account)))
        {
            await LoadUsersLocationAsync(_location, force: true, reprobeGroupSupport: true);
            return;
        }
        await ReadGroupManagementAsync(generation, Task.CompletedTask, reprobeUnsupported: true);
        RequireGeneration(generation);
        RenderAt();
    }

    /// <summary>The block under the Access group value. A write refusal is independent of the optional provider state.</summary>
    private FrameworkElement? GroupManagementBlock(bool manageable)
    {
        if (_review is not { } review || _workspace.EpochOf(_generation) != review.Epoch) return null;
        var account = review.User.Text("id");
        var view = _groupView is { } candidate && candidate.Review.Epoch == review.Epoch && candidate.Review.User.Text("id") == account &&
            candidate.Review.User.Text("access_group_id") == review.User.Text("access_group_id") ? candidate : null;
        var error = _groupError is { } failure && failure.Epoch == review.Epoch && failure.Account == account ? failure : null;
        var stack = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        AutomationProperties.SetAutomationId(stack, "UsersAccessGroupManagement");
        TextBlock Line(string text, bool isError = false)
        {
            var line = Text(text, 12, !isError);
            line.TextAlignment = TextAlignment.Right; line.HorizontalAlignment = HorizontalAlignment.Right; line.TextWrapping = TextWrapping.Wrap;
            line.TextReadingOrder = TextReadingOrder.UseFlowDirection; line.MaxWidth = _phone ? 240 : 420;
            if (isError) line.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive);
            return line;
        }
        Button Link(string text, Func<Task> run, bool enabled = true)
        {
            var label = Text(text, 12); label.TextWrapping = TextWrapping.Wrap; label.TextAlignment = TextAlignment.Right;
            var button = AdminMonitorUi.LinkButton(label, text, AdminMonitorUi.Primary);
            button.HorizontalAlignment = HorizontalAlignment.Right; button.MinHeight = 0; button.MaxWidth = _phone ? 240 : 420;
            return Wire(button, run, enabled);
        }
        var pending = _workspace.ReceiptReview(account, AdminUsersOperation.SetGroupManagement);
        var validatorUnavailable = manageable && pending == null && view?.State?["provider"] is JsonObject &&
            (error?.ValidatorUnavailable == true || !AdminUsersApi.HasStrongValidator(review.ETag));
        var mismatch = _groupMismatch is { } observed && ReferenceEquals(pending, observed.Receipt) ? observed.Message : null;
        if ((pending == null || mismatch != null) && view?.State is { } state && state["provider"] is JsonObject provider)
        {
            var name = AdminNameText.SingleLine(view.Provider.Length > 0 ? view.Provider : provider.Text("plugin_id"));
            var expected = view.ExpectedGroup.Length > 0 ? view.ExpectedGroup : provider.Text("expected_access_group_id");
            expected = string.IsNullOrWhiteSpace(expected) ? T(GroupText + "groupUnavailable") : AdminNameText.SingleLine(expected);
            var pinned = state.Flag("pinned");
            stack.Children.Add(Line(T(AdminUsersGroupManagement.StatusKey(pinned, provider.Flag("managed"), provider.Text("reason")), ("provider", name), ("group", expected))));
            if (state.Flag("pending")) stack.Children.Add(Line(T(GroupText + "pending")));
            if (manageable && pending == null && !validatorUnavailable)
            {
                if (!pinned) stack.Children.Add(Line(T(GroupRecoveryText + "pinScope")));
                stack.Children.Add(Link(pinned ? T(GroupText + "unpin", ("provider", name)) : T(GroupText + "pin"),
                    () => SetGroupPinnedAsync(review, state), enabled: !_workspace.NeedsReloadReview));
            }
        }
        else if (!validatorUnavailable && mismatch == null && (view is { State: null } || pending != null && !_loadingLocation))
        {
            var unavailable = pending?.GroupReadUnavailable == true;
            var message = view?.AccountValidatorUnavailable == true ? GroupRecoveryText + "accountValidatorUnavailable" :
                unavailable ? GroupRecoveryText + "recoveryUnavailable" : GroupText + "loadFailed";
            stack.Children.Add(Line(T(message), isError: true));
            stack.Children.Add(Link(T(GroupText + "retry"), () => RetryGroupManagementAsync()));
            if (unavailable && pending is { GroupEditsVerified: false })
                stack.Children.Add(Link(T(GroupRecoveryText + "verify"), () => ConfirmSeparateVerificationAsync(pending)));
        }
        if (mismatch != null && pending != null)
        {
            stack.Children.Add(Line(mismatch, isError: true));
            var generation = _generation;
            stack.Children.Add(Link(T(GroupRecoveryText + "acknowledgeReadback"), () =>
            {
                if (_workspace.AcceptGroupReadback(generation, pending)) _groupMismatch = null;
                RenderAt();
                return Task.CompletedTask;
            }));
        }
        if (validatorUnavailable)
        {
            stack.Children.Add(Line(T(GroupRecoveryText + "accountValidatorRequired"), isError: true));
            stack.Children.Add(Link(T(GroupText + "retry"), () => RetryGroupManagementAsync(refreshAccount: true)));
        }
        else if (error is { ValidatorUnavailable: false }) stack.Children.Add(Line(error.Message, isError: true));
        return stack.Children.Count == 0 ? null : stack;
    }

    /// <summary>Bind the guarded write to the account and provider state behind the visible link. Never rebase the choice after a click.</summary>
    private async Task SetGroupPinnedAsync(AdminUserReview review, JsonObject state)
    {
        var generation = _generation;
        RequireGeneration(generation);
        const AdminUsersOperation operation = AdminUsersOperation.SetGroupManagement;
        if (!ReferenceEquals(state, _groupView?.State) || FormBlocked(operation)) return;
        var account = review.User.Text("id");
        _groupError = null;
        string? error = null;
        var capabilityRefusal = false;
        try
        {
            var result = await _workspace.WriteAsync(generation, _api, review, new(operation, AdminUsersGroupManagement.Body(!state.Flag("pinned")),
                Readbacks: [new(AdminUsersGroupManagement.Path(account), state)]));
            await result.DiscardViewAsAsync();
        }
        catch (OperationCanceledException) when (_workspace.IsCurrent(generation))
        {
            error = _workspace.OutcomeUnknownFor(account, operation) ? UnconfirmedPageText : T("admin.native.users.requestUnfinished");
        }
        catch (AdminUsersAccountValidatorUnavailableException) when (CanPublish(generation))
        {
            _data.ReviewedAt = null; // The previously displayed strong tag must not re-enable the action on a cached tab revisit.
            _groupError = new(review.Epoch, account, T(GroupRecoveryText + "accountValidatorRequired"), ValidatorUnavailable: true);
            RenderAt();
            return;
        }
        catch (Exception exception) when (_workspace.IsCurrent(generation))
        {
            if (AdminUsersApi.RefusedReadPath(exception) == AdminUsersGroupManagement.CapabilitiesPath)
            {
                _groupReader.MarkUnsupported(review.Epoch);
                capabilityRefusal = true;
                error = exception.Message;
            }
            else
            {
                if (HandlePreflightRefusal(generation, exception)) return;
                error = _workspace.OutcomeUnknownFor(account, operation) ? UnconfirmedPageText : exception switch
                {
                    AdminUsersReviewRequiredException => T(GroupText + "changed"),
                    _ => RefusalText(exception, T(GroupText + "failed")),
                };
            }
        }
        RequireGeneration(generation);
        if (error != null) _groupError = new(review.Epoch, account, error, capabilityRefusal);
        await LoadUsersLocationAsync(_location, force: true, reprobeGroupSupport: false);
    }
}
