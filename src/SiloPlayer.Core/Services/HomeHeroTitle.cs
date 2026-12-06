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
/// the slide shows its logo when the profile shows title art, the slide has a logo and is not an episode
/// (an episode slide carries its series' logo, so it keeps its own title in text), and the logo has not
/// failed to load.
/// </summary>
public static class HomeHeroTitle
{
    /// <summary>The slide's logo address, or null when the slide never shows one (none, an episode, or one that failed).</summary>
    public static string? UsableLogoUrl(string? type, string? logoUrl, Func<string, bool>? hasFailed = null)
    {
        if (string.IsNullOrWhiteSpace(logoUrl)) return null;
        if (string.Equals(type, "episode", StringComparison.OrdinalIgnoreCase)) return null;
        return hasFailed?.Invoke(logoUrl) == true ? null : logoUrl;
    }

    /// <param name="showTitleArt">The profile's title-art choice; null while it is still loading.</param>
    public static HomeHeroTitleKind Decide(bool? showTitleArt, string? type, string? logoUrl, bool logoFailed)
    {
        if (UsableLogoUrl(type, logoUrl, _ => logoFailed) is null) return HomeHeroTitleKind.Text;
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
