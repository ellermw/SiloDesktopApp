using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Tests.LiveGuide;
using static SiloPlayer.Tests.LiveTv.ChannelListKit;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>The player's channel list (WebUI <c>ChannelTray.test.tsx</c>), driven as its panel drives it.</summary>
public sealed class ChannelListModelTests
{
    private const int Page = ChannelListWindow.PageSize;

    // ---- opening ----------------------------------------------------------------------------------------------

    [Fact]
    public void OpensOnThePlayingChannelOfALongLineupWithOneRequestForItsRows()
    {
        using var kit = new ChannelListKit(new(200_000), "ch-150000");
        Assert.Equal("ch-150000", kit.View.Focus);
        // Its place in the whole list, which the rows are a stretch of.
        Assert.Equal((150_000, 200_000), (kit.Model.Offset + kit.Model.ActiveIndex + 1, kit.Model.Total));
        // One page around the channel, and the two counts; the lineup itself is never read through.
        Assert.Equal(["around=ch-150000"], kit.Server.Asked);
        Assert.Equal(["", "favorites_only=true"], kit.Server.Counted);
        Assert.Equal("All 200000", $"{kit.Model.Group.Name} {kit.Model.Group.Count}");
        // Put in the middle in one step, and nowhere else first.
        Assert.Equal([Centred(Page / 2)], kit.View.Stood);
        Assert.Null(kit.Model.Empty);
        Assert.False(kit.Model.Busy);
        Assert.Equal(6, kit.Model.NumberChars);
    }

    [Fact]
    public void OpensOnThePlayingChannelOnceTheListIsLaidOut()
    {
        using var kit = new ChannelListKit(new(16_000), "ch-9000", laidOut: false);
        Assert.Equal((Page, ""), (kit.View.Rows.Count, kit.View.Focus));
        // Nothing more is read for a view that has no height yet.
        Assert.Single(kit.Asked);
        kit.Model.ViewMoved(0, Height);
        kit.Server.H.Pump();
        Assert.Equal(("ch-9000", Centred(Page / 2)), (kit.View.Focus, kit.View.Top));
        Assert.Single(kit.Asked);
    }

    [Fact]
    public void OpensAtANumberTypedWhileWatchingAsARemoteDoes()
    {
        using var kit = new ChannelListKit(new(16_000), "ch-8000", number: "42", byGroup: true);
        Assert.Equal(("ch-42", "42"), (kit.View.Focus, kit.Model.TypedNumber));
        Assert.Equal("from_number=42", kit.Asked[0]);
        // The next digit goes on with the number, until the pause.
        kit.Type("7");
        Assert.Equal("427", kit.Model.TypedNumber);
        kit.Server.H.Advance(0.3);
        Assert.Equal("ch-427", kit.View.Focus);
        kit.Server.H.Advance(1.3);
        Assert.Equal("", kit.Model.TypedNumber);
    }

    // ---- moving -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReturningFromAnEmptyListCentresThePlayingChannel(bool search)
    {
        using var kit = new ChannelListKit(new(400), "ch-200");
        if (search) kit.Search("missing");
        else kit.Model.ChooseGroup("favorites");
        kit.Server.H.Pump();
        Assert.Empty(kit.Ids);
        if (search) kit.Model.ClearSearch();
        else kit.Model.ChooseGroup("all");
        kit.Server.H.Pump();
        Assert.Equal(Centred(Page / 2), kit.View.Top);
        Assert.Equal("ch-200", kit.Ids[Page / 2]);
        if (search) Assert.Equal("search", kit.View.Focus);
    }

