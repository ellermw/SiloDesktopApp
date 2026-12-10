namespace SiloPlayer.Core.Services;

/// <summary>
/// The languages a subtitle can be searched for, uploaded in or labelled with (official player/utils/languageNames.ts, #6024): the common
/// language list plus Serbian, Bosnian and Macedonian, which subtitle providers serve. The other language pickers (library metadata
/// language and AI translation among them) keep the common list, whose codes are the only ones the server accepts there.
/// </summary>
public static class SubtitleLanguageChoices
{
    /// <summary>Official COMMON_LANGUAGE_CODES, in its order.</summary>
    public static IReadOnlyList<string> CommonCodes { get; } = Array.AsReadOnly(new[]
    {
        "en", "es", "fr", "de", "it", "pt", "pt-BR", "pt-PT", "nl", "pl", "ru", "zh", "ja", "ko", "ar", "tr", "sv", "da", "no", "fi",
        "hu", "cs", "ro", "he", "th", "vi", "el", "bg", "hr", "sk", "sl", "uk", "id", "ms", "hi", "ta", "te", "bn", "fa",
    });

    /// <summary>Official SUBTITLE_LANGUAGE_CODES.</summary>
    public static IReadOnlyList<string> Codes { get; } = Array.AsReadOnly(CommonCodes.Concat(["sr", "bs", "mk"]).ToArray());

    /// <summary>The English name of a subtitle-only language, which the shared language catalog does not list; null for any other code.</summary>
    public static string? SubtitleOnlyName(string? code) => code?.Trim().ToLowerInvariant() switch
    {
        "sr" => "Serbian",
        "bs" => "Bosnian",
        "mk" => "Macedonian",
        _ => null,
    };

    /// <summary>
    /// The language a subtitle search starts on for a preference such as the profile's subtitle language (official
    /// preferredSubtitleSearchLanguage): the exact tag when it is listed, else its base language, else English. Bokmål and Nynorsk open on
    /// the listed Norwegian.
    /// </summary>
    public static string SearchDefault(string? preferred)
    {
        var tag = preferred?.Trim().Replace('_', '-') ?? "";
        if (tag.Length == 0) return "en";
        var exact = Codes.FirstOrDefault(code => string.Equals(code, tag, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;
        var language = MediaLanguageCatalog.Normalize(tag);
        if (language is "nb" or "nn") language = "no";
        return Codes.Contains(language, StringComparer.Ordinal) ? language : "en";
    }
}
