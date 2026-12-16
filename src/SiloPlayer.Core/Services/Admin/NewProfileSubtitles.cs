using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Settings;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The server copies this sparse snapshot only when it creates a profile.</summary>
public sealed class NewProfileSubtitles
{
    public const string Key = "playback.new_profile_subtitles";
    public const string LanguageKey = "playback.subtitle_language";
    public const string ModeKey = "playback.subtitle_mode";
    public const string ForcedKey = "playback.show_forced_subtitles";
    public const string StyleKey = "playback.subtitle_appearance";

    private readonly JsonObject _values;
    private NewProfileSubtitles(JsonObject values) => _values = values;

    public string Language => _values[LanguageKey]?.GetValue<string>() ?? "";
    public string Mode => _values[ModeKey]?.GetValue<string>() ?? "auto";
    public bool Forced => _values[ForcedKey]?.GetValue<bool>() ?? true;
    public SubtitleAppearance Appearance => SubtitleAppearance.Parse(_values[StyleKey]?.ToJsonString());

    public static NewProfileSubtitles Read(string raw) => new(Parse(raw) ?? new JsonObject());
    public static bool IsValid(string raw) => Parse(raw) != null;

    // The JSON is an object encoded as one string in the revision-checked settings write.
    // Preserve omitted fields and sparse appearance properties on each edit.
    public string WithLanguage(string? tag) => Change(LanguageKey, string.IsNullOrEmpty(tag) ? null : tag);
    public string WithMode(string mode) => Change(ModeKey, mode);
    public string WithForced(bool forced) => Change(ForcedKey, forced);

    private string Change(string key, JsonNode? value)
    {
        var next = _values.DeepClone().AsObject();
        next[key] = value;
        return next.ToJsonString();
    }

    public string WithAppearance(string property, JsonNode value)
    {
        var style = _values[StyleKey]?.DeepClone().AsObject() ?? new JsonObject();
        style[property] = value;
        return Change(StyleKey, style);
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
        LanguageKey => value.ValueKind == JsonValueKind.Null || value.GetString() is { Length: > 0 } tag &&
            tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'),
        ModeKey => value.GetString() is "auto" or "always" or "off",
        ForcedKey => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        StyleKey => ValidObject(value, ValidStyle) && value.EnumerateObject().Any(),
        _ => false,
    };

    private static bool ValidStyle(string name, JsonElement value) => name switch
    {
        "fontSize" => value.GetString() is "small" or "medium" or "large" or "xlarge" or "xxlarge",
        // Other Silo clients can save a named system font. Keep it through unrelated edits.
        "fontFamily" => value.GetString() is { Length: > 0 } family && !family.StartsWith(' ') &&
            family.EnumerateRunes().Count() <= 64 && !family.Any(c => c < ' ' || "\"'(){};:,\\/".Contains(c)),
        "fontColor" or "backgroundColor" or "textOutlineColor" => value.GetString() is { Length: 7 } color &&
            color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit),
        "textOpacity" => value.TryGetInt32(out var text) && text is >= 1 and <= 100,
        "backgroundOpacity" => value.TryGetInt32(out var opacity) && opacity is >= 0 and <= 100,
        "textOutline" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "backgroundStyle" => value.GetString() is "box" or "shadow" or "outline" or "none",
        "position" => value.GetString() is "bottom" or "lower-third" or "top",
        _ => false,
    };
}
