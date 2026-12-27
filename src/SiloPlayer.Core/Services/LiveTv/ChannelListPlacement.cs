namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// Where the channel list stands on the player, in the window's own pixels at 100 % (WebUI <c>live-tv.css</c>): beside the
/// picture, or under it in a window that is tall and narrow.
/// </summary>
/// <param name="Under">The list is a sheet under the picture.</param>
public readonly record struct ChannelListPlacement(double X, double Y, double Width, double Height, bool Under)
{
    /// <summary>From this width of the window on the groups stand in a column of their own beside the list.</summary>
    public const double WideFrom = 1200;

    public static ChannelListPlacement For(double width, double height)
    {
        (width, height) = (Math.Max(1, width), Math.Max(1, height));
        var tall = height >= width;
        if (tall && width < 768)
        {
            var picture = Math.Min(.5625 * width, .36 * height);
            return new(0, picture, width, height - picture, true);
        }
        var list = Math.Min(width, tall ? Math.Clamp(.4 * width, 320, 416) : Math.Clamp(.48 * width, 320, 672));
        return new(width - list, 0, list, height, false);
    }
}
