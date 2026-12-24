namespace SiloPlayer.Core.Services;

/// <summary>
/// The sizes and position of the header every plain viewer page opens with (official <c>PageHeader</c>, #6752), by
/// viewport width: one title size and one page gutter, so moving between pages never moves the title.
/// </summary>
public static class PageHeaderMetrics
{
    /// <summary>The page's side gutter: 16, 24 from <c>sm</c> (640), 40 from <c>lg</c> (1024), 48 from <c>xl</c> (1280).</summary>
    public static double Gutter(double viewportWidth)
        => viewportWidth >= 1280 ? 48 : viewportWidth >= 1024 ? 40 : viewportWidth >= 640 ? 24 : 16;

    /// <summary>28, 32 from 640.</summary>
    public static double TitleSize(double viewportWidth) => viewportWidth >= 640 ? 32 : 28;

    public static double TitleLineHeight(double viewportWidth) => TitleSize(viewportWidth) * 1.15;

    /// <summary>
    /// The title's offset on the pages that lay out their own gutters, as pages of carousels do (For You, Calendar,
    /// Requests; <c>pt-6 lg:pt-14</c>): 24, 56 from 1024.
    /// </summary>
    public static double FullBleedTop(double viewportWidth) => viewportWidth >= 1024 ? 56 : 24;

    /// <summary>
    /// The title's offset on the pages inside the layout's padding (Notifications, Issues, catalog lists): the
    /// layout's <c>py-4 lg:py-8</c> and the page's <c>py-4 sm:py-6</c>, so 56 from 1024, 40 from 640 and 32 below.
    /// </summary>
    public static double PaddedTop(double viewportWidth)
        => (viewportWidth >= 1024 ? 32 : 16) + (viewportWidth >= 640 ? 24 : 16);
}
