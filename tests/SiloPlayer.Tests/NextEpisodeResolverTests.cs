using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class NextEpisodeResolverTests
{
    [Fact]
    public void FindNextEpisode_ReturnsSameSeasonNextEpisode()
    {
        var episodes = new[]
        {
            Episode("s1e1", 1, 1),
            Episode("s1e2", 1, 2),
        };

        var next = NextEpisodeResolver.FindNextEpisode(episodes, currentSeason: 1, currentEpisode: 1);

        Assert.NotNull(next);
        Assert.Equal("s1e2", next.ContentId);
    }

    [Fact]
    public void FindNextEpisode_ReturnsFirstEpisodeOfNextSeason()
    {
        var episodes = new[]
        {
            Episode("s1e10", 1, 10),
            Episode("s2e1", 2, 1),
        };

        var next = NextEpisodeResolver.FindNextEpisode(episodes, currentSeason: 1, currentEpisode: 10);

        Assert.NotNull(next);
        Assert.Equal("s2e1", next.ContentId);
    }

    [Fact]
    public void FindNextEpisode_ReturnsNullAtEndOfAvailableEpisodes()
    {
        var episodes = new[]
        {
            Episode("s1e1", 1, 1),
        };

        var next = NextEpisodeResolver.FindNextEpisode(episodes, currentSeason: 1, currentEpisode: 1);

        Assert.Null(next);
    }

    [Theory]
    [InlineData("first", 4)]
    [InlineData("folded", 0)]
    [InlineData(null, 5)]
    public void NextAndPreviousSkipTheOtherPartsOfTheCurrentVideo(string? id, int number)
    {
        var first = Episode("first", 1, 4);
        first.EpisodeNumberEnd = 5;
        first.SpannedEpisodes = [new() { ContentId = "folded", EpisodeNumber = 5 }];
        var following = Episode("following", 2, 1);
        following.EpisodeNumberEnd = 2;
        Episode[] episodes = [Episode("previous", 1, 3), first, following];

        var index = EpisodeRange.IndexOfRow(episodes, id, 1, number);
        Assert.Equal(1, index);
        Assert.Equal("previous", episodes[index - 1].ContentId);
        Assert.Same(following, NextEpisodeResolver.FindNextEpisode(episodes, 1, number, id));
        Assert.Equal("1–2", EpisodeRange.Number(following));
    }

    private static Episode Episode(string contentId, int season, int episode)
        => new()
        {
            ContentId = contentId,
            SeasonNumber = season,
            EpisodeNumber = episode,
            Title = $"Episode {episode}",
        };
}
