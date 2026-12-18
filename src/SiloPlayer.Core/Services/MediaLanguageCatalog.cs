namespace SiloPlayer.Core.Services;

/// <summary>
/// The canonical ISO 639-1 language choices exposed by the current Silo WebUI.
/// Keep this list aligned with web/src/player/utils/languageNames.ts.
/// </summary>
public static class MediaLanguageCatalog
{
    public sealed record Language(string Code, string Label);

    public static IReadOnlyList<Language> All { get; } =
    [
        new("ar", "Arabic"),
        new("bn", "Bengali"),
        new("bg", "Bulgarian"),
        new("zh", "Chinese"),
        new("zh-Hans", "Chinese (Simplified)"),
        new("zh-Hant", "Chinese (Traditional)"),
        new("hr", "Croatian"),
        new("cs", "Czech"),
        new("da", "Danish"),
        new("nl", "Dutch"),
        new("en", "English"),
        new("en-US", "English (United States)"),
        new("en-GB", "English (United Kingdom)"),
        new("fi", "Finnish"),
        new("fr", "French"),
        new("fr-CA", "French (Canada)"),
        new("de", "German"),
        new("el", "Greek"),
        new("he", "Hebrew"),
        new("hi", "Hindi"),
        new("hu", "Hungarian"),
        new("id", "Indonesian"),
        new("it", "Italian"),
        new("ja", "Japanese"),
        new("ko", "Korean"),
        new("ms", "Malay"),
        new("no", "Norwegian"),
        new("fa", "Persian"),
        new("pl", "Polish"),
        new("pt", "Portuguese"),
        new("pt-BR", "Portuguese (Brazil)"),
        new("pt-PT", "Portuguese (Portugal)"),
        new("ro", "Romanian"),
        new("ru", "Russian"),
        new("sk", "Slovak"),
        new("sl", "Slovenian"),
        new("es", "Spanish"),
        new("es-419", "Spanish (Latin America)"),
        new("es-ES", "Spanish (Spain)"),
        new("sv", "Swedish"),
        new("ta", "Tamil"),
        new("te", "Telugu"),
        new("th", "Thai"),
        new("tr", "Turkish"),
        new("uk", "Ukrainian"),
        new("vi", "Vietnamese"),
    ];

    // Like the web picker, accept off-list locales, not arbitrary words or partial extensions.
    public static bool IsLanguageTag(string value)
    {
        var parts = value.Replace('_', '-').Split('-');
        if (parts[0].Length is not (2 or 3) ||
            parts.Any(part => part.Length is 0 or > 8 || !part.All(char.IsAsciiLetterOrDigit))) return false;

        var i = 0;
        if (!ReadLanguageId(parts, ref i)) return false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (i < parts.Length)
        {
            var singleton = parts[i++];
            if (singleton.Length != 1 || !seen.Add(singleton) || i == parts.Length) return false;
            if (singleton is "x" or "X") return true; // remaining private-use subtags may be single characters
            if (parts[i].Length < 2) return false;
            if (singleton is "t" or "T")
            {
                // Optional source locale, then letter-digit keys with one or more 3–8 character values.
                if (!IsTransformKey(parts[i]) && !ReadLanguageId(parts, ref i)) return false;
                while (i < parts.Length && parts[i].Length > 1)
                {
                    if (!IsTransformKey(parts[i++]) || i == parts.Length || parts[i].Length < 3) return false;
                    while (i < parts.Length && parts[i].Length >= 3) i++;
                }
                continue;
            }
            while (i < parts.Length && parts[i].Length >= 2)
            {
                // In a Unicode extension, two-character subtags are keys and must end in a letter.
                if (singleton is "u" or "U" && parts[i].Length == 2 && !char.IsAsciiLetter(parts[i][1])) return false;
                i++;
            }
        }
        return true;
    }

    private static bool IsTransformKey(string part) =>
        part.Length == 2 && char.IsAsciiLetter(part[0]) && char.IsAsciiDigit(part[1]);

    private static bool ReadLanguageId(string[] parts, ref int i)
    {
        var language = parts[i++];
        if (language.Length is not (2 or 3 or >= 5) || !language.All(char.IsAsciiLetter)) return false;
        if (i < parts.Length && parts[i].Length == 4 && parts[i].All(char.IsAsciiLetter)) i++; // script
        if (i < parts.Length && (parts[i].Length == 2 && parts[i].All(char.IsAsciiLetter) ||
            parts[i].Length == 3 && parts[i].All(char.IsAsciiDigit))) i++; // region

        var variants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (i < parts.Length && (parts[i].Length >= 5 || parts[i].Length == 4 && char.IsAsciiDigit(parts[i][0])))
            if (!variants.Add(parts[i++])) return false;
        return true;
    }

    public static string Label(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return "Unknown";

        var normalized = Normalize(code);
        return All.FirstOrDefault(language => language.Code == normalized)?.Label
            ?? char.ToUpperInvariant(code[0]) + code[1..];
    }

    public static string Normalize(string? code)
    {
        var normalized = code?.Trim().ToLowerInvariant() ?? "";
        var separator = normalized.IndexOfAny(['-', '_']);
        if (separator >= 0)
            normalized = normalized[..separator];

        return ThreeLetterAliases.TryGetValue(normalized, out var twoLetter)
            ? twoLetter
            : normalized;
    }

    private static readonly IReadOnlyDictionary<string, string> ThreeLetterAliases =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["eng"] = "en", ["spa"] = "es", ["fre"] = "fr", ["fra"] = "fr",
            ["ger"] = "de", ["deu"] = "de", ["ita"] = "it", ["por"] = "pt",
            ["dut"] = "nl", ["nld"] = "nl", ["pol"] = "pl", ["rus"] = "ru",
            ["chi"] = "zh", ["zho"] = "zh", ["jpn"] = "ja", ["kor"] = "ko",
            ["ara"] = "ar", ["tur"] = "tr", ["swe"] = "sv", ["dan"] = "da",
            ["nor"] = "no", ["fin"] = "fi", ["hun"] = "hu", ["cze"] = "cs",
            ["ces"] = "cs", ["rum"] = "ro", ["ron"] = "ro", ["heb"] = "he",
            ["tha"] = "th", ["vie"] = "vi", ["gre"] = "el", ["ell"] = "el",
            ["bul"] = "bg", ["hrv"] = "hr", ["slo"] = "sk", ["slk"] = "sk",
            ["slv"] = "sl", ["ukr"] = "uk", ["ind"] = "id", ["may"] = "ms",
            ["msa"] = "ms", ["hin"] = "hi", ["tam"] = "ta", ["tel"] = "te",
            ["ben"] = "bn", ["per"] = "fa", ["fas"] = "fa",
        };
}
