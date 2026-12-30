using System.Text.Json;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Notifications;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests;

/// <summary>
/// An episode without a title of its own reads as its code, air date or a translated "Episode 2", never the server's
/// stored English default (official #5143, #7242); a show's season count leaves out Specials (#7199).
/// </summary>
public sealed class EpisodeNameTests
{
    [Theory]
    [InlineData(2, null, null)]
    [InlineData(2, "   ", null)]
    [InlineData(2, "Episode 2", null)]
    [InlineData(2, " Episode 2 ", null)]
    [InlineData(2, "Episode 3", "Episode 3")]
    [InlineData(2, "Pilot", "Pilot")]
    [InlineData(null, "Episode 1", "Episode 1")]
    [InlineData(null, " Heat ", "Heat")]
    public void OwnTitleDropsOnlyTheStoredDefaultForItsOwnNumber(int? number, string? title, string? expected)
        => Assert.Equal(expected, EpisodeLabels.OwnTitle(number, title));

    [Fact]
    public void NameFallsBackToTheNumberedName()
    {
        Assert.Equal("Episode 2", EpisodeLabels.Name(2, "Episode 2"));
        Assert.Equal("Episode 2", EpisodeLabels.Name(2, ""));
        Assert.Equal("Pilot", EpisodeLabels.Name(2, "Pilot"));
        Assert.Equal("", EpisodeLabels.Name(null, null));
        Assert.Equal("Episode 1", EpisodeLabels.DisplayTitle("movie", null, "Episode 1"));
        Assert.Equal("Episode 4", EpisodeLabels.DisplayTitle("episode", 4, null));
    }

    private static MediaItem Untitled(string? labels = null) => new()
    {
        Type = "episode", Title = "Episode 2", SeriesTitle = "Show", SeasonNumber = 1, EpisodeNumber = 2,
        EpisodeLabels = labels, AirDate = "2026-11-20",
    };

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Episode 2")]
    public void AnUntitledEpisodeCardShowsItsCodeOnceUnderTheSeries(string? title)
    {
        var item = Untitled();
        item.Title = title!;
        Assert.Equal("Show", MediaItemDisplayText.BuildTitle(item));
        Assert.Equal("S01E02", MediaItemDisplayText.BuildEpisodeTitle(item));
        Assert.DoesNotContain("S01E02", MediaItemDisplayText.BuildSubtitle(item, "title"));
        item.EpisodeLabels = "air_date";
        Assert.Equal("Show", MediaItemDisplayText.BuildTitle(item));
        Assert.Equal("Nov 20, 2026", MediaItemDisplayText.BuildEpisodeTitle(item, "Nov 20, 2026"));
        Assert.DoesNotContain("S01E02", MediaItemDisplayText.BuildSubtitle(item, "title"));
    }