    [Fact]
    public void MovesWithTheArrowsAndAPageAtATimeAndTunesWithAPress()
    {
        using var kit = new ChannelListKit(new(40), "ch-20");
        kit.Press(ChannelListKey.Down);
        Assert.Equal("ch-21", kit.View.Focus);
        kit.Press(ChannelListKey.Up);
        kit.Press(ChannelListKey.Up);
        Assert.Equal("ch-19", kit.View.Focus);
        // The row was in view: the list did not move for it.
        Assert.Single(kit.View.Stood);
        kit.Press(ChannelListKey.PageDown);
        Assert.Equal("ch-28", kit.View.Focus);
        // Only as far as it takes to see it whole.
        Assert.Equal(28 * Row - Height, kit.View.Top);
        kit.Press(ChannelListKey.Home);
        Assert.Equal(("ch-1", 0d), (kit.View.Focus, kit.View.Top));
        kit.Press(ChannelListKey.Up);
        Assert.Equal("ch-1", kit.View.Focus);
        kit.Press(ChannelListKey.End);
        Assert.Equal("ch-40", kit.View.Focus);
        kit.Model.Pick(kit.View.Rows[kit.Model.ActiveIndex]);
        Assert.Equal(["ch-40"], kit.Picked);
        // The whole list was held: no key asked the server for anything.
        Assert.Single(kit.Asked);
    }

    [Fact]
    public void GoesToEitherEndOfALongListWithOneRequestEach()
    {
        using var kit = new ChannelListKit(new(16_000), "ch-8000");
        kit.Press(ChannelListKey.End);
        Assert.Equal("ch-16000", kit.View.Focus);
        kit.Press(ChannelListKey.Home);
        Assert.Equal("ch-1", kit.View.Focus);
        // The last page by its place, which the list's own count gives; the first is the list's start.
        Assert.Equal(["around=ch-8000", "offset=15940", ""], kit.Asked);
    }

    [Fact]
    public void GoesToTheRealLastChannelWhenChannelsWithNoNumberFollow()
    {
        var server = new ChannelListServer(4_000);
        server.Channels.AddRange(Enumerable.Range(1, 300).Select(n => new ChannelListServer.Listed($"u-{n}", $"Plain {n}")));
        using var kit = new ChannelListKit(server, "ch-2000");
        kit.Press(ChannelListKey.End);
        Assert.Equal(("u-300", 4_300), (kit.View.Focus, kit.Model.Offset + kit.Model.ActiveIndex + 1));
        Assert.Equal("offset=4240", kit.Asked[^1]);
    }

    [Fact]
    public void GoesToTheEndsOfTheListShownAGroupsACollectionsASearchs()
    {
        var server = ChannelListServer.Grouped(4_000);
        server.Collections["c"] = ("Movies", [.. Enumerable.Range(0, 500).Select(n => $"ch-{4_000 - n}")]);
        using var kit = new ChannelListKit(server, "ch-2001", byGroup: true);
        kit.Press(ChannelListKey.End);
        Assert.Equal(("ch-3997", "group=Harbor&offset=940"), (kit.View.Focus, kit.Asked[^1]));
        kit.Press(ChannelListKey.Home);
        Assert.Equal(("ch-1", "group=Harbor"), (kit.View.Focus, kit.Asked[^1]));

        // A collection, in its own order: its last channel is not the lineup's.
        kit.Model.ChooseGroup("collection:c");
        kit.Server.H.Pump();
        Assert.Equal("ch-4000", kit.Ids[0]);
        kit.View.Focus = "ch-4000";
        kit.Press(ChannelListKey.End);
        Assert.Equal(("ch-3501", "collection_id=c&offset=440"), (kit.View.Focus, kit.Asked[^1]));

        // A search, in its order of best match.
        kit.Search("channel 3");
        Assert.Equal("ch-3", kit.Ids[0]);
        Assert.True(kit.Model.DownInSearch());
        kit.Press(ChannelListKey.End);
        Assert.Equal(kit.Model.Total, kit.Model.Offset + kit.Model.ActiveIndex + 1);
        Assert.StartsWith("offset=", kit.Asked[^1]);
        Assert.EndsWith("q=channel 3", kit.Asked[^1]);
        kit.Press(ChannelListKey.Home);
        Assert.Equal("ch-3", kit.View.Focus);
    }

    [Fact]
    public void GoesBackToTheSameRowFromTheGroupsAndTheSearch()
    {
        using var kit = new ChannelListKit(new(40), "ch-20");
        kit.Press(ChannelListKey.Down);
        kit.View.Focus = "group:all";
        Assert.True(kit.Model.PressInGroups("all", ChannelListKey.Down));
        Assert.Equal("ch-21", kit.View.Focus);
        kit.View.Focus = "search";
        Assert.True(kit.Model.DownInSearch());
        Assert.Equal("ch-21", kit.View.Focus);
    }

