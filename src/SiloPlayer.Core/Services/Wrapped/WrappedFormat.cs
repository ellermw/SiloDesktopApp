using System.Globalization;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.Wrapped;

/// <summary>Times, days and names in the recap (official <c>wrappedFormat.ts</c>), always on the Gregorian calendar.</summary>
public static class WrappedFormat
{
    /// <summary>A catalog message, or its exact English while the catalog in use has none.</summary>
    public static string T(string key, string english, params ReadOnlySpan<(string Name, object? Value)> values)
    {
        if (values.IsEmpty) return AppStrings.Get(key, null, english);
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in values) arguments[name] = value;
        return AppStrings.Get(key, arguments, english);
    }

    /// <summary>A number inside an English plural: "1,204".</summary>
    public static string Count(long count) => count.ToString("N0", CultureInfo.GetCultureInfo("en-US"));

    /// <summary>A number that stands alone, such as a year.</summary>
    public static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Duration(double seconds)
    {
        if (seconds < 60)
        {
            var whole = (long)Math.Ceiling(Math.Max(0, seconds));
            return IcuUnits.SecondsNarrow(AppStrings.FormatCulture.Name, whole) ?? whole + "s";
        }
        var minutes = (long)Math.Floor(seconds / 60 + .5);
        var hours = minutes / 60;
        var rest = minutes % 60;
        return hours > 0
            ? T("web.common.format.runtime.hoursMinutes", $"{hours}h {rest}m", ("hours", hours), ("minutes", rest))
            : T("web.common.format.runtime.minutes", $"{rest}m", ("count", rest), ("count_text", Number(rest)));
    }

    /// <summary>"3 days".</summary>
    public static string DayCount(long days)
        => IcuUnits.Days(AppStrings.FormatCulture.Name, days) ?? (days == 1 ? "1 day" : Count(days) + " days");

    /// <summary>January is 0.</summary>
    public static string MonthName(int index) => Gregorian().GetMonthName(index + 1);
    public static string MonthShort(int index) => Gregorian().GetAbbreviatedMonthName(index + 1);

    /// <summary>The single letter under a bar.</summary>
    public static string MonthNarrow(int index)
    {
        // A region may keep another calendar, whose months these are not.
        var name = AppStrings.FormatCulture.TwoLetterISOLanguageName;
        return IcuDates.Format(name == "ar" ? "ar" : name + "@calendar=gregorian", "UTC", "LLLLL", new DateTimeOffset(2000, index + 1, 1, 12, 0, 0, TimeSpan.Zero))
            ?? StringInfo.GetNextTextElement(MonthShort(index)).ToUpper(AppStrings.FormatCulture);
    }

    /// <summary>1 is Monday.</summary>
    public static string WeekdayName(int iso) => Gregorian().GetDayName((DayOfWeek)(iso % 7));

    private static DateTimeFormatInfo Gregorian() => GregorianCulture().DateTimeFormat;

    internal static CultureInfo GregorianCulture()
    {
        var culture = AppStrings.FormatCulture;
        if (culture.DateTimeFormat.Calendar is GregorianCalendar) return culture;
        if (culture.OptionalCalendars.OfType<GregorianCalendar>().FirstOrDefault() is not { } calendar) return CultureInfo.InvariantCulture;
        var display = (CultureInfo)culture.Clone();
        display.DateTimeFormat.Calendar = calendar;
        return display;
    }
}

/// <summary>Dates and clock times in the recap, by the viewer's own date and time preferences.</summary>
public sealed class WrappedDates(string? datePreference = null, string? timePreference = null)
{
    /// <summary>A calendar day as that day, an instant as the day it was on this device; empty when it is neither.</summary>
    public string Date(string? value)
        => TryDay(value, out var day) ? Date(day)
            : DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant) ? Date(instant.ToLocalTime().DateTime) : "";

    public string Date(DateTime day) => DisplayDateFormatting.Date(day, datePreference, WrappedFormat.GregorianCulture(), AppStrings.Current.LocalizedFormats, medium: true);

    public string Time(DateTime time) => timePreference switch
    {
        "12h" => time.ToString("h:mm tt", CultureInfo.InvariantCulture),
        "24h" => time.ToString("HH:mm", CultureInfo.InvariantCulture),
        _ => time.ToString("t", AppStrings.FormatCulture),
    };

    public string Hour(int hour) => Time(new DateTime(2000, 1, 1, Math.Clamp(hour, 0, 23), 0, 0));

    internal static bool TryDay(string? value, out DateTime day)
        => DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
}
