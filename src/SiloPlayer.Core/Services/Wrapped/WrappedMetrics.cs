namespace SiloPlayer.Core.Services.Wrapped;

/// <summary>
/// The story's sizes for a window (official <c>wrapped.css</c>). Lengths follow one unit, a hundredth of the width; a wide, short
/// window goes by its height, so a scene scales like a slide and fits a laptop without scrolling.
/// </summary>
public sealed record WrappedMetrics(double Width, double Height, double Rem = 16)
{
    public const double NarrowWidth = 700;

    public bool Narrow => Width <= NarrowWidth;
    /// <summary>The web's <c>--wr-vw</c>.</summary>
    public double Unit => Narrow ? Width / 100 : Math.Min(Width / 100, 1.6 * Height / 100);
    /// <summary>A hundredth of the height.</summary>
    public double Tall => Height / 100;
    public double Edge => Narrow ? 1.45 * Rem : Clamp(1.15, 5.5 * Unit, 6);
    /// <summary>What a scene has across.</summary>
    public double Frame => Math.Max(0, Width - 2 * Edge);

    /// <summary>CSS clamp(min rem, value, max rem).</summary>
    public double Clamp(double minRem, double value, double maxRem) => Math.Max(minRem * Rem, Math.Min(value, maxRem * Rem));

    public double Heading => Clamp(1.85, 5 * Unit, 5.5);
    public double SmallHeading => Clamp(1.5, 3 * Unit, 3.6);
    public double Paragraph => Clamp(1.04, 1.75 * Unit, 1.8);
    public double Note => Clamp(.9, Unit, 1.15);
    public double Stat => Clamp(2.35, 7 * Unit, 8);
    public double Runtime => Narrow ? Clamp(3, 15 * Unit, 6.5) : Clamp(3.5, 9.8 * Unit, 11);

    /// <summary>Long names step down in size so they still fit the screen.</summary>
    public static double Fit(string? name) => name?.Length switch { > 44 => .46, > 22 => .68, _ => 1 };

    /// <summary>The space above and below a scene.</summary>
    public double StagePadding(string scene) => scene switch
    {
        "finale" => Rem,
        "episodeRun" or "topShows" or "topMovies" => Clamp(.85, 3 * Tall, 3),
        _ => Narrow ? 1.6 * Rem : Clamp(.75, 3.5 * Tall, 5),
    };

    /// <summary>The finale's ticket, leaving room for the header, the buttons and the picture's own shape.</summary>
    public double Ticket => Narrow
        ? Math.Min(Frame, Height <= 810 ? Math.Max(11 * Rem, 31 * Tall) : Math.Max(12 * Rem, 38 * Tall))
        : Math.Min(Math.Min(Frame, Math.Max(20 * Rem, (Height - 21 * Rem) * 1.78)), 84 * Rem);

    /// <summary>Where the scene's light stands, as a share of the width from the reading's start.</summary>
    public static double LightSide(string scene) => scene switch
    {
        "firstTitle" => .12,
        "episodeRun" or "latestTitle" or "topMovies" or "finale" => .5,
        _ => .88,
    };

    /// <summary>The scene's light: <c>blue</c>, <c>orange</c> or <c>red</c>.</summary>
    public static string Light(string scene) => scene switch
    {
        "origins" or "actor" or "busiest" => "orange",
        "rewatch" or "audience" or "streak" => "red",
        _ => "blue",
    };

    /// <summary>Scenes whose content fills the width shade their still evenly.</summary>
    public static bool EvenShade(string scene) => scene is "episodeRun" or "latestTitle" or "topMovies" or "topShows" or "rhythm" or "habits";
}
