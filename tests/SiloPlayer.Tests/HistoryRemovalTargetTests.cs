using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Tests;

// Official #7025: a podcast in History is removed as a show, like a series.
public sealed class HistoryRemovalTargetTests
{
    [Theory]
    [InlineData("series", "show")]
    [InlineData("season", "show")]
    [InlineData("podcast", "show")]
    [InlineData("episode", "item")]
    [InlineData("movie", "item")]
    [InlineData("audiobook", "item")]
    [InlineData(null, "item")]
    public void AShowASeasonAndAPodcastAreRemovedWhole(string? type, string scope)
    {
        var target = HistoryRemovalTarget.For("id", type);
        Assert.Equal(("id", scope), (target.ContentId, target.Scope));
    }
}