    [Fact]
    public void AirDateAloneIdentifiesAnUntitledEpisodeUnderItsSeries()
    {
        var item = Untitled("air_date");
        item.Title = "";
        item.SeasonNumber = item.EpisodeNumber = null;
        Assert.Equal("Show", MediaItemDisplayText.BuildTitle(item));
        Assert.Equal("Nov 20, 2026", MediaItemDisplayText.BuildEpisodeTitle(item, "Nov 20, 2026"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Episode 4")]
    public void PartialEpisodeDetailsKeepTheOnlyIdentifier(string title)
    {
        var notification = new AppNotification { Type = "episode.available", SeriesTitle = "Show", EpisodeNumber = 4, EpisodeTitle = title };
        Assert.Equal("Episode 4", notification.Subtitle);
        notification.SeasonNumber = 1;
        Assert.Equal("S1E4", notification.Subtitle);
        var download = DownloadPresentation.Row(new() { EpisodeId = "e4" },
            new() { SeriesTitle = "Show", Title = title, EpisodeNumber = 4 }, null, true, false, date => date);
        Assert.Equal("Episode 4", download.Subtitle);
        Assert.Equal("Episode 4", IssueText.TargetDetail(new() { Kind = "episode", EpisodeNumber = 4, EpisodeTitle = title }));
        var history = JsonSerializer.SerializeToElement(new { series_title = "Show", media_title = title, episode_number = 4 });
        Assert.Equal("Episode 4", PlaybackHistoryPresentation.Format(history).Detail);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public void RealGuideSubtitleWinsOverLibraryPlaceholder(int? season)
    {
        var result = LiveProgramText.Episode(new() { Subtitle = "The Crossing" },
            new() { Type = "episode", Title = "Episode 5", SeasonNumber = season, EpisodeNumber = 5 });
        Assert.Equal("The Crossing", result.Name);
    }

    [Fact]
    public void ATitledEpisodeKeepsItsTitleAndCode()
    {
        var item = Untitled();
        item.Title = "Pilot";
        Assert.Equal("Pilot", MediaItemDisplayText.BuildEpisodeTitle(item));
        Assert.Equal("S01E02", MediaItemDisplayText.BuildSubtitle(item, "title"));
    }

    [Fact]
    public void AnUntitledEpisodeWithoutASeriesIsNamedByItsNumber()
    {
        var item = Untitled();
        item.SeriesTitle = null;
        Assert.Equal("Episode 2", MediaItemDisplayText.BuildTitle(item));
        Assert.Null(MediaItemDisplayText.BuildEpisodeTitle(item));
        Assert.Equal("S01E02", MediaItemDisplayText.BuildSubtitle(item, "title"));
    }

    [Fact]
    public void AnUpcomingLineLeavesOutThePlaceholder()
    {
        Assert.Equal(MediaItemDisplayText.FormatUpcomingSubtitle("episode", 1, 2, null),
            MediaItemDisplayText.FormatUpcomingSubtitle("episode", 1, 2, "Episode 2"));
        Assert.Contains("Pilot", MediaItemDisplayText.FormatUpcomingSubtitle("episode", 1, 2, "Pilot"));
    }

    [Fact]
    public void TheHeroNamesNoSecondLineForAnUntitledEpisode()
    {
        Assert.Equal("Show", HomeHeroTitle.Heading("episode", "Episode 2", "Show", 2));
        Assert.Null(HomeHeroTitle.EpisodeTitle("episode", "Episode 2", "Show", 2));
        Assert.Equal("Episode 2", HomeHeroTitle.Heading("episode", "", null, 2));
        Assert.Equal("Pilot", HomeHeroTitle.EpisodeTitle("episode", "Pilot", "Show", 2));
    }

    [Theory]
    [InlineData(null, "S01E02", "Nov 20, 2026")]
    [InlineData("air_date", "Nov 20, 2026", "")]
    public void AnUntitledEpisodeCaptionDoesNotRepeatItsHeading(string? labels, string heading, string metadata)
    {
        var episode = new Episode { SeasonNumber = 1, EpisodeNumber = 2, Title = "Episode 2" };
        var caption = EpisodeCardPresentation.Caption(episode, "Nov 20, 2026", false, labels,
            labels == null ? null : "Nov 20, 2026");
        Assert.Equal(heading, caption.Title);
        Assert.Equal(metadata, caption.Metadata);
        Assert.DoesNotContain("Episode 2,", caption.SpokenTitle);
    }

    [Fact]
    public void SpecialsIsNotCountedAsASeason()
    {
        Season[] seasons = [new() { SeasonNumber = 0 }, new() { SeasonNumber = 1 }, new() { SeasonNumber = 2 },
            new() { SeasonNumber = 99, IsSpecials = true }];
        Assert.Equal(2, SeasonLabels.RegularCount(seasons));
        Assert.Equal(0, SeasonLabels.RegularCount([new Season { SeasonNumber = 0, IsSpecials = true }]));
    }
}
