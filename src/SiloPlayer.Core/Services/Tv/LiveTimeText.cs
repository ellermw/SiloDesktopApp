using System.Globalization;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>
/// Times and days as the Live page writes them: in the zone the profile chose, with the viewer's 12 or 24 hour preference
/// and the interface's display culture. One of these is made for the page and handed to everything it draws, so no card
/// reads the settings; make another when the zone, the preference or the language changes.
/// </summary>
public sealed class LiveTimeText
{
    private static readonly TimeSpan ShortSpan = TimeSpan.FromMinutes(2);

    private readonly string? _preference;
    private readonly CultureInfo _culture;

    /// <param name="zoneId">An IANA zone. One Windows does not have falls back to this PC's.</param>
    /// <param name="timePreference"><c>AppSettings.UiTimeFormat</c>: <c>12h</c>, <c>24h</c> or <c>auto</c>.</param>
    public LiveTimeText(string zoneId, string? timePreference, CultureInfo? culture = null)
    {
        Zone = TvTimeZones.Find(zoneId) ?? TimeZoneInfo.Local;
        ZoneId = TvTimeZones.Find(zoneId) != null ? zoneId : TvTimeZones.DeviceZone;
        _preference = timePreference;
        _culture = culture ?? AppStrings.FormatCulture;
    }

    public TimeZoneInfo Zone { get; }
    public string ZoneId { get; }

    public string Time(DateTimeOffset at, bool seconds = false)
    {
        var local = TimeZoneInfo.ConvertTime(at, Zone);
        if (seconds) return DisplayDateFormatting.TimeWithSeconds(local, _preference, _culture);
        return _preference switch
        {
            "12h" => local.ToString("h:mm tt", CultureInfo.InvariantCulture),
            "24h" => local.ToString("HH:mm", CultureInfo.InvariantCulture),
            _ => local.ToString("t", _culture),
        };
    }

    /// <summary>
    /// A span's start and end. One that starts and ends inside one minute would read as the same time twice, and one under
    /// two minutes as a minute, so those are given to the second.
    /// </summary>
    public (string Start, string End) Span(DateTimeOffset start, DateTimeOffset end)
    {
        var (from, to) = (Time(start), Time(end));
        return from != to && !IsShort(start, end) ? (from, to) : (Time(start, seconds: true), Time(end, seconds: true));
    }

    /// <summary>When a span starts: to the second for a short one.</summary>
    public string Start(DateTimeOffset start, DateTimeOffset end) => Time(start, seconds: IsShort(start, end));

    /// <summary>The day an instant falls on, to read: "Thursday, December 3", or "Thu, Dec 3".</summary>
    public string Day(DateTimeOffset at, bool brief = false)
    {
        var locale = _culture.Name;
        if (IcuDates.Pattern(locale, brief ? "EEEMMMd" : "EEEEMMMMd") is { } pattern && IcuDates.Format(locale, ZoneId, pattern, at) is { } text) return text;
        var day = brief ? "ddd, " : "dddd, ";
        var month = _culture.DateTimeFormat.MonthDayPattern;
        return TimeZoneInfo.ConvertTime(at, Zone).ToString(day + (brief ? month.Replace("MMMM", "MMM") : month), _culture);
    }

    /// <summary>When a program of about now starts: "9:00 PM", "Tomorrow 1:00 AM", or with its date on any other day.</summary>
    public string Upcoming(DateTimeOffset start, DateTimeOffset now)
    {
        var time = Time(start);
        var days = TvTimeZones.Day(start, Zone).DayNumber - TvTimeZones.Day(now, Zone).DayNumber;
        return days switch
        {
            0 => time,
            1 => AppStrings.Get("web.tv.guide.tomorrow", null, "Tomorrow") + " " + time,
            _ => Day(start, brief: true) + " " + time,
        };
    }

    // Spans that start and end on whole minutes say all they have in minutes.
    private static bool IsShort(DateTimeOffset start, DateTimeOffset end)
        => end - start < ShortSpan && (start.UtcTicks % TimeSpan.TicksPerMinute != 0 || end.UtcTicks % TimeSpan.TicksPerMinute != 0);
}
