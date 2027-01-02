using System.Text.Json.Nodes;

namespace SiloPlayer.Core.Services.Admin.Users;

public static class AdminUserSubtitlePreferences
{
    public const string Mode = "playback.subtitle_mode";
    public const string Language = "playback.subtitle_language";
    public const string Fallback = "playback.subtitle_fallback_language";
    public const string Forced = "playback.show_forced_subtitles";
    private static readonly string[] Order = [Mode, Language, Fallback, Forced];

    public static bool Includes(string key) => Order.Contains(key);

    public static IEnumerable<JsonObject> InDisplayOrder(IReadOnlyList<JsonObject> definitions)
    {
        var selection = definitions.Where(row => Includes(row.Text("key")))
            .OrderBy(row => Array.IndexOf(Order, row.Text("key"))).ToArray();
        var inserted = false;
        foreach (var definition in definitions)
        {
            if (!Includes(definition.Text("key"))) yield return definition;
            else if (!inserted)
            {
                foreach (var row in selection) yield return row;
                inserted = true;
            }
        }
    }

    public readonly record struct Usage(bool LacksLanguage, bool PreferredUnused, bool FallbackUnused, bool PromptForAlways)
    {
        public bool IsUnused(string key) => key switch
        {
            Language => PreferredUnused,
            Fallback => FallbackUnused,
            _ => false,
        };
    }

    public static Usage Inspect(AdminUserSettingIdentity identity, IReadOnlyList<JsonObject> definitions, IEnumerable<JsonObject> rows)
    {
        var profileRows = rows.Where(row => row.Text("profile_id") == identity.ProfileId).ToArray();
        var mode = Values(Mode);
        var language = Values(Language);
        var off = mode.Possible.All(value => value == "off");
        var noLanguage = language.Possible.All(value => value == "");
        return new(
            identity.Scope != "profile_series" && noLanguage && mode.Possible.All(value => value is "auto" or "always"),
            off,
            off || noLanguage,
            language.Baseline == "");

        (string? Baseline, IReadOnlyList<string?> Possible) Values(string key)
        {
            var stored = profileRows.FirstOrDefault(row => row.Text("key") == key && AdminUserSettingIdentity.FromRow(row) == identity);
            if (stored != null)
            {
                var value = stored.Text("value");
                return (value, [value]);
            }
            if (definitions.FirstOrDefault(definition => definition.Text("key") == key) is not { } definition)
                return (null, [null]);
            var scopes = InheritedScopes(definition, identity);
            var inherit = InheritedValue(definition, identity, profileRows)?.GetValue<string>() ?? "";
            var varyingScopes = scopes.TakeWhile(scope => scope is not ("profile" or "default")).ToHashSet(StringComparer.Ordinal);
            return (inherit, [inherit, .. profileRows
                .Where(row => row.Text("key") == key && varyingScopes.Contains(row.Text("scope")))
                .Select(row => row.Text("value"))]);
        }
    }

    public static JsonNode? InheritedValue(JsonObject definition, AdminUserSettingIdentity identity, IEnumerable<JsonObject> rows)
    {
        var key = definition.Text("key");
        var scopes = InheritedScopes(definition, identity);
        if (scopes.TakeWhile(scope => scope != "default").Contains("profile") &&
            rows.FirstOrDefault(row => row.Text("key") == key && row.Text("scope") == "profile" &&
                row.Text("profile_id") == identity.ProfileId) is { } profile)
            return profile["value"];
        return definition["default_value"];
    }

    public static string Replaces(JsonObject definition, AdminUserSettingIdentity identity, IEnumerable<JsonObject> rows,
        string profileName, Func<JsonNode?, string> display)
    {
        var candidates = rows.Where(row => row.Text("key") == definition.Text("key") && row.Text("profile_id") == identity.ProfileId).ToList();
        string? varies = null;
        foreach (var scope in InheritedScopes(definition, identity))
        {
            if (scope == "default") break;
            var source = candidates.FirstOrDefault(row => row.Text("scope") == scope);
            if (source == null) continue;
            if (scope == "profile") return Format("profile", source["value"]);
            varies ??= scope switch
            {
                "profile_device" => "device", "profile_library" => "library",
                "profile_series" => "series", "profile_client" => "appFamily", _ => null,
            };
        }
        return Format("appDefaultValue", definition["default_value"]);

        string Format(string key, JsonNode? value) => AdminUsersText.T(
            "web.admin.users.detail.preferences.replaces." + key + (varies == null ? "" : "OrVaries"),
            ("scope", varies ?? ""), ("profile", profileName), ("value", display(value)));
    }

    private static string[] InheritedScopes(JsonObject definition, AdminUserSettingIdentity identity)
    {
        var order = (definition["resolution_order"] as JsonArray ?? []).Select(scope => scope!.GetValue<string>()).ToArray();
        return order[(Array.IndexOf(order, identity.Scope) + 1)..];
    }
}
