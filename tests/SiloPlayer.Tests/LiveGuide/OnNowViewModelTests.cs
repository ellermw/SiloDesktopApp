using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests.LiveGuide;

/// <summary>On Now's rules (WebUI <c>LiveTV.onnow.test.tsx</c>, <c>LiveTV.blocks.test.tsx</c>), driven as the view drives them.</summary>
public sealed class OnNowViewModelTests
{
    /// <summary>A lineup of any length. Channel n is <c>n{n}</c>; its program runs for <see cref="Runs"/>.</summary>
    private sealed class Lineup : IDisposable
    {
        public readonly TvHarness H = new();
        public readonly List<string> Asked = [];
        public int Total = 300;
        public TimeSpan Runs = TimeSpan.FromHours(1);
        public Func<TvRequest, (int Status, string Type)?> Refuses = _ => null;
        public Func<int, string?> SearchRevision = _ => null;
        public bool Partial;
        public readonly OnNowViewModel View;

        public Lineup()
        {
            H.Respond = request =>
            {
                if (!request.Path.EndsWith("on-now")) return TvHarness.Answer("""{"state":"available","allowed":true}""");
                Asked.Add(string.Join(' ', request.Query.Where(pair => pair.Key is not "upcoming").OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + pair.Value)));
                if (Refuses(request) is { } refusal) return Task.FromResult(TvHarness.Problem(refusal.Status, refusal.Type));
                var now = H.Time.GetUtcNow();
                if (request.Query.TryGetValue("channel_id", out var one)) return TvHarness.Answer(TvJson.OnNow(H.Revision, now, [Item(one, now)]));
                var size = int.Parse(request.Query["limit"]);
                var items = Enumerable.Range(request.Offset, Math.Max(0, Math.Min(size, Total - request.Offset))).Select(at => Item("n" + at, now));
                return TvHarness.Answer(TvJson.OnNow(H.Revision, now, items, request.Offset, Total,
                    request.Offset + size < Total ? "next" : null, SearchRevision(request.Offset / size), Partial));
            };
            H.Snapshot();
            View = new(H.Reads, H.Post);
            View.Activate();
        }

        private string Item(string id, DateTimeOffset now) => TvJson.Item(id, "\"now\":" + TvJson.Slot("p-" + id + "-" + now.UtcTicks / Runs.Ticks, now, new((now.UtcTicks / Runs.Ticks + 1) * Runs.Ticks, TimeSpan.Zero), channel: id));

        public void Show(OnNowRequest request)
        {
            View.Show(request);
            H.Pump();
        }

        public void Rows(int first, int last, int? firstVisible = null, int? lastVisible = null)
        {
            View.ShowRows(first, last, firstVisible ?? first, lastVisible ?? last);
            H.Pump();
        }

