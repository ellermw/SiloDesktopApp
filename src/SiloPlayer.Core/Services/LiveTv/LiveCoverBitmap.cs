namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>A rectangle of the frame the cover leaves clear, in the frame's own pixels.</summary>
public readonly record struct CoverHole(double X, double Y, double Width, double Height, double Radius);

/// <summary>
/// The ground of the tune cover: the picture the last channel left, blurred and dimmed, or on a first
/// tune the channel's own color as a glow (the WebUI's <c>.hud-cover-frame</c> and
/// <c>.hud-cover-ground</c>).
///
/// mpv draws bitmaps above its text. So the picture is laid over the cover's words as light: each
/// pixel is only as opaque as its strongest color. On the cover's black that is the dimmed picture
/// itself, and near-white text under it stays near-white. The buttons keep their own dark ground, for
/// which it is left out.
/// </summary>
public static class LiveCoverBitmap
{
    public const double Brightness = 0.32;
    public const double Saturation = 1.15;
    public const double Zoom = 1.12;
    /// <summary>The blur, in layout pixels.</summary>
    public const double BlurRadius = 24;
    /// <summary>The bitmap is this wide at most; mpv scales it to the frame, and it is a blur.</summary>
    public const int MaximumWidth = 640;
    // How softly the picture ends inside a button's edge, in layout pixels: past the edge, the black under
    // the picture would show as a ring around the button.
    private const double HoleFeather = 2.5;
    // The controls draw the bitmap this many frame pixels past each edge of the frame (silo-osc.lua, live.overhang):
    // a scaled bitmap is faint at its own edge, which would stand around the picture as a thin line.
    private const int Overhang = 4;

    public static (int Width, int Height) TargetSize(int frameWidth, int frameHeight)
    {
        if (frameWidth <= 0 || frameHeight <= 0) return (0, 0);
        var scale = Math.Min(1d, MaximumWidth / (double)Math.Max(frameWidth, frameHeight));
        return (Math.Max(1, (int)Math.Round(frameWidth * scale)), Math.Max(1, (int)Math.Round(frameHeight * scale)));
    }

    /// <param name="source">An opaque BGRA picture.</param>
    /// <param name="layoutScale">The on-screen controls' scale: frame pixels to one layout pixel.</param>
    public static byte[] FromPicture(ReadOnlySpan<byte> source, int sourceWidth, int sourceHeight, int frameWidth, int frameHeight,
        double layoutScale, ReadOnlySpan<CoverHole> holes)
    {
        var (width, height) = TargetSize(frameWidth, frameHeight);
        if (width <= 0 || sourceWidth <= 0 || sourceHeight <= 0 || source.Length < sourceWidth * sourceHeight * 4)
            throw new ArgumentException("Invalid cover dimensions.");
        var picture = new float[width * height * 3];
        // Cover: the picture fills the frame, a little larger than it, and the blur has no edge to show.
        var scale = Math.Max(width / (double)sourceWidth, height / (double)sourceHeight) * Zoom;
        for (var y = 0; y < height; y++)
        {
            var sy = Math.Clamp((y + 0.5 - height / 2d) / scale + sourceHeight / 2d - 0.5, 0, sourceHeight - 1);
            var y0 = (int)sy;
            var y1 = Math.Min(y0 + 1, sourceHeight - 1);
            var fy = (float)(sy - y0);
            for (var x = 0; x < width; x++)
            {
                var sx = Math.Clamp((x + 0.5 - width / 2d) / scale + sourceWidth / 2d - 0.5, 0, sourceWidth - 1);
                var x0 = (int)sx;
                var x1 = Math.Min(x0 + 1, sourceWidth - 1);
                var fx = (float)(sx - x0);
                var at = (y * width + x) * 3;
                for (var channel = 0; channel < 3; channel++)
                {
                    var above = source[(y0 * sourceWidth + x0) * 4 + channel] * (1 - fx) + source[(y0 * sourceWidth + x1) * 4 + channel] * fx;
                    var below = source[(y1 * sourceWidth + x0) * 4 + channel] * (1 - fx) + source[(y1 * sourceWidth + x1) * 4 + channel] * fx;
                    picture[at + channel] = above * (1 - fy) + below * fy;
                }
            }
        }
        Blur(picture, width, height, BlurRadius * Zoom * Math.Max(0.1, layoutScale) * width / frameWidth);
        for (var i = 0; i < picture.Length; i += 3)
        {
            float blue = picture[i], green = picture[i + 1], red = picture[i + 2];
            var grey = 0.213 * red + 0.715 * green + 0.072 * blue;
            for (var channel = 0; channel < 3; channel++)
                picture[i + channel] = (float)Math.Clamp((grey + (picture[i + channel] - grey) * Saturation) * Brightness, 0, 255);
        }
        return AsLight(picture, width, height, frameWidth, frameHeight, layoutScale, holes);
    }

