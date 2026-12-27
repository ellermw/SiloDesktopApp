using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>A zone in the picker: its id, and the city that identifies it with the name people use.</summary>
public sealed record TvTimeZoneChoice(string Id, string Label);

/// <summary>
/// The zones the Live page shows its times in (WebUI <c>lib/tv/timeZone.ts</c>). Zones are IANA ids, as the server keeps
/// them. A zone is named as people call it ("Central European Time"), not by its id.
/// </summary>
public static class TvTimeZones
{
    private static readonly TimeSpan QuarterHour = TimeSpan.FromMinutes(15);
    // "GMT+05:45": what ICU gives a zone it has no name for in the asked style.
    private static readonly Regex OffsetName = new("^(GMT|UTC)(?:[+\u2212-]|$)", RegexOptions.CultureInvariant);
    // A language abbreviates the zones of its own region only. The English abbreviations are the ones in use everywhere.
    private static readonly string[] AbbreviationLocales = ["en-US", "en-GB", "en-AU", "en-IN"];
    private static readonly ConcurrentDictionary<(string Locale, string Zone, string Pattern, TimeSpan Offset), string?> Names = new();

    /// <summary>The zone, or null for a name Windows does not have.</summary>
    public static TimeZoneInfo? Find(string? zone)
        => !string.IsNullOrWhiteSpace(zone) && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var found) ? found : null;

    /// <summary>The IANA zone this PC is set to.</summary>
    public static string DeviceZone
    {
        get
        {
            var local = TimeZoneInfo.Local;
            if (local.HasIanaId) return local.Id;
            // A Windows zone covers many places; the PC's region picks the one it is in.
            return TimeZoneInfo.TryConvertWindowsIdToIanaId(local.Id, RegionInfo.CurrentRegion.TwoLetterISORegionName, out var near) ? near
                : TimeZoneInfo.TryConvertWindowsIdToIanaId(local.Id, out var zone) ? zone : "UTC";
        }
    }

    /// <summary>
    /// The zone as people call it. Where the language has no generic name for it the name in force at <paramref name="at"/> stands in
    /// ("Coordinated Universal Time"), and where it has none at all, the city with its offset.
    /// </summary>
    public static string Name(string zone, DateTimeOffset at, CultureInfo? culture = null)
    {
        if (Find(zone) is not { } found) return zone;
        var locale = (culture ?? AppStrings.FormatCulture).Name;
        var generic = Part(zone, found, "vvvv", at, locale);
        if (generic != null && !OffsetName.IsMatch(generic)) return generic;
        var specific = Part(zone, found, "zzzz", at, locale);
        if (specific != null && !OffsetName.IsMatch(specific)) return specific;
        // Without ICU, Windows' own name; its display language is the PC's.
        if (generic == null && specific == null && found.StandardName is { Length: > 0 } windows) return windows;
        var offset = specific ?? generic ?? Offset(found, at);
        // Punctuation around an offset, not words to translate.
        return zone.Contains('/') ? $"{City(zone)} ({offset})" : offset;
    }

    /// <summary>The zone in a few letters: "CET", "PST", or the offset ("GMT+5:30") where nobody abbreviates it.</summary>
    public static string Abbreviation(string zone, DateTimeOffset at, CultureInfo? culture = null)
    {
        if (Find(zone) is not { } found) return zone;
        var own = Part(zone, found, "z", at, (culture ?? AppStrings.FormatCulture).Name);
        if (own != null && (own is "UTC" || !OffsetName.IsMatch(own))) return own;
        foreach (var locale in AbbreviationLocales)
            if (Part(zone, found, "z", at, locale) is { } known && !OffsetName.IsMatch(known)) return known;
        return own ?? Offset(found, at);
    }

    /// <summary>The city part of a zone's id, for telling apart zones that share a name.</summary>
    public static string City(string zone) => zone[(zone.LastIndexOf('/') + 1)..].Replace('_', ' ');

    /// <summary>A zone in the picker: "Berlin · Central European Time".</summary>
    public static string ChoiceLabel(string zone, DateTimeOffset at, CultureInfo? culture = null)
    {
        var name = Name(zone, at, culture);
        var city = City(zone);
        // Punctuation between a city and its zone's name, not words to translate.
        return name.StartsWith(city, StringComparison.Ordinal) ? name : $"{city} \u00b7 {name}";
    }

    /// <summary>
    /// Every zone this PC can name. Naming some four hundred zones takes a noticeable moment the first time: make the list away
    /// from the UI thread, before the picker needs it.
    /// </summary>
    public static IReadOnlyList<TvTimeZoneChoice> Choices(DateTimeOffset at, CultureInfo? culture = null)
    {
        var ids = IcuDates.Zones() ?? TimeZoneInfo.GetSystemTimeZones()
            .Select(zone => zone.HasIanaId ? zone.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : null)
            .OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return (ids.Contains("UTC") ? ids : ids.Prepend("UTC")).Where(id => Find(id) != null)
            .Select(id => new TvTimeZoneChoice(id, ChoiceLabel(id, at, culture))).ToList();
    }

    /// <summary>
    /// The instants inside a span where a new day starts in the zone; one that opens the span is not inside it. Zone offsets are
    /// whole quarter hours, so midnight is found on one.
    /// </summary>
    public static IReadOnlyList<DateTimeOffset> MidnightsWithin(DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone)
    {
        var found = new List<DateTimeOffset>();
        var ticks = QuarterHour.Ticks;
        var at = new DateTimeOffset((start.UtcTicks + ticks - 1) / ticks * ticks, TimeSpan.Zero);
        var previous = Day(at - QuarterHour, zone);
        for (; at < end; at += QuarterHour)
        {
            var day = Day(at, zone);
            if (day != previous && at > start) found.Add(at);
            previous = day;
        }
        return found;
    }

    /// <summary>
    /// The first instant after <paramref name="at"/> that is on the hour in the zone. It is looked for over two hours: a clock
    /// change can skip an hour's start (a zone that moves by half an hour skips from 2:00 to 2:30).
    /// </summary>
    public static DateTimeOffset NextHour(DateTimeOffset at, TimeZoneInfo zone)
    {
        var next = new DateTimeOffset((at.UtcTicks / QuarterHour.Ticks + 1) * QuarterHour.Ticks, TimeSpan.Zero);
        for (var step = 0; step < 8 && TimeZoneInfo.ConvertTime(next, zone).Minute != 0; step++) next += QuarterHour;
        return next;
    }

    /// <summary>The calendar day an instant falls on in the zone.</summary>
    public static DateOnly Day(DateTimeOffset at, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);

    // A zone's name depends on the season, not on the instant.
    private static string? Part(string zone, TimeZoneInfo found, string pattern, DateTimeOffset at, string locale)
        => Names.GetOrAdd((locale, zone, pattern, found.GetUtcOffset(at)), key => IcuDates.Format(key.Locale, key.Zone, key.Pattern, at));

    private static string Offset(TimeZoneInfo zone, DateTimeOffset at)
    {
        var offset = zone.GetUtcOffset(at);
        if (offset == TimeSpan.Zero) return "UTC";
        var size = offset.Duration();
        return $"GMT{(offset < TimeSpan.Zero ? '-' : '+')}{(int)size.TotalHours}" + (size.Minutes == 0 ? "" : $":{size.Minutes:00}");
    }
}
