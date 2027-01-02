using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;

namespace SiloPlayer.Core.Api;

public sealed record AdminUsersDocument(JsonObject? Body, string? ETag)
{
    internal Func<string, Task>? RevokeViewAs { get; init; }

    /// <summary>The session the server opened to view the account with, or null on any other document.</summary>
    public SiloPlayer.Core.Models.Auth.LoginResponse? ViewAsSession() =>
        RevokeViewAs == null || Body == null ? null : SiloApiClient.ReadViewAsSession(Body);
    public Task DiscardViewAsAsync()
    {
        if (RevokeViewAs == null || Body == null) return Task.CompletedTask;
        var access = Body.Text("access_token");
        Body.Remove("access_token"); Body.Remove("refresh_token");
        return access.Length == 0 ? Task.CompletedTask : RevokeViewAs(access);
    }
}
public sealed record AdminUsersCollectionPage(IReadOnlyList<JsonObject> Items, string? NextCursor, JsonObject Envelope);
public sealed record AdminUserReview(JsonObject User, JsonObject Viewer, JsonObject Capabilities, string? ETag, long Epoch);
public sealed record AdminUsersReadback(string Path, JsonObject Body, string? ETag = null, bool Strong = false);
public enum AdminUsersOperation
{
    CreateUser, UpdateAccount, UpdatePolicy, DeleteAccount, ViewAs, Transfer, ResetLink, ResetEmail,
    CreateProfile, UpdateProfile, DeleteProfile, LinkIdentity, UnlinkIdentity, RevokeSession, RevokeSessions,
    Quota, SetSetting, ResetSetting, SaveSections, ResetSections, CreateInvitation, ResendInvitation,
    RevokeInvitation, CreateCode, UpdateCode, TopUpCode, DeleteCode, SetGroupManagement,
    CreateSignInLink, RemoveAppDevice, RemovePersonKey, DenyAppDevice, WithdrawDeviceApproval,
    ClearProfileSetOverride, ClearHiddenProfile, DismissSettledProfileEdit, ChooseAlwaysOn
}
public sealed record AdminUsersWrite(AdminUsersOperation Operation, JsonObject? Body = null, string? ResourceId = null,
    AdminUserSettingIdentity? Identity = null, string? SettingKey = null, IReadOnlyList<AdminUsersReadback>? Readbacks = null);
public sealed class AdminUsersReviewRequiredException() : InvalidOperationException("This data changed or the write outcome is unknown. Reload locally, review the current values, and explicitly choose the action again. Nothing was replayed.");

public sealed partial class AdminUsersApi(SiloApiClient client)
{
    public Task<bool> AppDevicesSignBackInAsync(MonitorAuthorityLease lease, CancellationToken ct)
        => AppDeviceReturn.AvailableAsync(client, lease, ct);

    public const int MaxRows = 1000;
    public static string Segment(string value) => string.IsNullOrWhiteSpace(value) || value is "." or ".." || value.Length > 256
        ? throw new ArgumentException("A complete resource identity is required.") : Uri.EscapeDataString(value);
    public static string UserPath(string id) => "/api/v2/admin/users/" + Segment(id);
    private static readonly object RefusedPathKey = new();
    public static string? RefusedReadPath(Exception error) => error.Data[RefusedPathKey] as string;
    public static bool CanRetainAfterReadFailure(Exception error) => error switch
    {
        ApiException api => RetryableReadStatus(api.StatusCode),
        HttpRequestException { StatusCode: { } status } => RetryableReadStatus((int)status),
        HttpRequestException or TimeoutException or OperationCanceledException => true,
        _ => false,
    };
    internal static bool RetryableReadStatus(int status) => status is 408 or 429 or 500 or 502 or 503 or 504;

    private static void RequireCapability(bool available, string path)
    {
        if (available) return;
        var error = new InvalidOperationException("This capability is no longer available. Reload before making another change.");
        error.Data[RefusedPathKey] = path;
        throw error;
    }

