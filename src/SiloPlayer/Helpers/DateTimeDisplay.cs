using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Helpers;

/// <summary>
/// Displayed dates and times: the explicit date/time preferences win; "auto" and
/// month names follow the interface's display culture (<see cref="AppStrings.FormatCulture"/>).
/// </summary>
public static class DateTimeDisplay
{
    public static string FormatDate(DateTimeOffset value, bool medium = false)
    {
        var local = value.ToLocalTime();
        var preference = App.Services.GetRequiredService<SettingsService>().Load().UiDateFormat;
        return DisplayDateFormatting.Date(local.DateTime, preference, AppStrings.FormatCulture, AppStrings.Current.LocalizedFormats, medium);
    }

    public static string? EpisodeAirDate(string? mode, string? airDate)
        => EpisodeLabels.AirDate(mode, airDate, FormatEpisodeCalendarDate);

    public static string EpisodeLabel(string? mode, string? airDate, int season, int episode)
        => EpisodeLabels.Label(mode, airDate, season, episode, FormatEpisodeCalendarDate);

    private static string FormatEpisodeCalendarDate(DateTime day)
    {
        var preference = App.Services.GetRequiredService<SettingsService>().Load().UiDateFormat;
        return DisplayDateFormatting.Date(day, preference, AppStrings.FormatCulture, AppStrings.Current.LocalizedFormats, medium: true);
    }

    public static string FormatTime(DateTimeOffset value, bool seconds = false)
    {
        var local = value.ToLocalTime();
        var preference = App.Services.GetRequiredService<SettingsService>().Load().UiTimeFormat;
        if (seconds) return DisplayDateFormatting.TimeWithSeconds(local, preference, AppStrings.FormatCulture);
        return preference switch
        {
            "12h" => local.ToString("h:mm tt", CultureInfo.InvariantCulture),
            "24h" => local.ToString("HH:mm", CultureInfo.InvariantCulture),
            _ => local.ToString("t", AppStrings.FormatCulture)
        };
    }

    public static string FormatDateTime(DateTimeOffset value, bool seconds = false)
        => $"{FormatDate(value)} {FormatTime(value, seconds)}";

    public static string FormatInsightsTimestamp(DateTimeOffset value)
        => $"{FormatDate(value)}, {FormatTime(value, seconds: true)}";

    /// <summary>
    /// Writes a date and time, with seconds, on the clock the value already reads, for times shown in a chosen time zone
    /// (<see cref="FormatInsightsTimestamp"/> moves them to this machine's). The preferences are read once, for a whole table.
    /// </summary>
    public static Func<DateTimeOffset, string> ZonedTimestampFormatter()
    {
        var settings = App.Services.GetRequiredService<SettingsService>().Load();
        var (date, time) = (settings.UiDateFormat, settings.UiTimeFormat);
        return value => DisplayDateFormatting.Date(value.DateTime, date, AppStrings.FormatCulture, AppStrings.Current.LocalizedFormats) +
            ", " + DisplayDateFormatting.TimeWithSeconds(value, time, AppStrings.FormatCulture);
    }

    public static string FormatMonthDay(DateTimeOffset value)
    {
        var preference = App.Services.GetRequiredService<SettingsService>().Load().UiDateFormat;
        return DisplayDateFormatting.MonthNameDate(value.ToLocalTime().DateTime, preference,
            AppStrings.FormatCulture, AppStrings.Current.LocalizedFormats, year: false);
    }

    public static string FormatShortDateTime(DateTimeOffset value)
    {
        var preference = App.Services.GetRequiredService<SettingsService>().Load().UiDateFormat;
        var day = DisplayDateFormatting.MonthNameDate(value.ToLocalTime().DateTime, preference,
            AppStrings.FormatCulture, AppStrings.Current.LocalizedFormats, year: false);
        return $"{day}, {FormatTime(value)}";
    }
}
