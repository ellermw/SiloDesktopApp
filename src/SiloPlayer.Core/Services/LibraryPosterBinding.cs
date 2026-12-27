using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Core.Services;

public static class LibraryPosterBinding
{
    public static bool HasSameArtworkUrl(string? previous, string? next) => string.Equals(
        ImageService.NormalizeImageUrlForCache(previous ?? ""),
        ImageService.NormalizeImageUrlForCache(next ?? ""), StringComparison.Ordinal);

    /// <summary>The same picture: at the same address, or at another of the sizes the server caches it in.</summary>
    public static bool IsSameArtwork(string? previous, string? next)
        => HasSameArtworkUrl(previous, next) || ArtworkRungs.AreSizesOfOneArtwork(previous, next);

    /// <summary>
    /// The decode size of a card's artwork, filling its frame (UniformToFill) with 25 % headroom for
    /// the hover zoom and small resizes. A poster fills the frame across its width. A backdrop shown
    /// for an item without a poster is wider than the frame, so it fills it top to bottom and is
    /// decoded by height; decoding it by width scaled it up about twice and blurred it.
    /// Exactly one of the two is set; the other is 0.
    /// The size steps through a few buckets, so a small grid card does not decode several times what it draws,
    /// cards a few pixels apart share a cached bitmap and a window being resized does not decode again at every step.
    /// </summary>
    public static (int Width, int Height) DecodeSize(double frameWidth, double frameHeight, bool backdrop) => backdrop
        ? (0, Math.Min(960, Bucket(frameHeight * 1.25)))
        : (Math.Min(640, Bucket(frameWidth * 1.25)), 0);

    /// <summary>Whether a frame has grown past the pixels its artwork was decoded at. Shrinking keeps the bitmap.</summary>
    public static bool NeedsRedecode((int Width, int Height) decoded, double frameWidth, double frameHeight)
        => decoded.Height > 0 ? frameHeight > decoded.Height : frameWidth > decoded.Width;

    /// <summary>
    /// The decode width of a row or grid card's poster: the size above with its headroom up to 200, which covers
    /// ordinary cards, and past that the width drawn. The poster is requested at that width, so it is not cut down again.
    /// </summary>
    public static int CardDecodeWidth(double cardWidth)
        => cardWidth <= 200 ? Math.Min(200, Bucket(cardWidth * 1.25)) : Math.Min(640, Bucket(cardWidth));

    private static int Bucket(double pixels)
    {
        var wanted = (int)Math.Ceiling(pixels);
        // Widths stop at 640 and backdrop heights at 960; the caller clamps to its own limit.
        return wanted switch
        {
            <= 96 => 96, <= 128 => 128, <= 160 => 160, <= 200 => 200, <= 256 => 256,
            <= 320 => 320, <= 400 => 400, <= 512 => 512, <= 640 => 640, <= 768 => 768, _ => 960,
        };
    }

    public static bool RequiresReload(MediaItem? previous, MediaItem next)
    {
        if (previous == null || previous.ContentId != next.ContentId) return true;
        var oldPoster = !string.IsNullOrWhiteSpace(previous.PosterUrl);
        var newPoster = !string.IsNullOrWhiteSpace(next.PosterUrl);
        return oldPoster != newPoster || !IsSameArtwork(
            oldPoster ? previous.PosterUrl : previous.BackdropUrl,
            newPoster ? next.PosterUrl : next.BackdropUrl);
    }
}
