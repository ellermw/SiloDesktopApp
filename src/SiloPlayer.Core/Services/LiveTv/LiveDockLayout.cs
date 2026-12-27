namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// The sizes of the bar a channel is docked in, from the window's size alone, so the row has its height before
/// anything is known of the channel (WebUI <c>live-tv.css</c>, <c>.tv-browse</c> and <c>.tv-dock-bar</c>).
/// </summary>
/// <param name="ReturnLabelled">"Return to player" is written beside its icon.</param>
/// <param name="Tight">The buttons stand against each other and the edges give room.</param>
public readonly record struct LiveDockLayout(double PictureWidth, double PictureHeight, double Height, bool ReturnLabelled, bool Tight, bool SmallText)
{
    /// <summary>A button of 44 and the 6 above and below it.</summary>
    public const double BarHeight = 56;

    public static LiveDockLayout For(double windowWidth, double windowHeight)
    {
        var width = Math.Max(0, windowWidth);
        var height = Math.Max(0, windowHeight);
        // min(26vw, 24dvh, 16rem); below 23rem of width, min(21vw, 24dvh).
        var picture = width < 368 ? Math.Min(width * 0.21, height * 0.24) : Math.Min(Math.Min(width * 0.26, height * 0.24), 256);
        var pictureWidth = Math.Floor(picture);
        var pictureHeight = Math.Round(pictureWidth * 9 / 16, MidpointRounding.AwayFromZero);
        return new(pictureWidth, pictureHeight, Math.Max(pictureHeight, BarHeight), width >= 768, width < 480, width < 368);
    }
}
