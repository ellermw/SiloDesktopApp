using System.Globalization;
using System.Runtime.InteropServices;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.LiveTv;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>The zone the player shows times in, and the viewer's choice of clock ("12h", "24h", else the interface language's).</summary>
public sealed record LiveTimes(TimeZoneInfo Zone, string? ClockPreference)
{
    public string Clock(DateTimeOffset at, bool seconds = false)
    {
        var local = TimeZoneInfo.ConvertTime(at, Zone);
        if (seconds) return DisplayDateFormatting.TimeWithSeconds(local, ClockPreference, AppStrings.FormatCulture);
        return ClockPreference switch
        {
            "12h" => local.ToString("h:mm tt", CultureInfo.InvariantCulture),
            "24h" => local.ToString("HH:mm", CultureInfo.InvariantCulture),
            _ => local.ToString("t", AppStrings.FormatCulture),
        };
    }
}

/// <summary>The one thing a title is marked with.</summary>
public enum ProgramBadge { None, Live, Premiere, New }

/// <summary>What the player says of a program; the WebUI's <c>programText.ts</c>, <c>TimeLeft.tsx</c> and <c>ProgramBadge.tsx</c>.</summary>
public static class LiveHudText
{
    /// <summary>Punctuation between two facts on one line, not a word to translate.</summary>
    public const string Separator = " · ";
    private const long MinuteMs = 60_000;
    /// <summary>From here on what is left is counted by the second.</summary>
    public const long CountedMs = 90_000;

    /// <summary>"S2:E6 · The Lighthouse"; empty for a program without either.</summary>
    public static string EpisodeLine(TvPlayProgram program)
    {
        var code = program is { SeasonNumber: { } season, EpisodeNumber: { } episode }
            ? AppStrings.Get("web.player.episode.code", new Dictionary<string, object?>
            {
                ["season"] = season.ToString(CultureInfo.InvariantCulture), ["episode"] = episode.ToString(CultureInfo.InvariantCulture),
            }, string.Create(CultureInfo.InvariantCulture, $"S{season}:E{episode}"))
            : "";
        return string.Join(Separator, new[] { code, program.Subtitle ?? "" }.Where(part => part.Length > 0));
    }

    /// <summary>
    /// "9:00 PM – 9:30 PM". A span under two minutes, or inside one, is told to the second, unless it
    /// starts and ends on whole minutes that differ.
    /// </summary>
    public static string Range(TvPlayProgram program, LiveTimes times)
    {
        var start = times.Clock(program.StartAt);
        var end = times.Clock(program.EndAt);
        if (start == end || IsShort(program))
        {
            start = times.Clock(program.StartAt, seconds: true);
            end = times.Clock(program.EndAt, seconds: true);
        }
        return AppStrings.Get("web.tv.cell.timeRange", new Dictionary<string, object?> { ["start"] = start, ["end"] = end }, $"{start} – {end}");
    }

    public static string StartTime(TvPlayProgram program, LiveTimes times) => times.Clock(program.StartAt, IsShort(program));

    private static bool IsShort(TvPlayProgram program)
    {
        var start = program.StartAt.ToUnixTimeMilliseconds();
        var end = program.EndAt.ToUnixTimeMilliseconds();
        return end - start < 2 * MinuteMs && (start % MinuteMs != 0 || end % MinuteMs != 0);
    }

    /// <summary>"37m left", and by the second at the end; empty once nothing is.</summary>
    public static string TimeLeft(TvPlayProgram program, long nowMs)
    {
        var left = program.EndAt.ToUnixTimeMilliseconds() - nowMs;
        if (left <= 0) return "";
        string time;
        if (left < MinuteMs)
        {
            var seconds = (int)Math.Max(1, (left + 999) / 1000);
            time = Counted("web.tv.block.seconds", seconds, "s");
        }
        else time = Minutes((left + MinuteMs - 1) / MinuteMs);
        return AppStrings.Get("web.tv.progress.timeLeft", new Dictionary<string, object?> { ["time"] = time }, $"{time} left");
    }

    /// <summary>How long until <see cref="TimeLeft"/> says something else; null once the program is over.</summary>
    public static double? NextTickMs(TvPlayProgram program, long nowMs)
    {
        var left = program.EndAt.ToUnixTimeMilliseconds() - nowMs;
        if (left <= 0) return null;
        var step = left <= CountedMs ? 1_000 : MinuteMs;
        var rest = left % step;
        return rest == 0 ? step : rest;
    }

