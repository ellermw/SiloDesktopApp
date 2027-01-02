using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Settings;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The server copies this sparse snapshot only when it creates a profile.</summary>
public sealed class NewProfileSubtitles
{
    public const string Key = "playback.new_profile_subtitles";
    public const string LanguageKey = "playback.subtitle_language";
    public const string FallbackKey = "playback.subtitle_fallback_language";
    public const string ModeKey = "playback.subtitle_mode";
    public const string ForcedKey = "playback.show_forced_subtitles";
    public const string StyleKey = "playback.subtitle_appearance";

    private readonly JsonObject _values;
    private NewProfileSubtitles(JsonObject values) => _values = values;

    public string Language => _values[LanguageKey]?.GetValue<string>() ?? "";
    public string Fallback => _values[FallbackKey]?.GetValue<string>() ?? "";
    public string Mode => _values[ModeKey]?.GetValue<string>() ?? "auto";
    public bool Forced => _values[ForcedKey]?.GetValue<bool>() ?? true;
    public SubtitleAppearance Appearance => SubtitleAppearance.Parse(_values[StyleKey]?.ToJsonString());
    public string? Style(string property) => _values[StyleKey]?[property]?.GetValue<string>();

    public static NewProfileSubtitles Read(string raw) => new(Parse(raw) ?? new JsonObject());
    public static bool IsValid(string raw) => ValidationError(raw) == null;

    // Read and rebase legacy language strings intact, but require a valid tag or explicit None on save.
    internal static string? ValidationError(string raw)
    {
        var values = Parse(raw);
        if (values == null) return "Review the subtitle defaults or reset them.";
        if (values[LanguageKey] is { } language && !MediaLanguageCatalog.IsLanguageTag(language.GetValue<string>()))
            return "Choose a valid preferred subtitle language or clear it before saving.";
        if (values[FallbackKey] is { } fallback && !MediaLanguageCatalog.IsLanguageTag(fallback.GetValue<string>()))
            return "Choose a valid fallback subtitle language or clear it before saving.";
        return null;
    }

    // Omit the field rather than sending an explicit None without confirmed support.
    public string WithoutFallback()
    {
        var next = _values.DeepClone().AsObject();
        next.Remove(FallbackKey);
        return SerializeEdit(next);
    }

    internal static bool HasFallbackEdit(string baseline, string draft) =>
        Parse(draft) is { } next && next.ContainsKey(FallbackKey) &&
        (Parse(baseline) is not { } saved || !Same(saved, next, FallbackKey));

    // The JSON is an object encoded as one string in the revision-checked settings write.
    // Preserve omitted fields and sparse appearance properties on each edit.
    public string WithLanguage(string? tag) => Change(LanguageKey, string.IsNullOrEmpty(tag) ? null : tag);
    public string WithFallback(string? tag) => Change(FallbackKey, string.IsNullOrEmpty(tag) ? null : tag);
    public string WithAlwaysOn(string language)
    {
        if (!MediaLanguageCatalog.IsLanguageTag(language)) throw new ArgumentException("Invalid language.", nameof(language));
        return Change(LanguageKey, language, alwaysOn: true);
    }
    public string WithMode(string mode) => Change(ModeKey, mode);
    public string WithForced(bool forced) => Change(ForcedKey, forced);

    private string Change(string key, JsonNode? value, bool alwaysOn = false)
    {
        var next = _values.DeepClone().AsObject();
        next[key] = value;
        if (alwaysOn) next[ModeKey] = "always";
        return SerializeEdit(next);
    }

    private static string SerializeEdit(JsonObject next)
    {
        // The picker shows a legacy empty string as None. Leave an omitted language omitted.
        if (next[LanguageKey]?.GetValue<string>() == "") next[LanguageKey] = null;
        if (next[FallbackKey]?.GetValue<string>() == "") next[FallbackKey] = null;
        return next.ToJsonString();
    }

