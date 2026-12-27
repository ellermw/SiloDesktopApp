using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SiloPlayer.Core.Localization;

/// <summary>
/// The date text .NET has no name for, from the ICU library Windows carries: what a time zone is called in a language,
/// the order a language writes a day in, and the zones there are. Every member answers null where Windows has no ICU
/// (older Windows 10) or ICU does not know what was asked; the caller has a plainer text ready.
/// </summary>
internal static class IcuDates
{
    private const int PatternStyle = -2, CanonicalLocationZones = 2, BufferOverflow = 15;

    private static readonly ConcurrentDictionary<(string Locale, string Skeleton), string?> Patterns = new();

    /// <summary>An instant in a zone (an IANA id), in the pattern given: "vvvv" is the zone's generic name, "zzzz" the one in force, "z" the short one.</summary>
    internal static string? Format(string locale, string zone, string pattern, DateTimeOffset at) => Guarded(() =>
    {
        var status = 0;
        var formatter = udat_open(PatternStyle, PatternStyle, Tag(locale), zone, zone.Length, pattern, pattern.Length, ref status);
        try
        {
            return formatter == 0 || status > 0 ? null
                : Text((buffer, size) =>
                {
                    var code = 0;
                    return (udat_format(formatter, at.ToUnixTimeMilliseconds(), buffer, size, 0, ref code), code);
                });
        }
        finally { if (formatter != 0) udat_close(formatter); }
    });

    /// <summary>The pattern a language writes the fields of a skeleton in: "EEEEMMMMd" is "EEEE, MMMM d" in English and "EEEE, d. MMMM" in German.</summary>
    internal static string? Pattern(string locale, string skeleton) => Patterns.GetOrAdd((locale, skeleton), static key => Guarded(() =>
    {
        var status = 0;
        var generator = udatpg_open(Tag(key.Locale), ref status);
        try
        {
            return generator == 0 || status > 0 ? null
                : Text((buffer, size) =>
                {
                    var code = 0;
                    return (udatpg_getBestPattern(generator, key.Skeleton, key.Skeleton.Length, buffer, size, ref code), code);
                });
        }
        finally { if (generator != 0) udatpg_close(generator); }
    }));

    /// <summary>The IANA zones a viewer can pick from, as a browser lists them.</summary>
    internal static IReadOnlyList<string>? Zones() => Guarded(() =>
    {
        var status = 0;
        var zones = ucal_openTimeZoneIDEnumeration(CanonicalLocationZones, null, 0, ref status);
        if (zones == 0) return null;
        try
        {
            var ids = new List<string>();
            while (status <= 0 && uenum_unext(zones, out var length, ref status) is var id && id != 0) ids.Add(Marshal.PtrToStringUni(id, length));
            return status <= 0 && ids.Count > 0 ? ids : null;
        }
        finally { uenum_close(zones); }
    });

    private static T? Guarded<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    private static string? Text(Func<char[]?, int, (int Length, int Status)> write)
    {
        var buffer = new char[96];
        var (length, status) = write(buffer, buffer.Length);
        if (status == BufferOverflow || status <= 0 && length > buffer.Length)
        {
            buffer = new char[length + 1];
            (length, status) = write(buffer, buffer.Length);
        }
        return status > 0 || length <= 0 || length > buffer.Length ? null : new string(buffer, 0, length);
    }

    // ICU reads "en-US" as it reads "en_US"; the invariant culture has no name. Arabic shows Latin digits here, as everywhere
    // in the interface (AppLocale.NumberFormatFor).
    internal static string Tag(string locale)
        => string.IsNullOrEmpty(locale) ? "en" : locale.Replace('-', '_') + (locale == "ar" || locale.StartsWith("ar-", StringComparison.Ordinal) ? "@numbers=latn" : "");

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint udat_open(int timeStyle, int dateStyle, [MarshalAs(UnmanagedType.LPUTF8Str)] string locale,
        string zone, int zoneLength, string pattern, int patternLength, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int udat_format(nint formatter, double at, [Out] char[]? result, int capacity, nint position, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void udat_close(nint formatter);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern nint udatpg_open([MarshalAs(UnmanagedType.LPUTF8Str)] string locale, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int udatpg_getBestPattern(nint generator, string skeleton, int length, [Out] char[]? result, int capacity, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void udatpg_close(nint generator);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern nint ucal_openTimeZoneIDEnumeration(int type, [MarshalAs(UnmanagedType.LPUTF8Str)] string? region, nint rawOffset, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern nint uenum_unext(nint enumeration, out int length, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void uenum_close(nint enumeration);
}
