using System.Globalization;
using SiloPlayer.Core.Models.Images;

namespace SiloPlayer.Core.Services;

/// <summary>What a read feeds. The WebUI's surfaces of the same name, then the desktop's own.</summary>
public enum ArtworkSurface
{
    /// <summary>A carousel of poster cards, and the wide cards of Continue Watching and Next Up.</summary>
    Row,
    /// <summary>A featured section's full-width backdrops and title logos.</summary>
    Hero,
    /// <summary>A library, catalog or search poster grid.</summary>
    Grid,
    /// <summary>A movie, series, season or episode page: backdrop, title logo, poster and cast photos.</summary>
    Detail,
    /// <summary>A series' season posters.</summary>
    Seasons,
    /// <summary>A season's episode cards.</summary>
    Episodes,
    /// <summary>The next episode's still on the finished screen.</summary>
    UpNext,
    /// <summary>The finished screen's On Deck cards.</summary>
    OnDeck,
    /// <summary>The 40 px posters of quick search and compact lists.</summary>
    SearchThumb,
    /// <summary>The 80 px posters of the watch history.</summary>
    History,
    /// <summary>The posters of "Pick what you love".</summary>
    TasteSeed,
    /// <summary>The square cover in Now Listening.</summary>
    AudiobookPlayer,
}

/// <summary>The app window in layout pixels, its display scale and the profile's poster size.</summary>
public sealed record ArtworkWindow(double Width, double Height, double Scale, string? PosterSize = null);

/// <summary>The width in layout pixels a surface draws each slot at. Null: the surface does not draw it.</summary>
public readonly record struct DrawnArtwork(
    double? Poster = null, double? Backdrop = null, double? Logo = null, double? Still = null, double? Photo = null);

/// <summary>
/// The width parameters of a read that returns artwork (docs/images-api.md, "Per-slot widths"): the server answers
/// each slot with the narrowest cached size at least that wide. The rules are the WebUI's (lib/artworkWidths.ts).
/// </summary>
public static class ArtworkWidthSelector
{
    /// <summary>Nothing past three times looks sharper.</summary>
    public const double MaxScale = 3;
    /// <summary>How much narrower than the drawn width a size may be, so a few pixels do not fetch the next one at several times the bytes.</summary>
    public const double RungSlack = 0.05;
    /// <summary>Past the widest size the server answers the original. The widest stands in while it covers this share of the drawn width.</summary>
    public const double TopRungCoverage = 0.8;
    private const int MaxSlotWidth = 7680;

    /// <summary>The query ("poster_width=176&amp;backdrop_width=300"), or "" when the server takes no widths.</summary>
    public static string Query(DrawnArtwork drawn, ArtworkLadders? ladders, double scale)
    {
        if (ladders is null) return "";
        ArtworkLadders known = ladders;
        var ratio = Math.Min(double.IsFinite(scale) ? Math.Max(scale, 1) : 1, MaxScale);
        var query = new List<string>(4);
        Add("poster", "poster", drawn.Poster);
        Add("backdrop", "backdrop", drawn.Backdrop);
        Add("logo", "logo", drawn.Logo);
        Add("still", "still", drawn.Still);
        Add("photo", "profile", drawn.Photo);
        return string.Join('&', query);

        void Add(string slot, string ladder, double? width)
        {
            if (width is not > 0 || !double.IsFinite(width.Value)
                || !known.SlotWidthParams.TryGetValue(slot, out var parameter) || string.IsNullOrEmpty(parameter)) return;
            var device = width.Value * ratio;
            var top = known.Widths.TryGetValue(ladder, out var sizes) ? sizes?.Large ?? 0 : 0;
            var wanted = top > 0 && device > top && top >= device * TopRungCoverage ? top : Math.Ceiling(device * (1 - RungSlack));
            query.Add(slot + "_width=" + ((int)Math.Clamp(wanted, 1, MaxSlotWidth)).ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>The width each slot of <paramref name="surface"/> is drawn at in this window.</summary>
    public static DrawnArtwork Drawn(ArtworkSurface surface, ArtworkWindow window, double? gridPosterWidth = null)
    {
        var width = window.Width;
        return surface switch
        {
            ArtworkSurface.Row => new(Poster: RowPoster(window.PosterSize, width), Backdrop: width >= 640 ? 315 : 260),
            ArtworkSurface.Hero => new(Backdrop: Cover(width, Math.Clamp(window.Height * (width >= 1024 ? 0.72 : 0.6), 420, 760)), Logo: TitleLogo(width)),
            ArtworkSurface.Grid => new(Poster: gridPosterWidth ?? GridPoster(window.PosterSize, width)),
            ArtworkSurface.AudiobookPlayer => new(Poster: 360),
            ArtworkSurface.Detail => new(Poster: width >= 640 ? 220 : 170, Logo: TitleLogo(width), Photo: 110,
                Backdrop: Cover(width, window.Height * (width >= 1024 ? 0.72 : 0.6))),
            ArtworkSurface.Seasons => new(Poster: width >= 640 ? 170 : 160),
            ArtworkSurface.Episodes => new(Still: EpisodeCard(width)),
            // The finished screen's column (PlayingNextLayout) and card widths, which the desktop lays out itself.
            ArtworkSurface.UpNext => new(Still: Math.Clamp(width - 48, 240, 544)),
            ArtworkSurface.OnDeck => new(Poster: 190, Backdrop: 190),
            ArtworkSurface.SearchThumb => new(Poster: 40),
            ArtworkSurface.History => new(Poster: 80),
            ArtworkSurface.TasteSeed => new(Poster: 147),
            _ => default,
        };
    }

    private static double PageGutter(double width) => width >= 1280 ? 48 : width >= 1024 ? 40 : width >= 640 ? 24 : 16;

    // A backdrop taller than 16:9 is scaled to the height of its box and cropped at the sides.
    private static double Cover(double width, double height) => Math.Max(width, height * 16 / 9);

    private static double TitleLogo(double width) => Math.Min(width >= 1024 ? 480 : 420, width - 2 * PageGutter(width));

    private static double RowPoster(string? size, double width) => size switch
    {
        "compact" => width >= 1024 ? 160 : width >= 640 ? 140 : 120,
        "large" => width >= 1024 ? 220 : width >= 640 ? 195 : 170,
        _ => width >= 1024 ? 185 : width >= 640 ? 160 : 140,
    };

    private static double GridPoster(string? size, double width)
    {
        var step = width >= 1280 ? 4 : width >= 1024 ? 3 : width >= 768 ? 2 : width >= 640 ? 1 : 0;
        ReadOnlySpan<int> counts = size switch { "compact" => [3, 5, 6, 8, 10], "large" => [2, 3, 4, 5, 6], _ => [3, 4, 5, 7, 8] };
        var gap = size == "large" ? 16 : 12;
        // The open sidebar, the gutters and the A-Z bar of a title-sorted library.
        var column = width - (width >= 1024 ? 260 : 0) - 2 * PageGutter(width) - (width >= 640 ? 36 : 24);
        return (column - gap * (counts[step] - 1)) / counts[step];
    }

    private static double EpisodeCard(double width)
    {
        var column = Math.Min(width - (width >= 1024 ? 64 : 0), 1520) - 2 * PageGutter(width);
        var columns = width >= 1024 ? 5 : width >= 768 ? 4 : width >= 640 ? 3 : 2;
        return Math.Max(240, (column - 16 * (columns - 1)) / columns);
    }
}