    // ---- paging -----------------------------------------------------------------------------------------------

    [Fact]
    public void ReadsAPageMoreNearAnEndOneRequestAPageAndTheRowsInViewStayWhereTheyAre()
    {
        using var kit = new ChannelListKit(new(16_000), "ch-8000");
        const int first = 8_000 - Page / 2;
        // Within the rows held a scroll asks nothing.
        kit.Scroll(Centred(Page / 2 + 5));
        Assert.Single(kit.Asked);
        // Near their end: the page after, once.
        kit.Scroll((Page - 10) * Row);
        Assert.Equal(2, kit.Asked.Length);
        Assert.StartsWith("cursor=", kit.Asked[1]);
        Assert.Contains($"ch-{first + Page}", kit.Ids);
        Assert.Equal((Page - 10) * Row, kit.View.Top);
        // Near their start: the page before, and the row at the top of the view stays the same one.
        kit.Scroll(2 * Row + 7);
        Assert.Equal(3, kit.Asked.Length);
        Assert.Equal(2 * Row + 7 + Page * Row, kit.View.Top);
        Assert.Equal($"ch-{first + 2}", kit.Ids[(int)(kit.View.Top / Row)]);

        // A long way down: a request a page, and never more than the pages held.
        for (var page = 0; page < ChannelListWindow.PagesHeld + 3; page++)
        {
            var asked = kit.Asked.Length;
            var top = kit.Ids[^10];
            kit.Scroll((kit.Ids.Length - 10) * Row);
            Assert.Equal(asked + 1, kit.Asked.Length);
            Assert.Equal(top, kit.Ids[(int)(kit.View.Top / Row)]);
        }
        Assert.Equal(ChannelListWindow.PagesHeld * Page, kit.Ids.Length);
    }

    [Fact]
    public async Task KeepsItsRowsAndWaitsForARetryInEachDirectionAfterAPageFails()
    {
        using var kit = new ChannelListKit(new(400), "ch-200");
        kit.Server.Refuses = _ => (503, "dependency_unavailable");
        kit.Scroll((Page - 10) * Row);
        await kit.Through(() => kit.Model.NextFailed);
        Assert.Contains("ch-229", kit.Ids);
        Assert.Equal(1 + 3, kit.Asked.Length);
        kit.Scroll(0);
        await kit.Through(() => kit.Model.PreviousFailed);
        Assert.True(kit.Model.NextFailed);
        kit.Scroll((Page - 10) * Row);
        await kit.Server.H.Rest();
        Assert.Equal(1 + 6, kit.Asked.Length);

        kit.Server.Refuses = _ => null;
        kit.Model.RetryPage(next: true);
        kit.Server.H.Pump();
        Assert.Contains("ch-230", kit.Ids);
        Assert.Equal((false, true), (kit.Model.NextFailed, kit.Model.PreviousFailed));
        kit.Model.RetryPage(next: false);
        kit.Server.H.Pump();
        Assert.False(kit.Model.PreviousFailed);
    }

    [Fact]
    public void ReadsTheRowsInViewAgainWhenTheServerNoLongerTakesItsCursor()
    {
        using var kit = new ChannelListKit(new(16_000), "ch-8000");
        kit.Server.Generation++;
        kit.Scroll((Page - 10) * Row);
        // The list opens again around the row in the middle of the view, which stays where it was.
        var middle = $"ch-{8_000 - Page / 2 + Page - 10 + 5}";
        Assert.Equal($"around={middle}", kit.Asked[^1]);
        Assert.Equal(3, kit.Asked.Length);
        Assert.Equal((Page / 2 - 5) * Row, kit.View.Top);
        Assert.Equal(middle, kit.Ids[Page / 2]);
        Assert.False(kit.Model.NextFailed);
    }

