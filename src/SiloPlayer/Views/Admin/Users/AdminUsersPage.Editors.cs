using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin.Users;
using Windows.ApplicationModel.DataTransfer;
using static SiloPlayer.Views.Admin.AdminUsersUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminUsersPage
{
    private void RequireGeneration(long generation)
    {
        if (!_activePage || _generation != generation || !_workspace.IsCurrent(generation)) throw new OperationCanceledException();
    }
    private async Task<AdminUserReview> FreshReviewAsync(long generation)
    {
        RequireGeneration(generation);
        var accountId = _review!.User.Text("id");
        AdminUserReview review;
        try { review = await _workspace.ReadAsync(generation, (lease, token) => _api.ReviewAsync(lease, accountId, token)); }
        catch (Exception error)
        {
            HandlePreflightRefusal(generation, error);
            throw;
        }
        RequireGeneration(generation);
        if (!AdminUsersRules.Available(review.Capabilities) && (_location.Segment(0) != null || AdminUsersRules.Available(_review?.Capabilities)))
        {
            InvalidateGeneralCapability();
            var error = new InvalidOperationException("Admin Users capability is unavailable. Reload to review current access.");
            ShowError(error);
            throw error;
        }
        return review;
    }
    private async Task<AdminUsersDocument> ReadResourceAsync(string path, long generation)
    {
        RequireGeneration(generation);
        AdminUsersDocument result;
        try { result = await _workspace.ReadAsync(generation, (lease, token) => _api.ReadAsync(lease, path, token)); }
        catch (Exception error)
        {
            HandlePreflightRefusal(generation, error);
            throw;
        }
        RequireGeneration(generation);
        return result;
    }
    private async Task CheckListCapabilityAsync(AdminUsersOperation operation, long generation)
    {
        var (key, path) = operation switch
        {
            AdminUsersOperation.CreateCode or AdminUsersOperation.UpdateCode or AdminUsersOperation.TopUpCode or AdminUsersOperation.DeleteCode
                => ("codes-capabilities", "/api/v2/admin/invite-codes/capabilities"),
            AdminUsersOperation.CreateInvitation or AdminUsersOperation.ResendInvitation or AdminUsersOperation.RevokeInvitation
                => ("invitations-capabilities", "/api/v2/admin/invitations/capabilities"),
            _ => ("", ""),
        };
        if (path.Length == 0) return;
        var capability = await ReadResourceAsync(path, generation);
        if (AdminUsersRules.Available(capability.Body)) return;
        var error = new InvalidOperationException("This list is no longer available. Reload to review current access.");
        FailedRead(key, error);
        ShowError(error);
        throw error;
    }
    private Task<PasswordPolicy> ReadPasswordPolicyAsync(long generation) =>
        _workspace.ReadAsync(generation, (lease, ct) =>
            App.Services.GetRequiredService<AuthApi>().GetPasswordPolicyAsync(lease.Context.BaseUrl, ct));

    /// <summary>Remove PIN (official <c>RemovePinDialog</c>).</summary>
    private async Task ProfilePinAsync(JsonObject row, bool remove)
    {
        if (!remove) { await SetPinAsync(row); return; }
        var generation = _generation;
        RequireGeneration(generation);
        var path = AdminUsersApi.UserPath(_review!.User.Text("id")) + "/profiles/" + AdminUsersApi.Segment(row.Text("id"));
        var full = await ReadResourceAsync(path, generation);
        var current = full.Body ?? row;
        await ConfirmAsync(new(T("web.admin.users.detail.profiles.removePinTitle", ("name", current.Text("name"))),
            T(current.Flag("is_primary") ? "web.admin.users.detail.profiles.removePinPrimary" : "web.admin.users.detail.profiles.removePinDescription"), T("web.admin.users.detail.profiles.removePin")),
            new(AdminUsersOperation.UpdateProfile, new JsonObject { ["pin"] = null }, row.Text("id"), Readbacks: [new AdminUsersReadback(path, full.Body!)]), expectedGeneration: generation);
    }

    /// <summary>Delete profile (official <c>DeleteProfileDialog</c>).</summary>
    private async Task DeleteProfileAsync(JsonObject row)
    {
        var generation = _generation;
        RequireGeneration(generation);
        var path = AdminUsersApi.UserPath(_review!.User.Text("id")) + "/profiles/" + AdminUsersApi.Segment(row.Text("id"));
        var full = await ReadResourceAsync(path, generation);
        await ConfirmAsync(new(T("web.admin.users.detail.profiles.deleteTitle", ("name", (full.Body ?? row).Text("name"))), T("web.admin.users.detail.profiles.deleteDescription"),
            T("web.admin.users.detail.profiles.deleteProfile"), Destructive: true, Irreversible: true),
            new(AdminUsersOperation.DeleteProfile, ResourceId: row.Text("id"), Readbacks: Baselines("profiles").Append(new AdminUsersReadback(path, full.Body!)).ToArray()), expectedGeneration: generation);
    }

    /// <summary>
    /// Takes the account's own request approval and limit back to the group or server default. Clearing a legacy block is the one-click "Reset to default" of the web card; the plain reset
    /// asks first, since it removes what the admin set.
    /// </summary>
    private async Task ResetQuotaAsync(bool legacyOnly)
    {
        var generation = _generation;
        RequireGeneration(generation);
        var path = "/api/v2/admin/request-users/" + AdminUsersApi.Segment(_review!.User.Text("id")) + "/limit";
        var full = await ReadResourceAsync(path, generation);
        if (!JsonNode.DeepEquals(full.Body, Document("quota"))) throw new AdminUsersReviewRequiredException();
        var body = legacyOnly ? AdminUserRequestTerms.ClearLegacy(full.Body!) : new JsonObject { ["limit_mode"] = "inherit", ["approval_mode"] = "inherit", ["max_requests"] = null, ["window_days"] = null };
        var write = new AdminUsersWrite(AdminUsersOperation.Quota, body, Readbacks: [new(path, full.Body!, full.ETag, true)]);
        if (legacyOnly) { await QuickWriteAsync(write, T("admin.native.users.confirmFailed"), generation); return; }
        await ConfirmFreshAsync(user =>
        {
            var unresolved = GroupAssignmentUnconfirmed(user.Text("id"));
            var grouped = AdminUsersGroupManagement.GroupQuotaPath(user) != null;
            return new(T("admin.native.users.quota.resetTitle", ("username", user.Text("username"))),
                T(unresolved ? "admin.native.users.quota.resetUnconfirmed" : grouped ? "admin.native.users.quota.resetGroup" : "admin.native.users.quota.resetServer"),
                T(unresolved ? "admin.native.users.quota.resetAction" : grouped ? "web.admin.users.detail.access.requests.useGroupDefault" : "web.admin.users.detail.access.requests.useServerDefault"));
        }, write, expectedGeneration: generation);
    }

    private Task CopySensitiveAsync(string value)
    {
        if (!_workspace.IsCurrent(_generation)) return Task.CompletedTask;
        var package = new DataPackage(); package.SetText(value); Clipboard.SetContent(package);
        return Task.CompletedTask;
    }
}