    private static string Minutes(long minutes)
    {
        var hours = minutes / 60;
        var rest = minutes % 60;
        return hours > 0
            ? AppStrings.Get("web.common.format.runtime.hoursMinutes", new Dictionary<string, object?>
            {
                ["hours"] = hours.ToString(CultureInfo.InvariantCulture), ["minutes"] = rest.ToString(CultureInfo.InvariantCulture),
            }, string.Create(CultureInfo.InvariantCulture, $"{hours}h {rest}m"))
            : Counted("web.common.format.runtime.minutes", (int)rest, "m");
    }

    private static string Counted(string key, int count, string unit)
    {
        var text = count.ToString("N0", AppStrings.FormatCulture);
        return AppStrings.Get(key, new Dictionary<string, object?> { ["count"] = count, ["count_text"] = text }, text + unit);
    }

    /// <summary>A broadcast as it happens, while it is on; else a premiere or a first airing.</summary>
    public static ProgramBadge BadgeOf(TvPlayProgram program, long nowMs)
        => program.IsLive && nowMs < program.EndAt.ToUnixTimeMilliseconds() ? ProgramBadge.Live
            : program.IsPremiere == true ? ProgramBadge.Premiere : program.IsNew ? ProgramBadge.New : ProgramBadge.None;

    public static string BadgeText(ProgramBadge badge) => badge switch
    {
        ProgramBadge.Live => AppStrings.Get("web.tv.detail.live", null, "Live"),
        ProgramBadge.Premiere => AppStrings.Get("web.tv.detail.premiere", null, "Premiere"),
        ProgramBadge.New => AppStrings.Get("web.tv.onNow.new", null, "New"),
        _ => "",
    };

    /// <summary>
    /// What follows the program the header shows: the first listed one that starts at or after its end.
    /// Null when the list has run out, rather than a title that is not next.
    /// </summary>
    public static TvPlaySlot? NextAfter(TvPlayProgram? program, IReadOnlyList<TvPlaySlot> listed)
        => program == null ? null : listed.FirstOrDefault(slot => slot.Program.StartAt >= program.EndAt);
}

/// <summary>A zone in a few letters ("CET"), as Windows' ICU names it.</summary>
public static class LiveZone
{
    // A language abbreviates the zones of its own region only. The English abbreviations are in use everywhere.
    private static readonly string[] EnglishLocales = ["en-US", "en-GB", "en-AU", "en-IN"];
    private const int PatternStyle = -2;

    /// <summary>The zone's abbreviation at that moment, or its offset ("GMT+5:30") where it has none.</summary>
    public static string Abbreviation(TimeZoneInfo zone, DateTimeOffset at, string language)
    {
        var id = zone.HasIanaId ? zone.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : null;
        string? own = null;
        if (id != null)
            try
            {
                foreach (var locale in EnglishLocales.Prepend(language))
                {
                    if (Name(id, at, locale) is not { Length: > 0 } name) continue;
                    if (!IsOffset(name)) return name;
                    own ??= name;
                }
            }
            // Older Windows 10 releases lack ICU.
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
        return own ?? Offset(zone.GetUtcOffset(at));
    }

    /// <summary>The zone of this id, when this device knows it.</summary>
    public static TimeZoneInfo? Find(string? id)
        => !string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : null;

    private static bool IsOffset(string name)
        => (name.StartsWith("GMT", StringComparison.Ordinal) || name.StartsWith("UTC", StringComparison.Ordinal))
            && (name.Length == 3 || name[3] is '+' or '-' or '−');

    private static string Offset(TimeSpan offset)
        => offset == TimeSpan.Zero ? "UTC"
            : string.Create(CultureInfo.InvariantCulture, $"GMT{(offset < TimeSpan.Zero ? "−" : "+")}{Math.Abs(offset.Hours)}{(offset.Minutes == 0 ? "" : $":{Math.Abs(offset.Minutes):00}")}");

    private static string? Name(string zone, DateTimeOffset at, string locale)
    {
        var status = 0;
        var format = udat_open(PatternStyle, PatternStyle, locale, zone, zone.Length, "z", 1, ref status);
        try
        {
            if (format == 0 || status > 0) return null;
            var text = new char[64];
            var length = udat_format(format, at.ToUnixTimeMilliseconds(), text, text.Length, 0, ref status);
            return status > 0 || length <= 0 || length > text.Length ? null : new string(text, 0, length);
        }
        finally { if (format != 0) udat_close(format); }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint udat_open(int timeStyle, int dateStyle, [MarshalAs(UnmanagedType.LPUTF8Str)] string locale,
        string zone, int zoneLength, string pattern, int patternLength, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int udat_format(nint format, double date, [Out] char[] result, int capacity, nint position, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void udat_close(nint format);
}