    public string WithAppearance(string property, JsonNode value)
    {
        var style = _values[StyleKey]?.DeepClone().AsObject() ?? new JsonObject();
        style[property] = value;
        return Change(StyleKey, style);
    }

    private static bool Same(JsonObject a, JsonObject b, string key) =>
        a.ContainsKey(key) == b.ContainsKey(key) && JsonNode.DeepEquals(a[key], b[key]);

    // Replay only local changes on the fresh snapshot. A missing language and explicit null differ.
    internal static (string Draft, bool Conflict) Rebase(string baseline, string draft, string latest)
    {
        if (baseline == latest || draft == latest) return (draft, false);
        var original = Parse(baseline);
        var local = Parse(draft);
        var server = Parse(latest);
        if (original == null || local == null || server == null) return (draft, true);
        if (JsonNode.DeepEquals(local, server)) return (latest, false);
        // Reset intentionally replaces the whole object. Never silently reset a newer snapshot.
        if (local.Count == 0) return (draft, !JsonNode.DeepEquals(original, server));

        var merged = server.DeepClone().AsObject();
        var conflict = false;
        Merge(original, local, merged, appearance: false);
        return (JsonNode.DeepEquals(merged, server) ? latest : merged.ToJsonString(), conflict);

        void Merge(JsonObject before, JsonObject edited, JsonObject target, bool appearance)
        {
            foreach (var key in before.Select(p => p.Key).Union(edited.Select(p => p.Key)))
            {
                if (Same(before, edited, key) || Same(edited, target, key)) continue;
                if (!appearance && key == StyleKey && edited[key] is JsonObject style)
                {
                    var next = target[key] as JsonObject ?? new JsonObject();
                    Merge(before[key] as JsonObject ?? new JsonObject(), style, next, appearance: true);
                    if (next.Count == 0) target.Remove(key);
                    else if (next.Parent == null) target[key] = next;
                    continue;
                }
                if (!Same(before, target, key)) conflict = true;
                if (edited.TryGetPropertyValue(key, out var value)) target[key] = value?.DeepClone();
                else target.Remove(key);
            }
        }
    }

    private static JsonObject? Parse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (!ValidObject(doc.RootElement, ValidField)) return null;
            return JsonNode.Parse(raw)!.AsObject();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { return null; }
    }

    private static bool ValidObject(JsonElement value, Func<string, JsonElement, bool> validate)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!seen.Add(field.Name) || !validate(field.Name, field.Value)) return false;
        return true;
    }

    private static bool ValidField(string key, JsonElement value) => key switch
    {
        LanguageKey or FallbackKey => value.ValueKind == JsonValueKind.Null || value.GetString() is not null,
        ModeKey => value.GetString() is { Length: > 0 },
        ForcedKey => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        StyleKey => ValidObject(value, ValidStyle) && value.EnumerateObject().Any(),
        // Preserve settings added by newer servers. The server validates the complete draft.
        _ => true,
    };

    private static bool ValidStyle(string name, JsonElement value) => name switch
    {
        "fontSize" or "backgroundStyle" or "position" => value.GetString() is { Length: > 0 },
        // Other Silo clients can save a named system font. Keep it through unrelated edits.
        "fontFamily" => value.GetString() is { Length: > 0 } family && !family.StartsWith(' ') &&
            family.EnumerateRunes().Count() <= 64 && !family.Any(c => c < ' ' || "\"'(){};:,\\/".Contains(c)),
        "fontColor" or "backgroundColor" or "textOutlineColor" => value.GetString() is { Length: 7 } color &&
            color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit),
        "textOpacity" => value.TryGetInt32(out var text) && text is >= 1 and <= 100,
        "backgroundOpacity" => value.TryGetInt32(out var opacity) && opacity is >= 0 and <= 100,
        "textOutline" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        // Preserve settings added by newer servers. The server validates the complete draft.
        _ => true,
    };
}
