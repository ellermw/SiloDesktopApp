namespace SiloPlayer.Tests;

public sealed class PlayHistoryFilterTests
{
    [Theory]
    [InlineData("series", "series_id")]
    [InlineData("movie", "media_item_id")]
    [InlineData(null, "media_item_id")]
    public void SelectsFilterByItemType(string? type, string expected)
        => Assert.Equal(expected, SiloPlayer.Core.Services.PlayHistoryFilter.QueryName(type));
}
