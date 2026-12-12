using System.Globalization;
using System.Text.RegularExpressions;

namespace SiloPlayer.Core.Localization;

/// <summary>Presentation-only dates and times; explicit numeric preferences remain invariant.</summary>
public static class DisplayDateFormatting
{
    public static string Date(DateTime value, string? preference, CultureInfo culture, bool localized, bool medium = false)
    {
        if (preference == "YYYY-MM-DD") return value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (medium) return MonthNameDate(value, preference, culture, localized);
        return preference switch
        {
            "DD/MM/YYYY" => value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            "MM/DD/YYYY" => value.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture),
            _ => value.ToString("d", culture),
        };
    }

    public static string TimeWithSeconds(DateTimeOffset local, string? preference, CultureInfo culture)
    {
        if (preference == "12h") return local.ToString("h:mm:ss tt", CultureInfo.InvariantCulture);
        if (preference == "24h") return local.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

        // Windows allows a long time without seconds. Keep the clock and day period in place,
        // ignoring quoted or escaped letters when locating the actual time fields.
        var pattern = culture.DateTimeFormat.LongTimePattern;
        var hourEnd = 0;
        var minuteEnd = 0;
        var separator = ":";
        foreach (Match field in Regex.Matches(pattern, """\\.|'(?:\\.|[^'\\])*'|"(?:\\.|[^"\\])*"|[Hh]+|m+|s+"""))
        {
            switch (field.Value[0])
            {
                case 'h' or 'H': hourEnd = field.Index + field.Length; break;
                case 'm':
                    if (hourEnd > 0 && field.Index > hourEnd) separator = pattern[hourEnd..field.Index];
                    minuteEnd = field.Index + field.Length;
                    break;
                case 's': return local.ToString(field.Length == 1 ? pattern.Insert(field.Index, "s") : pattern, culture);
            }
        }
        // Don't reuse an hour label as the minute-to-second separator.
        var unitSeparator = culture.DateTimeFormat.TimeSeparator.Any(char.IsLetterOrDigit);
        if (separator.Any(char.IsLetterOrDigit) || (separator == ":" && unitSeparator))
        {
            var numeric = hourEnd > 0 && pattern[hourEnd - 1] == 'h' ? "h:mm:ss tt" : "HH:mm:ss";
            return local.ToString(unitSeparator ? numeric.Replace(":", "':'") : numeric, culture);
        }
        var withSeconds = minuteEnd > 0 ? WithoutMinuteLabel(pattern, minuteEnd).Insert(minuteEnd, separator + "ss")
            : hourEnd > 0 ? pattern.Insert(hourEnd, ":mm:ss") : "HH:mm:ss";
        return local.ToString(withSeconds, culture);
    }

    private static string WithoutMinuteLabel(string pattern, int minuteEnd)
    {
        if (minuteEnd == pattern.Length) return pattern;

        // Stop before an adjacent day period or offset, but keep the final t in labels like phút.
        var suffix = Regex.Match(pattern[minuteEnd..],
            """^\s*(?:'(?<quoted>(?:\\.|[^'\\])*)'|"(?<quoted>(?:\\.|[^"\\])*)"|(?<bare>(?:\\.|(?!(?<![A-Za-zÀ-ɏḀ-ỿ\p{M}])(?:t{1,2}|z{1,3}|K)(?![\p{L}\p{M}]))[\p{L}\p{M}\p{S}′’])+)\.?)""");
        if (!suffix.Success || suffix.Groups["bare"].Value is "t" or "z" or "zz" or "zzz" or "K")
            return pattern;

        var quoted = suffix.Groups["quoted"];
        if (quoted.Success)
        {
            // Keep whole-time annotations and quoted prose. A parenthetical note can also
            // share the unit's quotes; retain it without moving the unit onto the seconds.
            var text = quoted.Value.Trim();
            if (text.ToLowerInvariant() is "hours" or "local" or "utc" or "gmt" or "uhr" or "uur" or "h" or "hrs"
                || (text is not ("MIN" or "MINS") && Regex.IsMatch(text, @"^[A-Z]{2,5}$")))
                return pattern;
            var label = Regex.Match(text, @"^(?:[\p{L}\p{M}\p{S}′’']+\.?|(?:\\.)+)\s*(?<note>[\p{Ps}\p{Pi}].*)?$");
            if (!label.Success)
                return quoted.Index == 1 && quoted.Length > 0 && char.IsLetter(quoted.Value, 0)
                    ? pattern.Remove(minuteEnd, suffix.Length) : pattern;
            if (label.Groups["note"] is { Success: true } note)
            {
                var quote = pattern[minuteEnd + quoted.Index - 1];
                return pattern.Remove(minuteEnd, suffix.Length).Insert(minuteEnd, $" {quote}{note.Value}{quote}");
            }
        }
        return pattern.Remove(minuteEnd, suffix.Length);
    }

    public static string MonthNameDate(DateTime value, string? preference, CultureInfo culture, bool localized, bool year = true)
    {
        if (!localized)
            culture = preference switch
            {
                "DD/MM/YYYY" => CultureInfo.GetCultureInfo("en-GB"),
                "MM/DD/YYYY" => CultureInfo.GetCultureInfo("en-US"),
                _ => culture,
            };
        var pattern = culture.TwoLetterISOLanguageName switch
        {
            "ja" or "zh" => year ? "yyyy年M月d日" : "M月d日",
            "de" => year ? "d. MMM yyyy" : "d. MMM",
            "es" or "fr" or "ar" => year ? "d MMM yyyy" : "d MMM",
            "pt" => year ? "d 'de' MMM 'de' yyyy" : "d 'de' MMM",
            "en" => culture.DateTimeFormat.MonthDayPattern.TrimStart().StartsWith('d')
                ? (year ? "d MMM yyyy" : "d MMM") : (year ? "MMM d, yyyy" : "MMM d"),
            // Other device locales retain their own field order and punctuation.
            _ => year
                ? Regex.Replace(culture.DateTimeFormat.LongDatePattern, @"dddd[\s,]*|[\s,]*dddd", "").Replace("MMMM", "MMM")
                : culture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM"),
        };
        return value.ToString(pattern, culture);
    }
}
