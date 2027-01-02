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

    private static string[] InheritedScopes(JsonObject definition, AdminUserSettingIdentity identity)
    {
        var order = (definition["resolution_order"] as JsonArray ?? []).Select(scope => scope!.GetValue<string>()).ToArray();
        return order[(Array.IndexOf(order, identity.Scope) + 1)..];
    }
}
