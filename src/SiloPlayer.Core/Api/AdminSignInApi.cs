using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Api;

public sealed class AdminSignInApi(SiloApiClient client)
{
    public const int PasswordOffPageSize = 5;

    private sealed class Inventory { public List<AdminSignInProvider> Items { get; set; } = []; }
    public async Task<AdminSignInCapabilities> CapabilitiesAsync(MonitorAuthorityLease owner) =>
        (await client.AdminAccessSendAsync<AdminSignInCapabilities>(owner, HttpMethod.Get, "/api/v2/auth/external-sign-in/capabilities").ConfigureAwait(false)).Body;
    public async Task<IReadOnlyList<AdminSignInProvider>> GetInstallationsAsync(MonitorAuthorityLease owner)
    {
        var result = (await client.AdminAccessSendAsync<Inventory>(owner, HttpMethod.Get, "/api/v2/admin/plugins/installations").ConfigureAwait(false)).Body;
        if (result.Items == null || result.Items.Count > 500) throw new AdminAccessException("invalid_response");
        foreach (var provider in result.Items)
        {
            AdminAccessRules.Id(provider.Id);
            foreach (var schema in provider.GlobalConfigSchema)
            {
                schema.AdminForm = AdminSignInSchemaRules.InferForm(schema);
                var config = provider.GlobalConfigs.FirstOrDefault(c => c.Key == schema.Key);
                if (config == null) continue;
                foreach (var key in config.ConfiguredSecrets) config.Value.Remove(key);
                foreach (var field in schema.AdminForm?.Fields.Where(f => f.IsSecret) ?? []) config.Value.Remove(field.Key);
            }
        }
        return result.Items.Where(p => p.Auth != null).ToArray();
    }
    public Task<AdminAccessPage<AdminAccessAccount>> AccountsAsync(MonitorAuthorityLease owner, string? cursor = null) => AdminAccessRules.AccountsAsync(client, owner, cursor);

    private sealed class SignInRiskList
    {
        [System.Text.Json.Serialization.JsonRequired]
        public List<AppSignInRisk>? Items { get; set; }
    }

    public async Task<IReadOnlyList<AppSignInRisk>> ReadAppSignInRiskAsync(MonitorAuthorityLease owner, CancellationToken ct = default)
    {
        var result = (await client.AdminAccessSendAsync<SignInRiskList>(owner, HttpMethod.Get,
            "/api/v2/admin/sign-in/accounts-at-risk?change=app_keys_off", ct: ct).ConfigureAwait(false)).Body;
        if (result.Items is not { } items || items.Any(account => account == null || string.IsNullOrWhiteSpace(account.Id)))
            throw new AdminAccessException("invalid_response");
        return items;
    }

    public async Task<AdminPasswordOffAccounts> PasswordOffAccountsAsync(MonitorAuthorityLease owner, AdminPasswordOffGroup group,
        bool emailMatch, string? cursor = null, CancellationToken ct = default)
    {
        var groupName = group switch
        {
            AdminPasswordOffGroup.EmailMatch => "email_match",
            AdminPasswordOffGroup.AdminLink => "admin_link",
            AdminPasswordOffGroup.Blocking => "blocking",
            _ => throw new ArgumentOutOfRangeException(nameof(group)),
        };
        var query = $"/api/v2/admin/sign-in/local-password-off/accounts?group={groupName}&email_auto_match={(emailMatch ? "true" : "false")}";
        var path = AdminPaging.WithPage(query, PasswordOffPageSize, cursor);
        var result = (await client.AdminAccessSendAsync<AdminPasswordOffAccounts>(owner, HttpMethod.Get, path, ct: ct).ConfigureAwait(false)).Body;
        AdminAccessRules.Page(new AdminAccessPage<AdminPasswordOffAccount> { Items = result.Items, Page = result.Page }, cursor, PasswordOffPageSize);
        if (result.EmailAutoMatch != emailMatch || result.Totals is not { EmailMatch: >= 0, AdminLink: >= 0, Blocking: >= 0 } ||
            result.Items.Any(account => account == null || string.IsNullOrEmpty(account.Id) || account.Username == null || account.Email == null ||
                account.Role is not ("admin" or "user") ||
                !ValidReason(group, account.Reason)))
            throw new AdminAccessException("invalid_response");
        return result;

        static bool ValidReason(AdminPasswordOffGroup group, string reason) => group switch
        {
            AdminPasswordOffGroup.EmailMatch => reason == "email_match",
            AdminPasswordOffGroup.AdminLink => reason is "administrator" or "email_match_off" or "no_email",
            AdminPasswordOffGroup.Blocking => reason is "keys_only" or "no_way_in",
            _ => false
        };
    }

