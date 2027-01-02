using System.Text.Json.Nodes;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;

namespace SiloPlayer.Core.Api;

public sealed partial class AdminUsersApi
{
    private static bool MatchesReadback(AdminUsersWrite write, string root, AdminUsersReadback reviewed, JsonObject current)
    {
        const string codes = "/api/v2/admin/invite-codes";
        if ((write.Operation is AdminUsersOperation.UpdateCode or AdminUsersOperation.TopUpCode) &&
            (reviewed.Path == codes || reviewed.Path.StartsWith(codes + "?", StringComparison.Ordinal)))
        {
            // The list is the read endpoint, but unrelated redemptions are not changes to this code.
            var before = reviewed.Body.Items().SingleOrDefault(row => row.Text("id") == write.ResourceId);
            if (before != null) return JsonNode.DeepEquals(before, current.Items().SingleOrDefault(row => row.Text("id") == write.ResourceId));
        }
        if (write.Operation == AdminUsersOperation.UpdateProfile && reviewed.Path == root + "/profiles/" + Segment(write.ResourceId!))
            return JsonNode.DeepEquals(WithoutLastSeen(reviewed.Body), WithoutLastSeen(current));
        if (write.Operation == AdminUsersOperation.CreateProfile && reviewed.Path == root + "/profiles")
        {
            // Playback activity is not a profile configuration change.
            var before = reviewed.Body.Copy(); var after = current.Copy();
            foreach (var row in before.Items().Concat(after.Items()).OfType<JsonObject>()) row.Remove("last_seen_at");
            return JsonNode.DeepEquals(before, after);
        }
        return JsonNode.DeepEquals(reviewed.Body, current);

        static JsonObject WithoutLastSeen(JsonObject body)
        {
            var copy = body.Copy(); copy.Remove("last_seen_at"); return copy;
        }
    }

    private static void RequireCompleteChain(string path, IReadOnlyList<AdminUsersReadback> pages)
    {
        if (pages.Count is < 1 or > 10) throw new InvalidDataException("A complete bounded readback chain is required.");
        string? cursor = null; var seen = new HashSet<string>(StringComparer.Ordinal); var count = 0;
        for (var index = 0; index < pages.Count; index++)
        {
            var page = pages[index];
            if (page.Path != AdminPaging.WithPage(path, path.EndsWith("/settings/values", StringComparison.Ordinal) ? 200 : 100, cursor)) throw new InvalidDataException("Readback pages do not describe one exact collection.");
            if (page.Body["items"] is not JsonArray items || items.Any(item => item is not JsonObject)) throw new InvalidDataException("Invalid readback rows.");
            count += items.Count;
            if (count > MaxRows || page.Body["page"] is not JsonObject state || state["has_more"] is not JsonValue more || !more.TryGetValue<bool>(out _)) throw new InvalidDataException("Invalid bounded readback collection.");
            if (!state.Flag("has_more"))
            {
                if (index != pages.Count - 1 || state.Text("next_cursor").Length > 0) throw new InvalidDataException("Unexpected readback continuation.");
                return;
            }
            cursor = state.Text("next_cursor");
            if (!AdminPaging.IsValidCursor(cursor) || !seen.Add(cursor) || page.Body.Items().Count == 0) throw new InvalidDataException("Invalid readback continuation.");
        }
        throw new InvalidDataException("The readback collection is partial.");
    }

