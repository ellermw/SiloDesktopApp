using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services;

/// <summary>What a home hero slide draws as its title.</summary>
public enum HomeHeroTitleKind
{
    /// <summary>The title as text.</summary>
    Text,
    /// <summary>The title's logo image, once it has loaded.</summary>
    Logo,
    /// <summary>
    /// The profile's title-art choice is still loading for a slide that has a logo: the logo box is held
    /// without text or image, so the title does not flash one and swap to the other.
    /// </summary>
    Reserved,
}

/// <summary>
/// The home hero's "logo or text title" decision (official #5818, <c>HeroBanner</c> and <c>useTitleLogo</c>):
/// the slide shows its logo when the profile shows title art, the slide has a logo and the logo has not failed to
/// load. An episode's logo is its series', so it is used only when the slide also names the series as text
/// (official #6545); the episode's own title then sits under it.
/// </summary>
public static class HomeHeroTitle
{
    /// <summary>The series name an episode slide is headed by, or null for any other slide (and for a server that sends none).</summary>
    public static string? SeriesHeading(string? type, string? seriesTitle)
        => string.Equals(type, "episode", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(seriesTitle)
            ? seriesTitle.Trim() : null;

    /// <summary>The slide's heading: an episode's series name, otherwise the title.</summary>
    public static string Heading(string? type, string? title, string? seriesTitle, int? episodeNumber = null)
        => SeriesHeading(type, seriesTitle) ?? EpisodeLabels.DisplayTitle(type, episodeNumber, title);

    /// <summary>The episode title under a series heading, or null when there is no series heading or the two read the same.</summary>
    public static string? EpisodeTitle(string? type, string? title, string? seriesTitle, int? episodeNumber = null)
        => SeriesHeading(type, seriesTitle) is { } series && EpisodeLabels.OwnTitle(episodeNumber, title) is { } own && series != own
            ? title : null;

    /// <summary>What a screen reader hears for the slide: the heading, and the episode title under it (WebUI <c>joinList</c>).</summary>
    public static string SpokenHeading(string heading, string? episodeTitle)
        => episodeTitle is null ? heading : AppStrings.JoinList(heading, episodeTitle);

    /// <summary>The episode title's size and line: 18/28, 20/28 from <c>sm</c> (640) and 24/32 from <c>lg</c> (1024).</summary>
    public static (double FontSize, double LineHeight) EpisodeTitleType(double viewportWidth)
        => viewportWidth >= 1024 ? (24, 32) : viewportWidth >= 640 ? (20, 28) : (18, 28);

    /// <summary>The slide's logo address, or null when the slide never shows one (none, an episode without its series name, or one that failed).</summary>
    public static string? UsableLogoUrl(string? type, string? logoUrl, Func<string, bool>? hasFailed = null, string? seriesTitle = null)
    {
        if (string.IsNullOrWhiteSpace(logoUrl)) return null;
        if (string.Equals(type, "episode", StringComparison.OrdinalIgnoreCase) && SeriesHeading(type, seriesTitle) is null) return null;
        return hasFailed?.Invoke(logoUrl) == true ? null : logoUrl;
    }

    /// <param name="showTitleArt">The profile's title-art choice; null while it is still loading.</param>
    public static HomeHeroTitleKind Decide(bool? showTitleArt, string? type, string? logoUrl, bool logoFailed, string? seriesTitle = null)
    {
        if (UsableLogoUrl(type, logoUrl, _ => logoFailed, seriesTitle) is null) return HomeHeroTitleKind.Text;
        return showTitleArt switch
        {
            null => HomeHeroTitleKind.Reserved,
            true => HomeHeroTitleKind.Logo,
            false => HomeHeroTitleKind.Text,
        };
    }

    /// <summary>The logo box's height: 80, 96 from the <c>sm</c> breakpoint (640) and 112 from <c>lg</c> (1024).</summary>
    public static double LogoBoxHeight(double viewportWidth) => viewportWidth >= 1024 ? 112 : viewportWidth >= 640 ? 96 : 80;

    /// <summary>The logo box's widest width: 420, 480 from <c>lg</c>.</summary>
    public static double LogoBoxMaxWidth(double viewportWidth) => viewportWidth >= 1024 ? 480 : 420;
}
