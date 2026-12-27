namespace SiloPlayer.Core.Services;

/// <summary>
/// The width the Home hero decodes its backdrop at: what the covering picture is drawn at, in physical pixels, rounded
/// up to a step so a window being resized does not decode again at every pixel. 0 means the whole source.
/// </summary>
public static class HeroBackdropDecode
{
    private static readonly int[] Steps = [640, 960, 1280, 1600, 1920, 2560, 3200, 3840];

    public static int Width(double frameWidth, double frameHeight, double scale, int sourceWidth, int sourceHeight)
    {
        if (!Known(frameWidth) || !Known(frameHeight) || !Known(scale) || sourceWidth <= 0 || sourceHeight <= 0) return 0;
        // The picture covers the frame (UniformToFill), so a frame taller than the picture draws it wider than itself.
        var drawn = Math.Max(frameWidth, frameHeight * sourceWidth / sourceHeight) * scale;
        var step = Array.Find(Steps, candidate => candidate >= drawn - .5);
        // Never above the source: decoding it larger adds memory and no detail.
        return step > 0 && step < sourceWidth ? step : 0;
    }

    /// <summary>Whether a picture decoded at one width is too small for the width now wanted. Shrinking keeps it.</summary>
    public static bool Outgrown(int decodedWidth, int wantedWidth)
        => decodedWidth > 0 && (wantedWidth == 0 || wantedWidth > decodedWidth);

    private static bool Known(double value) => double.IsFinite(value) && value > 0;
}
