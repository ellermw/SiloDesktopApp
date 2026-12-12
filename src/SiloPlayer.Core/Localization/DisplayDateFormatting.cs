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
        // Don't reuse an hour label or move an attached minute label onto seconds.
        // Unquoted ASCII letters may be format fields (e.g. tt), not unit labels.
        var minuteLabel = minuteEnd > 0 && pattern.AsSpan(minuteEnd) switch
        {
            ['\'' or '"' or '\\', var first, ..] => char.IsLetter(first),
            [var first, ..] => !char.IsAscii(first) && char.IsLetter(first),
            _ => false
        };
        // Remove only a recognized unit, keeping any following annotation or day period.
        if (minuteEnd > 0 && minuteEnd < pattern.Length)
        {
            var suffix = Regex.Match(pattern[minuteEnd..],
                """^\s*(?:'(?<unit>(?:\\.|[^'\\])*)'|"(?<unit>(?:\\.|[^"\\])*)"|(?<unit>(?:\\.)+|[′ʹ’分분]))""");
            var unit = suffix.Groups["unit"].Value.Replace("\\", "").Trim().ToLowerInvariant();
            if (unit is "m" or "min" or "min." or "mins" or "minute" or "minutes" or "分" or "분" or "′" or "ʹ" or "’" or "'")
            {
                pattern = pattern.Remove(minuteEnd, suffix.Length);
                minuteLabel = false;
            }
        }
        var unitSeparator = culture.DateTimeFormat.TimeSeparator.Any(char.IsLetterOrDigit);
        if (minuteLabel || separator.Any(char.IsLetterOrDigit) || (separator == ":" && unitSeparator))
        {
            var numeric = hourEnd > 0 && pattern[hourEnd - 1] == 'h' ? "h:mm:ss tt" : "HH:mm:ss";
            return local.ToString(unitSeparator ? numeric.Replace(":", "':'") : numeric, culture);
        }
        var withSeconds = minuteEnd > 0 ? pattern.Insert(minuteEnd, separator + "ss")
            : hourEnd > 0 ? pattern.Insert(hourEnd, ":mm:ss") : "HH:mm:ss";
        return local.ToString(withSeconds, culture);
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
