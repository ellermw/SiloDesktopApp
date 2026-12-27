namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// The picture mpv lays over the video for a channel's on-screen logo: the WebUI's <c>OnScreenLogo.tsx</c>
/// styles, made once into pixels. mpv shows a bitmap as it is, so the white style, the thin shadow and the
/// opacity are all in it.
/// </summary>
public static class OnScreenLogoBitmap
{
    private const double ShadowStrength = 0.45;
    private const int MaxSigma = 12;
    public const int FadeSteps = 10;
    private const int MaxFadeBytes = 48 * 1024 * 1024;

    /// <summary>Premultiplied BGRA, with <paramref name="Pad"/> pixels of room for the shadow on every side of the logo.</summary>
    public sealed record Result(byte[] Pixels, int Width, int Height, int Pad);

    /// <summary>Retry a transient pixel decode or file write without needing another resize from mpv.</summary>
    public static async Task PublishWithRetryAsync(Func<Task> publish, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { await publish().ConfigureAwait(false); return; }
            catch (Exception error) when (attempt < 2 && error is not (InvalidDataException or OutOfMemoryException) && !token.IsCancellationRequested)
            {
                await Task.Delay(200 << attempt, token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The logo kept whole in a square of this side: as wide as that, unless it is taller than wide.</summary>
    public static (int Width, int Height) FitSize(int box, int width, int height)
    {
        if (box <= 0 || width <= 0 || height <= 0) return (0, 0);
        var scale = Math.Min(box / (double)width, box / (double)height);
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    /// <summary>
    /// The shadow's standard deviation: the WebUI's <c>0.15cqw</c>, a share of the width of what the logo
    /// stands on, of which the box is <paramref name="widthPercent"/> per cent.
    /// </summary>
    public static double ShadowSigma(int box, double widthPercent) => widthPercent > 0 ? Math.Min(MaxSigma, box * 0.15 / widthPercent) : 0;

    /// <param name="straight">The logo's BGRA pixels, not premultiplied.</param>
    /// <param name="white">Every pixel is white, and keeps how solid it is.</param>
    /// <param name="opacity">Of logo and shadow together, from 0 to 1.</param>
    /// <param name="cancellationToken">The requested size or image may change while blurring.</param>
    public static Result Compose(byte[] straight, int width, int height, bool white, double sigma, double opacity,
        CancellationToken cancellationToken = default)
    {
        if (width <= 0 || height <= 0 || (long)width * height > straight.Length / 4)
            throw new ArgumentException("The logo's pixels do not fill its size.", nameof(straight));
        if (!(sigma is >= 0 and <= MaxSigma)) throw new ArgumentOutOfRangeException(nameof(sigma));
        var pad = sigma > 0 ? (int)Math.Ceiling(sigma * 3) : 0;
        int w = width + pad * 2, h = height + pad * 2;
        if ((long)w * h > MaxFadeBytes / (4 * FadeSteps)) throw new ArgumentOutOfRangeException(nameof(width));
        cancellationToken.ThrowIfCancellationRequested();
        var alpha = new float[w * h];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                alpha[(y + pad) * w + x + pad] = straight[(y * width + x) * 4 + 3] / 255f;
        var shadow = pad > 0 ? Blur(alpha, w, h, sigma, pad, cancellationToken) : alpha;
        var strength = (float)Math.Clamp(opacity, 0, 1);
        var pixels = new byte[checked(w * h * 4)];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var index = y * w + x;
                var logo = alpha[index];
                // Black under the logo: it adds to how solid the pixel is, and nothing to its color.
                var solid = logo + shadow[index] * (float)ShadowStrength * (1 - logo);
                if (solid <= 0) continue;
                var target = index * 4;
                pixels[target + 3] = (byte)MathF.Round(Math.Min(1, solid) * strength * 255);
                if (logo <= 0) continue;
                var source = ((y - pad) * width + x - pad) * 4;
                for (var channel = 0; channel < 3; channel++)
                    pixels[target + channel] = (byte)MathF.Round((white ? 255 : straight[source + channel]) * logo * strength);
            }
        return new(pixels, w, h, pad);
    }

    // A Gaussian, one axis after the other.
    private static float[] Blur(float[] source, int width, int height, double sigma, int radius, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var kernel = new float[radius * 2 + 1];
        var sum = 0f;
        for (var i = -radius; i <= radius; i++)
            sum += kernel[i + radius] = (float)Math.Exp(-(i * i) / (2 * sigma * sigma));
        for (var i = 0; i < kernel.Length; i++) kernel[i] /= sum;
        var across = new float[source.Length];
        for (var y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                var total = 0f;
                for (var k = Math.Max(-radius, -x); k <= Math.Min(radius, width - 1 - x); k++)
                    total += source[y * width + x + k] * kernel[k + radius];
                across[y * width + x] = total;
            }
        }
        var result = new float[source.Length];
        for (var y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                var total = 0f;
                for (var k = Math.Max(-radius, -y); k <= Math.Min(radius, height - 1 - y); k++)
                    total += across[(y + k) * width + x] * kernel[k + radius];
                result[y * width + x] = total;
            }
        }
        return result;
    }
}
