using SiloPlayer.Core.Models;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>Official #6555: Home's loading rows have the card, artwork shape and caption of the rows that replace them.</summary>
public sealed class SectionRowShapeTests
{
    [Theory]
    [InlineData("recently_added", null, SectionRowCard.Poster, SectionRowArtwork.Poster, 0)]
    [InlineData("", null, SectionRowCard.Poster, SectionRowArtwork.Poster, 0)]
    [InlineData(null, null, SectionRowCard.Poster, SectionRowArtwork.Poster, 0)]
    [InlineData("recently_added", "home.section.recentlyAddedAudiobooks", SectionRowCard.Poster, SectionRowArtwork.Poster, 0)]
    [InlineData("continue_watching", null, SectionRowCard.Landscape, SectionRowArtwork.Wide, 3)]
    [InlineData("continue_watching", "home.section.continueWatching", SectionRowCard.Landscape, SectionRowArtwork.Wide, 3)]
    [InlineData("next_up", "home.section.nextUp", SectionRowCard.Landscape, SectionRowArtwork.Wide, 3)]
    [InlineData("continue_watching", "home.section.continueListening", SectionRowCard.ContinuePoster, SectionRowArtwork.Square, 2)]
    [InlineData("continue_watching", "home.section.continueReading", SectionRowCard.ContinuePoster, SectionRowArtwork.Poster, 2)]
    [InlineData("continue_listening", null, SectionRowCard.AudiobookSquare, SectionRowArtwork.Square, 0)]
    [InlineData("collection_posters", null, SectionRowCard.Collection, SectionRowArtwork.Poster, 1)]
    public void The_layout_alone_decides_the_loading_card(
        string? sectionType, string? titleKey, SectionRowCard card, SectionRowArtwork artwork, int lines)
        => Assert.Equal(new SectionRowShape(card, artwork, lines), SectionRowShape.For(sectionType, titleKey));

    [Theory]
    [InlineData(SectionRowArtwork.Poster, 160, 240)]
    [InlineData(SectionRowArtwork.Square, 160, 160)]
    [InlineData(SectionRowArtwork.Wide, 320, 180)]
    public void The_artwork_height_follows_the_shape(SectionRowArtwork artwork, double width, double height)
        => Assert.Equal(height, new SectionRowShape(SectionRowCard.Poster, artwork, 0).ArtworkHeight(width));

    [Theory]
    [InlineData("home.section.recentlyReleasedEpisodesIn", "episode")]
    [InlineData("home.section.continueListening", "audiobook")]
    [InlineData("home.section.recentlyAdded", null)]
    [InlineData(null, null)]
    public void The_servers_own_titles_name_what_some_rows_hold(string? titleKey, string? expected)
        => Assert.Equal(expected, SectionRowShape.ExpectedItemType(titleKey));

    [Fact]
    public void A_profile_gets_a_banner_placeholder_only_after_its_home_had_one()
    {
        var settings = new AppSettings();
        const string server = "https://silo.invalid";

        Assert.False(HomeBannerHint.Get(settings, server, "alpha"));
        Assert.False(HomeBannerHint.Set(settings, server, "alpha", false));
        Assert.True(HomeBannerHint.Set(settings, server, "alpha", true));
        Assert.False(HomeBannerHint.Set(settings, server + "/", "alpha", true));
        Assert.True(HomeBannerHint.Get(settings, server + "/", "alpha"));
        // Another profile, and the same profile id on another server, have their own record.
        Assert.False(HomeBannerHint.Get(settings, server, "beta"));
        Assert.False(HomeBannerHint.Get(settings, "https://other.invalid", "alpha"));
        Assert.True(HomeBannerHint.Set(settings, server, "alpha", false));
        Assert.False(HomeBannerHint.Get(settings, server, "alpha"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Without_a_profile_there_is_no_record(string? profileId)
    {
        var settings = new AppSettings();

        Assert.False(HomeBannerHint.Set(settings, "https://silo.invalid", profileId, true));
        Assert.False(HomeBannerHint.Get(settings, "https://silo.invalid", profileId));
        Assert.Empty(settings.HomeBannerProfiles);
    }

    [Fact]
    public void The_record_stays_bounded()
    {
        var settings = new AppSettings();
        for (var index = 0; index < 150; index++) HomeBannerHint.Set(settings, "https://silo.invalid", "profile-" + index, true);

        Assert.Equal(100, settings.HomeBannerProfiles.Count);
        Assert.False(HomeBannerHint.Get(settings, "https://silo.invalid", "profile-0"));
        Assert.True(HomeBannerHint.Get(settings, "https://silo.invalid", "profile-149"));
    }
}
