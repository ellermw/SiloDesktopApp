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

    public static bool IsConcreteLanguage(string value) =>
        MediaLanguageCatalog.IsLanguageTag(value) && SubtitleAutoSelect.NormalizeConcreteLanguage(value) != null;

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

    public readonly record struct Usage(bool LacksLanguage, bool PreferredUnused, bool FallbackUnused, bool PromptForAlways, bool LanguageUnknown = false)
    {
        public bool HasLanguage => !PromptForAlways && !LanguageUnknown;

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
            language.Baseline == "",
            language.Baseline == null);

        (string? Baseline, IReadOnlyList<string?> Possible) Values(string key)
        {
            var stored = profileRows.FirstOrDefault(row => row.Text("key") == key && AdminUserSettingIdentity.FromRow(row) == identity);
            if (stored != null)
            {
                var value = Read(stored, "value");
                return (value, [value]);
            }
            if (definitions.FirstOrDefault(definition => definition.Text("key") == key) is not { } definition)
                return (null, [null]);
            var scopes = InheritedScopes(definition, identity);
            var source = ResolveInheritance(definition, identity, profileRows);
            var inherit = Read(source.Source, source.Field);
            var varyingScopes = scopes.TakeWhile(scope => scope is not ("profile" or "default")).ToHashSet(StringComparer.Ordinal);
            return (inherit, [inherit, .. profileRows
                .Where(row => row.Text("key") == key && varyingScopes.Contains(row.Text("scope")))
                .Select(row => Read(row, "value"))]);

            // Empty means a known absence. Unknown data must not trigger a language overwrite.
            string? Read(JsonObject source, string field)
            {
                if (!source.TryGetPropertyValue(field, out var node)) return null;
                if (node == null) return key == Language ? "" : null;
                if (node is not JsonValue scalar || !scalar.TryGetValue<string>(out var text)) return null;
                if (key == Mode) return text;
                if (SubtitleAutoSelect.NormalizeConcreteLanguage(text) == null) return "";
                return IsConcreteLanguage(text) ? text : null;
            }
        }
    }

    public readonly record struct Inheritance(JsonObject Source, bool FromProfile, string? VariesBy)
    {
        internal string Field => FromProfile ? "value" : "default_value";
        public JsonNode? Value => Source[Field];

        public string Describe(string profileName, string value, bool preview = true) => AdminUsersText.T(
            "web.admin.users.detail.preferences." + (preview ? "replaces." : "short.") +
            (FromProfile ? "profile" : "appDefaultValue") + (VariesBy == null ? "" : "OrVaries"),
            ("scope", VariesBy ?? ""), ("profile", profileName), ("value", value));
    }

    public static JsonNode? InheritedValue(JsonObject definition, AdminUserSettingIdentity identity, IEnumerable<JsonObject> rows) =>
        ResolveInheritance(definition, identity, rows).Value;

    public static string Replaces(JsonObject definition, AdminUserSettingIdentity identity, IEnumerable<JsonObject> rows,
        string profileName, Func<JsonNode?, string> display)
    {
        var destination = ResolveInheritance(definition, identity, rows);
        return destination.Describe(profileName, display(destination.Value));
    }

    public static Inheritance ResolveInheritance(JsonObject definition, AdminUserSettingIdentity identity, IEnumerable<JsonObject> rows)
    {
        var candidates = rows.Where(row => row.Text("key") == definition.Text("key") && row.Text("profile_id") == identity.ProfileId).ToList();
        string? varies = null;
        foreach (var scope in InheritedScopes(definition, identity))
        {
            if (scope == "default") break;
            var source = candidates.FirstOrDefault(row => row.Text("scope") == scope);
            if (source == null) continue;
            if (scope == "profile") return new(source, true, varies);
            varies ??= scope switch
            {
                "profile_device" => "device", "profile_library" => "library",
                "profile_series" => "series", "profile_client" => "appFamily", _ => null,
            };
        }
        return new(definition, false, varies);
    }

    private static string[] InheritedScopes(JsonObject definition, AdminUserSettingIdentity identity)
    {
        var order = (definition["resolution_order"] as JsonArray ?? []).Select(scope => scope!.GetValue<string>()).ToArray();
        return order[(Array.IndexOf(order, identity.Scope) + 1)..];
    }
}
