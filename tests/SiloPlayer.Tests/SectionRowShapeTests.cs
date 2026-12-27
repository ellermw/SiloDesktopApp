using SiloPlayer.Core.Models;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>Official #6555: Home's loading rows have the card, artwork shape and caption of the rows that replace them.</summary>
public sealed class SectionRowShapeTests
{
    [Theory]
    [InlineData("recently_added", null, SectionRowCard.Poster, SectionRowArtwork.Poster, 0)]
    [InlineData("", null, SectionRowCard.Poster, SectionRowArtwork.Poster, 0)]
    [InlineData(null, null, SectionRowCard.Poster, SectionRowArtwork.Poster, 0)]
    [InlineData("recently_added", "home.section.recentlyAddedAudiobooks", SectionRowCard.Poster, SectionRowArtwork.Square, 0)]
    [InlineData("recently_released", "home.section.recentlyReleasedAudiobooks", SectionRowCard.Poster, SectionRowArtwork.Square, 0)]
    [InlineData("recently_added", "home.section.recentlyAddedTv", SectionRowCard.Poster, SectionRowArtwork.Poster, 0)]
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

    // Once a row's cards are known they decide, for the loaded row as for its placeholder (official #2362, #6555).
    [Theory]
    [InlineData("continue_watching", "movie", SectionRowCard.Landscape, SectionRowArtwork.Wide)]
    [InlineData("continue_watching", "movie,ebook", SectionRowCard.Landscape, SectionRowArtwork.Wide)]
    [InlineData("continue_watching", "movie,audiobook", SectionRowCard.Landscape, SectionRowArtwork.Wide)]
    [InlineData("continue_watching", "episode", SectionRowCard.Landscape, SectionRowArtwork.Wide)]
    [InlineData("continue_watching", "ebook", SectionRowCard.ContinuePoster, SectionRowArtwork.Poster)]
    [InlineData("continue_watching", "audiobook,ebook", SectionRowCard.ContinuePoster, SectionRowArtwork.Poster)]
    [InlineData("continue_watching", "audiobook", SectionRowCard.ContinuePoster, SectionRowArtwork.Square)]
    [InlineData("next_up", "audiobook", SectionRowCard.Landscape, SectionRowArtwork.Wide)]
    [InlineData("recently_added", "audiobook,audiobook", SectionRowCard.Poster, SectionRowArtwork.Square)]
    [InlineData("recently_added", "audiobook,ebook", SectionRowCard.Poster, SectionRowArtwork.Poster)]
    [InlineData("recently_added", "movie", SectionRowCard.Poster, SectionRowArtwork.Poster)]
    public void The_cards_a_row_holds_decide_its_shape(
        string sectionType, string types, SectionRowCard card, SectionRowArtwork artwork)
    {
        var items = types.Split(',').Select(type => new MediaItem { Type = type }).ToArray();

        // A title naming other items does not override what the row holds.
        var shape = SectionRowShape.For(sectionType, "home.section.continueListening", items);

        Assert.Equal((card, artwork), (shape.Card, shape.Artwork));
    }

    [Theory]
    [InlineData("compact", "compact")]
    [InlineData("standard", "compact")]
    [InlineData("large", "standard")]
    [InlineData(null, "compact")]
    public void A_row_of_audiobooks_draws_its_covers_one_size_down(string? profile, string expected)
    {
        Assert.Equal(expected, SectionRowShape.For("recently_added", "home.section.recentlyAddedAudiobooks").PosterSize(profile));
        Assert.Equal(expected, SectionRowShape.For("continue_watching", "home.section.continueListening").PosterSize(profile));
    }

    [Theory]
    [InlineData("recently_added", null)]
    [InlineData("continue_watching", "home.section.continueReading")]
    // The audiobook square card has a fixed size of its own.
    [InlineData("continue_listening", null)]
    public void Other_rows_keep_the_profiles_poster_size(string sectionType, string? titleKey)
        => Assert.Equal("large", SectionRowShape.For(sectionType, titleKey).PosterSize("large"));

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

    // A poster card takes this from its item, so a mixed row draws its audiobooks square too.
    [Theory]
    [InlineData("audiobook", true)]
    [InlineData("Audiobook", true)]
    [InlineData("ebook", false)]
    [InlineData("movie", false)]
    [InlineData(null, false)]
    public void An_audiobook_has_a_square_cover_wherever_it_is_drawn(string? type, bool square)
        => Assert.Equal(square, SectionRowShape.HasSquareCover(type));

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
    public void A_null_banner_record_in_the_settings_file_does_not_stop_a_server_being_removed()
    {
        var directory = Path.Combine(Path.GetTempPath(), "silo-banner-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "settings.json"), """
                {
                  "servers": [ { "url": "https://silo.invalid", "name": "Home" } ],
                  "homeBannerProfiles": [ null, "https://silo.invalid|alpha", null, "https://other.invalid|alpha" ]
                }
                """);
            var service = new SettingsService(directory);
            Assert.DoesNotContain(null, service.Load().HomeBannerProfiles);

            service.RemoveServer("https://silo.invalid");

            var saved = new SettingsService(directory).Load();
            Assert.Empty(saved.Servers);
            Assert.Equal("https://other.invalid|alpha", Assert.Single(saved.HomeBannerProfiles));

            // The helper does not rely on the load having cleaned the list.
            saved.HomeBannerProfiles.Add(null!);
            HomeBannerHint.Forget(saved, "https://other.invalid");
            Assert.Empty(saved.HomeBannerProfiles);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Removing_a_server_forgets_its_profiles_banners()
    {
        var directory = Path.Combine(Path.GetTempPath(), "silo-banner-" + Guid.NewGuid().ToString("N"));
        try
        {
            var service = new SettingsService(directory);
            service.AddServer("https://silo.invalid", "Home");
            var settings = service.Load();
            HomeBannerHint.Set(settings, "https://silo.invalid", "alpha", true);
            HomeBannerHint.Set(settings, "https://silo.invalid", "beta", true);
            HomeBannerHint.Set(settings, "https://silo.invalid/media", "alpha", true);
            HomeBannerHint.Set(settings, "https://other.invalid", "alpha", true);

            // Written another way: the same normalization as the saved server list.
            service.RemoveServer("HTTPS://Silo.Invalid:443/");

            var saved = new SettingsService(directory).Load();
            Assert.Empty(saved.Servers);
            Assert.False(HomeBannerHint.Get(saved, "https://silo.invalid", "alpha"));
            Assert.False(HomeBannerHint.Get(saved, "https://silo.invalid", "beta"));
            // Another deployment under the same host, and another server, keep theirs.
            Assert.True(HomeBannerHint.Get(saved, "https://silo.invalid/media", "alpha"));
            Assert.True(HomeBannerHint.Get(saved, "https://other.invalid", "alpha"));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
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
