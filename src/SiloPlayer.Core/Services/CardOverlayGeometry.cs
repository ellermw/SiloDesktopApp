namespace SiloPlayer.Core.Services;

/// <summary>
/// Scales poster overlay geometry from the current WebUI's 185px visual
/// reference. Wide cards deliberately retain fixed geometry.
/// </summary>
public readonly record struct CardOverlayGeometry(
    double Scale,
    double EdgeInset,
    double StackGap)
{
    public const double PosterReferenceWidth = 185;
    /// <summary>
    /// Extra space bottom badge corners keep above a watch-progress bar along the artwork's
    /// bottom edge (added to <see cref="EdgeInset"/>). Top corners never move for it.
    /// </summary>
    public const double ProgressBarClearance = 8;
    /// <summary>Badge and status text grow with the text size up to this factor, and never shrink below 1.</summary>
    public const double MaximumStatusTextFactor = 1.35;
    /// <summary>The clear space between the top-left badges and the watch-status mark.</summary>
    public const double WatchStatusGap = 3;

    /// <summary>A wide still or backdrop: it shows the watched check, never an episode count.</summary>
    public bool Wide { get; init; }
    /// <summary>The wide artwork's size; a poster's follows from <see cref="Scale"/>.</summary>
    public double WideWidth { get; init; }
    public double WideHeight { get; init; }

    /// <summary>The tallest the watch-status mark gets at this size, which badges below it clear.</summary>
    public double WatchStatusSize => WatchStatus(1).CountHeight;

    /// <summary>The watch-status mark's sizes (official <c>watchStatusMetrics</c>, #6456): bounded, not proportional.</summary>
    public WatchStatusMetrics WatchStatus(double textFactor)
    {
        var width = Wide ? WideWidth : Scale * PosterReferenceWidth;
        var height = Wide ? WideHeight : width * 1.5;
        var text = double.IsFinite(textFactor) ? Math.Clamp(textFactor, 1, MaximumStatusTextFactor) : 1;
        static double Bounded(double value, double minimum, double maximum) => Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), minimum, maximum);
        return new(
            (Wide ? Bounded(height * .125, 18, 24) : Bounded(width * .11, 16, 20)) * text,
            Bounded(width * .14, 20, 24) * text,
            Bounded(width * .085, 11, 13),
            Bounded(Math.Min(width, height) * .045, 5, 9) * text,
            text);
    }

    public static double ProgressClearance(bool progressBarVisible) => progressBarVisible ? ProgressBarClearance : 0;

    /// <summary>The room bottom badges keep above a progress bar: twice the corner inset, and never under 14
    /// from the edge, so a small card's badges still clear the bar.</summary>
    public double BadgeBottomInset(bool progressBarVisible) => progressBarVisible ? Math.Max(2 * EdgeInset, 14) : EdgeInset;

    public static CardOverlayGeometry ForPoster(double cardWidth, string preset = "classic")
    {
        var width = double.IsFinite(cardWidth) && cardWidth > 0
            ? cardWidth
            : PosterReferenceWidth;
        var scale = width / PosterReferenceWidth;
        return new CardOverlayGeometry(scale, 8 * scale, (preset is "minimal" or "square" ? 2 : 4) * scale);
    }

    public static CardOverlayGeometry ForWideCard(double width = 315, double height = 177)
        => new(1, 8, 4) { Wide = true, WideWidth = width, WideHeight = height };
}

/// <summary>Sizes of the watch-status corner: the check's disc, the count's height, its digits before the text
/// size applies, the inset from the artwork's corner, and the text factor used.</summary>
public readonly record struct WatchStatusMetrics(double CheckDiameter, double CountHeight, double FontSize, double Inset, double TextFactor);
