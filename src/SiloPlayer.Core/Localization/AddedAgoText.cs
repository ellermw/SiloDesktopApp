using System.Globalization;
using System.Runtime.InteropServices;

namespace SiloPlayer.Core.Localization;

/// <summary>
/// The date-added line of a card (official lib/timeAgo.ts): "Added just now", "Added 3 minutes ago", and nothing after 30 days,
/// when the card shows its usual line instead. The time is worded by Windows ICU as Intl.RelativeTimeFormat words it.
/// </summary>
public static class AddedAgoText
{
    private const int Day = 4, Hour = 5, Minute = 6;
    private const int LongStyle = 0, NoCapitalization = 256;

    public static string? Format(string? addedAt, DateTimeOffset now)
    {
        if (!DateTimeOffset.TryParse(addedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var added)) return null;
        var seconds = Math.Floor((now - added).TotalSeconds);
        if (seconds < 60) return AppStrings.Get("web.item.card.addedJustNow", fallback: "Added just now");
        var (count, unit) = seconds < 3600 ? ((int)(seconds / 60), Minute)
            : seconds < 86400 ? ((int)(seconds / 3600), Hour) : ((int)Math.Min(int.MaxValue, seconds / 86400), Day);
        if (unit == Day && count > 30) return null;
        return AppStrings.Get("web.item.card.addedAgo", new Dictionary<string, object?> { ["ago"] = Ago(count, unit) });
    }

    private static readonly object Gate = new();
    private static string? _language;
    private static nint _formatter;

    private static string Ago(int count, int unit)
    {
        try
        {
            lock (Gate)
            {
                // One formatter per interface language: a grid asks for a hundred of these at once.
                if (_formatter == 0 || _language != AppStrings.Language)
                {
                    if (_formatter != 0) ureldatefmt_close(_formatter);
                    var opened = 0;
                    _formatter = ureldatefmt_open(IcuDates.Tag(AppStrings.Language), 0, LongStyle, NoCapitalization, ref opened);
                    if (opened > 0) _formatter = 0;
                    _language = AppStrings.Language;
                }
                if (_formatter != 0)
                {
                    var status = 0;
                    var buffer = new char[128];
                    var length = ureldatefmt_formatNumeric(_formatter, -count, unit, buffer, buffer.Length, ref status);
                    if (status <= 0 && length > 0 && length <= buffer.Length) return new string(buffer, 0, length);
                }
            }
        }
        // Older Windows 10 releases lack ICU.
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return AppStrings.Get(unit switch { Minute => "web.common.date.minutesAgo", Hour => "web.common.date.hoursAgo", _ => "web.common.date.daysAgo" },
            new Dictionary<string, object?> { ["count"] = count, ["count_text"] = count.ToString("N0", AppStrings.FormatCulture) });
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern nint ureldatefmt_open([MarshalAs(UnmanagedType.LPUTF8Str)] string locale, nint numberFormat, int style,
        int capitalization, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ureldatefmt_formatNumeric(nint formatter, double offset, int unit, [Out] char[] result, int capacity, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void ureldatefmt_close(nint formatter);
}
