using System.Globalization;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What the "Set access groups from groups" row says under its description.</summary>
public enum AdminGroupMappingEnabledStatus { None, ProviderOff, Releasing }

/// <summary>
/// The rules of Settings → Sign-in → "Access groups from provider groups" (official <c>ProviderGroupMappingSection</c> and <c>groupMapping.ts</c> at
/// a55887d31): which provider the section belongs to, how a draft starts, how two drafts compare, what a save sends, and which sentence a state gets.
/// Everything here is pure; nothing reads or writes the server.
/// </summary>
public static class AdminSignInGroupMappingRules
{
    /// <summary>Most rules a mapping holds (the write schema's <c>maxItems</c>); a longer answer is not a mapping.</summary>
    public const int MaxRules = 200;
    /// <summary>Most seen groups a read lists (the schema says at most 500).</summary>
    public const int MaxSeenGroups = 500;
    /// <summary>The account list's page size (official <c>limit: 50</c>).</summary>
    public const int AccountPageSize = 50;
    /// <summary>The adopt request's <c>maxItems</c>.</summary>
    public const int MaxAdoptedAtOnce = 500;
    /// <summary>Most accounts the hand-over dialog holds; a longer list is finished after the chosen accounts leave it.</summary>
    public const int MaxListedAccounts = 1000;
    private const int MaxProviderGroupsPerAccount = 500, MaxIdLength = 2048, MaxNameLength = 512, MaxSourceLength = 256, MaxStateLength = 16;
    private static int _nextKey;

    /// <summary>
    /// The provider the rules belong to (official <c>mappedProvider</c>): the primary provider that is on, else the only primary one installed. A network
    /// sign-in has no group rules. Null when there is no such provider.
    /// </summary>
    public static AdminSignInProvider? MappedProvider(IEnumerable<AdminSignInProvider> providers)
    {
        var primary = providers.Where(p => p.Auth != null && !p.Network).ToArray();
        return primary.FirstOrDefault(p => p.Binding?.Enabled == true) ?? (primary.Length == 1 ? primary[0] : null);
    }

    /// <summary>Whether a read is a mapping this client can show. A server that sends more than the schema allows is refused as a whole.</summary>
    public static void Validate(AdminGroupMapping mapping)
    {
        if (mapping.State is not ("off" or "on" or "releasing") || mapping.Source == null || mapping.CurrentSource == null ||
            mapping.Source.Length > MaxSourceLength || mapping.CurrentSource.Length > MaxSourceLength || mapping.State.Length > MaxStateLength ||
            mapping.Rules == null || mapping.Rules.Count > MaxRules || mapping.SeenGroups == null || mapping.SeenGroups.Count > MaxSeenGroups ||
            mapping.ManagedAccounts < 0 || mapping.PinnedAccounts < 0 || mapping.FallbackAccessGroupId is { Length: 0 })
            throw new AdminAccessException("invalid_response");
        foreach (var rule in mapping.Rules)
            if (rule == null || string.IsNullOrEmpty(rule.ProviderGroupId) || rule.ProviderGroupId.Length > MaxIdLength || string.IsNullOrEmpty(rule.AccessGroupId) ||
                rule.ProviderGroupName is { Length: > MaxNameLength }) throw new AdminAccessException("invalid_response");
        foreach (var seen in mapping.SeenGroups)
            if (seen == null || seen.Id == null || seen.Name == null || seen.Accounts < 0 || seen.Id.Length > MaxIdLength || seen.Name.Length > MaxNameLength) throw new AdminAccessException("invalid_response");
    }

    /// <summary>Whether a listed account is one this client can show.</summary>
    public static void Validate(AdminGroupMappingAccount account)
    {
        if (account == null || account.Username == null || account.Reason == null || account.Username.Length > 1024 ||
            account.Groups is { Count: > MaxProviderGroupsPerAccount } ||
            account.Groups?.Any(g => g == null || g.Id == null || g.Name == null || g.Id.Length > MaxIdLength || g.Name.Length > MaxNameLength) == true)
            throw new AdminAccessException("invalid_response");
    }

    /// <summary>The draft a read starts from (official <c>draftOf</c>).</summary>
    public static AdminGroupMappingDraft DraftOf(AdminGroupMapping mapping) => new()
    {
        Enabled = mapping.State == "on",
        Fallback = mapping.FallbackAccessGroupId ?? "",
        Source = mapping.Source,
        Rules = mapping.Rules.Select(rule => new AdminGroupMappingRuleDraft
        {
            Key = Interlocked.Increment(ref _nextKey), ProviderGroupId = rule.ProviderGroupId, ProviderGroupName = rule.ProviderGroupName ?? "", AccessGroupId = rule.AccessGroupId,
        }).ToList(),
    };