    /// <summary>A soft glow of the channel's color, or of plain light for a channel without one.</summary>
    /// <param name="color">0xRRGGBB, or null.</param>
    public static byte[] Glow(int? color, int frameWidth, int frameHeight, double layoutScale, ReadOnlySpan<CoverHole> holes)
    {
        var (width, height) = TargetSize(frameWidth, frameHeight);
        if (width <= 0) throw new ArgumentException("Invalid cover dimensions.");
        // rgb(255 255 255 / 0.5) where there is no color, and 28 % of it in the middle.
        var tint = color is { } known ? known : 0x808080;
        ReadOnlySpan<float> bgr = [(tint & 0xFF) * 0.28f, ((tint >> 8) & 0xFF) * 0.28f, ((tint >> 16) & 0xFF) * 0.28f];
        var picture = new float[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            var dy = ((y + 0.5) / height - 0.42) / 0.55;
            for (var x = 0; x < width; x++)
            {
                var dx = ((x + 0.5) / width - 0.5) / 0.7;
                var strength = (float)Math.Max(0, 1 - Math.Sqrt(dx * dx + dy * dy) / 0.7);
                if (strength <= 0) continue;
                var at = (y * width + x) * 3;
                for (var channel = 0; channel < 3; channel++) picture[at + channel] = bgr[channel] * strength;
            }
        }
        return AsLight(picture, width, height, frameWidth, frameHeight, layoutScale, holes);
    }

    private static byte[] AsLight(float[] picture, int width, int height, int frameWidth, int frameHeight, double layoutScale, ReadOnlySpan<CoverHole> holes)
    {
        var result = new byte[checked(width * height * 4)];
        var feather = HoleFeather * Math.Max(0.1, layoutScale);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var strength = 1d;
                foreach (var hole in holes)
                    strength = Math.Min(strength, OutsideOf(hole, (x + 0.5) * (frameWidth + 2 * Overhang) / width - Overhang,
                        (y + 0.5) * (frameHeight + 2 * Overhang) / height - Overhang, feather));
                if (strength <= 0) continue;
                var from = (y * width + x) * 3;
                var at = (y * width + x) * 4;
                byte most = 0;
                for (var channel = 0; channel < 3; channel++)
                {
                    var value = (byte)Math.Round(picture[from + channel] * strength);
                    result[at + channel] = value;
                    if (value > most) most = value;
                }
                result[at + 3] = most;
            }
        return result;
    }

    /// <summary>1 from the edge of the rounded rectangle on, 0 a feather inside of it.</summary>
    private static double OutsideOf(CoverHole hole, double x, double y, double feather)
    {
        var radius = Math.Min(hole.Radius, Math.Min(hole.Width, hole.Height) / 2);
        var dx = Math.Max(Math.Max(hole.X + radius - x, x - (hole.X + hole.Width - radius)), 0);
        var dy = Math.Max(Math.Max(hole.Y + radius - y, y - (hole.Y + hole.Height - radius)), 0);
        var distance = Math.Sqrt(dx * dx + dy * dy) - radius;
        return Math.Clamp(1 + distance / feather, 0, 1);
    }

    /// <summary>A Gaussian blur, near enough, by three box blurs each way.</summary>
    private static void Blur(float[] picture, int width, int height, double sigma)
    {
        var radius = (int)Math.Round((Math.Sqrt(4 * sigma * sigma + 1) - 1) / 2);
        if (radius < 1) return;
        var scratch = new float[picture.Length];
        for (var pass = 0; pass < 3; pass++)
        {
            Box(picture, scratch, height, width, width * 3, 3, radius);
            Box(scratch, picture, width, height, 3, width * 3, radius);
        }
    }

    private static void Box(float[] from, float[] to, int lines, int length, int lineStep, int step, int radius)
    {
        var share = 1f / (2 * radius + 1);
        for (var line = 0; line < lines; line++)
            for (var channel = 0; channel < 3; channel++)
            {
                var start = line * lineStep + channel;
                var first = from[start];
                var last = from[start + (length - 1) * step];
                // Past an edge the edge goes on.
                double sum = first * (radius + 1);
                for (var i = 0; i < radius; i++) sum += from[start + Math.Min(i, length - 1) * step];
                for (var i = 0; i < length; i++)
                {
                    sum += i + radius < length ? from[start + (i + radius) * step] : last;
                    sum -= i - radius - 1 >= 0 ? from[start + (i - radius - 1) * step] : first;
                    to[start + i * step] = (float)(sum * share);
                }
            }
    }
}
