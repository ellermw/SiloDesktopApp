using System.Runtime.InteropServices;

namespace SiloPlayer.Core.Localization;

/// <summary>Use Windows ICU's list patterns for Intl.ListFormat({ type: "unit", style: "short" }).</summary>
internal static class ShortUnitList
{
    private const int Units = 2, Short = 1, BufferOverflow = 15;

    internal static string Format(string language, string[] items)
    {
        if (items.Length < 2) return string.Concat(items);
        try
        {
            var status = 0;
            var formatter = ulistfmt_openForType(language, Units, Short, ref status);
            try
            {
                if (formatter != 0 && status <= 0)
                {
                    var lengths = Array.ConvertAll(items, item => item.Length);
                    var size = ulistfmt_format(formatter, items, lengths, items.Length, null, 0, ref status);
                    if (status == BufferOverflow)
                    {
                        status = 0;
                        var result = new char[size + 1];
                        var written = ulistfmt_format(formatter, items, lengths, items.Length, result, result.Length, ref status);
                        if (status <= 0) return new string(result, 0, written);
                    }
                }
            }
            finally { if (formatter != 0) ulistfmt_close(formatter); }
        }
        // Older Windows 10 releases lack ICU or predate the typed list API (ICU 67).
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }

        return string.Join(language switch { "ja" or "zh-Hans" or "zh-Hant" => "、", "ar" => "، ", _ => ", " }, items);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern nint ulistfmt_openForType([MarshalAs(UnmanagedType.LPUTF8Str)] string locale, int type, int width, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ulistfmt_format(nint formatter,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] items, int[] lengths, int count,
        [Out] char[]? result, int capacity, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void ulistfmt_close(nint formatter);
}
