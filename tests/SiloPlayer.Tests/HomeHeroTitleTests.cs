using SiloPlayer.Core.Localization;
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

    // Official #6545: an episode slide is headed by its series, with the episode's title beneath it.
    [Theory]
    [InlineData("episode", "The Pilot", "The Show", "The Show", "The Pilot")]
    [InlineData("Episode", "The Pilot", "  The Show ", "The Show", "The Pilot")]
    // The two read the same: one line is enough.
    [InlineData("episode", " The Show ", "The Show", "The Show", null)]
    // An older server sends no series title: the episode title stays the heading.
    [InlineData("episode", "The Pilot", null, "The Pilot", null)]
    [InlineData("episode", "The Pilot", "   ", "The Pilot", null)]
    [InlineData("movie", "A Film", "Stray series", "A Film", null)]
    public void The_heading_and_episode_title_follow_the_series_name(
        string type, string title, string? seriesTitle, string heading, string? episodeTitle)
    {
        Assert.Equal(heading, HomeHeroTitle.Heading(type, title, seriesTitle));
        Assert.Equal(episodeTitle, HomeHeroTitle.EpisodeTitle(type, title, seriesTitle));
    }

    [Fact]
    public void An_episode_uses_its_series_logo_only_when_the_series_is_named()
    {
        Assert.Equal(Logo, HomeHeroTitle.UsableLogoUrl("episode", Logo, seriesTitle: "The Show"));
        Assert.Null(HomeHeroTitle.UsableLogoUrl("episode", Logo, seriesTitle: " "));
        Assert.Null(HomeHeroTitle.UsableLogoUrl("episode", Logo, _ => true, "The Show"));
        Assert.Equal(HomeHeroTitleKind.Logo, HomeHeroTitle.Decide(true, "episode", Logo, false, "The Show"));
        Assert.Equal(HomeHeroTitleKind.Reserved, HomeHeroTitle.Decide(null, "episode", Logo, false, "The Show"));
        Assert.Equal(HomeHeroTitleKind.Text, HomeHeroTitle.Decide(false, "episode", Logo, false, "The Show"));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    public void A_screen_reader_hears_the_series_and_the_episode(string formats)
    {
        using var locale = AppStrings.UseForCurrentFlow(LocaleService.Shared.Create(AppLocaleResolution.Resolve(null, ["en"], formats)));
        Assert.Equal(formats, AppStrings.FormatCulture.Name);
        Assert.Equal("The Show, The Pilot", HomeHeroTitle.SpokenHeading("The Show", "The Pilot"));
        Assert.Equal("The Show", HomeHeroTitle.SpokenHeading("The Show", null));
    }

    [Fact]
    public void The_spoken_list_follows_the_Japanese_interface_even_with_English_formats()
    {
        using var locale = AppStrings.UseForCurrentFlow(LocaleService.Shared.Create(AppLocaleResolution.Resolve(null, ["ja"], "en-US")));
        Assert.Equal("ja", AppStrings.Language);
        Assert.Equal("en-US", AppStrings.FormatCulture.Name);
        var spoken = HomeHeroTitle.SpokenHeading("番組", "第1話");
        Assert.StartsWith("番組", spoken);
        Assert.EndsWith("第1話", spoken);
        Assert.NotEqual("番組, 第1話", spoken);
        Assert.Equal(AppStrings.JoinList("番組", "第1話"), spoken);
    }

    [Theory]
    [InlineData(480, 18, 28)]
    [InlineData(640, 20, 28)]
    [InlineData(1023, 20, 28)]
    [InlineData(1024, 24, 32)]
    public void The_episode_title_follows_the_web_breakpoints(double width, double size, double line)
        => Assert.Equal((size, line), HomeHeroTitle.EpisodeTitleType(width));
}