    [Fact]
    public void ASecondRefusalInARowWaitsForTheViewer()
    {
        // A panel so tall that both ends of a page are near it wherever the list opens, and a server that takes no cursor.
        using var kit = new ChannelListKit(new(16_000), "ch-8000");
        kit.Server.Refuses = request => request.Query.ContainsKey("cursor") ? (400, "invalid_cursor") : null;
        void Move(double top)
        {
            kit.Model.ViewMoved(top, 40 * Row);
            kit.Server.H.Pump();
        }
        Move(25 * Row);
        // Opened again once for it, and then each end is asked once more and left.
        Assert.Equal(["around", "cursor", "around", "cursor", "cursor"], kit.Asked.Select(query => query.Split('=')[0]));
        Assert.True(kit.Model.NextFailed && kit.Model.PreviousFailed);
        Assert.Equal(Page, kit.Ids.Length);
        Move(11 * Row);
        Assert.Equal(5, kit.Asked.Length);

        kit.Server.Refuses = _ => null;
        kit.Model.RetryPage(next: true);
        kit.Server.H.Pump();
        Assert.False(kit.Model.NextFailed);
        Assert.Equal(2 * Page, kit.Ids.Length);
    }

    // ---- the lineup and the clock -----------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailedEdgeDoesNotStopProgramOrSearchRefresh(bool search)
    {
        using var kit = new ChannelListKit(new(400) { HasProgram = _ => true, Partial = search }, "ch-200");
        if (search) kit.Search("channel");
        kit.Server.Refuses = request => request.Query.ContainsKey("cursor") ? (403, "permission_denied") : null;
        kit.Scroll((Page - 10) * Row);
        Assert.True(kit.Model.NextFailed);
        kit.Scroll(Centred(Page / 2));
        var asked = kit.Asked.Length;
        kit.Server.Generation++;
        kit.Server.Partial = false;
        kit.Server.H.Advance(search ? 7 : 16 * 60 + 2);
        Assert.Equal(asked + 1, kit.Asked.Length);
        Assert.StartsWith("around=", kit.Asked[^1]);
        Assert.False(kit.Model.ChecksPrograms);
        if (!search) Assert.Null(kit.View.Rows[Page / 2].Now);
        kit.Scroll((Page - 10) * Row);
        Assert.True(kit.Model.NextFailed);
        Assert.Equal(asked + 1, kit.Asked.Length);
        kit.Server.Refuses = _ => null;
        kit.Model.RetryPage(next: true);
        kit.Server.H.Pump();
        Assert.False(kit.Model.NextFailed);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(50)]
    public async Task ARefreshFollowsScrollingWhileItIsOnItsWay(int moved)
    {
        using var kit = new ChannelListKit(new(400) { HasProgram = _ => true }, "ch-200");
        kit.Scroll((Page - 10) * Row);
        kit.Scroll(Centred(Page / 2));
        var gate = kit.Server.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Server.H.Advance(16 * 60 + 2);
        Assert.True(kit.Model.IsFetching);
        Assert.True(kit.Model.RowsCurrent);
        kit.Scroll(Centred(Page / 2 + moved) + 13);
        kit.Server.Gate = null;
        gate.SetResult();
        await kit.Server.H.Until(() => !kit.Model.IsFetching);
        var place = Array.IndexOf(kit.Ids, $"ch-{200 + moved}");
        Assert.True(place >= 0);
        Assert.Equal(Centred(place) + 13, kit.View.Top);
    }

    private static void Moves(ChannelListKit kit)
    {
        kit.Server.H.Revision = "rev-2";
        kit.Server.H.Event("tv.collections_changed", "rev-2");
        kit.Server.H.Pump();
    }

    [Fact]
    public void ReadsTheRowsInViewAgainWhenTheLineupChanges()
    {
        using var kit = new ChannelListKit(new(16_000), "ch-8000");
        Moves(kit);
        Assert.Equal(2, kit.Asked.Length);
        Assert.StartsWith("around=", kit.Asked[1]);
        Assert.Equal("ch-8000", kit.View.Focus);
    }

    [Fact]
    public void ReadsNothingForALineupChangeWhileTheWindowIsHidden()
    {
        using var kit = new ChannelListKit(new(16_000), "ch-8000");
        kit.Server.H.Reads.WindowShown = false;
        Moves(kit);
        Assert.Single(kit.Asked);
        kit.Server.H.Reads.WindowShown = true;
        kit.Server.H.Pump();
        Assert.Equal(2, kit.Asked.Length);
        Assert.StartsWith("around=", kit.Asked[1]);
    }

