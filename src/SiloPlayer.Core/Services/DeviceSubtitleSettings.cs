namespace SiloPlayer.Core.Services;

/// <summary>
/// The device settings that choose a subtitle track, as both device pages show them (official 592fda18
/// <c>subtitleSettings.ts</c> and <c>subtitleBehavior.ts</c>).
/// </summary>
public static class DeviceSubtitleSettings
{
    public const string ModeKey = "playback.subtitle_mode";
    public const string LanguageKey = "playback.subtitle_language";
    /// <summary>Settings contract revision 40. The device catalogs withhold it from an older server.</summary>
    public const string FallbackKey = "playback.subtitle_fallback_language";
    public const string ForcedKey = "playback.show_forced_subtitles";
    public const string AlwaysOn = "always";

    private static readonly string[] SelectionOrder = [ModeKey, LanguageKey, FallbackKey, ForcedKey];

    /// <summary>Puts these settings together, in their shared order, where the first of them stands. Everything else keeps its order.</summary>
    public static IReadOnlyList<T> InOrder<T>(IEnumerable<T> items, Func<T, string> keyOf)
    {
        var rows = items.ToList();
        bool IsSelection(T item) => SelectionOrder.Contains(keyOf(item), StringComparer.Ordinal);
        var first = rows.FindIndex(IsSelection);
        if (first < 0) return rows;
        var selection = rows.Where(IsSelection).OrderBy(item => Array.IndexOf(SelectionOrder, keyOf(item))).ToArray();
        rows.RemoveAll(IsSelection);
        rows.InsertRange(first, selection);
        return rows;
    }

    /// <summary>The row that carries the missing-language note: the language's own, or the behavior's when only that one is listed.</summary>
    public static string NoteKey(IEnumerable<string> keys) => keys.Contains(LanguageKey, StringComparer.Ordinal) ? LanguageKey : ModeKey;
}

/// <summary>
/// The subtitle behavior and preferred language in effect on a device. Null means the value is not known;
/// an empty <paramref name="Language"/> means none, whether inherited or chosen for the device.
/// </summary>
public readonly record struct DeviceSubtitleSelection(string? Mode, string? Language)
{
    private bool KnownMissingLanguage => Language != null && !SubtitleAutoSelect.IsConcreteLanguageTag(Language);

    /// <summary>Nothing would use the setting: a subtitle language while subtitles are Off, or a fallback with no preferred language.</summary>
    public bool Unused(string key) => key switch
    {
        DeviceSubtitleSettings.LanguageKey => Mode == "off",
        DeviceSubtitleSettings.FallbackKey => Mode == "off" || KnownMissingLanguage,
        _ => false,
    };

    /// <summary>Always on has nothing to choose subtitles by until a language is set.</summary>
    public bool NeedsLanguageFor(string mode) => mode == DeviceSubtitleSettings.AlwaysOn && KnownMissingLanguage;

    public bool LacksLanguage => (Mode is "auto" or DeviceSubtitleSettings.AlwaysOn) && KnownMissingLanguage;
}
