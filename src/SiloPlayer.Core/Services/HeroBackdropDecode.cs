namespace SiloPlayer.Core.Services;

/// <summary>
/// The width the Home hero decodes its backdrop at: what the covering picture is drawn at, in physical pixels, rounded
/// up to a step so a window being resized does not decode again at every pixel. 0 means the whole source.
/// </summary>
public static class HeroBackdropDecode
{
    private const int MaxDimension = 8192;
    private const int MaxPixels = 16 * 1024 * 1024; // 64 MiB of BGRA per layer.
    private static readonly int[] Steps = [640, 960, 1280, 1600, 1920];

    public static int Width(double frameWidth, double frameHeight, double scale, int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0) return 0;
        // The picture covers the frame (UniformToFill), so a frame taller than the picture draws it wider than itself.
        var drawn = Known(frameWidth) && Known(frameHeight) && Known(scale)
            ? Math.Max(frameWidth, frameHeight * sourceWidth / sourceHeight) * scale : sourceWidth;
        var step = Array.Find(Steps, candidate => candidate >= drawn - .5);
        if (step == 0) step = (int)Math.Ceiling((Math.Min(drawn, MaxDimension) - .5) / 640) * 640;

        // Honor both limits even before layout, including rounding the scaled height to a whole pixel.
        var aspect = (double)sourceWidth / sourceHeight;
        var limit = Math.Min(MaxDimension, Math.Min(MaxDimension * aspect, Math.Sqrt(MaxPixels * aspect)));
        var width = Math.Min(step, (int)limit);
        if (width >= sourceWidth) return 0;
        while (width > 1 && width * Height(width, sourceWidth, sourceHeight) > MaxPixels) width--;
        return Math.Max(1, width);
    }

    // Even a one-pixel-wide decode can otherwise exceed the height limit for extreme portrait art.
    public static int Height(int width, int sourceWidth, int sourceHeight) => width == 0 ? 0
        : (int)Math.Clamp(Math.Round((double)width * sourceHeight / sourceWidth), 1, MaxDimension);

    /// <summary>Whether a picture decoded at one width is too small for the width now wanted. Shrinking keeps it.</summary>
    public static bool Outgrown(int decodedWidth, int wantedWidth)
        => decodedWidth > 0 && (wantedWidth == 0 || wantedWidth > decodedWidth);

    private static bool Known(double value) => double.IsFinite(value) && value > 0;
}
