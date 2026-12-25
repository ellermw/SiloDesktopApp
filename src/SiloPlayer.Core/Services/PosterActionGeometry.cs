namespace SiloPlayer.Core.Services;

public readonly record struct PosterActionGeometry(
    double TriggerSize,
    double IconSize,
    double EdgeInset,
    double Gap);

/// <summary>How a card lays out its artwork actions: side by side, the quick actions one above the other, or More alone.</summary>
public enum PosterActionArrangement { Row, Stacked, MenuOnly }

public readonly record struct PosterActionLayout(PosterActionGeometry Geometry, PosterActionArrangement Arrangement);

public static class PosterActionGeometryFactory
{
    private const double SmallViewportBreakpoint = 640;
    private static readonly PosterActionGeometry Narrow = new(24, 12, 6, 2);
    private static readonly PosterActionGeometry Compact = new(28, 14, 8, 4);
    private static readonly PosterActionGeometry Standard = new(32, 16, 10, 6);

    /// <summary>
    /// Keeps a card's actions off one another at its actual width. The web sizes these controls by the window
    /// alone, so on its smallest grid cards More lies over Favorite; here the quick actions stack above one
    /// another, shrink through the web's smaller sizes, and on a card too narrow for that stay in More.
    /// </summary>
    public static PosterActionLayout Arrange(PosterActionGeometry preferred, double cardWidth, int quickActions)
    {
        if (!double.IsFinite(cardWidth) || cardWidth <= 0) return new(preferred, PosterActionArrangement.Row);
        static double More(PosterActionGeometry size) => 2 * size.EdgeInset + size.TriggerSize;
        if (quickActions <= 0) return new(More(preferred) <= cardWidth ? preferred : Narrow, PosterActionArrangement.Row);
        // Left inset, the quick actions and their gaps, one more gap, More and its inset.
        var row = More(preferred) + quickActions * (preferred.TriggerSize + preferred.Gap);
        if (row <= cardWidth) return new(preferred, PosterActionArrangement.Row);
        foreach (var size in new[] { preferred, Compact, Narrow })
            if (size.TriggerSize <= preferred.TriggerSize && More(size) + size.TriggerSize + size.Gap <= cardWidth)
                return new(size, PosterActionArrangement.Stacked);
        return new(Narrow, PosterActionArrangement.MenuOnly);
    }

    public static PosterActionGeometry Create(string? source, string? posterSize, double viewportWidth)
    {
        var personalGrid = source is "favorites" or "watchlist";
        var smallViewport = double.IsFinite(viewportWidth) && viewportWidth < SmallViewportBreakpoint;

        if (personalGrid || smallViewport)
            return Narrow;

        return string.Equals(posterSize, "compact", StringComparison.OrdinalIgnoreCase) ? Compact : Standard;
    }
}
