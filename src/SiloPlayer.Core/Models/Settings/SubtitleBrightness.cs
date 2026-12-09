using System.Globalization;
using System.Text.Json;

namespace SiloPlayer.Core.Models.Settings;

/// <summary>The dynamic range a subtitle brightness applies to (official <c>web/src/lib/subtitleBrightness.ts</c>, #5994).</summary>
public enum SubtitleDynamicRange { Sdr, Hdr, DolbyVision }

/// <summary>
/// <c>playback.subtitle_brightness</c> (settings contract revision 32): a percentage from 10 to 100 for each
/// dynamic range. A missing or invalid field reads as 100, so an absent value renders exactly as before.
/// </summary>
public sealed record SubtitleBrightness(int Sdr = 100, int Hdr = 100, int DolbyVision = 100)
{
    public const int Minimum = 10;
    public const int Maximum = 100;
    public static readonly SubtitleBrightness Default = new();
    public static readonly SubtitleDynamicRange[] Ranges = [SubtitleDynamicRange.Sdr, SubtitleDynamicRange.Hdr, SubtitleDynamicRange.DolbyVision];

    public static string WireName(SubtitleDynamicRange range) => range switch
    {
        SubtitleDynamicRange.Hdr => "hdr",
        SubtitleDynamicRange.DolbyVision => "dolbyVision",
        _ => "sdr",
    };

    public int For(SubtitleDynamicRange range) => range switch
    {
        SubtitleDynamicRange.Hdr => Hdr,
        SubtitleDynamicRange.DolbyVision => DolbyVision,
        _ => Sdr,
    };

    public SubtitleBrightness With(SubtitleDynamicRange range, int percent) => range switch
    {
        SubtitleDynamicRange.Hdr => this with { Hdr = percent },
        SubtitleDynamicRange.DolbyVision => this with { DolbyVision = percent },
        _ => this with { Sdr = percent },
    };

    /// <summary>The value with the edited ranges replaced; untouched ranges keep this value's percent.</summary>
    public SubtitleBrightness Apply(IReadOnlyDictionary<SubtitleDynamicRange, int> patch)
    {
        var next = this;
        foreach (var (range, percent) in patch) next = next.With(range, Clamp(percent));
        return next;
    }

    public static int Clamp(int percent) => Math.Clamp(percent, Minimum, Maximum);

    /// <summary>The PUT body's value: all three ranges, as the official clients write it.</summary>
    public Dictionary<string, int> ToWire() => new()
    {
        ["sdr"] = Sdr,
        ["hdr"] = Hdr,
        ["dolbyVision"] = DolbyVision,
    };

    public string ToJson() => JsonSerializer.Serialize(ToWire());

    public static SubtitleBrightness Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try
        {
            using var document = JsonDocument.Parse(json);
            return ParseObject(document.RootElement);
        }
        catch (JsonException) { return Default; }
    }

    /// <summary>Official <c>parseSubtitleBrightness</c>: a JSON string is parsed once, anything but an object is the default, each field is an integer from 10 to 100 or 100.</summary>
    public static SubtitleBrightness Parse(JsonElement value)
    {
        return value.ValueKind == JsonValueKind.String ? Parse(value.GetString()) : ParseObject(value);
    }

    private static SubtitleBrightness ParseObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return Default;
        return new(Field(value, "sdr"), Field(value, "hdr"), Field(value, "dolbyVision"));
    }

    private static int Field(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.Number) return Maximum;
        if (field.TryGetInt32(out var whole)) return whole is >= Minimum and <= Maximum ? whole : Maximum;
        // 50.0 is an integer in JSON's number model, as in the web's Number.isInteger.
        return field.TryGetDouble(out var number) && number == Math.Floor(number) && number is >= Minimum and <= Maximum
            ? (int)number : Maximum;
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"sdr={Sdr} hdr={Hdr} dolbyVision={DolbyVision}");
}

/// <summary>Pure rendering rules for subtitle brightness in the libmpv player.</summary>
public static class SubtitleBrightnessRendering
{
    /// <summary>
    /// The range of what is on screen, following official <c>resolveWebSubtitleDynamicRange</c>: an SDR output shows SDR,
    /// otherwise Dolby Vision before HDR10/HDR10+/HLG before SDR. Inputs are mpv's measured values: the output target's
    /// transfer (<c>video-target-params/gamma</c>), the decoded video's transfer (<c>video-params/gamma</c>) and the
    /// selected video track's Dolby Vision profile.
    /// </summary>
    public static SubtitleDynamicRange ResolveRange(string? targetTransfer, string? sourceTransfer, int? dolbyVisionProfile)
    {
        if (!IsHdrTransfer(targetTransfer)) return SubtitleDynamicRange.Sdr;
        if (dolbyVisionProfile is > 0) return SubtitleDynamicRange.DolbyVision;
        return IsHdrTransfer(sourceTransfer) ? SubtitleDynamicRange.Hdr : SubtitleDynamicRange.Sdr;
    }

    public static bool IsHdrTransfer(string? transfer) =>
        string.Equals(transfer, "pq", StringComparison.OrdinalIgnoreCase) || string.Equals(transfer, "hlg", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// CSS <c>brightness(p)</c> on an mpv colour: each RGB channel is multiplied by the percent and alpha is kept, so the
    /// subtitle dims without becoming more transparent. Accepts <c>#RRGGBB</c> or <c>#AARRGGBB</c>; returns <c>#AARRGGBB</c>.
    /// </summary>
    public static string ScaleColor(string color, int percent)
    {
        // 100% is no filter at all (official subtitleBrightnessFilter): the colour is passed through untouched.
        if (percent >= 100) return color;
        var hex = (color ?? "").Trim().TrimStart('#');
        if (hex.Length == 6) hex = "FF" + hex;
        if (hex.Length != 8 || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb)) return color ?? "";
        var factor = Math.Clamp(percent, SubtitleBrightness.Minimum, 100) / 100d;
        byte Channel(int shift) => (byte)Math.Round(((argb >> shift) & 0xFF) * factor, MidpointRounding.AwayFromZero);
        return string.Create(CultureInfo.InvariantCulture, $"#{(argb >> 24) & 0xFF:X2}{Channel(16):X2}{Channel(8):X2}{Channel(0):X2}");
    }

    /// <summary>
    /// Image subtitles on an HDR video take mpv's <c>image-subs-hdr-peak</c> (cd/m²). CSS dims the encoded sRGB value, so the
    /// light the viewer sees is the sRGB curve of the percent: the peak scales by that, never below mpv's minimum of 10.
    /// </summary>
    public static int ImageSubtitlePeak(int baselineNits, int percent)
    {
        if (percent >= 100) return baselineNits;
        var encoded = Math.Clamp(percent, SubtitleBrightness.Minimum, 100) / 100d;
        var linear = encoded <= 0.04045 ? encoded / 12.92 : Math.Pow((encoded + 0.055) / 1.055, 2.4);
        return Math.Max(10, (int)Math.Round(baselineNits * linear, MidpointRounding.AwayFromZero));
    }
}
