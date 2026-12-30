using System.Runtime.InteropServices;

namespace SiloPlayer.Core.Localization;

/// <summary>
/// A whole number with its unit as a language writes it ("3 days", "30s"), from the ICU library Windows carries: the counterpart
/// of the web's <c>Intl.NumberFormat({ style: "unit" })</c>. Null where Windows has no ICU; the caller has English ready.
/// </summary>
internal static class IcuUnits
{
    internal static string? Days(string locale, long count) => Format(locale, "measure-unit/duration-day unit-width-full-name", count);
    internal static string? SecondsNarrow(string locale, long count) => Format(locale, "measure-unit/duration-second unit-width-narrow", count);

    private static string? Format(string locale, string skeleton, long count)
    {
        nint formatter = 0, result = 0;
        try
        {
            var status = 0;
            formatter = unumf_openForSkeletonAndLocale(skeleton, skeleton.Length, IcuDates.Tag(locale), ref status);
            if (status > 0) return null;
            result = unumf_openResult(ref status);
            unumf_formatInt(formatter, count, result, ref status);
            var buffer = new char[96];
            var length = unumf_resultToString(result, buffer, buffer.Length, ref status);
            return status > 0 || length <= 0 || length > buffer.Length ? null : new string(buffer, 0, length);
        }
        // Older Windows 10 releases lack ICU or predate its number formatter.
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return null; }
        finally
        {
            if (result != 0) unumf_closeResult(result);
            if (formatter != 0) unumf_close(formatter);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint unumf_openForSkeletonAndLocale(string skeleton, int length, [MarshalAs(UnmanagedType.LPUTF8Str)] string locale, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern nint unumf_openResult(ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void unumf_formatInt(nint formatter, long value, nint result, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int unumf_resultToString(nint result, [Out] char[] buffer, int capacity, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void unumf_closeResult(nint result);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void unumf_close(nint formatter);
}
