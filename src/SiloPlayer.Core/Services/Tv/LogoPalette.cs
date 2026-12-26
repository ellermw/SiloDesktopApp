namespace SiloPlayer.Core.Services.Tv;

public enum LogoTone { Light, Dark }

/// <summary>
/// What a logo's pixels say of the plate to set it on (WebUI <c>logoPaletteOf</c>): the tone of its art, and the color it is
/// mostly. Both are null when the art says neither.
/// </summary>
public readonly record struct LogoPalette(LogoTone? Tone, (byte R, byte G, byte B)? Color)
{
    /// <summary>The side of the small copy to read: enough to judge by, whatever the logo's own size.</summary>
    public const int SampleSize = 16;

    /// <summary>Reads straight (not premultiplied) BGRA pixels, as a Windows decoder gives them.</summary>
    public static LogoPalette OfBgra(ReadOnlySpan<byte> pixels) => new(ToneOf(pixels), ColorOf(pixels));

    /// <summary>A logo with little that is clear brings its own ground and has no tone; nor has mid-grey art.</summary>
    private static LogoTone? ToneOf(ReadOnlySpan<byte> pixels)
    {
        double weight = 0, light = 0;
        var clear = 0;
        var count = pixels.Length / 4;
        for (var i = 0; i + 3 < pixels.Length; i += 4)
        {
            var alpha = pixels[i + 3] / 255d;
            if (alpha < 0.5) clear++;
            if (alpha == 0) continue;
            // Relative luminance, near enough for a choice of two grounds.
            light += (0.2126 * pixels[i + 2] + 0.7152 * pixels[i + 1] + 0.0722 * pixels[i]) / 255 * alpha;
            weight += alpha;
        }
        if (weight == 0 || clear < count * 0.05) return null;
        return (light / weight) switch
        {
            >= 0.6 => LogoTone.Light,
            <= 0.45 => LogoTone.Dark,
            _ => null,
        };
    }

    /// <summary>The pixels' mean, each counted by how much color it has, so white lettering and black outlines do not grey a mark.</summary>
    private static (byte, byte, byte)? ColorOf(ReadOnlySpan<byte> pixels)
    {
        double red = 0, green = 0, blue = 0, weight = 0;
        for (var i = 0; i + 3 < pixels.Length; i += 4)
        {
            var alpha = pixels[i + 3] / 255d;
            if (alpha == 0) continue;
            double b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
            var most = Math.Max(r, Math.Max(g, b));
            // Saturation, less for the nearly black: 0 for any grey.
            var chroma = most == 0 ? 0 : (most - Math.Min(r, Math.Min(g, b))) / most * (most / 255);
            var counted = alpha * chroma * chroma;
            red += r * counted;
            green += g * counted;
            blue += b * counted;
            weight += counted;
        }
        // Too little color in all of it to call it one.
        if (weight == 0 || weight < pixels.Length / 4 * 0.02) return null;
        return (Channel(red), Channel(green), Channel(blue));

        byte Channel(double sum) => (byte)Math.Round(sum / weight, MidpointRounding.AwayFromZero);
    }
}
