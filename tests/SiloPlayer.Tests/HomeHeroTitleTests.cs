using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>Official #5818: a home hero slide shows the title's logo instead of its text title.</summary>
public sealed class HomeHeroTitleTests
{
    private const string Logo = "/api/v2/items/abc/logo";

    [Theory]
    [InlineData(true, "movie", Logo, false, HomeHeroTitleKind.Logo)]
    [InlineData(true, "series", Logo, false, HomeHeroTitleKind.Logo)]
    // The profile's title-art choice is off: the text title stays.
    [InlineData(false, "movie", Logo, false, HomeHeroTitleKind.Text)]
    // The choice is still loading: the logo box is held with neither text nor image.
    [InlineData(null, "movie", Logo, false, HomeHeroTitleKind.Reserved)]
    // No logo: text whatever the choice is, including while it loads (nothing to hold).
    [InlineData(true, "movie", null, false, HomeHeroTitleKind.Text)]
    [InlineData(true, "movie", "", false, HomeHeroTitleKind.Text)]
    [InlineData(true, "movie", "  ", false, HomeHeroTitleKind.Text)]
    [InlineData(null, "movie", null, false, HomeHeroTitleKind.Text)]
    [InlineData(false, "movie", null, false, HomeHeroTitleKind.Text)]
    // An episode slide carries its series' logo, so it keeps its own title in text.
    [InlineData(true, "episode", Logo, false, HomeHeroTitleKind.Text)]
    [InlineData(null, "episode", Logo, false, HomeHeroTitleKind.Text)]
    [InlineData(true, "Episode", Logo, false, HomeHeroTitleKind.Text)]
    // A logo that failed to load falls back to the text title.
    [InlineData(true, "movie", Logo, true, HomeHeroTitleKind.Text)]
    [InlineData(null, "movie", Logo, true, HomeHeroTitleKind.Text)]
    public void The_slide_shows_its_logo_only_when_every_condition_holds(
        bool? showTitleArt, string type, string? logoUrl, bool failed, HomeHeroTitleKind expected)
        => Assert.Equal(expected, HomeHeroTitle.Decide(showTitleArt, type, logoUrl, failed));

    [Fact]
    public void A_slide_without_a_type_still_shows_its_logo()
        => Assert.Equal(HomeHeroTitleKind.Logo, HomeHeroTitle.Decide(true, null, Logo, false));

    [Fact]
    public void Failed_logos_are_remembered_by_address()
    {
        var failed = new HashSet<string> { Logo };

        Assert.Null(HomeHeroTitle.UsableLogoUrl("movie", Logo, failed.Contains));
        Assert.Equal("/other", HomeHeroTitle.UsableLogoUrl("movie", "/other", failed.Contains));
        Assert.Equal(Logo, HomeHeroTitle.UsableLogoUrl("movie", Logo));
        Assert.Null(HomeHeroTitle.UsableLogoUrl("episode", "/other", failed.Contains));
    }

    [Theory]
    [InlineData(320, 80, 420)]
    [InlineData(639, 80, 420)]
    [InlineData(640, 96, 420)]
    [InlineData(1023, 96, 420)]
    [InlineData(1024, 112, 480)]
    [InlineData(1440, 112, 480)]
    public void The_logo_box_follows_the_web_breakpoints(double width, double height, double maxWidth)
    {
        Assert.Equal(height, HomeHeroTitle.LogoBoxHeight(width));
        Assert.Equal(maxWidth, HomeHeroTitle.LogoBoxMaxWidth(width));
    }
}