    [Fact]
    public async Task KeepsASearchOnItsWayAtItsBestMatchWhenTheLineupChanges()
    {
        var server = new ChannelListServer(16_000);
        server.Channels.Add(new("film", "Film Four", "20001"));
        using var kit = new ChannelListKit(server, "ch-8000");
        var gate = server.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Search("film");
        Assert.Equal("q=film", kit.Asked[^1]);
        Moves(kit);
        server.Gate = null;
        gate.SetResult();
        await server.H.Until(() => kit.Ids is ["film"]);
        // Never around a row of the list before.
        Assert.DoesNotContain(kit.Asked, query => query.Contains("q=") && query.Contains("around="));
    }

    [Fact]
    public void ReadsAListWithNoRowsAgainWhenTheLineupChanges()
    {
        using var kit = new ChannelListKit(new(100), "ch-50");
        kit.Search("zzz");
        Assert.Equal("No channels match your search", kit.Model.Empty!.Text);
        var before = kit.Asked.Length;
        Moves(kit);
        Assert.Equal(before + 1, kit.Asked.Length);
        Assert.Equal("q=zzz", kit.Asked[^1]);
    }

    [Fact]
    public void ReadsTheRowsInViewAgainWhenTheFirstProgramAmongThemEndsWhereTheyStand()
    {
        using var kit = new ChannelListKit(new(16_000) { HasProgram = _ => true }, "ch-8000");
        kit.Scroll(Centred(Page / 2 + 8) + 20);
        kit.Server.H.Advance(16 * 60 - 1);
        Assert.Single(kit.Asked);
        kit.Server.H.Advance(3);
        Assert.Equal("around=ch-8008", kit.Asked[1]);
        // The row in the middle is as far down the view as it was: nothing moves under the viewer.
        Assert.Equal(Centred(Page / 2) + 20, kit.View.Top);
        // Nothing is on any more, so nothing is waited for: asked again only now and then.
        kit.Server.H.Advance(4 * 60);
        Assert.Equal(2, kit.Asked.Length);
        kit.Server.H.Advance(70);
        Assert.Equal(3, kit.Asked.Length);
    }

    // ---- numbers ----------------------------------------------------------------------------------------------

    [Fact]
    public void GoesToANumberTypedWithOneRequestForANumberTypedInOneGo()
    {
        using var kit = new ChannelListKit(new(16_000), "ch-8000");
        kit.Type("123");
        Assert.Equal("123", kit.Model.TypedNumber);
        Assert.Single(kit.Asked);
        kit.Server.H.Advance(0.3);
        Assert.Equal("ch-123", kit.View.Focus);
        // The number is the first row of its page, at the top of the view, so the page before it is read as well.
        Assert.Equal(3, kit.Asked.Length);
        Assert.Equal("from_number=123", kit.Asked[1]);
        Assert.StartsWith("cursor=", kit.Asked[2]);
        Assert.Equal("ch-123", kit.Ids[(int)(kit.View.Top / Row)]);

        // A digit taken back is another number; a dot waits for what follows it.
        Assert.True(kit.Model.Backspace());
        kit.Server.H.Advance(0.3);
        Assert.Equal("ch-12", kit.View.Focus);
        kit.Type(".");
        kit.Server.H.Advance(0.4);
        Assert.Equal("12.", kit.Model.TypedNumber);
        Assert.Equal(["from_number=123", "from_number=12"], kit.Asked.Where(query => query.StartsWith("from_number")));
        kit.Server.H.Advance(2);
        Assert.Equal("", kit.Model.TypedNumber);
        Assert.False(kit.Model.Backspace());
    }

    [Fact]
    public void ALetterAfterDigitsIsANameAndGoesToNoNumber()
    {
        using var kit = new ChannelListKit(new(40), "ch-8");
        kit.Type("3s");
        kit.Server.H.Advance(0.5);
        Assert.Equal(("3s", "", "search"), (kit.Model.Search, kit.Model.TypedNumber, kit.View.Focus));
        Assert.DoesNotContain(kit.Asked, query => query.StartsWith("from_number"));
        Assert.Equal("q=3s", kit.Asked[^1]);
        Assert.False(kit.Model.TypeInRows(" "));
    }

