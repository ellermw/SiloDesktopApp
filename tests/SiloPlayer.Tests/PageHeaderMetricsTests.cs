using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>The shared viewer page header (official PageHeader and catalog results header, #6752).</summary>
public sealed class PageHeaderMetricsTests
{
    [Theory]
    [InlineData(480, 16, 28, 24, 32)]
    [InlineData(639, 16, 28, 24, 32)]
    [InlineData(640, 24, 32, 24, 40)]
    [InlineData(1023, 24, 32, 24, 40)]
    [InlineData(1024, 40, 32, 56, 56)]
    [InlineData(1279, 40, 32, 56, 56)]
    [InlineData(1280, 48, 32, 56, 56)]
    public void Every_page_takes_the_same_gutter_title_and_offset_for_the_width(
        double width, double gutter, double title, double fullBleedTop, double paddedTop)
    {
        Assert.Equal(gutter, PageHeaderMetrics.Gutter(width));
        Assert.Equal(title, PageHeaderMetrics.TitleSize(width));
        Assert.Equal(title * 1.15, PageHeaderMetrics.TitleLineHeight(width), 5);
        Assert.Equal(fullBleedTop, PageHeaderMetrics.FullBleedTop(width));
        Assert.Equal(paddedTop, PageHeaderMetrics.PaddedTop(width));
    }

    [Theory]
    // A library browse (the WebUI's "query" source) counts titles in the person's libraries.
    [InlineData("library", 1, "1 in library")]
    [InlineData("library", 107000, "107000 in library")]
    [InlineData("favorites", 1, "1 result")]
    [InlineData("watchlist", 0, "0 results")]
    [InlineData("history", 250, "250 results")]
    public void The_catalog_subtitle_is_the_exact_count(string source, int total, string expected)
        => Assert.Equal(expected, CatalogCountLine.Text(source, total, exact: true));

    [Fact]
    public void The_count_line_is_held_open_but_empty_until_the_count_is_exact()
    {
        Assert.True(CatalogCountLine.Reserved("favorites", externalWatchlist: false));
        Assert.Equal("", CatalogCountLine.Text("favorites", 12, exact: false));
    }

    [Theory]
    // A stored Home or library row, and the watchlist's titles outside the library, have no count line.
    [InlineData("section", false)]
    [InlineData("watchlist", true)]
    public void Some_lists_have_no_count_line(string source, bool externalWatchlist)
    {
        Assert.False(CatalogCountLine.Reserved(source, externalWatchlist));
        Assert.Equal("", CatalogCountLine.Text(source, 12, exact: true, externalWatchlist));
    }
}
