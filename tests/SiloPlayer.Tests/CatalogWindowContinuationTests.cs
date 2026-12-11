using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>
/// Official silo-server (internal/apiv2/catalog_items.go browseCatalog): the next position is the rows the server
/// has returned, and page.has_more is always sent for a catalog read.
/// </summary>
public sealed class CatalogWindowContinuationTests
{
    private static MediaItem Row(string id) => new() { ContentId = id };
    private static List<MediaItem> Rows(params string[] ids) => ids.Select(Row).ToList();

    [Fact]
    public void ThePositionFollowsRowsReadNotCardsShown()
    {
        var continuation = new CatalogWindowContinuation();
        continuation.Begin(Rows("a", "b", "c"));
        Assert.Equal(3, continuation.RowsRead);

        var fresh = continuation.Accept(Rows("c", "d", "e"));
        Assert.Equal(["d", "e"], fresh.Select(item => item.ContentId));
        Assert.Equal(6, continuation.RowsRead); // the repeated row still counts
    }

    [Fact]
    public void APageOfOnlyRepeatedRowsStillMovesThePosition()
    {
        var continuation = new CatalogWindowContinuation();
        continuation.Begin(Rows("a", "b", "c"));
        Assert.Empty(continuation.Accept(Rows("a", "b")));
        Assert.Equal(5, continuation.RowsRead);
    }

    [Fact]
    public void ARepeatInsideOnePageIsShownOnce()
    {
        var continuation = new CatalogWindowContinuation();
        continuation.Begin(Rows("a"));
        Assert.Equal(["b"], continuation.Accept(Rows("b", "b", "a")).Select(item => item.ContentId));
        Assert.Equal(4, continuation.RowsRead);
    }

    [Fact]
    public void ResetForgetsThePositionAndTheShownCards()
    {
        var continuation = new CatalogWindowContinuation();
        continuation.Begin(Rows("a", "b"));
        continuation.Reset();
        Assert.Equal(0, continuation.RowsRead);
        Assert.Equal(["a"], continuation.Accept(Rows("a")).Select(item => item.ContentId));
    }

    [Fact]
    public void BeginReplacesWhatAnEarlierResultSetHeld()
    {
        var continuation = new CatalogWindowContinuation();
        continuation.Begin(Rows("a", "b", "c", "d"));
        continuation.Begin(Rows("x"));
        Assert.Equal(1, continuation.RowsRead);
        Assert.Equal(["a"], continuation.Accept(Rows("a")).Select(item => item.ContentId));
    }

    [Theory]
    [InlineData(false, 0, false)] // page.has_more false wins over "the total is unknown"
    [InlineData(false, 100, false)]
    [InlineData(true, 0, true)]
    [InlineData(true, 3, true)] // and true wins over "the rows reached the total"
    public void PageHasMoreWinsWhenTheServerSendsIt(bool hasMore, int total, bool expected)
    {
        var response = new CatalogResponse { Items = Rows("a", "b", "c"), Total = total, Page = new BrowsePage { HasMore = hasMore } };
        Assert.Equal(expected, CatalogWindowContinuation.HasMore(response, rowsRead: 3));
    }

    [Theory]
    [InlineData(0, 0, true)] // rows came back and no total was sent: assume more
    [InlineData(10, 3, true)] // fewer rows than the total
    [InlineData(3, 3, false)] // reached the total
    [InlineData(2, 3, false)]
    public void WithoutAPageObjectTheTotalIsStillUsed(int total, int rowsRead, bool expected)
    {
        var response = new CatalogResponse { Items = Rows("a", "b", "c"), Total = total };
        Assert.Equal(expected, CatalogWindowContinuation.HasMore(response, rowsRead));
    }

    [Fact]
    public void WithoutAPageObjectAnEmptyPageEndsTheWindowAndATopLevelFlagStillCounts()
    {
        Assert.False(CatalogWindowContinuation.HasMore(new CatalogResponse { Items = [], Total = 0 }, 3));
        Assert.True(CatalogWindowContinuation.HasMore(new CatalogResponse { Items = [], HasMore = true }, 3));
    }
}
