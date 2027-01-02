using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services;

/// <summary>Device definitions from the official Silo manifest; title-art default metadata is aligned to revision22. Render metadata is never a write authority.</summary>
public sealed record DeviceSettingDefinition(JsonElement Data)
{
    public string Key => Data.GetProperty("key").GetString()!;
    public string Label => Translated("label", Data.GetProperty("label").GetString()!);
    public int ManifestRevision { get; init; } = PlaybackAudioLanguage.OriginalByDefaultRevision;
    public DeviceSettingDefinition AtRevision(int? revision) =>
        Key == PlaybackAudioLanguage.Key && revision is int value ? this with { ManifestRevision = value } : this;
    public string PickerValue(string current) => Key == PlaybackAudioLanguage.Key
        ? PlaybackAudioLanguage.PickerValue(current, ManifestRevision) : current;
    public string Description => Key == PlaybackAudioLanguage.Key && ManifestRevision < PlaybackAudioLanguage.OriginalByDefaultRevision
        ? "Choose which spoken language Silo should prefer first." : Translated("description", Data.GetProperty("description").GetString() ?? "");
    // The Live TV rows read the same catalog text as the profile's Live group, and the fallback language its own; the older rows keep the manifest's English.
    private string Translated(string member, string english) => Key.StartsWith("tv.", StringComparison.Ordinal) || Key == DeviceSubtitleSettings.FallbackKey
        ? AppStrings.Get($"settingsManifest.{Key}.{member}", fallback: english) : english;
    public string Type => Schema.GetProperty("type").GetString()!;
    public string Control => Data.TryGetProperty("recommended_control", out var control) ? control.GetString()! : Type == "boolean" ? "switch" : "text";
    public JsonElement Schema => Data.GetProperty("value_schema");
    public string Unit => Data.TryGetProperty("unit", out var unit) ? unit.GetString()! : "";
    public double Minimum => Schema.TryGetProperty("minimum", out var value) ? value.GetDouble() : 0;
    public double Maximum => Schema.TryGetProperty("maximum", out var value) ? value.GetDouble() : 100;
    public double Step => Schema.TryGetProperty("step", out var value) ? value.GetDouble() : Type == "integer" ? 1 : .05;
    public bool ProfileFirst => Data.TryGetProperty("resolution_order", out var order) && order.GetArrayLength() > 0 && order[0].GetString() == "profile";
    public string Default => Scalar(Data.GetProperty("default_value"));
    public static string Scalar(JsonElement value) => value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "" : value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
    public (string Value, string Label)[] Options => Schema.TryGetProperty("values", out var values)
        ? values.EnumerateArray().Where(value => !value.TryGetProperty("deprecated", out var deprecated) || deprecated.ValueKind != JsonValueKind.True)
            .Select(value => (Scalar(value.GetProperty("value")), value.TryGetProperty("label", out var label)
                ? Translated($"option.{Scalar(value.GetProperty("value"))}", label.GetString()!) : Scalar(value.GetProperty("value")))).ToArray() : [];
    public string Group => Key.Contains("subtitle") || Key == "playback.show_forced_subtitles" ? "Subtitles"
        : Key.Contains("audio") || Key == "player.playback_speed" || Key.StartsWith("ui.theme_music") ? "Sound"
        : Key.Contains("skip") || Key.Contains("auto_play") || Key.Contains("next_up") || Key.Contains("sleep_timer") ? "Episodes" : "Picture";
    public bool AppliesTo(string platform)
    {
        var p = platform.ToLowerInvariant();
        var mapped = p.Contains("web") || p.Contains("browser") ? "web"
            : p.Contains("android-tv") || p.Contains("android_tv") || p.Contains("android tv") ? "android_tv"
            : p.Contains("tvos") || p.Contains("apple tv") ? "tvos"
            : p.Contains("ios") || p.Contains("iphone") || p.Contains("ipad") ? "ios"
            : p.Contains("macos") || p.Contains("mac os") ? "macos"
            : p.Contains("android") ? "android" : null;
        return mapped == null || !Data.TryGetProperty("platforms", out var platforms) || platforms.GetArrayLength() == 0
            || platforms.EnumerateArray().Any(value => value.GetString() == mapped);
    }
}

public static class DeviceSettingDisplay
{
    private static readonly HashSet<string> Hidden = ["ui.theme", "ui.text_scale", "ui.text_weight", "ui.high_contrast", "ui.library_page_state", "ui.remember_library_page_state", "nav.primary_menu", "ui.card_presentation",
        // No player acts on it since Next Up moved to the end of the file (silo-server #4502); a control would save a choice that changes nothing.
        "playback.auto_play_next_preview"];
    private static readonly IReadOnlyList<DeviceSettingDefinition> Definitions = Load();
    private static IReadOnlyList<DeviceSettingDefinition> Load()
    {
        using var stream = typeof(DeviceSettingDisplay).Assembly.GetManifestResourceStream("SiloPlayer.Core.Models.Settings.device-settings.json")!;
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.EnumerateArray().Select(data => new DeviceSettingDefinition(data.Clone())).ToArray();
    }
    public static IReadOnlyList<DeviceSettingDefinition> ForRevision(int revision) => Definitions.Where(definition =>
        !Hidden.Contains(definition.Key) && definition.Data.GetProperty("introduced_in").GetInt32() <= revision
        && !(definition.Key == "playback.auto_skip_intro" && revision >= 7)).Select(definition => definition.AtRevision(revision)).ToArray();
    public static bool CanWrite(ContractEffectiveSettingEntry entry) => entry.ConstraintKind != "locked";
    public static string? InheritedSource(ContractEffectiveSettingEntry entry, string ownerLabel)
        => entry.Source switch
        {
            "profile" => $"From {ownerLabel} profile",
            "default" => Definitions.Any(definition => definition.Key == entry.Key
                && definition.Data.TryGetProperty("admin_default", out var adminDefault) && adminDefault.ValueKind == JsonValueKind.True)
                ? "Server default" : "App default",
            _ => null,
        };
    public static string ConstraintExplanation(ContractEffectiveSettingEntry entry)
    {
        if (entry.ConstraintKind == "locked") return "This is set for your household and can't be changed here.";
        if (entry.StoredValue is { } stored && DeviceSettingDefinition.Scalar(stored) != DeviceSettingDefinition.Scalar(entry.Value))
            return $"Your household settings limit this to {DeviceSettingDefinition.Scalar(entry.Value)}, so your choice of {DeviceSettingDefinition.Scalar(stored)} isn't available right now.";
        return "Your household settings limit this option.";
    }
    public static bool IsDormant(UserDevice device, DateTimeOffset now) => !device.IsCurrentDevice && device.ChangedCount == 0
        && (!DateTimeOffset.TryParse(device.LastSeenAt, out var seen) || now - seen > TimeSpan.FromDays(90));
}