    /// <summary>A copy that is edited without touching the one it came from. Rows keep their keys.</summary>
    public static AdminGroupMappingDraft Copy(AdminGroupMappingDraft draft) => new()
    {
        Enabled = draft.Enabled, Fallback = draft.Fallback, Source = draft.Source,
        Rules = draft.Rules.Select(rule => new AdminGroupMappingRuleDraft { Key = rule.Key, ProviderGroupId = rule.ProviderGroupId, ProviderGroupName = rule.ProviderGroupName, AccessGroupId = rule.AccessGroupId }).ToList(),
    };

    public static AdminGroupMappingRuleDraft NewRule() => new() { Key = Interlocked.Increment(ref _nextKey) };

    /// <summary>
    /// Whether two drafts mean the same mapping (official <c>sameDraft</c>): the switch, the fallback, the source and each rule's provider group and access group,
    /// compared exactly and in order. A rule's display name does not count.
    /// </summary>
    public static bool SameDraft(AdminGroupMappingDraft a, AdminGroupMappingDraft b) =>
        a.Enabled == b.Enabled && a.Fallback == b.Fallback && a.Source == b.Source && a.Rules.Count == b.Rules.Count &&
        a.Rules.Select((rule, i) => rule.ProviderGroupId == b.Rules[i].ProviderGroupId && rule.AccessGroupId == b.Rules[i].AccessGroupId).All(same => same);

    /// <summary>The name of an access group, or "" for none or an unknown one (official <c>groupName</c>).</summary>
    public static string GroupName(string? id, IReadOnlyList<AdminSignInAccessGroup> groups) =>
        id == null ? "" : groups.FirstOrDefault(group => group.Id == id)?.Name ?? "";

    /// <summary>The display name the provider last reported for a group id; "" when it was never seen.</summary>
    public static string SeenName(AdminGroupMapping mapping, string id) => mapping.SeenGroups.FirstOrDefault(group => group.Id == id)?.Name ?? "";

    /// <summary>The provider now reports groups from another source than the rules were written for (official <c>sourceChanged</c>).</summary>
    public static bool SourceChanged(AdminGroupMapping mapping, AdminGroupMappingDraft draft) =>
        mapping.Source != "" && mapping.CurrentSource != "" && draft.Source != mapping.CurrentSource;

    /// <summary>A fallback group and, for every rule, a provider group and an access group are required before a save (official <c>incomplete</c>).</summary>
    public static bool Incomplete(AdminGroupMappingDraft draft) =>
        draft.Fallback == "" || draft.Rules.Any(rule => JsTrim(rule.ProviderGroupId) == "" || rule.AccessGroupId == "");

    /// <summary>The save turns the rules off, which moves the accounts they placed at once and so waits for a confirmation.</summary>
    public static bool TurningOff(AdminGroupMapping mapping, AdminGroupMappingDraft draft) => mapping.State == "on" && !draft.Enabled;

    /// <summary>The switch cannot be changed: the provider is off and the rules are off, or the accounts are still moving to the fallback group.</summary>
    public static bool EnabledSwitchLocked(AdminGroupMapping mapping, AdminGroupMappingDraft draft) =>
        !mapping.ProviderActive && !draft.Enabled || mapping.State == "releasing";

    public static AdminGroupMappingEnabledStatus EnabledStatus(AdminGroupMapping mapping, AdminGroupMappingDraft draft) =>
        !mapping.ProviderActive && !draft.Enabled ? AdminGroupMappingEnabledStatus.ProviderOff
        : mapping.State == "releasing" ? AdminGroupMappingEnabledStatus.Releasing : AdminGroupMappingEnabledStatus.None;

    /// <summary>
    /// What a save sends (official <c>submit</c>): the switch, the fallback, the source (the first one seen when the rules were written before any group was), and the
    /// rules with each provider group id trimmed and its display name kept, else the one last seen for that id.
    /// </summary>
    public static Dictionary<string, object?> Body(AdminGroupMapping mapping, AdminGroupMappingDraft draft) => new()
    {
        ["enabled"] = draft.Enabled,
        ["fallback_access_group_id"] = draft.Fallback,
        ["source"] = draft.Source == "" ? mapping.CurrentSource : draft.Source,
        ["rules"] = draft.Rules.Select(rule =>
        {
            var id = JsTrim(rule.ProviderGroupId);
            return new Dictionary<string, object?>
            {
                ["provider_group_id"] = id,
                ["provider_group_name"] = rule.ProviderGroupName != "" ? rule.ProviderGroupName : SeenName(mapping, id),
                ["access_group_id"] = rule.AccessGroupId,
            };
        }).ToList(),
    };

    /// <summary>The body of a hand-over: the chosen account ids, in the order they were chosen.</summary>
    public static Dictionary<string, object?> AdoptBody(IEnumerable<string> userIds) => new() { ["user_ids"] = userIds.ToList() };

