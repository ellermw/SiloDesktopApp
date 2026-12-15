using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services;

/// <summary>Manifest 35 makes null an explicit original-language choice. Removing an override still inherits.</summary>
public static class PlaybackAudioLanguage
{
    public const string Key = "playback.audio_language";
    public const string Original = "x-silo-original";
    public const int OriginalByDefaultRevision = 35;

    public static bool IsOriginal(string? value) =>
        string.Equals(value?.Trim(), Original, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value?.Trim(), "original", StringComparison.OrdinalIgnoreCase);

    public static string OriginalLabel =>
        AppStrings.Get("web.settings.metadataLanguage.originalLanguage", fallback: "Original language");

    public static string UnsetLabel(int revision) =>
        revision >= OriginalByDefaultRevision ? OriginalLabel : "No preference";

    public static string PickerValue(string? value, int revision)
    {
        if (!IsOriginal(value)) return value ?? "";
        if (revision >= OriginalByDefaultRevision) return "";
        return revision >= 9 ? Original : "original";
    }

    // On the library preferences endpoint the empty tag clears the row. A
    // stored null comes back as x-silo-original to preserve this distinction.
    public static string LibraryValue(string? value) => IsOriginal(value) ? Original : value ?? "";
}