        public void Dispose()
        {
            View.Dispose();
            H.Dispose();
        }
    }

    private static readonly OnNowRequest Cards = new() { Layout = OnNowLayout.Cards };
    private static TvCollection Collection(string id, int count) => new() { Id = id, Name = id, ChannelCount = count };

    [Fact]
    public void NothingIsReadUntilTheLayoutIsKnownAndThenOneBlockIsTheFirstScreenOfAnyLineup()
    {
        using var l = new Lineup { Total = 16_000 };
        l.Show(new());
        Assert.Empty(l.Asked);
        Assert.Equal((OnNowStatus.Loading, 8), (l.View.Status, l.View.Count));

        l.Show(Cards);
        l.Rows(0, 19);
        Assert.Equal(["limit=50"], l.Asked);
        Assert.Equal((OnNowStatus.Rows, 16_000), (l.View.Status, l.View.Count));
        Assert.Equal("n7", l.View.ItemAt(7)!.Channel.Id);
        Assert.Null(l.View.ItemAt(60));

        // Dragged far down: the one block there. What is not in yet is a place, and the list keeps its length.
        l.Rows(8010, 8030);
        Assert.Equal(["limit=50", "limit=50 offset=8000"], l.Asked);
        Assert.Equal("n8012", l.View.ItemAt(8012)!.Channel.Id);
        Assert.Equal(16_000, l.View.Count);
    }

    [Fact]
    public void AnotherLayoutOfTheSameChannelsReadsNothingAgain()
    {
        using var l = new Lineup();
        l.Show(Cards);
        l.Show(Cards with { Layout = OnNowLayout.List });
        Assert.Single(l.Asked);
        l.Show(Cards with { List = new() { FavoritesOnly = true } });
        Assert.Equal("favorites_only=true limit=50", l.Asked[^1]);
    }

    [Fact]
    public void ShelvesWaitForTheCountsAndEachReadsItsOwnAsItComesNear()
    {
        using var l = new Lineup();
        var shelves = new OnNowRequest { Layout = OnNowLayout.Shelves };
        l.Show(shelves);
        l.Show(shelves with { Favorites = 12 });
        Assert.Equal(OnNowStatus.Loading, l.View.Status);
        l.Show(shelves with { Favorites = 12, Collections = [Collection("c1", 3), Collection("c2", 0)], Uncollected = 30 });
        Assert.True(l.View.Shelved);
        Assert.Equal(["favorites", "c1"], l.View.Rails.Select(rail => rail.Shelf.Id));
        Assert.Equal(30, l.View.Count);
        // None of them is on screen yet, so nobody has read anything.
        Assert.Empty(l.Asked);

        var favorites = l.View.Rails[0];
        Assert.Equal(OnNowShelf.Placeholders, favorites.Slots);
        l.Total = 12;
        favorites.SetNear(true);
        l.H.Pump();
        Assert.Equal(["favorites_only=true limit=8"], l.Asked);
        Assert.Equal("n3", favorites.ItemAt(3)!.Channel.Id);
        // The places of the next page are there before it is browsed to: nothing is added under the viewer's hand.
        Assert.Equal(12, favorites.Slots);
        Assert.Null(favorites.ItemAt(9));
        favorites.Extend();
        l.H.Pump();
        Assert.Equal("favorites_only=true limit=8 offset=8", l.Asked[^1]);
        Assert.Equal("n9", favorites.ItemAt(9)!.Channel.Id);

        l.Total = 30;
        l.Rows(0, 11);
        Assert.Equal("limit=50 uncollected=true", l.Asked[^1]);

        // The same shelf keeps its cards when the counts change.
        l.Show(shelves with { Favorites = 13, Collections = [Collection("c1", 3)], Uncollected = 30 });
        Assert.Same(favorites, l.View.Rails[0]);
        Assert.Equal(13, favorites.Shelf.Count);
    }

    [Fact]
    public void WithNoFavoritesAndNoCollectionsShelvesAreCards()
    {
        using var l = new Lineup();
        l.Show(new() { Layout = OnNowLayout.Shelves, Favorites = 0, Collections = [], Uncollected = 300 });
        Assert.False(l.View.Shelved);
        Assert.Equal(["limit=50"], l.Asked);
    }

    [Fact]
    public void ASearchIsSentWhenTheTypingRestsAndTheRowsStayUntilThen()
    {
        using var l = new Lineup();
        l.Show(Cards);
        l.Show(Cards with { Search = "fi" });
        l.H.Advance(.2);
        l.Show(Cards with { Search = "film" });
        l.H.Advance(.2);
        Assert.Single(l.Asked);
        Assert.Equal((OnNowStatus.Rows, "n0"), (l.View.Status, l.View.ItemAt(0)!.Channel.Id));
        l.Total = 0;
        l.H.Advance(.1);
        Assert.Equal("limit=50 q=film", l.Asked[^1]);
        Assert.Equal(OnNowStatus.Empty, l.View.Status);

        // Cleared, the whole list is back at once, and it was kept.
        l.Show(Cards);
        Assert.Equal((OnNowStatus.Rows, 2), (l.View.Status, l.Asked.Count));
    }

    [Fact]
    public void ASearchTheServerIsStillLookingThroughSaysSoAndIsReadAgainSoon()
    {
        using var l = new Lineup { Total = 0, Partial = true };
        l.Show(Cards with { Search = "cup" });
        l.H.Advance(.3);
        Assert.True(l.View is { SearchPartial: true, Status: OnNowStatus.Loading });
        l.Partial = false;
        l.Total = 2;
        l.H.Advance(8);
        Assert.True(l.View is { SearchPartial: false, Status: OnNowStatus.Rows, Count: 2 });
        var asked = l.Asked.Count;
        // A complete one follows what is on at most a minute later.
        l.H.Advance(62);
        Assert.Equal(asked + 1, l.Asked.Count);
    }

    [Fact]
    public void ASearchWhoseOrderChangesIsOpenedAgainOnceAndThenWaitsForTheViewer()
    {
        using var l = new Lineup();
        l.SearchRevision = block => "s-" + block + "-" + l.Asked.Count;
        l.Show(Cards with { Search = "cup" });
        l.H.Advance(.3);
        l.Rows(40, 70);
        Assert.True(l.View.Reordered);
        Assert.True(l.View.HasFailure);
        var asked = l.Asked.Count;
        l.H.Advance(3);
        Assert.Equal(asked, l.Asked.Count);
        l.SearchRevision = _ => "same";
        l.View.Retry();
        l.H.Pump();
        Assert.False(l.View.HasFailure);
        Assert.Equal("n60", l.View.ItemAt(60)!.Channel.Id);
    }

    [Fact]
    public void AFirstReadThatFailsIsThePagesAndALaterOneIsSaidOverTheRows()
    {
        using var l = new Lineup();
        l.Refuses = _ => (403, "forbidden");
        l.Show(Cards);
        Assert.Equal((OnNowStatus.Failed, 0), (l.View.Status, l.View.Count));
        l.Refuses = request => request.Offset == 50 ? (403, "forbidden") : null;
        l.View.Retry();
        l.H.Pump();
        Assert.Equal(OnNowStatus.Rows, l.View.Status);
        Assert.False(l.View.HasFailure);
        l.Rows(30, 60);
        Assert.True(l.View is { Status: OnNowStatus.Rows, HasFailure: true, Count: 300 });
        Assert.Equal("n30", l.View.ItemAt(30)!.Channel.Id);
        l.Refuses = _ => null;
        l.View.Retry();
        l.H.Pump();
        Assert.False(l.View.HasFailure);
        Assert.Equal("n55", l.View.ItemAt(55)!.Channel.Id);
    }

    [Fact]
    public void ASearchTheServerRefusesIsToBeCleared()
    {
        using var l = new Lineup { Refuses = request => request.Query.ContainsKey("q") ? (422, "validation_failed") : null };
        l.Show(Cards with { Search = "x" });
        l.H.Advance(.3);
        Assert.True(l.View is { Status: OnNowStatus.Failed, SearchRefused: true });
    }

    [Fact]
    public void OnlyTheBlocksOnScreenAreReadAgainWhenAProgramEnds()
    {
        using var l = new Lineup { Runs = TimeSpan.FromMinutes(10) };
        l.Show(Cards);
        l.Rows(0, 120, 60, 70);
        Assert.Equal(["limit=50", "limit=50 offset=50", "limit=50 offset=100"], l.Asked.Order(StringComparer.Ordinal).OrderBy(asked => asked.Length));
        var before = l.View.ItemAt(65)!.Now!.Program.Id;
        l.H.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal("limit=50 offset=50", l.Asked[^1]);
        Assert.Equal(4, l.Asked.Count);
        Assert.NotEqual(before, l.View.ItemAt(65)!.Now!.Program.Id);
    }

    [Fact]
    public void ALeftViewKeepsItsRowsForTheWayBackAndReadsNothingMeanwhile()
    {
        using var l = new Lineup { Runs = TimeSpan.FromMinutes(1) };
        l.Show(Cards);
        l.View.Deactivate();
        var asked = l.Asked.Count;
        l.H.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(asked, l.Asked.Count);
        Assert.Equal("n3", l.View.ItemAt(3)!.Channel.Id);
        l.View.Activate();
        l.H.Pump();
        Assert.Equal((asked + 1, OnNowStatus.Rows), (l.Asked.Count, l.View.Status));
    }

    [Fact]
    public async Task ADelayedNotFoundRemovesTheContinuePlaceholderWithoutOtherNews()
    {
        using var l = new Lineup();
        l.Show(Cards);
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = l.H.Respond;
        l.H.Respond = request => request.Query.ContainsKey("channel_id") ? gate.Task : answer(request);
        l.Show(Cards with { FollowedChannelId = "gone" });
        Assert.True(l.View.OffersContinue);
        Assert.Null(l.View.ContinueItem);
        gate.SetResult(TvHarness.Problem(404, "not_found"));
        await l.H.Until(() => !l.View.OffersContinue);
    }

    [Fact]
    public void TheChannelWatchedLastHasItsPlaceBeforeItAnswersAndNoneWhenItIsGone()
    {
        using var l = new Lineup();
        l.Show(Cards with { Ready = false });
        // Read already, and not drawn until the page knows whether a panel stands over the channels.
        Assert.Equal((OnNowStatus.Loading, 1), (l.View.Status, l.Asked.Count));
        l.Show(Cards with { FollowedChannelId = "far" });
        Assert.True(l.View.OffersContinue);
        Assert.Equal("far", l.View.ContinueItem!.Channel.Id);
        Assert.Equal(OnNowStatus.Rows, l.View.Status);
        // A search has the page to itself.
        l.Show(Cards with { FollowedChannelId = "far", Search = "x" });
        Assert.False(l.View.OffersContinue);

        l.Refuses = request => request.Query.ContainsKey("channel_id") ? (404, "not_found") : null;
        l.Show(Cards with { FollowedChannelId = "gone" });
        Assert.False(l.View.OffersContinue);
        // The lineup's own item stands in for one that is on the page.
        l.Show(Cards with { FollowedChannelId = "n2" });
        Assert.Equal("n2", l.View.ContinueItem!.Channel.Id);
    }

    [Fact]
    public void TheDetailsFollowTheChannelAndAskForWhatTheLibraryDoesNotSay()
    {
        using var l = new Lineup();
        l.Show(Cards);
        var answer = l.H.Respond;
        var programs = 0;
        l.H.Respond = request =>
        {
            if (!request.Path.Contains("/programs/")) return answer(request);
            programs++;
            var id = Uri.UnescapeDataString(request.Path[(request.Path.LastIndexOf('/') + 1)..]);
            return TvHarness.Answer($$"""{"id":"{{id}}","channel_id":"n2","title":"T","start_at":"2026-01-02T18:00:00Z","end_at":"2026-01-02T19:00:00Z","categories":[],"is_live":false,"is_new":false,"description":" About it. ","credits":[{"role":"actor","name":"A"}]}""");
        };
        using var details = new LiveDetailsViewModel(l.H.Reads, l.H.Post, l.View.Find);
        details.Open(l.View.ItemAt(2)!);
        // At once with what the card holds, and with one read of the program and one of the channel.
        Assert.Equal("n2", details.Panel!.Channel.Id);
        l.H.Pump();
        Assert.Equal(("About it.", 1), (details.About, programs));
        Assert.Equal("A", Assert.Single(details.Own!.Credits!).Name);
        Assert.Contains("channel_id=n2 limit=1", l.Asked);

        // It moves on with the channel, and asks about the next program once it rests on it.
        var first = details.Panel.Program!.Id;
        l.H.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(30));
        Assert.NotEqual(first, details.Panel!.Program!.Id);
        Assert.Equal(2, programs);
        details.Close();
        Assert.Null(details.Panel);
        var asked = l.Asked.Count;
        l.View.Deactivate();
        l.H.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(asked, l.Asked.Count);
    }
}
