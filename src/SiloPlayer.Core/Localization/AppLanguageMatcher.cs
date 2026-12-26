using System.Globalization;

namespace SiloPlayer.Core.Localization;

/// <summary>
/// Language-tag canonicalization and the shared client matching rule
/// (docs/architecture/i18n.md "Matching"): a regional tag matches its own
/// regional variant when one ships (<c>pt-PT</c> → <c>pt-PT</c>) and its
/// language otherwise (<c>es-MX</c> → <c>es</c>, <c>pt</c>/<c>pt-AO</c> → <c>pt-BR</c>),
/// and Chinese matches by script (<c>zh</c>, <c>zh-CN</c>, <c>zh-SG</c> →
/// <c>zh-Hans</c>; <c>zh-TW</c>, <c>zh-HK</c>, <c>zh-MO</c>, <c>zh-Hant</c> →
/// <c>zh-Hant</c>). Norwegian <c>no</c> matches <c>nb</c>; <c>nn</c> remains
/// unmatched. Tags are compared after filling the likely script of each shipped
/// language, as the web compares maximized tags.
/// </summary>
public static class AppLanguageMatcher
{
    // Names the web's canonicalLanguageTag accepts for stored values.
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["arabic"] = "ar",
        ["english"] = "en",
        ["spanish"] = "es",
        ["french"] = "fr",
        ["german"] = "de",
        ["portuguese"] = "pt",
        ["brazilian portuguese"] = "pt-BR",
        ["portuguese (brazil)"] = "pt-BR",
        ["chinese (traditional)"] = "zh-Hant",
        ["traditional chinese"] = "zh-Hant",
    };

    // Canonical language aliases. Only interface matching treats Norwegian as Bokmål.
    private static readonly Dictionary<string, string> LanguageAliases = new(StringComparer.Ordinal)
    {
        ["iw"] = "he", ["in"] = "id", ["ji"] = "yi", ["jw"] = "jv", ["mo"] = "ro",
        ["eng"] = "en", ["spa"] = "es", ["deu"] = "de", ["ger"] = "de", ["fra"] = "fr", ["fre"] = "fr", ["por"] = "pt",
        ["nld"] = "nl", ["dut"] = "nl", ["ita"] = "it", ["pol"] = "pl", ["tur"] = "tr", ["swe"] = "sv", ["dan"] = "da",
        ["nob"] = "nb", ["nor"] = "no", ["fin"] = "fi", ["ces"] = "cs", ["cze"] = "cs", ["hrv"] = "hr", ["scr"] = "hr",
        ["hun"] = "hu", ["ron"] = "ro", ["rum"] = "ro", ["mol"] = "ro", ["slk"] = "sk", ["slo"] = "sk", ["slv"] = "sl",
        ["cat"] = "ca", ["lit"] = "lt", ["lav"] = "lv", ["lvs"] = "lv", ["est"] = "et", ["ekk"] = "et", ["ind"] = "id",
        ["msa"] = "ms", ["may"] = "ms", ["zsm"] = "ms", ["vie"] = "vi", ["ell"] = "el", ["gre"] = "el", ["bul"] = "bg",
        ["rus"] = "ru", ["ukr"] = "uk", ["hin"] = "hi", ["tha"] = "th", ["jpn"] = "ja", ["kor"] = "ko", ["heb"] = "he",
        ["zho"] = "zh", ["chi"] = "zh", ["cmn"] = "zh", ["ara"] = "ar", ["arb"] = "ar",
    };

    // Numeric territory aliases for languages whose region determines the catalog or script.
    private static readonly Dictionary<string, string> RegionAliases = new(StringComparer.Ordinal)
    {
        ["076"] = "BR", ["620"] = "PT",
        ["156"] = "CN", ["702"] = "SG", ["158"] = "TW", ["344"] = "HK", ["446"] = "MO",
    };

    // CLDR likely scripts for the languages the catalogs ship (and Chinese regions).
    private static readonly Dictionary<string, string> LikelyScripts = new(StringComparer.Ordinal)
    {
        ["en"] = "Latn", ["es"] = "Latn", ["de"] = "Latn", ["fr"] = "Latn", ["pt"] = "Latn",
        ["ja"] = "Jpan", ["ar"] = "Arab", ["zh"] = "Hans",
        ["nl"] = "Latn", ["it"] = "Latn", ["pl"] = "Latn", ["tr"] = "Latn", ["sv"] = "Latn",
        ["da"] = "Latn", ["nb"] = "Latn", ["fi"] = "Latn", ["cs"] = "Latn", ["hr"] = "Latn",
        ["ru"] = "Cyrl", ["uk"] = "Cyrl", ["ko"] = "Kore",
        ["hu"] = "Latn", ["ro"] = "Latn", ["sk"] = "Latn", ["sl"] = "Latn", ["ca"] = "Latn", ["lt"] = "Latn",
        ["lv"] = "Latn", ["et"] = "Latn", ["id"] = "Latn", ["ms"] = "Latn", ["vi"] = "Latn",
        ["el"] = "Grek", ["bg"] = "Cyrl", ["hi"] = "Deva", ["th"] = "Thai", ["he"] = "Hebr",
    };

    // CLDR likely regions, only for a language shipped in more than one regional variant: a bare tag maximizes to this one.
    private static readonly Dictionary<string, string> LikelyRegions = new(StringComparer.Ordinal) { ["pt"] = "BR" };

    private static readonly HashSet<string> TraditionalChineseRegions = new(StringComparer.Ordinal) { "TW", "HK", "MO" };

    /// <summary>
    /// The canonical form of a structurally valid language tag with a
    /// 2–3 letter primary subtag, or null otherwise. Only for
    /// comparison and display; stored values are never rewritten by reading.
    /// </summary>
    public static string? Canonicalize(string? value) => Canonicalize(value, forInterface: true);

    internal static string? Canonicalize(string? value, bool forInterface)
    {
        if (value == null) return null;
        var trimmed = value.Trim();
        if (Aliases.TryGetValue(trimmed, out var alias)) trimmed = alias;
        if (trimmed.Length == 0) return null;
        var parts = trimmed.Replace('_', '-').Split('-');
        if (parts.Any(part => part.Length is 0 or > 8 || !part.All(char.IsAsciiLetterOrDigit))) return null;
        var language = parts[0].ToLowerInvariant();
        if (language.Length is < 2 or > 3 || !language.All(char.IsAsciiLetter)) return null;
        if (LanguageAliases.TryGetValue(language, out var replacement)) language = replacement;
        if (forInterface && language == "no") language = "nb";
        if (!forInterface && language == "nno") language = "nn";
        var result = new List<string> { language };
        var index = 1;
        if (index < parts.Length && IsScript(parts[index]))
            result.Add(char.ToUpperInvariant(parts[index][0]) + parts[index++][1..].ToLowerInvariant());
        if (index < parts.Length && IsRegion(parts[index]))
        {
            var region = parts[index++].ToUpperInvariant();
            result.Add(RegionAliases.GetValueOrDefault(region, region));
        }
        if (index < parts.Length && !IsValidSuffix(parts, index)) return null;
        for (; index < parts.Length; index++) result.Add(parts[index].ToLowerInvariant());
        return string.Join('-', result);
    }

    private static bool IsScript(string part) => part.Length == 4 && part.All(char.IsAsciiLetter);

    private static bool IsRegion(string part) => part.Length == 2 && part.All(char.IsAsciiLetter)
                                                 || part.Length == 3 && part.All(char.IsAsciiDigit);

    private static bool ReadVariants(ReadOnlySpan<string> parts, ref int index)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (index < parts.Length && (parts[index].Length >= 5 || parts[index].Length == 4 && char.IsAsciiDigit(parts[index][0])))
            if (!seen.Add(parts[index++])) return false;
        return true;
    }

    // All subtags already contain 1–8 ASCII letters or digits. Check their order
    // and payloads before matching just the language, script and region.
    private static bool IsValidSuffix(string[] parts, int index)
    {
        if (!ReadVariants(parts, ref index)) return false;
        var singletons = new HashSet<char>();
        while (index < parts.Length)
        {
            var part = parts[index++];
            if (part.Length != 1 || index == parts.Length) return false;
            var singleton = char.ToLowerInvariant(part[0]);
            if (singleton == 'x') return true; // Private use consumes the rest, even one-character subtags.
            if (!singletons.Add(singleton)) return false;
            var start = index;
            while (index < parts.Length && parts[index].Length > 1)
            {
                var subtag = parts[index++];
                // Two-character Unicode locale keys must end in a letter.
                if (singleton == 'u' && subtag.Length == 2 && !char.IsAsciiLetter(subtag[1])) return false;
            }
            if (index == start) return false;
            if (singleton == 't' && !IsValidTransform(parts.AsSpan(start, index - start))) return false;
        }
        return true;
    }

    // A transformed-content extension has an optional source locale followed
    // by zero or more letter-digit keys, each with at least one value.
    private static bool IsValidTransform(ReadOnlySpan<string> parts)
    {
        var index = 0;
        if (parts[0].All(char.IsAsciiLetter))
        {
            if (parts[0].Length == 4) return false;
            index++;
            if (index < parts.Length && IsScript(parts[index])) index++;
            if (index < parts.Length && IsRegion(parts[index])) index++;
            if (!ReadVariants(parts, ref index)) return false;
        }
        while (index < parts.Length)
        {
            var key = parts[index++];
            if (key.Length != 2 || !char.IsAsciiLetter(key[0]) || !char.IsAsciiDigit(key[1])) return false;
            if (index == parts.Length || parts[index].Length < 3) return false;
            while (index < parts.Length && parts[index].Length >= 3) index++;
        }
        return true;
    }

    /// <summary>
    /// The shipped language a tag selects, or null: the one with the same language and script, preferring the one
    /// for the same region, else the first listed.
    /// </summary>
    public static string? Match(string? tag, IEnumerable<string> shipped)
    {
        var wanted = Maximize(Canonicalize(tag));
        if (wanted == null) return null;
        string? first = null;
        foreach (var candidate in shipped)
        {
            if (Maximize(Canonicalize(candidate)) is not { } s || s.Language != wanted.Value.Language || s.Script != wanted.Value.Script) continue;
            if (s.Region == wanted.Value.Region) return candidate;
            first ??= candidate;
        }
        return first;
    }

    /// <summary>The shipped language a tag selects among the desktop's catalogs, or null.</summary>
    public static string? MatchShipped(string? tag) => Match(tag, MessageCatalog.ShippedLanguages.Select(language => language.Tag));

    /// <summary>The primary language subtag of a tag, or "" when it is not a tag.</summary>
    public static string LanguageOf(string? tag) => Canonicalize(tag)?.Split('-')[0] ?? "";

    private static (string Language, string Script, string? Region)? Maximize(string? canonical)
    {
        if (canonical == null) return null;
        var parts = canonical.Split('-');
        var language = parts[0];
        string? script = parts.Length > 1 && parts[1].Length == 4 && char.IsAsciiLetterUpper(parts[1][0]) ? parts[1] : null;
        var regionIndex = script == null ? 1 : 2;
        var region = regionIndex < parts.Length && IsRegion(parts[regionIndex]) ? parts[regionIndex] : null;
        if (script == null)
        {
            if (language == "zh") script = region != null && TraditionalChineseRegions.Contains(region) ? "Hant" : "Hans";
            else script = LikelyScripts.GetValueOrDefault(language) ?? "";
        }
        return (language, script, region ?? LikelyRegions.GetValueOrDefault(language));
    }

    /// <summary>A culture for a tag when the platform knows it, else null.</summary>
    public static CultureInfo? TryCulture(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        try { return CultureInfo.GetCultureInfo(tag); }
        catch (CultureNotFoundException) { return null; }
    }
}
