using System.Text.Json;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class EpisodeRangeTests
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [Fact]
    public void CatalogRangeUsesInt64PartsAndMetadata()
    {
        var episode = JsonSerializer.Deserialize<Episode>("""
            {"content_id":"first","season_number":1,"episode_number":2,"title":"First","overview":"Earlier",
             "episode_number_end":2147483648,"spanned_episodes":[
                {"content_id":"later","episode_number":2147483648,"title":"Later","overview":"New",
                 "machine_translated_fields":["overview"]}]}
            """, Options)!;

        Assert.Equal(2147483648L, EpisodeRange.End(episode));
        Assert.Equal(2, EpisodeRange.Count(episode));
        Assert.Equal("2–2147483648", EpisodeRange.Number(episode));
        Assert.Equal("S01E02–E2147483648", EpisodeRange.Code(episode));
        Assert.Equal("2 episodes", EpisodeRange.Badge(2));
        Assert.True(EpisodeRange.PartsDiffer(episode));
        var part = Assert.Single(episode.SpannedEpisodes!);
        Assert.Equal(("later", 2147483648L, "Later", "New"), (part.ContentId, part.EpisodeNumber, part.Title, part.Overview));
        Assert.Equal("overview", Assert.Single(part.MachineTranslatedFields!));
    }

    [Fact]
    public void CatalogRowWithoutRangeRetainsSingleEpisodeIdentity()
    {
        var episode = JsonSerializer.Deserialize<Episode>("""
            {"content_id":"first","season_number":1,"episode_number":2,"title":"First"}
            """, Options)!;

        Assert.Null(episode.EpisodeNumberEnd);
        Assert.Null(episode.SpannedEpisodes);
        Assert.Null(EpisodeRange.End(episode));
        Assert.Equal(1, EpisodeRange.Count(episode));
        Assert.Equal("2", EpisodeRange.Number(episode));
        Assert.Equal("S01E02", EpisodeRange.Code(episode));
        Assert.False(EpisodeRange.PartsDiffer(episode));
        Assert.Equal(-1, EpisodeRange.IndexOfRow([episode], "later", 1, 3));
        Assert.Equal(0, EpisodeRange.IndexOfRow([episode], "first", 4, 3));
    }

    [Theory]
    [InlineData(null, " ", false)]
    [InlineData("Same plot", " Same plot ", false)]
    [InlineData("Same plot", null, true)]
    [InlineData(null, "Later plot", true)]
    public void PartsCompareTrimmedOverviews(string? first, string? later, bool differ)
        => Assert.Equal(differ, EpisodeRange.PartsDiffer(new Episode
        {
            Overview = first, SpannedEpisodes = [new() { Overview = later }],
        }));
}