    /// <summary>JavaScript's <c>String.prototype.trim</c> (white space and line terminators, including U+FEFF; not U+0085), which the official page applies to a provider group id.</summary>
    public static string JsTrim(string value)
    {
        var start = 0; var end = value.Length;
        while (start < end && IsJsSpace(value[start])) start++;
        while (end > start && IsJsSpace(value[end - 1])) end--;
        return value[start..end];
    }
    private static bool IsJsSpace(char c) => c is >= (char)9 and <= (char)13 or (char)32 or (char)0xA0 or (char)0x1680 or >= (char)0x2000 and <= (char)0x200A or (char)0x2028 or (char)0x2029 or (char)0x202F or (char)0x205F or (char)0x3000 or (char)0xFEFF;

    /// <summary>
    /// The seen groups a typed text matches, as the browser's list of suggestions does: by id or by name, ignoring case; an empty text offers all of them, at most <paramref name="limit"/>.
    /// A suggestion is the group's name (or its id when it has none) and how many accounts hold it, with the id under it when the name differs. Both are plain text; choosing one types the id.
    /// </summary>
    public static IReadOnlyList<AdminGroupSuggestion> Suggestions(AdminGroupMapping mapping, string typed, int limit = 50) => mapping.SeenGroups
        .Where(group => typed.Length == 0 || group.Id.Contains(typed, StringComparison.OrdinalIgnoreCase) || group.Name.Contains(typed, StringComparison.OrdinalIgnoreCase))
        .Take(limit).Select(group =>
        {
            var label = SuggestionLabel(group);
            return new AdminGroupSuggestion(group.Id, group.Name.Length > 0 && group.Name != group.Id ? label + (char)10 + AdminSignInText.Plain(group.Id, 200) : label);
        }).ToArray();

    /// <summary>The seen-group suggestion's label: the group's name (or its id when it has none) and how many accounts hold it.</summary>
    public static string SuggestionLabel(AdminSeenProviderGroup group) =>
        AdminText.T("web.admin.settings.signIn.groupMapping.seenGroupOption", new Dictionary<string, object?> { ["name"] = AdminSignInText.Plain(group.Name.Length > 0 ? group.Name : group.Id, 120), ["count"] = group.Accounts });

    /// <summary>The provider groups of a linked account in one line (official <c>providerGroupsText</c>).</summary>
    public static string ProviderGroupsText(AdminGroupMappingAccount account)
    {
        if (account.Groups == null) return AdminText.T("web.admin.settings.signIn.groupMapping.noGroupsYet");
        if (account.Groups.Count == 0) return AdminText.T("web.admin.settings.signIn.groupMapping.inNoGroups");
        return string.Join(", ", account.Groups.Select(group => AdminSignInText.Plain(group.Name.Length > 0 ? group.Name : group.Id, 120)));
    }

    /// <summary>"Now {current} · rules give {expected}" for a linked account (official <c>adoptAccountLine</c>).</summary>
    public static string AccountLine(AdminGroupMappingAccount account, IReadOnlyList<AdminSignInAccessGroup> groups)
    {
        var current = GroupName(account.AccessGroupId, groups); var expected = GroupName(account.ExpectedAccessGroupId, groups);
        return AdminText.T("web.admin.settings.signIn.groupMapping.adoptAccountLine", new Dictionary<string, object?>
        {
            ["current"] = AdminSignInText.Plain(current.Length > 0 ? current : AdminText.T("web.admin.settings.signIn.groupMapping.noAccessGroup"), 120),
            ["expected"] = AdminSignInText.Plain(expected.Length > 0 ? expected : AdminText.T("web.admin.settings.signIn.groupMapping.unchanged"), 120),
        });
    }

    /// <summary>"{count} accounts move to {group} now. …" for the confirmation that turns the rules off.</summary>
    public static string TurnOffDescription(AdminGroupMapping mapping, AdminGroupMappingDraft draft, IReadOnlyList<AdminSignInAccessGroup> groups) =>
        AdminText.T("web.admin.settings.signIn.groupMapping.offConfirmDescription", new Dictionary<string, object?>
        {
            ["count"] = mapping.ManagedAccounts, ["group"] = AdminSignInText.Plain(GroupName(draft.Fallback, groups), 120),
        });

    /// <summary>
    /// What a failed save or hand-over says (official <c>v2ErrorText</c>): the server's own sentence for an answer that explains itself (the rules changed since they
    /// were read: 409, 412, 428; values it refused: 422), else this page's sentence for a refusal it knows (sign-in, permission, a missing resource, a wait), an unknown outcome
    /// as it is, and the section's own failure text for anything else.
    /// </summary>
    public static string ErrorText(Exception error, string fallback)
    {
        if (error is not AdminAccessException access) return fallback;
        if (access.Uncertain) return access.Message;
        if (access.Status is 409 or 412 or 422 or 428 && access.ServerText is { Length: > 0 } text) return text;
        return access.Status is 401 or 403 or 404 or 409 or 412 or 428 or 429 ? access.Message : fallback;
    }
}

/// <summary>A suggestion for a rule's provider group box. Public, so the list can bind its <c>Label</c>.</summary>
public sealed record AdminGroupSuggestion(string Id, string Label);