    public Task<AdminUsersDocument> ReadAsync(MonitorAuthorityLease lease, string path, CancellationToken ct = default) => ReadCoreAsync(lease, path, ct);
    private async Task<AdminUsersDocument> ReadCoreAsync(MonitorAuthorityLease lease, string path, CancellationToken ct)
    {
        try
        {
            var response = await client.AdminUsersSendAsync(lease, HttpMethod.Get, path, ct: ct).ConfigureAwait(false);
            if (response.Body == null) throw new InvalidDataException("Empty U1 read response.");
            return response;
        }
        catch (Exception error) when (!CanRetainAfterReadFailure(error))
        {
            error.Data[RefusedPathKey] = path;
            throw;
        }
    }
    /// <summary>
    /// Whether this server can say who sets an account's access group. A server that predates the feature answers 404 (or leaves the field out): that is a plain
    /// no, never a failure. Any other failure is thrown so the caller can leave the answer unknown and ask again later.
    /// </summary>
    public async Task<bool> ReadGroupManagementSupportAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        try
        {
            var response = await client.AdminUsersSendAsync(lease, HttpMethod.Get, AdminUsersGroupManagement.CapabilitiesPath, ct: ct).ConfigureAwait(false);
            return AdminUsersGroupManagement.Supported(response.Body);
        }
        catch (ApiException error) when (error.StatusCode == 404) { return false; }
    }
    public async Task<JsonObject> ReadGroupManagementAsync(MonitorAuthorityLease lease, string accountId, CancellationToken ct = default)
    {
        var response = await client.AdminUsersSendAsync(lease, HttpMethod.Get, AdminUsersGroupManagement.Path(accountId), ct: ct).ConfigureAwait(false);
        return AdminUsersGroupManagement.Valid(response.Body) ? response.Body! : throw new InvalidDataException("Invalid access group management read.");
    }
    /// <summary>The label of one installed sign-in provider; without a readable installation list it is the plugin id, as in the official page.</summary>
    public async Task<string> ReadProviderLabelAsync(MonitorAuthorityLease lease, string installationId, string pluginId, CancellationToken ct = default)
    {
        try
        {
            string? cursor = null;
            for (var page = 0; page < 5; page++)
            {
                var read = await PageAsync(lease, "/api/v2/admin/plugins/installations", 200, cursor, ct: ct).ConfigureAwait(false);
                if (read.Items.FirstOrDefault(item => item.Text("id") == installationId) is { } installation) return AdminUsersGroupManagement.ProviderLabel(installation, pluginId);
                if (read.NextCursor == null) break;
                cursor = read.NextCursor;
            }
        }
        catch (Exception error) when (error is not OperationCanceledException && lease.IsCurrent) { }
        return pluginId;
    }
    public async Task<AdminUsersCollectionPage> PageAsync(MonitorAuthorityLease lease, string path, int limit = 100, string? cursor = null,
        bool unpaged = false, CancellationToken ct = default)
    {
        limit = AdminPaging.ClampLimit(limit, 200);
        var response = await ReadAsync(lease, unpaged ? path : AdminPaging.WithPage(path, limit, cursor), ct).ConfigureAwait(false);
        var body = response.Body!;
        if (body["items"] is not JsonArray items || items.Count > (unpaged ? MaxRows : limit) || items.Any(item => item is not JsonObject))
            throw new InvalidDataException("Invalid or oversized U1 collection.");
        string? next = null;
        if (body["page"] is JsonObject page)
        {
            if (page["has_more"] is not JsonValue hasMore || !hasMore.TryGetValue<bool>(out var more)) throw new InvalidDataException("Missing continuation state.");
            var token = page.Text("next_cursor");
            if (more)
            {
                if (unpaged || items.Count == 0 || !AdminPaging.IsValidCursor(token) || token == cursor) throw new InvalidDataException("Invalid continuation.");
                next = token;
            }
            else if (token.Length != 0) throw new InvalidDataException("Unexpected continuation.");
        }
        else if (!unpaged) throw new InvalidDataException("Missing page state.");
        return new(items.Cast<JsonObject>().Select(item => item.Copy()).ToArray(), next, body);
    }
    public static int DirectoryPageSize => AdminWalkLimits.AccountDirectory.PageSize;

    // Search, sorting and group selection all need the same complete directory.
    // Keep the read under one authority. Never publish a prefix as the whole list.
    public async Task<IReadOnlyList<JsonObject>> DirectoryAsync(MonitorAuthorityLease lease, string path, CancellationToken ct = default)
    {
        var groups = path == "/api/v2/admin/access-groups";
        var result = await AdminCollectionWalk.ReadAsync<JsonObject>(lease, new(path),
            AdminWalkLimits.AccountDirectory, async (cursor, limit, token) =>
            {
                var page = await PageAsync(lease, path, limit, cursor, ct: token).ConfigureAwait(false);
                return new ApiCollectionPage<JsonObject>
                {
                    Items = groups ? page.Items.ToList() : page.Items.Select(DirectoryRow).ToList(),
                    Page = new() { HasMore = page.NextCursor != null, NextCursor = page.NextCursor }
                };
            }, row => row.Text("id"), ct).ConfigureAwait(false);
        if (!result.IsComplete) throw new InvalidDataException("The account directory exceeded its safety limit.");
        return groups ? result.Items.OrderBy(row => row.Text("name"), StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.Text("id"), StringComparer.Ordinal).ToArray() : result.Items;
    }

    // Do not retain every account's policy, permissions and library list for local search.
    // Detail and actions always read the selected account again.
    private static JsonObject DirectoryRow(JsonObject user)
    {
        var row = new JsonObject();
        foreach (var key in DirectoryFields) row[key] = user[key]?.DeepClone();
        return row;
    }

    private static readonly string[] DirectoryFields =
        ["id", "username", "email", "role", "is_owner", "enabled", "access_group_id", "created_at", "last_active_at"];

    public async Task<AdminUserReview> ReviewAsync(MonitorAuthorityLease lease, string? id, CancellationToken ct = default)
    {
        var viewerPath = UserPath(lease.AccountId);
        var targetPath = id == null ? viewerPath : UserPath(id);
        var capabilitiesRead = ReadAsync(lease, "/api/v2/admin/users/capabilities", ct);
        var viewerRead = ReadAsync(lease, viewerPath, ct);
        var targetRead = targetPath == viewerPath ? viewerRead : ReadAsync(lease, targetPath, ct);
        var reads = Task.WhenAll(capabilitiesRead, viewerRead, targetRead);
        try { await reads.ConfigureAwait(false); }
        catch
        {
            // One failed sibling must not mask an authoritative refusal from another.
            var errors = reads.Exception?.InnerExceptions;
            var refusal = errors?.FirstOrDefault(error => error is ApiException { StatusCode: 401 or 403 }) ??
                errors?.FirstOrDefault(error => !CanRetainAfterReadFailure(error));
            if (refusal != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(refusal);
            if (capabilitiesRead.IsCompletedSuccessfully) RequireCapability(AdminUsersRules.Available(capabilitiesRead.Result.Body), "/api/v2/admin/users/capabilities");
            throw;
        }
        var caps = (await capabilitiesRead.ConfigureAwait(false)).Body!;
        var viewer = (await viewerRead.ConfigureAwait(false)).Body!;
        if (viewer.Text("id") != lease.AccountId) throw InvalidReview("The viewer identity did not match.", viewerPath);
        var target = await targetRead.ConfigureAwait(false);
        if (target.Body!.Text("id") != (id ?? lease.AccountId)) throw InvalidReview("The target account identity did not match.", targetPath);
        if (target.Body["effective_policy"] is JsonObject policy &&
            (policy["permissions"] is JsonArray permissions && permissions.Any(item => item != null && !IsString(item)) ||
             policy["max_playback_quality"] is { } quality && !IsString(quality)))
            throw InvalidReview("The account policy has an invalid permissions or playback-quality value.", targetPath);
        return new(target.Body!, viewer, caps, id == null ? null : target.ETag, lease.Epoch);

        static bool IsString(JsonNode value) => value is JsonValue scalar && scalar.TryGetValue<string>(out _);
        static InvalidDataException InvalidReview(string message, string path)
        {
            var error = new InvalidDataException(message);
            error.Data[RefusedPathKey] = path;
            return error;
        }
    }
    public async Task<AdminUsersDocument> WriteAsync(MonitorAuthorityLease lease, AdminUserReview reviewed, AdminUsersWrite write, CancellationToken ct = default, Action? writeAttempted = null)
    {
        lease.ThrowIfRetired();
        if (reviewed.Epoch != lease.Epoch || reviewed.Viewer.Text("id") != lease.AccountId) throw new MonitorAuthorityRetiredException();
        var fresh = await ReviewAsync(lease, reviewed.User.Text("id"), ct).ConfigureAwait(false);
        var operation = write.Operation;
        var invitation = operation is AdminUsersOperation.CreateInvitation or AdminUsersOperation.ResendInvitation or AdminUsersOperation.RevokeInvitation;
        var code = operation is AdminUsersOperation.CreateCode or AdminUsersOperation.UpdateCode or AdminUsersOperation.TopUpCode or AdminUsersOperation.DeleteCode;
        if (!invitation && !code) RequireCapability(AdminUsersRules.Available(fresh.Capabilities), "/api/v2/admin/users/capabilities");
        if (fresh.ETag != reviewed.ETag || !JsonNode.DeepEquals(fresh.User, reviewed.User)) throw new AdminUsersReviewRequiredException();
        var owner = fresh.Viewer.Flag("is_owner");
        var target = fresh.User;
        var manage = AdminUsersRules.CanManage(target, lease.AccountId, owner);
        var policy = AdminUsersRules.CanChangePolicy(target, lease.AccountId, owner);
        var root = UserPath(target.Text("id"));
        var body = write.Body?.Copy();
        string? tag = null;
        var path = root;
        var method = HttpMethod.Post;
        void Require(bool allowed) { if (!allowed) throw new InvalidOperationException("This exact action is not permitted by the current owner, identity or capability."); }
        void Feature(string feature) => Require(AdminUsersRules.Feature(fresh.Capabilities, feature));
        void Validate(string schema) => AdminUsersContract.Validate(AdminUsersContract.Schema(schema), body ?? new JsonObject());
        async Task<JsonObject> Capability(string resource) => (await ReadAsync(lease, resource, ct).ConfigureAwait(false)).Body!;
        if (operation is AdminUsersOperation.UpdateAccount or AdminUsersOperation.UpdatePolicy or AdminUsersOperation.DeleteAccount)
        {
            Feature("guarded_configuration"); Require(manage); tag = AdminValidators.RequireStrong(fresh.ETag);
        }
        await GuardNestedWriteAsync(lease, fresh, write, body, ct).ConfigureAwait(false);
        switch (operation)
        {
            case AdminUsersOperation.CreateUser:
                path = "/api/v2/admin/users"; Validate("AdminAccountCreateBody");
                Require(body!.Text("role") != "admin" || owner);
                if (body.Flag("create_default_profile")) Feature("default_profile");
                break;
            case AdminUsersOperation.UpdateAccount:
            case AdminUsersOperation.UpdatePolicy:
                method = HttpMethod.Put; Validate("AdminAccountUpdateBody");
                var policyFields = new[] { "access_group_id", "permissions", "library_ids", "max_profiles", "max_streams", "conditional_live_streams", "reserved_live_streams", "live_stream_priority", "max_transcodes", "max_playback_quality", "max_remote_stream_bitrate_kbps", "max_local_stream_bitrate_kbps", "transcode_allowed", "audio_transcode_allowed", "download_allowed", "download_transcode_allowed", "requests_allowed" };
                if (operation == AdminUsersOperation.UpdatePolicy || policyFields.Any(key => body!.ContainsKey(key))) Require(policy);
                if (body!.ContainsKey("role")) Require(owner && !target.Flag("is_owner"));
                if ((target.Flag("is_owner") || target.Text("id") == lease.AccountId) && body.ContainsKey("enabled")) Require(body.Flag("enabled"));
                if (body.Text("role") == "admin") body["access_group_id"] = null;
                if (body.ContainsKey("password") && target.Text("id") == lease.AccountId && !target.Flag("password_login")) Require(owner);
                if (body.ContainsKey("break_glass")) Require(owner && AdminUsersRules.Feature(await Capability("/api/v2/auth/external-sign-in/capabilities"), "break_glass") && target.Text("role") == "admin");
                break;
            case AdminUsersOperation.DeleteAccount:
                Require(!target.Flag("is_owner") && target.Text("id") != lease.AccountId); method = HttpMethod.Delete; break;
            case AdminUsersOperation.ViewAs:
                Require(AdminUsersRules.CanViewAs(target, lease.AccountId, owner)); path += "/impersonate"; break;
            case AdminUsersOperation.Transfer:
                Feature("ownership_transfer"); Require(AdminUsersRules.CanTransfer(target, lease.AccountId, owner)); path += "/transfer-ownership"; break;
            case AdminUsersOperation.ResetLink:
            case AdminUsersOperation.ResetEmail:
                Require(manage && target.Flag("password_login")); Feature(operation == AdminUsersOperation.ResetLink ? "password_reset_link" : "password_reset_email");
                path += "/password-reset"; body = new JsonObject { ["delivery"] = operation == AdminUsersOperation.ResetLink ? "link" : "email" }; break;
            case AdminUsersOperation.CreateSignInLink:
                Require(manage && target.Flag("enabled") && target.Flag("local_password_allowed"));
                Feature("sign_in_links");
                var sendEmail = body.Flag("send_email");
                if (sendEmail) { Feature("sign_in_link_email"); Require(target.Text("email").Length > 0); }
                path += "/sign-in-links"; body = new JsonObject { ["send_email"] = sendEmail }; break;
            case AdminUsersOperation.RemoveAppDevice:
            case AdminUsersOperation.RemovePersonKey:
            case AdminUsersOperation.DenyAppDevice:
            case AdminUsersOperation.WithdrawDeviceApproval:
                Require(manage); Feature("app_keys");
                var keyList = root + (operation == AdminUsersOperation.WithdrawDeviceApproval ? "/device-preapprovals" : "/keys");
                Require(write.Readbacks?.Any(entry => entry.Path == keyList) == true);
                method = HttpMethod.Delete;
                if (operation == AdminUsersOperation.RemovePersonKey) path += "/keys/person";
                else
                {
                    Require(Guid.TryParseExact(write.ResourceId, "D", out _));
                    var keyId = Segment(write.ResourceId!);
                    if (operation == AdminUsersOperation.WithdrawDeviceApproval) path += "/device-preapprovals/" + keyId;
                    else if (operation == AdminUsersOperation.RemoveAppDevice) path += "/keys/devices/" + keyId;
                    else { method = HttpMethod.Post; path += "/keys/pending/" + keyId + "/deny"; body = new JsonObject(); }
                }
                break;
            case AdminUsersOperation.ClearProfileSetOverride:
            case AdminUsersOperation.ClearHiddenProfile:
            case AdminUsersOperation.DismissSettledProfileEdit:
                Require(AdminUsersRules.CanManageProfiles(target, lease.AccountId, owner)); Feature("profile_set_edits");
                var edits = write.Readbacks?.SingleOrDefault(entry => entry.Path == root + "/profile-set/edits");
                Require(edits != null);
                method = HttpMethod.Delete;
                if (operation == AdminUsersOperation.ClearHiddenProfile)
                {
                    Require(Guid.TryParseExact(write.ResourceId, "D", out _));
                    path += "/profile-set/hidden/" + Segment(write.ResourceId!);
                }
                else
                {
                    var field = Segment(write.SettingKey!);
                    var profilePath = "/profiles/" + Segment(write.ResourceId!);
                    if (operation == AdminUsersOperation.DismissSettledProfileEdit) path += profilePath + "/settled-edits/" + field;
                    else
                    {
                        var record = (edits!.Body["edits"] as JsonArray ?? []).OfType<JsonObject>().SingleOrDefault(entry =>
                            entry.Text("kind") == "override" && entry.Text("profile_id") == write.ResourceId && entry.Text("field") == write.SettingKey);
                        Require(record != null && field != "pin");
                        tag = AdminValidators.RequireStrong(record.Text("etag"));
                        method = HttpMethod.Patch;
                        path += profilePath + "/overrides/" + field;
                        body = new JsonObject { ["state"] = "cleared" };
                    }
                }
                break;
            case AdminUsersOperation.CreateProfile:
            case AdminUsersOperation.UpdateProfile:
            case AdminUsersOperation.DeleteProfile:
                Feature("profile_management"); Require(AdminUsersRules.CanManageProfiles(target, lease.AccountId, owner)); path += "/profiles";
                if (operation != AdminUsersOperation.CreateProfile)
                {
                    path += "/" + Segment(write.ResourceId!);
                    Require(write.Readbacks?.Any(readback => readback.Path == path && readback.Body.Text("id") == write.ResourceId) == true);
                    var profile = write.Readbacks!.First(readback => readback.Path == path).Body;
                    if (operation == AdminUsersOperation.DeleteProfile) { Require(!profile.Flag("is_primary")); method = HttpMethod.Delete; }
                    else
                    {
                        if (profile.Text("sync_id").Length > 0) Require(body?.ContainsKey("pin") != true);
                        method = HttpMethod.Patch; Validate("ProfileUpdate"); AdminUsersRules.ValidateProfile(body!, profile.Flag("is_primary"));
                    }
                }
                else { Validate("ProfileCreate"); AdminUsersRules.ValidateProfile(body!, false); }
                break;
            case AdminUsersOperation.LinkIdentity:
            case AdminUsersOperation.UnlinkIdentity:
                Require(manage);
                const string identitiesCapability = "/api/v2/auth/external-sign-in/capabilities";
                RequireCapability(AdminUsersRules.Feature(await Capability(identitiesCapability), "admin_identities"), identitiesCapability);
                path += "/identities";
                if (operation == AdminUsersOperation.LinkIdentity) Validate("AdminUserIdentityCreateInputBody");
                else { path += "/" + Segment(write.ResourceId!); method = HttpMethod.Delete; }
                break;
            case AdminUsersOperation.RevokeSession:
            case AdminUsersOperation.RevokeSessions:
                Feature("login_sessions"); Require(manage);
                const string sessionsCapability = "/api/v2/auth/sessions/capabilities";
                RequireCapability(AdminUsersRules.Feature(await Capability(sessionsCapability), "admin_management"), sessionsCapability);
                path += "/login-sessions"; method = HttpMethod.Delete;
                if (operation == AdminUsersOperation.RevokeSession) path += "/" + Segment(write.ResourceId!);
                break;
            case AdminUsersOperation.Quota:
                Require(policy); path = "/api/v2/admin/request-users/" + Segment(target.Text("id")) + "/limit"; method = HttpMethod.Put;
                var quotaReadback = write.Readbacks?.FirstOrDefault(readback => readback.Path == path && readback.Strong);
                // An approval-only admin edit can round-trip a nullable custom quota from the guarded readback.
                if (target.Text("role") == "admin" && quotaReadback != null &&
                    new[] { "limit_mode", "max_requests", "window_days" }.All(key => JsonNode.DeepEquals(body?[key], quotaReadback.Body[key])))
                    Validate("AdminRequestLimitBody");
                else AdminUsersRules.ValidateQuota(body!);
                tag = AdminValidators.RequireStrong(quotaReadback?.ETag);
                break;
            case AdminUsersOperation.SetGroupManagement:
                Require(policy); Validate("AdminAccountGroupManagementUpdateInputBody");
                RequireCapability(AdminUsersGroupManagement.Supported(await Capability(AdminUsersGroupManagement.CapabilitiesPath)), AdminUsersGroupManagement.CapabilitiesPath);
                path = AdminUsersGroupManagement.Path(target.Text("id")); method = HttpMethod.Put; break;
            case AdminUsersOperation.SetSetting:
            case AdminUsersOperation.ResetSetting:
                Require(manage); write.Identity!.Validate(); path += "/settings/values/" + Segment(write.SettingKey!) + write.Identity.Query();
                method = operation == AdminUsersOperation.SetSetting ? HttpMethod.Put : HttpMethod.Delete;
                Require(write.Readbacks?.Any(readback => readback.Path == root + "/settings/values?limit=200") == true); break;
            case AdminUsersOperation.ChooseAlwaysOn:
                Require(manage);
                var language = body.Text("language");
                JsonObject SubtitleEntry(string key, string value)
                {
                    var entry = write.Identity!.ToRow();
                    foreach (var field in entry.Where(field => field.Value == null).ToArray()) entry.Remove(field.Key);
                    entry["key"] = key;
                    entry["value"] = value;
                    return entry;
                }
                body = new JsonObject
                {
                    ["entries"] = new JsonArray(SubtitleEntry(AdminUserSubtitlePreferences.Language, language),
                        SubtitleEntry(AdminUserSubtitlePreferences.Mode, "always")),
                };
                method = HttpMethod.Put;
                path += "/settings/values/batch";
                break;
            case AdminUsersOperation.SaveSections:
            case AdminUsersOperation.ResetSections:
                Require(manage); Feature("profile_sections"); path += "/profiles/" + Segment(write.ResourceId!) + "/sections?scope=home";
                method = operation == AdminUsersOperation.SaveSections ? HttpMethod.Put : HttpMethod.Delete;
                Require(write.Readbacks?.Any(readback => readback.Path == path) == true); break;
            default:
                if (invitation)
                {
                    const string capability = "/api/v2/admin/invitations/capabilities";
                    var caps = await Capability(capability); RequireCapability(AdminUsersRules.Available(caps), capability); path = "/api/v2/admin/invitations";
                    if (operation == AdminUsersOperation.CreateInvitation)
                    {
                        Validate("AdminInvitationCreateInputBody"); Require(body!.Text("role") != "admin" || owner);
                        Require(body.Text("delivery") != "email" || caps.Flag("email_delivery"));
                        Require(!body.Flag("create_profile") || caps.Flag("default_profile"));
                        if (body.Text("delivery") == "link") Require(!body.ContainsKey("email"));
                        if (body.Text("role") == "admin") body.Remove("access_group_id");
                    }
                    else { path += "/" + Segment(write.ResourceId!); if (operation == AdminUsersOperation.ResendInvitation) { path += "/resend"; Require(body?.Text("delivery") != "email" || caps.Flag("email_delivery")); } else method = HttpMethod.Delete; }
                }
                else if (code)
                {
                    const string capability = "/api/v2/admin/invite-codes/capabilities";
                    var caps = await Capability(capability); RequireCapability(AdminUsersRules.Available(caps), capability); path = "/api/v2/admin/invite-codes";
                    if (operation == AdminUsersOperation.CreateCode) { Require(caps.Flag("client_selected_code")); Validate("AdminInviteCodeCreateInputBody"); }
                    else { path += "/" + Segment(write.ResourceId!); if (operation == AdminUsersOperation.DeleteCode) method = HttpMethod.Delete;
                        else if (operation == AdminUsersOperation.UpdateCode) { method = HttpMethod.Put; Validate("AdminInviteCodeUpdateInputBody"); }
                        else { path += "/top-up"; Validate("AdminInviteCodeTopUpInputBody"); } }
                }
                else throw new ArgumentOutOfRangeException(nameof(write));
                break;
        }
        var readbacks = write.Readbacks ?? [];
        var settingsPath = root + "/settings/values";
        // Shortcut repair is a separate operation. Preserve any caller's strong validators as well.
        var resetReadbacks = operation == AdminUsersOperation.ResetSetting && write.SettingKey != "nav.shortcuts"
            ? readbacks.Where(row => row.Path.StartsWith(settingsPath + "?", StringComparison.Ordinal)).ToArray()
            : null;
        if (resetReadbacks?.Any(row => row.Strong) == true) resetReadbacks = null;
        foreach (var readback in readbacks)
        {
            if (resetReadbacks?.Contains(readback) == true) continue;
            var current = await ReadAsync(lease, readback.Path, ct).ConfigureAwait(false);
            if (readback.Strong) AdminValidators.RequireStrong(current.ETag);
            if ((readback.Strong && current.ETag != readback.ETag) || !MatchesReadback(write, root, readback, current.Body!)) throw new AdminUsersReviewRequiredException();
        }
        if (resetReadbacks != null)
        {
            var current = await ReadSettingValuesAsync(lease, settingsPath, ct).ConfigureAwait(false);
            var unchanged = resetReadbacks.Length == current.Count && resetReadbacks.Zip(current).All(pair =>
                pair.First.Path == pair.Second.Path && JsonNode.DeepEquals(pair.First.Body, pair.Second.Body));
            if (!unchanged)
            {
                if (!IsConfirmedSettingRemoval(write, resetReadbacks, current)) throw new AdminUsersReviewRequiredException();
                lease.ThrowIfRetired();
                ct.ThrowIfCancellationRequested();
                return new(null, null);
            }
        }
        lease.ThrowIfRetired();
        ct.ThrowIfCancellationRequested();
        AdminUsersDocument result;
        try { result = await client.AdminUsersSendAsync(lease, method, path, body, tag, ct, writeAttempted).ConfigureAwait(false); }
        catch (ApiException error) when (error.StatusCode == 404 && resetReadbacks != null)
        {
            // A missing route and an already-removed value can both return 404.
            var confirmed = false;
            try
            {
                var current = await ReadSettingValuesAsync(lease, settingsPath, ct).ConfigureAwait(false);
                confirmed = IsConfirmedSettingRemoval(write, resetReadbacks, current);
            }
            catch (Exception confirmationError) when (lease.IsCurrent && !ct.IsCancellationRequested &&
                (CanRetainAfterReadFailure(confirmationError) || confirmationError is
                    ApiException { StatusCode: not (401 or 403) } or InvalidDataException or JsonException or ArgumentException))
            {
                // A failed proof leaves the original DELETE refusal in place.
            }
            lease.ThrowIfRetired();
            ct.ThrowIfCancellationRequested();
            if (!confirmed) throw;
            var latest = await ReviewAsync(lease, target.Text("id"), ct).ConfigureAwait(false);
            if (latest.ETag != fresh.ETag || !JsonNode.DeepEquals(latest.User, target)) throw new AdminUsersReviewRequiredException();
            RequireCapability(AdminUsersRules.Available(latest.Capabilities), "/api/v2/admin/users/capabilities");
            Require(AdminUsersRules.CanManage(latest.User, lease.AccountId, latest.Viewer.Flag("is_owner")));
            await GuardNestedWriteAsync(lease, latest, write, body, ct).ConfigureAwait(false);
            lease.ThrowIfRetired();
            ct.ThrowIfCancellationRequested();
            return new(null, null);
        }
        if (write.Operation == AdminUsersOperation.Quota) client.InvalidateRequestStatus();
        try
        {
            if (operation == AdminUsersOperation.ViewAs && (result.Body?["user"] is not JsonObject user || user.Text("id") != target.Text("id") || result.Body.Text("access_token").Length == 0))
                throw new InvalidDataException("The temporary sign-in result did not identify the reviewed account. Read back/review; nothing was replayed.");
            if (operation == AdminUsersOperation.CreateSignInLink &&
                !SiloPlayer.Core.Models.Auth.AdminSignInLink.IsValid(result.Body.Text("url")))
                throw new InvalidDataException("The server returned an invalid sign-in link.");
            return result;
        }
        catch
        {
            await result.DiscardViewAsAsync().ConfigureAwait(false);
            throw;
        }
    }
}
