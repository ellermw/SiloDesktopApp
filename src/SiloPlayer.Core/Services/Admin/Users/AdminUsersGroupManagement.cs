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

    /// <summary>The state read: <c>pinned</c> and <c>pending</c> are required booleans, <c>provider</c> an object when a mapped provider is linked.</summary>
    public static bool Valid(JsonObject? state) =>
        state is { } && state["pinned"] is JsonValue pinned && pinned.TryGetValue<bool>(out _) && state["pending"] is JsonValue pending && pending.TryGetValue<bool>(out _) &&
        state["provider"] is null or JsonObject;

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

public enum GroupManagementReadKind { Unavailable, Failed, Ready }

/// <summary>One read of an account's group management: <see cref="Unavailable"/> shows nothing, <see cref="Failed"/> shows the error line with its retry.</summary>
public sealed record GroupManagementRead(GroupManagementReadKind Kind, JsonObject? State = null, string Provider = "");

/// <summary>
/// Asks the server whether it has the feature once per sign-in (one reader per page) and only then reads an account. An older server, or one that does not
/// report <c>group_mapping</c>, is never sent the account route; a capability read that fails for any other reason leaves the answer unknown and shows nothing.
/// </summary>
public sealed class AdminUsersGroupManagementReader
{
    private long? _epoch;
    private bool _supported;

    public async Task<GroupManagementRead> ReadAsync(AdminUsersApi api, MonitorAuthorityLease lease, string accountId, CancellationToken ct = default)
    {
        if (_epoch != lease.Epoch)
        {
            try { _supported = await api.ReadGroupManagementSupportAsync(lease, ct).ConfigureAwait(false); _epoch = lease.Epoch; }
            catch (Exception) when (lease.IsCurrent && !ct.IsCancellationRequested) { return new(GroupManagementReadKind.Unavailable); }
        }
        if (!_supported) return new(GroupManagementReadKind.Unavailable);
        try
        {
            var state = await api.ReadGroupManagementAsync(lease, accountId, ct).ConfigureAwait(false);
            if (state["provider"] is not JsonObject provider) return new(GroupManagementReadKind.Ready, state);
            var label = await api.ReadProviderLabelAsync(lease, provider.Text("installation_id"), provider.Text("plugin_id"), ct).ConfigureAwait(false);
            return new(GroupManagementReadKind.Ready, state, label);
        }
        catch (Exception) when (lease.IsCurrent && !ct.IsCancellationRequested) { return new(GroupManagementReadKind.Failed); }
    }
}
