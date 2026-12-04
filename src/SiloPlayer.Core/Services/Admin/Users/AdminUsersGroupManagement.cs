using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Services.Admin.Users;

/// <summary>
/// Who sets an account's access group (official <c>AccessGroupManagement</c>, Silo Server #5824): an administrator who keeps it, or a linked sign-in
/// provider's group rules. Servers older than that change have neither route, so the plugin capability document says whether to ask at all.
/// </summary>
public static class AdminUsersGroupManagement
{
    public const string CapabilitiesPath = "/api/v2/admin/plugins/capabilities";
    public static string Path(string accountId) => AdminUsersApi.UserPath(accountId) + "/access-group-management";

    /// <summary>The capability document names the feature: a missing document, a missing field or <c>false</c> all mean the server does not have it.</summary>
    public static bool Supported(JsonObject? capabilities) => capabilities.Flag("group_mapping");

    public static JsonObject Body(bool pinned) => new() { ["pinned"] = pinned };

    public static string? GroupQuotaPath(JsonObject? account) => account.Text("role") != "admin" && account.Text("access_group_id") is { Length: > 0 } group
        ? "/api/v2/admin/request-groups/" + AdminUsersApi.Segment(group) + "/limit" : null;

    internal static string ProviderInstallationId(JsonObject? state) => (state?["provider"] as JsonObject).Text("installation_id");

    public static string? OutcomeMismatch(AdminUsersReconciliation receipt, JsonObject state, JsonObject account)
    {
        if (receipt.RequestedPinned != state.Flag("pinned")) return receipt.RequestedPinned == true ? "pinNotObserved" : "unpinNotObserved";
        if (receipt.RequestedPinned == true) return receipt.ReviewedGroupId != account.Text("access_group_id") ? "differentGroupPinned" : null;
        var installation = ProviderInstallationId(state);
        if (installation.Length == 0) return "unpinProviderMissing";
        if (installation != receipt.ReviewedProviderInstallationId) return "unpinProviderChanged";
        return receipt.ReviewedMappingOn && !state["provider"].Flag("managed") ? "unpinRulesOff" : null;
    }

    /// <summary>The provider can be absent, but a present provider must identify the installation and report whether it manages the group.</summary>
    public static bool Valid(JsonObject? state) =>
        state is { } && Boolean(state["pinned"]) && Boolean(state["pending"]) &&
        (state["provider"] is null || state["provider"] is JsonObject provider &&
            !string.IsNullOrWhiteSpace(provider.Text("installation_id")) && !string.IsNullOrWhiteSpace(provider.Text("plugin_id")) && Boolean(provider["managed"]));

    private static bool Boolean(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out _);

    internal static bool MatchesReviewedControl(JsonObject reviewed, JsonObject current) =>
        Valid(current) && reviewed.Flag("pinned") == current.Flag("pinned") && reviewed.Flag("pending") == current.Flag("pending") &&
        (reviewed["provider"] is null && current["provider"] is null || reviewed["provider"] is JsonObject before && current["provider"] is JsonObject after &&
        before.Text("installation_id") == after.Text("installation_id") && before.Text("plugin_id") == after.Text("plugin_id") &&
        before.Flag("managed") == after.Flag("managed") && before.Text("mapping_state") == after.Text("mapping_state") &&
        before.Text("reason") == after.Text("reason") && before.Text("expected_access_group_id") == after.Text("expected_access_group_id"));

    /// <summary>Official <c>statusText</c>: pinned first, then rules off, then the reason the rules gave.</summary>
    public static string StatusKey(bool pinned, bool managed, string reason)
    {
        const string prefix = "web.admin.users.detail.access.groupManagement.";
        if (pinned) return prefix + "pinned";
        if (!managed) return prefix + "mappingOff";
        return prefix + (reason switch { "rule" => "managedByRule", "source_changed" => "sourceChanged", _ => "managedFallback" });
    }

    /// <summary>Official <c>authProviderLabel</c> over one installation: the saved display_name, the capability's declared one, its name, the installation's presented name, the plugin id.</summary>
    public static string ProviderLabel(JsonObject? installation, string pluginId)
    {
        if (installation == null) return pluginId;
        static string? Trimmed(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
        var saved = (installation["global_configs"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(entry => entry.Text("key") == "display_name")?["value"]?["value"];
        if (Trimmed(saved) is { } label) return label;
        var capability = (installation["capabilities"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(entry => entry.Text("type") == "auth_provider.v1");
        return Trimmed((capability?["metadata"] as JsonObject)?["display_name"]) ?? Trimmed(capability?["display_name"]) ??
            Trimmed((installation["presentation"] as JsonObject)?["display_name"]) ?? pluginId;
    }
}

public enum GroupManagementReadKind { Unavailable, Failed, Ready, AccountValidatorUnavailable }

/// <summary>One read of an account's group management: <see cref="Unavailable"/> shows nothing, <see cref="Failed"/> shows the error line with its retry.</summary>
public sealed record GroupManagementRead(GroupManagementReadKind Kind, JsonObject? State = null, bool Unsupported = false);

/// <summary>
/// Cache the feature probe per sign-in. An explicit reload can recheck a negative, and a definitive write preflight refusal supersedes a cached positive.
/// A transient capability failure leaves the answer unknown.
/// </summary>
public sealed class AdminUsersGroupManagementReader
{
    private sealed record Capability(long Epoch, bool Supported);
    private Capability? _capability;

    public void MarkUnsupported(long epoch) => _capability = new(epoch, false);

    public async Task<GroupManagementRead> ReadAsync(AdminUsersApi api, MonitorAuthorityLease lease, string accountId, CancellationToken ct = default,
        bool reprobeUnsupported = false)
    {
        var capability = _capability;
        if (capability == null || capability.Epoch != lease.Epoch || reprobeUnsupported && !capability.Supported)
        {
            try
            {
                var supported = await api.ReadGroupManagementSupportAsync(lease, ct).ConfigureAwait(false);
                lease.ThrowIfRetired();
                ct.ThrowIfCancellationRequested();
                _capability = capability = new(lease.Epoch, supported);
            }
            catch (Exception) when (lease.IsCurrent && !ct.IsCancellationRequested) { return new(GroupManagementReadKind.Unavailable); }
        }
        if (!capability.Supported) return new(GroupManagementReadKind.Unavailable, Unsupported: true);
        try { return new(GroupManagementReadKind.Ready, await api.ReadGroupManagementAsync(lease, accountId, ct).ConfigureAwait(false)); }
        catch (ApiException error) when (lease.IsCurrent && !ct.IsCancellationRequested && error.StatusCode is 404 or 501)
        { return new(GroupManagementReadKind.Failed, Unsupported: true); }
        catch (Exception) when (lease.IsCurrent && !ct.IsCancellationRequested) { return new(GroupManagementReadKind.Failed); }
    }
}