    [Fact]
    public void ATypedNumberPutsTheListBackOnAllWhicheverGroupWasShown()
    {
        using var kit = new ChannelListKit(ChannelListServer.Grouped(4_000), "ch-6", byGroup: true);
        Assert.Equal(("ch-6", "source:Meadow"), (kit.View.Focus, kit.Model.PressedGroup));
        kit.Type("9");
        kit.Server.H.Advance(0.3);
        Assert.Equal(("ch-9", "all"), (kit.View.Focus, kit.Model.PressedGroup));
        Assert.Contains("from_number=9", kit.Asked);
        // Where the list went by a number is not how the viewer browses.
        Assert.Null(kit.ByGroup);
    }

    // ---- the search -------------------------------------------------------------------------------------------

    [Fact]
    public void ChoosingAGroupEndsTheSearchAndCancelsPendingTyping()
    {
        using var kit = new ChannelListKit(ChannelListServer.Grouped(8), "ch-1");
        kit.Search("channel 2");
        Assert.Equal(["ch-2"], kit.Ids);
        kit.Model.SetSearch("channel 3");
        kit.Model.ChooseGroup("source:Harbor");
        kit.Server.H.Advance(1);
        Assert.Equal(("", "source:Harbor"), (kit.Model.Search, kit.Model.PressedGroup));
        Assert.Equal(["ch-1", "ch-5"], kit.Ids);
        Assert.True(kit.ByGroup);
    }