    private async Task<IReadOnlyList<AdminUsersReadback>> ReadSettingValuesAsync(
        MonitorAuthorityLease lease, string path, CancellationToken ct)
    {
        var pages = new List<AdminUsersReadback>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await PageAsync(lease, path, 200, cursor, ct: ct).ConfigureAwait(false);
            pages.Add(new(AdminPaging.WithPage(path, 200, cursor), page.Envelope));
            cursor = page.NextCursor;
            if (cursor != null && !seen.Add(cursor)) throw new InvalidDataException("Invalid readback continuation.");
        } while (cursor != null && pages.Count < 10);
        RequireCompleteChain(path, pages);
        return pages;
    }

    private static bool IsConfirmedSettingRemoval(AdminUsersWrite write, IReadOnlyList<AdminUsersReadback> reviewed,
        IReadOnlyList<AdminUsersReadback> current)
    {
        var key = write.SettingKey!;
        var companion = AdminDevicePresentation.IntroSkipCompanion(key);
        bool IsRemovedRow(JsonObject row) => (row.Text("key") == key || row.Text("key") == companion) &&
            AdminUserSettingIdentity.FromRow(row) == write.Identity;
        var rows = current.SelectMany(page => page.Body.Items()).OfType<JsonObject>().ToArray();
        if (rows.Any(IsRemovedRow)) return false;

        // Page boundaries can move when a row disappears. Only the reviewed setting and its alias may differ.
        var remaining = reviewed.SelectMany(page => page.Body.Items()).OfType<JsonObject>().Where(row => !IsRemovedRow(row)).ToArray();
        var revision = reviewed[0].Body["revision"];
        if (!reviewed.Concat(current).All(page => JsonNode.DeepEquals(page.Body["revision"], revision)) ||
            remaining.Length != rows.Length || !remaining.Zip(rows).All(pair => JsonNode.DeepEquals(pair.First, pair.Second)))
            throw new AdminUsersReviewRequiredException();
        return true;
    }

    private async Task GuardNestedWriteAsync(MonitorAuthorityLease lease, AdminUserReview fresh, AdminUsersWrite write, JsonObject? body, CancellationToken token)
    {
        var root = UserPath(fresh.User.Text("id"));
        var operation = write.Operation;
        void Require(bool permitted)
        {
            if (!permitted) throw new InvalidOperationException("The exact resource, capability or reviewed identity does not permit this action.");
        }
        async Task<JsonObject> Read(string path) => (await ReadAsync(lease, path, token).ConfigureAwait(false)).Body!;
        IReadOnlyList<AdminUsersReadback> Baseline(string prefix)
        {
            var rows = (write.Readbacks ?? []).Where(row => row.Path == prefix || row.Path.StartsWith(prefix + "?", StringComparison.Ordinal)).ToArray();
            Require(rows.Length > 0);
            return rows;
        }
        if (operation is AdminUsersOperation.CreateUser or AdminUsersOperation.UpdateAccount or AdminUsersOperation.UpdatePolicy)
        {
            if (body!.ContainsKey("access_group_id")) Require(AdminUsersRules.Feature(fresh.Capabilities, "access_groups"));
            if (body.ContainsKey("max_profiles")) Require(AdminUsersRules.Feature(fresh.Capabilities, "profile_limits"));
        }
        if (operation is AdminUsersOperation.CreateProfile or AdminUsersOperation.UpdateProfile or AdminUsersOperation.DeleteProfile)
        {
            var flags = await Read("/api/v2/profiles");
            if (body?.ContainsKey("avatar") == true) Require(AdminUsersRules.Feature(fresh.Capabilities, "profile_avatars") && flags.Flag("farm_avatars_supported"));
            foreach (var flag in new[] { "max_advisory_age", "require_advisory_age", "requests_allowed", "excluded_tags" })
                if (body?.ContainsKey(flag) == true) Require(flags.Flag(flag + "_supported"));
            if (operation == AdminUsersOperation.CreateProfile)
            {
                var profiles = Baseline(root + "/profiles").Single().Body.Items();
                var limit = fresh.User["effective_policy"].Count("max_profiles");
                Require(limit < 1 || profiles.Count < limit);
                AdminUsersRules.ValidateProfile(body!, profiles.Count == 0);
            }
            if (operation == AdminUsersOperation.DeleteProfile) Require(Baseline(root + "/profiles").Single().Body.Items().Count > 1);
        }
        if (operation == AdminUsersOperation.LinkIdentity)
        {
            var installations = Baseline("/api/v2/admin/plugins/installations").SelectMany(row => row.Body.Items()).OfType<JsonObject>();
            var selected = installations.SingleOrDefault(row => row.Text("id") == body!.Text("installation_id"));
            Require(selected != null);
            var providers = (selected!["capabilities"] as JsonArray ?? []).OfType<JsonObject>().Where(row => row.Text("type") == "auth_provider.v1");
            Require(providers.Any(capability => (selected["auth_bindings"] as JsonArray ?? []).OfType<JsonObject>().Any(binding => binding.Text("capability_id") == capability.Text("id"))));
            body!["external_subject"] = body.Text("external_subject").Trim();
            Require(body.Text("external_subject").Length > 0);
        }
        if (operation == AdminUsersOperation.UnlinkIdentity)
            Require(Baseline(root + "/identities").SelectMany(row => row.Body.Items()).Any(row => row.Text("id") == write.ResourceId));
        if (operation is AdminUsersOperation.RevokeSession or AdminUsersOperation.RevokeSessions)
        {
            var sessions = Baseline(root + "/login-sessions");
            if (operation == AdminUsersOperation.RevokeSession) Require(sessions.SelectMany(row => row.Body.Items()).Any(row => row.Text("id") == write.ResourceId));
            else RequireCompleteChain(root + "/login-sessions", sessions);
        }
        if (operation is AdminUsersOperation.SetSetting or AdminUsersOperation.ResetSetting or AdminUsersOperation.ChooseAlwaysOn)
        {
            var identity = write.Identity ?? throw new ArgumentException("Missing exact preference identity.");
            identity.Validate();
            const string capabilityPath = "/api/v2/settings/contract/capabilities";
            var capabilities = await Read(capabilityPath);
            RequireCapability(AdminUsersRules.Available(capabilities), capabilityPath);
            Require((capabilities["scopes"] as JsonArray ?? []).Any(scope => scope?.GetValue<string>() == identity.Scope));
            if (identity.ClientFamily != null) Require((capabilities["client_families"] as JsonArray ?? []).Any(family => family?.GetValue<string>() == identity.ClientFamily));
            if (identity.ProfileId != null) Require((await Read(root + "/profiles/" + Segment(identity.ProfileId))).Text("id") == identity.ProfileId);
            var baseline = Baseline(root + "/settings/values");
            RequireCompleteChain(root + "/settings/values", baseline);
            if (operation != AdminUsersOperation.ResetSetting)
            {
                var manifest = await Read("/api/v2/settings/contract");
                var definitions = (manifest["definitions"] as JsonArray ?? []).OfType<JsonObject>();
                if (operation == AdminUsersOperation.ChooseAlwaysOn)
                {
                    Require(AdminUsersRules.Feature(fresh.Capabilities, "settings_batch"));
                    Require(body is { Count: 1 } && AdminUserSubtitlePreferences.IsConcreteLanguage(body.Text("language")));
                    ValidateSetting(AdminUserSubtitlePreferences.Language, body!["language"]);
                    ValidateSetting(AdminUserSubtitlePreferences.Mode, JsonValue.Create("always"));
                }
                else
                {
                    Require(body is { Count: 1 } && body.ContainsKey("value"));
                    ValidateSetting(write.SettingKey!, body!["value"]);
                    if (write.SettingKey == AdminUserSubtitlePreferences.Mode && body.Text("value") == "always")
                    {
                        var eligible = definitions.Where(row => AdminUserPreferences.Supports(row, identity) &&
                            row.Count("introduced_in") <= capabilities.Count("manifest_revision")).ToArray();
                        Require(AdminUserSubtitlePreferences.Inspect(identity, eligible,
                            baseline.SelectMany(page => page.Body.Items()).OfType<JsonObject>()).HasLanguage);
                    }
                }

                void ValidateSetting(string key, JsonNode? value)
                {
                    var definition = definitions.SingleOrDefault(row => row.Text("key") == key);
                    Require(definition != null && AdminUserPreferences.Supports(definition, identity) &&
                        definition.Count("introduced_in") <= capabilities.Count("manifest_revision"));
                    AdminUsersContract.ValidateValue(key, AdminUserPreferences.ValueDefinition(definition!), value);
                }
            }
            else Require(baseline.SelectMany(row => row.Body.Items()).OfType<JsonObject>().Any(row => row.Text("key") == write.SettingKey && AdminUserSettingIdentity.FromRow(row) == identity));
        }
        if (operation is AdminUsersOperation.SaveSections or AdminUsersOperation.ResetSections)
        {
            Require((await Read(root + "/profiles/" + Segment(write.ResourceId!))).Text("id") == write.ResourceId);
            if (operation == AdminUsersOperation.SaveSections)
            {
                Require(body is { Count: 1 } && body["overrides"] is JsonArray { Count: <= 500 });
                foreach (var row in body!["overrides"]!.AsArray())
                    AdminUsersContract.Validate(AdminUsersContract.Schema("SectionOverrideWrite"), row?.AsObject() ?? throw new ArgumentException("Invalid section override."));
            }
        }
        if (operation is AdminUsersOperation.CreateInvitation or AdminUsersOperation.ResendInvitation)
        {
            const string capabilityPath = "/api/v2/admin/invitations/capabilities";
            var capability = await Read(capabilityPath);
            RequireCapability(AdminUsersRules.Available(capability), capabilityPath);
            if (operation == AdminUsersOperation.CreateInvitation)
            {
                var profile = !body!.ContainsKey("create_profile") || body.Flag("create_profile");
                Require(profile ? capability.Flag("default_profile") : capability.Flag("profileless"));
                Require(body.Text("delivery") is "link" or "email");
                Require(body.Text("delivery") == "link" ? !body.ContainsKey("email") : body.Text("email").Trim().Length > 0 && capability.Flag("email_delivery"));
            }
            else
            {
                var invitation = Baseline("/api/v2/admin/invitations/" + Segment(write.ResourceId!)).Single().Body;
                Require(invitation.Text("status") is "pending" or "expired");
                Require(!invitation.Flag("create_profile") || capability.Flag("default_profile"));
                Require(body?.Text("delivery") != "email" || invitation.Text("email").Length > 0 && capability.Flag("email_delivery"));
            }
        }
        if (operation == AdminUsersOperation.RevokeInvitation) Baseline("/api/v2/admin/invitations/" + Segment(write.ResourceId!));
        if (operation is AdminUsersOperation.UpdateCode or AdminUsersOperation.TopUpCode or AdminUsersOperation.DeleteCode)
            Require(Baseline("/api/v2/admin/invite-codes").SelectMany(row => row.Body.Items()).Any(row => row.Text("id") == write.ResourceId));
    }
}
