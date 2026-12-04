using System.Text.Json.Serialization;

namespace SiloPlayer.Core.Models.Admin;

/// <summary>
/// Settings → Sign-in, "Access groups from provider groups" (official Silo Server a55887d31, getAdminPluginGroupMapping and its siblings). Only the
/// plugin administration capability document's <c>group_mapping</c> flag is read; a server that predates the feature never sends it.
/// </summary>
public sealed class AdminPluginFeatureDocument
{
    public bool GroupMapping { get; set; }
}

/// <summary>One ordered rule: the first rule whose provider group a person is in picks the access group. The provider group id is matched exactly.</summary>
public sealed class AdminGroupMappingRule
{
    [JsonRequired] public string ProviderGroupId { get; set; } = "";
    public string? ProviderGroupName { get; set; }
    [JsonRequired, JsonConverter(typeof(AdminAccessStringIdConverter))] public string AccessGroupId { get; set; } = "";
}

/// <summary>A group the provider reported for linked accounts, most common first.</summary>
public sealed class AdminSeenProviderGroup
{
    [JsonRequired] public string Id { get; set; } = "";
    [JsonRequired] public string Name { get; set; } = "";
    [JsonRequired] public long Accounts { get; set; }
    public string? LastSeenAt { get; set; }
}

public sealed class AdminProviderGroup
{
    [JsonRequired] public string Id { get; set; } = "";
    [JsonRequired] public string Name { get; set; } = "";
}

/// <summary>What <c>GET .../installations/{id}/group-mapping</c> answers.</summary>
public sealed class AdminGroupMapping
{
    [JsonRequired] public bool Supported { get; set; }
    [JsonRequired] public bool ProviderActive { get; set; }
    /// <summary><c>off</c>, <c>on</c>, or <c>releasing</c> (turned off, its accounts are moving to the fallback group).</summary>
    [JsonRequired] public string State { get; set; } = "";
    [JsonRequired, JsonConverter(typeof(AdminAccessStringIdConverter))] public string? FallbackAccessGroupId { get; set; }
    [JsonRequired] public string Source { get; set; } = "";
    [JsonRequired] public string CurrentSource { get; set; } = "";
    [JsonRequired] public List<AdminGroupMappingRule> Rules { get; set; } = [];
    [JsonRequired] public List<AdminSeenProviderGroup> SeenGroups { get; set; } = [];
    [JsonRequired] public long ManagedAccounts { get; set; }
    [JsonRequired] public long PinnedAccounts { get; set; }
    public override string ToString() => nameof(AdminGroupMapping);
}

/// <summary>A mapping read with the ETag its save must send.</summary>
public sealed record AdminGroupMappingRead(AdminGroupMapping Mapping, string ETag);

/// <summary>A linked account the rules place, or an administrator keeps (pinned).</summary>
public sealed class AdminGroupMappingAccount
{
    [JsonRequired, JsonConverter(typeof(AdminAccessStringIdConverter))] public string Id { get; set; } = "";
    [JsonRequired] public string Username { get; set; } = "";
    [JsonRequired, JsonConverter(typeof(AdminAccessStringIdConverter))] public string? AccessGroupId { get; set; }
    [JsonRequired] public bool Pinned { get; set; }
    /// <summary>The provider's latest membership; null when it never reported one.</summary>
    [JsonRequired] public List<AdminProviderGroup>? Groups { get; set; }
    public string? GroupsSeenAt { get; set; }
    [JsonRequired, JsonConverter(typeof(AdminAccessStringIdConverter))] public string? ExpectedAccessGroupId { get; set; }
    [JsonRequired] public string Reason { get; set; } = "";
    public override string ToString() => nameof(AdminGroupMappingAccount);
}

public sealed class AdminGroupMappingAdoptResult
{
    [JsonRequired] public long Adopted { get; set; }
}

/// <summary>An access group as the fallback and rule pickers list it.</summary>
public sealed class AdminSignInAccessGroup
{
    [JsonConverter(typeof(AdminAccessStringIdConverter))] public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public override string ToString() => nameof(AdminSignInAccessGroup);
}

/// <summary>A list page whose <c>page</c> may be left out by a bounded list the server does not paginate.</summary>
public sealed class AdminBoundedPage<T>
{
    [JsonRequired] public List<T> Items { get; set; } = [];
    public AdminAccessContinuation? Page { get; set; }
}

/// <summary>The group rules a person is editing. <c>Key</c> is a stable identity for a row and is never sent.</summary>
public sealed class AdminGroupMappingRuleDraft
{
    public int Key { get; set; }
    public string ProviderGroupId { get; set; } = "";
    public string ProviderGroupName { get; set; } = "";
    public string AccessGroupId { get; set; } = "";
}

public sealed class AdminGroupMappingDraft
{
    public bool Enabled { get; set; }
    public string Fallback { get; set; } = "";
    public string Source { get; set; } = "";
    public List<AdminGroupMappingRuleDraft> Rules { get; set; } = [];
}
