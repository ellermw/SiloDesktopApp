using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class EpisodeOrderPreviewTests
{
    private static CustomSeason Season(int number, params CustomSeasonEpisode[] episodes) =>
        new(number, "Stored", "Stored overview", "Provider " + number, "Provider overview", null,
            "/stored.webp", "/provider.webp", episodes);

    private static CustomSeasonEpisode Episode(string key, int season, int episode, string? file = null) =>
        new(key, key, season, episode, null, file, false, null);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProjectsProviderMetadataAndAbsoluteNumbersWithoutMergingSpecials(bool absolute)
    {
        var response = new AdminCustomSeasons(true, new(), "tmdb",
            [Season(0, Episode("special", 0, 7, "special.mkv")), Season(1, Episode("first", 1, 2)),
             Season(2, Episode("second", 2, 0, "second.mkv")), Season(3, Episode("third", 3, 9))],
            2, 2, [], []);
        var result = new EpisodeOrderPreview(response, absolute, "tvdb", "tvdb");

        Assert.True(result.HasProvider);
        Assert.True(result.FellBack);
        Assert.Equal("tmdb", result.Provider);
        Assert.Equal(3, result.RegularCount);
        Assert.Equal(1, result.RegularLinked);
        Assert.Equal(1, result.Specials!.Linked);
        Assert.Equal(0, result.Seasons[^1].Number);
        Assert.Equal(7, result.Row(result.Specials, 0).Number);
        Assert.Equal(0, result.SelectSeason(0)!.Number);
        Assert.Equal(absolute ? 1 : 2, result.SelectSeason(8)!.Number);
        var first = result.Seasons[0];
        Assert.Equal(absolute ? "" : "Provider 1", first.Title);
        Assert.Equal(absolute ? "" : "Provider overview", first.Overview);
        Assert.Equal("/provider.webp", first.PosterUrl);
        Assert.Equal(absolute ? 1 : 2, result.Row(first, 0).Number);
        Assert.Equal(absolute ? 2 : 1, absolute ? result.Row(first, 1).Number : result.Row(result.Seasons[1], 0).Number);
    }

    [Fact]
    public void DistinguishesTitleAndPlacementSuggestionsAndLimitsListedFiles()
    {
        var input = new AdminCustomSeasons(false, new(), "tvdb", [], 60, 5,
            Enumerable.Range(1, 55).Select(i => i + ".mkv").ToArray(),
            [new("", 5, 5, 1), new("tmdb", 35, 35, 34), new("order", 60, 50, 30)]);
        var result = new EpisodeOrderPreview(input, false, "tvdb", "tvdb");
        Assert.Equal("tmdb", result.TitleSuggestion);
        Assert.Equal("order", result.PlacementSuggestion);
        Assert.Equal(4, result.Mismatched);
        Assert.Equal(55, result.Missing);
        Assert.Equal(50, result.Unmatched.Count);

        var sameSuggestion = new EpisodeOrderPreview(input with
        {
            FileOrderFits = [new("", 5, 5, 1), new("tmdb", 60, 35, 34)],
        }, false, "tvdb", "tvdb");
        Assert.Equal("tmdb", sameSuggestion.TitleSuggestion);
        Assert.Null(sameSuggestion.PlacementSuggestion);
    }

    [Fact]
    public void MissingProviderIsDifferentFromAnEmptyProviderSeason()
    {
        var empty = new AdminCustomSeasons(false, new(), "", [], 0, 0, [], []);
        Assert.False(new EpisodeOrderPreview(empty, false, "tvdb", "tvdb").HasProvider);
        Assert.Null(new EpisodeOrderPreview(empty, false, "tvdb", "tvdb").SelectSeason(null));
        var provider = new EpisodeOrderPreview(empty with { StructureProvider = "tvdb", Seasons = [Season(1)] },
            false, "tvdb", "tvdb");
        Assert.True(provider.HasProvider);
        Assert.Equal(1, provider.SelectSeason(null)!.Number);
    }
}
