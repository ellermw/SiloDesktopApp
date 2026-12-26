using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Tests.LiveGuide;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>A stretch of a channel list (WebUI <c>tvListWindow.test.tsx</c>).</summary>
public sealed class ChannelListWindowTests
{
    private const int Page = ChannelListWindow.PageSize;

    private static ChannelListWindow Open(ChannelListServer server, TvListFilter filter, ChannelListOpening opening)
    {
        var list = new ChannelListWindow(server.H.Reads, server.H.Post);
        list.Open(filter, opening);
        server.H.Pump();
        return list;
    }

    private static bool? More(ChannelListServer server, ChannelListWindow list, bool next)
    {
        bool? refused = null;
        list.More(next, answer => refused = answer);
        server.H.Pump();
        return refused;
    }

    private static string First(ChannelListWindow list) => list.Rows[0].Channel.Id;

    [Fact]
    public void OpensAroundAChannelFarDownALongLineupWithOneRequest()
    {
        var server = new ChannelListServer(200_000);
        using var _ = server.H;
        using var list = Open(server, TvListFilter.Everything, new(0) { Around = "ch-150000" });
        var request = Assert.Single(server.H.Requests);
        Assert.Equal("/api/v2/tv/on-now", request.Path);
        // The page's size, the place and the one picture a row draws; nothing else is named.
        Assert.Equal("around=ch-150000 limit=60 logo_width=300", string.Join(' ', request.Query.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}={pair.Value}")));
        Assert.True(list.Arrived);
        Assert.Equal(Page, list.Rows.Count);
        Assert.Contains(list.Rows, row => row.Channel.Id == "ch-150000");
        Assert.Equal((150_000 - 1 - Page / 2, 200_000), (list.Offset, list.Total));
        Assert.True(list.HasNext && list.HasPrevious);
    }

    [Fact]
    public void OpensAtItsStartWhenTheListDoesNotHoldTheChannel()
    {
        var server = new ChannelListServer(600);
        using var _ = server.H;
        server.Channels[9] = server.Channels[9] with { Favorite = true };
        using var list = Open(server, new() { FavoritesOnly = true }, new(0) { Around = "ch-500" });
        Assert.Equal(["around=ch-500&favorites_only=true", "favorites_only=true"], server.Asked);
        Assert.Equal("ch-10", Assert.Single(list.Rows).Channel.Id);
        Assert.Null(list.Error);
    }

    [Fact]
    public void ReadsAPageMoreEitherWayWithTheCursorAloneAndTheListsOwnFilters()
    {
        var server = new ChannelListServer(2_000, _ => "Harbor");
        using var _ = server.H;
        using var list = Open(server, new() { Group = "Harbor" }, new(0) { Around = "ch-1000" });
        Assert.False(More(server, list, next: true));
        Assert.False(More(server, list, next: false));
        Assert.Equal(3 * Page, list.Rows.Count);
        Assert.Equal(1000 - 1 - Page / 2 - Page, list.Offset);
        // A cursor is a place in the list already: the channel is not named again.
        Assert.Equal(["cursor=0:f:1029&group=Harbor", "cursor=0:b:969&group=Harbor"], server.Asked.Skip(1));
        // The rows are one run, in the list's order.
        Assert.Equal(Enumerable.Range(910, 3 * Page).Select(n => $"ch-{n}"), list.Rows.Select(row => row.Channel.Id));
    }

    [Fact]
    public void LetsGoOfThePagesFurthestBehindSoALongScrollHoldsNoMore()
    {
        var server = new ChannelListServer(16_000);
        using var _ = server.H;
        using var list = Open(server, TvListFilter.Everything, new(0));
        for (var page = 0; page < ChannelListWindow.PagesHeld + 4; page++) More(server, list, next: true);
        Assert.Equal(ChannelListWindow.PagesHeld * Page, list.Rows.Count);
        Assert.Equal(5 * Page, list.Offset);
        // And what was let go is read again on the way back.
        More(server, list, next: false);
        Assert.Equal(4 * Page, list.Offset);
        Assert.Equal(ChannelListWindow.PagesHeld * Page, list.Rows.Count);
    }

    [Fact]
    public void SaysWhenACursorIsNoLongerGoodAndKeepsTheRowsItHas()
    {
        var server = new ChannelListServer(16_000);
        using var _ = server.H;
        using var list = Open(server, TvListFilter.Everything, new(0) { Around = "ch-5000" });
        var before = list.Rows;
        server.Generation++;
        Assert.True(More(server, list, next: true));
        Assert.Same(before, list.Rows);
        Assert.Null(list.Error);
        Assert.True(list.NextFailed);
        Assert.False(list.PreviousFailed);
        // Refused once is not asked again by itself: the server says no to a cursor for good.
        Assert.Equal(2, server.Asked.Count);
    }

    [Fact]
    public void SearchesOnTheServerAndOpensAtANumberEachWithOneRequest()
    {
        var server = new ChannelListServer(20_000);
        using var _ = server.H;
        using var list = Open(server, new() { Search = "channel 1999" }, new(0));
        Assert.Equal(["q=channel 1999"], server.Asked);
        // 1999, 11999 and 19990 to 19999: every channel whose name holds both words, best match first.
        Assert.Equal(12, list.Total);
        Assert.Equal("ch-1999", First(list));

        list.Open(TvListFilter.Everything, new(1) { FromNumber = "105" });
        server.H.Pump();
        Assert.Equal("from_number=105", server.Asked[^1]);
        Assert.Equal(("ch-105", 104), (First(list), list.Offset));
    }

    [Fact]
    public async Task KeepsTheRowsOfTheListBeforeWhileTheNextIsReadAndDropsAnAnswerNobodyWaitsFor()
    {
        var server = new ChannelListServer(400);
        using var _ = server.H;
        using var list = Open(server, TvListFilter.Everything, new(0));
        var gate = server.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        list.Open(new() { Search = "channel 77" }, new(0));
        server.H.Pump();
        Assert.False(list.Arrived);
        Assert.Equal("ch-1", First(list));
        // Rows of another list lead nowhere.
        Assert.False(list.HasNext);
        Assert.Null(More(server, list, next: true));

        // Another search before that one has answered: it alone is shown.
        server.Gate = null;
        list.Open(new() { Search = "channel 88" }, new(0));
        server.H.Pump();
        Assert.Equal("ch-88", First(list));
        gate.SetResult();
        await server.H.Rest();
        Assert.Equal("ch-88", First(list));
    }

    [Fact]
    public void OpensAtAPlaceAndAtItsLastPageWhenThePlaceIsPastTheEnd()
    {
        var server = new ChannelListServer(20_000);
        using var _ = server.H;
        using var list = Open(server, TvListFilter.Everything, new(1) { Offset = 20_000 - Page });
        Assert.Equal(["offset=19940"], server.Asked);
        Assert.Equal("ch-20000", list.Rows[^1].Channel.Id);
        Assert.False(list.HasNext);

        // It was counted at 20,000 and has 15,000 by the time its end is asked for.
        server.Channels.RemoveRange(15_000, 5_000);
        list.Open(TvListFilter.Everything, new(2) { Offset = 20_000 - Page });
        server.H.Pump();
        Assert.Equal("ch-15000", list.Rows[^1].Channel.Id);
        Assert.StartsWith("cursor=", server.Asked[^1]);
    }

    [Fact]
    public void ChannelsWhoseNewsIsTheSameStayTheSameObjects()
    {
        var server = new ChannelListServer(400) { HasProgram = _ => true };
        using var _ = server.H;
        using var list = Open(server, TvListFilter.Everything, new(0) { Around = "ch-200" });
        var before = list.Rows;
        list.Open(TvListFilter.Everything, new(1) { Around = "ch-200" });
        server.H.Pump();
        Assert.Same(before, list.Rows);

        server.Channels[199] = server.Channels[199] with { Favorite = true };
        list.Open(TvListFilter.Everything, new(2) { Around = "ch-200" });
        server.H.Pump();
        var other = Assert.Single(list.Rows.Zip(before), pair => !ReferenceEquals(pair.First, pair.Second));
        Assert.Equal("ch-200", other.First.Channel.Id);
    }

    [Fact]
    public void AListThatCannotBeReadSaysSoAndHoldsNoRows()
    {
        var server = new ChannelListServer(400);
        using var _ = server.H;
        using var list = Open(server, TvListFilter.Everything, new(0));
        server.Refuses = _ => (403, "permission_denied");
        list.Open(TvListFilter.Everything, new(1));
        server.H.Pump();
        Assert.NotNull(list.Error);
        Assert.Empty(list.Rows);
        Assert.False(list.Arrived || list.IsFetching);
    }

    [Fact]
    public void ANewLineupInAnAnswerIsHeardByEverythingElse()
    {
        var server = new ChannelListServer(400);
        using var _ = server.H;
        var moved = 0;
        server.H.Reads.LineupChanged += () => moved++;
        using var list = Open(server, TvListFilter.Everything, new(0));
        Assert.Equal(0, moved);
        server.H.Revision = "rev-2";
        list.Open(TvListFilter.Everything, new(1));
        server.H.Pump();
        Assert.Equal((1, "rev-2"), (moved, server.H.Reads.LineupRevision!));
        // The page of a new lineup is not read again for its news.
        Assert.Equal(2, server.Asked.Count);
        Assert.True(list.Arrived);
    }
}