    public async Task<AdminAccessAccount> AccountAsync(MonitorAuthorityLease owner, string id)
    {
        var account = (await client.AdminAccessSendAsync<AdminAccessAccount>(owner, HttpMethod.Get, "/api/v2/admin/users/" + AdminAccessRules.Id(id)).ConfigureAwait(false)).Body;
        if (account.Id != id) throw new AdminAccessException("invalid_response"); return account;
    }
    public async Task SaveConfigAsync(MonitorAuthorityLease owner, string id, AdminSignInConfigWrite config) =>
        await client.AdminAccessSendAsync<object>(owner, HttpMethod.Put, Root(id) + "/config", new Dictionary<string, object?> { ["key"] = config.Key, ["value"] = config.Value, ["clear_secrets"] = config.ClearSecrets }, expected: HttpStatusCode.NoContent).ConfigureAwait(false);
    public async Task SaveBindingAsync(MonitorAuthorityLease owner, string id, AdminSignInBinding binding) =>
        await client.AdminAccessSendAsync<object>(owner, HttpMethod.Put, Root(id) + "/auth-binding", new Dictionary<string, object?> { ["capability_id"] = binding.CapabilityId, ["enabled"] = binding.Enabled, ["display_order"] = binding.DisplayOrder, ["auto_provision"] = binding.AutoProvision, ["default_login"] = binding.DefaultLogin }, expected: HttpStatusCode.NoContent).ConfigureAwait(false);
    public async Task<AdminSignInTestResult> TestAsync(MonitorAuthorityLease owner, string id, string capability, IReadOnlyList<AdminSignInConfigWrite> config)
    {
        var result = (await client.AdminAccessSendAsync<AdminSignInTestResult>(owner, HttpMethod.Post, Root(id) + "/auth-binding/test", new Dictionary<string, object?> { ["capability_id"] = capability, ["config"] = config }).ConfigureAwait(false)).Body;
        if (result.Steps == null || result.Steps.Count > 100) throw new AdminAccessException("invalid_response");
        // A provider may echo a staged secret in any result field. Exact submitted values are removed
        // before any result is retained or displayed; common credential/URL patterns are also redacted.
        var sensitive = config.SelectMany(c => c.Value.Select(p => p.Value is JsonValue v && v.TryGetValue<string>(out var value) ? value : null)).Where(v => !string.IsNullOrEmpty(v)).Cast<string>().OrderByDescending(v => v.Length).ToArray();
        string Safe(string? text)
        {
            var safe = LocalLog.RedactDiagnosticText(text ?? ""); foreach (var value in sensitive) safe = safe.Replace(value, "<redacted>", StringComparison.Ordinal);
            return safe.Length > 1000 ? safe[..1000] : safe;
        }
        foreach (var step in result.Steps) { step.Label = Safe(step.Label); step.Message = Safe(step.Message); }
        return result;
    }

    // ── Access groups from provider groups (official Silo Server a55887d31) ──
    /// <summary>
    /// Whether the server offers the group rules (<c>group_mapping: true</c> in the plugin administration capabilities). A server that predates them answers 404, or
    /// leaves the flag out or false: no section, no error and no request to the group-rule routes. Any failure to read the document means the same; only a retired page
    /// ends the read with an exception.
    /// </summary>
    public async Task<bool> GroupMappingAvailableAsync(MonitorAuthorityLease owner)
    {
        try
        {
            var document = (await client.AdminAccessSendAsync<AdminPluginFeatureDocument>(owner, HttpMethod.Get, "/api/v2/admin/plugins/capabilities").ConfigureAwait(false)).Body;
            return document.GroupMapping;
        }
        catch (AdminAccessException) { return false; }
    }

    /// <summary>One provider's group rules with the ETag a save of them must send.</summary>
    public async Task<AdminGroupMappingRead> GroupMappingAsync(MonitorAuthorityLease owner, string installationId, CancellationToken ct = default)
    {
        var response = await client.AdminAccessSendAsync<AdminGroupMapping>(owner, HttpMethod.Get, Root(installationId) + "/group-mapping", ct: ct).ConfigureAwait(false);
        AdminSignInGroupMappingRules.Validate(response.Body);
        return new(response.Body, StrongTag(response.ETag));
    }

