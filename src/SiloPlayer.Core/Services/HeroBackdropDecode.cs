namespace SiloPlayer.Core.Services;

/// <summary>
/// The width the Home hero decodes its backdrop at: what the covering picture is drawn at, in physical pixels, rounded
/// up to a step so a window being resized does not decode again at every pixel. 0 means the whole source.
/// </summary>
public static class HeroBackdropDecode
{
    private static readonly int[] Steps = [640, 960, 1280, 1600, 1920, 2560, 3200, 3840];
    private const int MaxEdge = 8192;
    private const int MaxPixels = 16 * 1024 * 1024; // At most 64 MiB of 32-bit pixels per layer.

    // The spoiler blur loads its input at full size, so it must pass the same limits before reaching Win2D.
    public static bool FitsSource(long width, long height) => width is > 0 and <= MaxEdge
        && height is > 0 and <= MaxEdge && width * height <= MaxPixels;

    public static int Width(double frameWidth, double frameHeight, double scale, int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0) return 0;
        // The picture covers the frame (UniformToFill), so a frame taller than the picture draws it wider than itself.
        var drawn = Known(frameWidth) && Known(frameHeight) && Known(scale)
            ? Math.Max(frameWidth, frameHeight * sourceWidth / sourceHeight) * scale : sourceWidth;
        var step = Array.Find(Steps, candidate => candidate >= drawn - .5);
        if (step == 0) step = (int)Math.Min(MaxEdge, Math.Ceiling((drawn - .5) / 640) * 640);
        var target = Math.Min(step, sourceWidth);
        if (Fits(target)) return target == sourceWidth ? 0 : target;

        // Find the largest safe width, including the decoder rounding the proportional height up.
        int low = 0, high = target;
        while (high - low > 1)
        {
            var mid = (low + high) / 2;
            if (Fits(mid)) low = mid;
            else high = mid;
        }
        // Zero would request the full source, not a zero-width image.
        if (low == 0) throw new InvalidDataException("Backdrop aspect ratio exceeds the decode limit.");
        return low;

        bool Fits(int width)
        {
            var height = ((long)width * sourceHeight + sourceWidth - 1) / sourceWidth;
            return FitsSource(width, height);
        }
    }

    /// <summary>Whether a picture decoded at one width is too small for the width now wanted. Shrinking keeps it.</summary>
    public static bool Outgrown(int decodedWidth, int wantedWidth)
        => decodedWidth > 0 && (wantedWidth == 0 || wantedWidth > decodedWidth);

    public enum GrowthResult { Keep, Replace, Retry }

    // A resize can change the bucket while SetSourceAsync owns the decoder. Compare both widths against
    // the same source, including a whole-source request (zero). Only a changed target warrants a retry.
    public static GrowthResult AfterGrowth(int displayedWidth, int candidateWidth, int wantedWidth, int sourceWidth)
    {
        var wanted = wantedWidth == 0 ? sourceWidth : wantedWidth;
        if (displayedWidth == 0 || wanted <= displayedWidth) return GrowthResult.Keep;
        var candidate = candidateWidth == 0 ? sourceWidth : candidateWidth;
        return candidate > displayedWidth && candidate <= wanted ? GrowthResult.Replace : GrowthResult.Retry;
    }

    private static bool Known(double value) => double.IsFinite(value) && value > 0;
}
