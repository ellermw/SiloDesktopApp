using SiloPlayer.Core.Localization;

namespace SiloPlayer.Tests;

// Official #6547: which Home and library rows the server may title after the items it picks for them.
public sealed class SectionTitledWithItemsTests
{
    [Theory]
    [InlineData("because_you_watched", "Because You Watched")]
    [InlineData("seasonal_themed", "Seasonal Picks")]
    [InlineData("editorial_spotlight", "Spotlight")]
    [InlineData("genre_roulette", "A name someone typed")]
    [InlineData("recommended_for_you", "Recommended for You")]
    [InlineData("recommended_for_you", "  TOP PICKS TODAY ")]
    [InlineData("taste_match", "")]
    [InlineData("taste_match", "Top Picks Today")]
    [InlineData("taste_match", null)]
    public void ARowTheServerMayRetitleHasNoHeadingYet(string type, string? title)
        => Assert.True(SectionTitles.TitledWithItems(type, title));

    [Theory]
    [InlineData("recommended_for_you", "Friday picks")]
    [InlineData("taste_match", "For the kids")]
    [InlineData("recently_added", "Recently Added")]
    [InlineData("continue_watching", "")]
    [InlineData("similar_users_liked", "Recommended for You")]
    [InlineData("collection_posters", "Collections")]
    [InlineData("", "")]
    [InlineData(null, null)]
    public void EveryOtherRowKeepsItsTitle(string? type, string? title)
        => Assert.False(SectionTitles.TitledWithItems(type, title));
}