    /// <summary>
    /// Saves the rules once, against the ETag of the read the draft started from. Nothing is retried or replayed: a stale tag is 412, another save that won is 409, and an
    /// answer that never came is an unknown outcome the page says so about.
    /// </summary>
    public async Task<AdminGroupMappingRead> SaveGroupMappingAsync(MonitorAuthorityLease owner, string installationId, string etag, IReadOnlyDictionary<string, object?> body)
    {
        var response = await client.AdminAccessSendAsync<AdminGroupMapping>(owner, HttpMethod.Put, Root(installationId) + "/group-mapping", body, etag: etag).ConfigureAwait(false);
        AdminSignInGroupMappingRules.Validate(response.Body);
        // A saved answer without a usable tag is still a save: the section reads the rules again for the tag.
        return new(response.Body, TryStrongTag(response.ETag) ?? "");
    }

    /// <summary>One page of linked accounts an administrator keeps (pinned), 50 at a time.</summary>
    public async Task<AdminAccessPage<AdminGroupMappingAccount>> GroupMappingAccountsAsync(MonitorAuthorityLease owner, string installationId, string? cursor, CancellationToken ct = default)
    {
        var path = AdminPaging.WithPage(Root(installationId) + "/group-mapping/accounts?pinned=true", AdminSignInGroupMappingRules.AccountPageSize, cursor);
        var page = Bounded((await client.AdminAccessSendAsync<AdminBoundedPage<AdminGroupMappingAccount>>(owner, HttpMethod.Get, path, ct: ct).ConfigureAwait(false)).Body, cursor, AdminSignInGroupMappingRules.AccountPageSize, AdminSignInGroupMappingRules.AccountPageSize);
        foreach (var account in page.Items) { if (account == null) throw new AdminAccessException("invalid_response"); AdminAccessRules.Id(account.Id); AdminSignInGroupMappingRules.Validate(account); }
        return page;
    }

    /// <summary>Hands the chosen accounts to the rules, once. The answer is how many were handed over.</summary>
    public async Task<long> AdoptGroupMappingAccountsAsync(MonitorAuthorityLease owner, string installationId, IReadOnlyList<string> userIds)
    {
        if (userIds.Count is 0 or > AdminSignInGroupMappingRules.MaxAdoptedAtOnce) throw new ArgumentException("Choose the accounts to hand over.");
        foreach (var id in userIds) AdminAccessRules.Id(id);
        var result = (await client.AdminAccessSendAsync<AdminGroupMappingAdoptResult>(owner, HttpMethod.Post, Root(installationId) + "/group-mapping/adopt", AdminSignInGroupMappingRules.AdoptBody(userIds)).ConfigureAwait(false)).Body;
        if (result.Adopted < 0) throw new AdminAccessException("invalid_response", uncertain: true);
        return result.Adopted;
    }

    /// <summary>The access groups the fallback and every rule pick from, read a page of 100 at a time (at most ten pages).</summary>
    public async Task<IReadOnlyList<AdminSignInAccessGroup>> AccessGroupsAsync(MonitorAuthorityLease owner, CancellationToken ct = default)
    {
        var groups = new List<AdminSignInAccessGroup>(); var cursors = new HashSet<string>(StringComparer.Ordinal); string? cursor = null;
        for (var pages = 0; pages < 10; pages++)
        {
            var page = Bounded((await client.AdminAccessSendAsync<AdminBoundedPage<AdminSignInAccessGroup>>(owner, HttpMethod.Get, AdminPaging.WithPage("/api/v2/admin/access-groups", 100, cursor), ct: ct).ConfigureAwait(false)).Body, cursor, 100, 1000);
            foreach (var group in page.Items) { if (group == null) throw new AdminAccessException("invalid_response"); AdminAccessRules.Id(group.Id); group.Name ??= ""; if (groups.All(g => g.Id != group.Id)) groups.Add(group); }
            cursor = page.Page!.NextCursor;
            if (cursor == null) return groups;
            if (!cursors.Add(cursor)) throw new AdminAccessException("invalid_response");
        }
        return groups;
    }

    /// <summary>A page the way every admin list is checked, except that a bounded list the server does not paginate omits <c>page</c> (the schema allows it) and is then the whole list.</summary>
    private static AdminAccessPage<T> Bounded<T>(AdminBoundedPage<T> read, string? cursor, int size, int whole)
    {
        var page = new AdminAccessPage<T> { Items = read.Items, Page = read.Page };
        if (page.Items != null && page.Page == null && page.Items.Count <= whole) { page.Page = new() { HasMore = false }; return page; }
        return AdminAccessRules.Page(page, cursor, size);
    }
    private static string StrongTag(string? tag) => TryStrongTag(tag) ?? throw new AdminAccessException("invalid_response");
    private static string? TryStrongTag(string? tag) => !string.IsNullOrEmpty(tag) && tag.Length <= 256 && !tag.StartsWith("W/", StringComparison.Ordinal) ? tag : null;

    private static string Root(string id) => "/api/v2/admin/plugins/installations/" + AdminAccessRules.Id(id);
}