    [Fact]
    public async Task SupersededRowsCannotBeFocusedOrPickedWhileTypingOrWaiting()
    {
        using var kit = new ChannelListKit(new(100), "ch-1");
        kit.Search("channel 77");
        var old = Assert.Single(kit.View.Rows);
        var gate = kit.Server.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Model.SetSearch("channel 88");
        void CheckPending()
        {
            Assert.False(kit.Model.DownInSearch());
            Assert.Equal("search", kit.View.Focus);
            Assert.False(kit.Model.EnterInSearch());
            kit.Model.Pick(old);
            Assert.Empty(kit.Picked);
        }
        CheckPending();
        kit.Server.H.Advance(0.3);
        CheckPending();
        kit.Server.Gate = null;
        gate.SetResult();
        await kit.Server.H.Until(() => !kit.Model.Busy);
        kit.Model.Pick(old);
        Assert.Empty(kit.Picked);
        Assert.True(kit.Model.DownInSearch());
        kit.Model.Pick(Assert.Single(kit.View.Rows));
        Assert.Equal(["ch-88"], kit.Picked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EnterInSearchPicksTheBestMatchEvenAfterItsPageWasDropped(bool jump)
    {
        using var kit = new ChannelListKit(new(1000), "ch-200");
        kit.Search("channel");
        Assert.True(kit.Model.DownInSearch());
        if (jump) kit.Press(ChannelListKey.End);
        else for (var page = 0; page < ChannelListWindow.PagesHeld; page++) kit.Scroll((kit.Ids.Length - 10) * Row);
        Assert.True(kit.Model.Offset > 0);
        kit.View.FocusSearch();
        Assert.True(kit.Model.EnterInSearch());
        kit.Server.H.Pump();
        Assert.Equal(["ch-1"], kit.Picked);
    }

    [Fact]
    public void SearchesTheWholeLineupAfterAPauseAndPicksTheBestMatchOnEnter()
    {
        var server = new ChannelListServer(16_000);
        server.Channels.AddRange([new("film", "Film Four", "20001"), new("late", "Late Film", "20002")]);
        using var kit = new ChannelListKit(server, "ch-8000");
        // A letter typed in the list starts the search with it.
        kit.Type("f");
        Assert.Equal(("f", "search"), (kit.Model.Search, kit.View.Focus));
        foreach (var typed in new[] { "fi", "fil", "film" }) kit.Model.SetSearch(typed);
        // The rows of the list before stay, and are not the search's.
        Assert.Contains("ch-8000", kit.Ids);
        Assert.True(kit.Model.Busy);
        Assert.False(kit.Model.EnterInSearch());
        Assert.Null(kit.Model.PressedGroup);

        server.H.Advance(0.3);
        Assert.Equal(["film", "late"], kit.Ids);
        // Four keystrokes, one request.
        Assert.Equal(["around=ch-8000", "q=film"], kit.Asked);
        // The focus stays with the typing.
        Assert.Equal("search", kit.View.Focus);
        Assert.True(kit.Model.EnterInSearch());
        Assert.Equal(["film"], kit.Picked);

        kit.Search("zzzz");
        Assert.Equal(new ChannelListEmpty("No channels match your search", CanClearSearch: true, CanRetry: false), kit.Model.Empty);
        // Cleared, the list is back at once, around the playing channel, and Enter picks nothing.
        kit.Model.ClearSearch();
        server.H.Pump();
        Assert.Contains("ch-8000", kit.Ids);
        Assert.False(kit.Model.EnterInSearch());
    }

    [Fact]
    public void AWordTheServerRefusesIsClearedAndNotAskedAgain()
    {
        using var kit = new ChannelListKit(new(40), "ch-8");
        kit.Server.Refuses = request => request.Query.ContainsKey("q") ? (422, "validation_failed") : null;
        kit.Search("??");
        Assert.Equal(new ChannelListEmpty("Silo can\u2019t search for that", true, false), kit.Model.Empty);

        kit.Server.Refuses = _ => (403, "permission_denied");
        kit.Search("news");
        Assert.Equal(new ChannelListEmpty("Couldn\u2019t load what\u2019s on.", false, true), kit.Model.Empty);
        kit.Server.Refuses = _ => null;
        kit.Model.Retry();
        kit.Server.H.Pump();
        Assert.Equal("q=news", kit.Asked[^1]);
        Assert.Equal("No channels match your search", kit.Model.Empty!.Text);
    }

    [Fact]
    public void ASearchNotFinishedSaysSoAndIsMadeAgain()
    {
        using var kit = new ChannelListKit(new(40) { Partial = true }, "ch-8");
        kit.Search("late show");
        Assert.True(kit.Model.ChecksPrograms);
        Assert.Null(kit.Model.Empty);
        kit.Server.H.Advance(4);
        Assert.Equal(2, kit.Asked.Length);
        kit.Server.H.Advance(3);
        Assert.Equal(3, kit.Asked.Length);
        Assert.True(kit.Model.ChecksPrograms);
        kit.Server.H.Advance(4);
        Assert.Equal(3, kit.Asked.Length);
        kit.Server.Partial = false;
        kit.Server.H.Advance(3);
        Assert.Equal(4, kit.Asked.Length);
        Assert.False(kit.Model.ChecksPrograms);
        // Finished, it is made again once a minute.
        kit.Server.H.Advance(50);
        Assert.Equal(4, kit.Asked.Length);
        kit.Server.H.Advance(12);
        Assert.Equal(5, kit.Asked.Length);
    }

    [Fact]
    public void AChannelFoundByALaterProgramOpensTheGuideThere()
    {
        var at = TvTestClock.Start.AddHours(3);
        var server = new ChannelListServer(3);
        server.Channels[1] = server.Channels[1] with
        {
            Extra = $",\"matched\":{{\"by\":\"upcoming\",\"program_title\":\"Harbor Lights\",\"program_id\":\"p\",\"program_start_at\":\"{TvJson.At(at)}\",\"program_end_at\":\"{TvJson.At(at.AddHours(1))}\"}}",
        };
        using var kit = new ChannelListKit(server, "ch-1");
        kit.Model.Pick(kit.View.Rows[1]);
        Assert.Equal([("ch-2", at)], kit.Guide);
        Assert.Empty(kit.Picked);
        // Once it has begun the channel shows it.
        server.H.Advance(TimeSpan.FromHours(3));
        kit.Model.Pick(kit.View.Rows[1]);
        Assert.Equal(["ch-2"], kit.Picked);
    }

    // ---- after it ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task AClosedListHearsNothingMore()
    {
        var kit = new ChannelListKit(new(16_000) { HasProgram = _ => true }, "ch-8000");
        kit.Type("12");
        kit.Model.Changed += () => Assert.Fail("A list that was closed still speaks.");
        kit.Model.Dispose();
        kit.Server.H.Advance(3);
        Moves(kit);
        kit.Server.H.Advance(17 * 60);
        await kit.Server.H.Rest();
        Assert.Single(kit.Asked);
        kit.Dispose();
    }
}
