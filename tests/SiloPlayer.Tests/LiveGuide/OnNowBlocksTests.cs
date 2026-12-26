using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

/// <summary>On Now in blocks (WebUI <c>useTVOnNowBlocks</c>): never the whole lineup, never two lineups side by side.</summary>
public sealed class OnNowBlocksTests
{
    /// <summary>
    /// A list of 150 channels served by block: each block's page holds one channel, <c>b{block}@{lineup}</c>. The members hold
    /// back or fail what a test says.
    /// </summary>
    private sealed class Server
    {
        public readonly TvHarness H = new();
        public readonly List<string> Read = [];
        public readonly HashSet<int> Fails = [];
        public readonly Dictionary<int, TaskCompletionSource> Held = [];
        public TaskCompletionSource? HeldCursor;
        public bool Cut;
        public int Total = 150;
        public Func<int, string?> Search = _ => null;

        public Server()
        {
            H.Respond = async request =>
            {
                if (!request.Path.EndsWith("on-now")) return TvHarness.Problem(404, "not_found");
                var revision = H.Revision;
                request.Query.TryGetValue("cursor", out var cursor);
                var block = cursor != null ? int.Parse(cursor[1..]) : request.Offset / 50;
                Read.Add(cursor ?? request.Offset.ToString());
                if (cursor == null && Held.TryGetValue(block, out var gate)) await gate.Task;
                if (cursor != null && HeldCursor != null) await HeldCursor.Task;
                if (Fails.Contains(block)) return TvHarness.Problem(403, "forbidden");
                return TvHarness.Json(TvJson.OnNow(revision, H.Time.GetUtcNow(), [TvJson.Item($"b{block}{(cursor == null ? "" : "+")}@{revision}")],
                    block * 50, Total, Cut && cursor == null ? "c" + block : null, Search(block)));
            };
            H.Snapshot("rev-1");
        }

        public OnNowBlocks Show(params int[] blocks)
        {
            var list = new OnNowBlocks(H.Reads, TvListFilter.Everything, H.Post);
            list.Show(blocks);
            H.Pump();
            return list;
        }

        public TaskCompletionSource Hold(int block) => Held[block] = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static string Ids(IReadOnlyList<TvOnNowItem>? items) => items == null ? "none" : string.Join(' ', items.Select(item => item.Channel.Id));

    [Fact]
    public async Task CursorPagesKeepTheFirstPagesArtworkWidths()
    {
        var s = new Server { Cut = true };
        using var _ = s.H;
        s.H.Reads.OnNowArtwork = new(360, 135, 300);
        var gate = s.Hold(0);
        using var list = s.Show(0);
        s.H.Reads.OnNowArtwork = new(720, 270, 300);
        gate.SetResult();
        await s.H.Until(() => list.Current.Items?.Count == 2);
        Assert.Equal(["360", "360"], s.H.Requests.Select(request => request.Query["backdrop_width"]));
        Assert.Equal(["135", "135"], s.H.Requests.Select(request => request.Query["poster_width"]));
    }

    [Fact]
    public void ReadsTheBlocksAskedForEachOpenedAtItsPlaceAndNoOther()
    {
        var s = new Server { Total = 16_000 };
        using var _ = s.H;
        var list = s.Show(0, 1);
        Assert.Equal("b0@rev-1 b1@rev-1", Ids(list.Current.Items));
        Assert.Equal(["0", "50"], s.Read);
        Assert.Equal("b1@rev-1", list.Current.ByPosition[50].Channel.Id);
        Assert.Equal(1, list.Current.BlockOf["b1@rev-1"]);

        // Scrolled far down: one read there, and what was left is kept a minute for scrolling back.
        list.Show(160);
        Assert.Equal(["0", "50", "8000"], s.Read);
        list.Show(0, 1);
        Assert.Equal(3, s.Read.Count);
        s.H.Pump();
        Assert.Equal("b0@rev-1 b1@rev-1", Ids(list.Current.Items));
    }

    [Fact]
    public void AReadAgainKeepsWhatIsShownAndTheSameNewsKeepsTheSameObjects()
    {
        var s = new Server();
        using var _ = s.H;
        var list = s.Show(0, 1);
        var before = list.Current.Items!;
        var changed = 0;
        list.Changed += () => changed++;
        list.RefreshBlocks([1]);
        s.H.Pump();
        Assert.Equal(["0", "50", "50"], s.Read);
        Assert.Same(before[1], list.Current.Items![1]);
        // One turn of the view's thread for all that came together.
        Assert.InRange(changed, 0, 1);
    }

    [Fact]
    public async Task ALineupChangeKeepsTheBlocksBeforeWholeUntilAsManyOfTheNewOneAreIn()
    {
        var s = new Server();
        using var _ = s.H;
        var list = s.Show(0, 1);
        var slow = s.Hold(0);
        s.H.Revision = "rev-2";
        s.H.Event("tv.collections_changed", "rev-2");
        s.H.Pump();
        // Block 1 of the new lineup is in, block 0 is not: never the two lineups side by side, and no shorter list.
        Assert.Equal(4, s.Read.Count);
        Assert.Equal("b0@rev-1 b1@rev-1", Ids(list.Current.Items));
        Assert.True(list.Current.Stale);

        slow.SetResult();
        await s.H.Until(() => !list.Current.Stale);
        Assert.Equal("b0@rev-2 b1@rev-2", Ids(list.Current.Items));
        Assert.Equal(4, s.Read.Count);
    }

    [Fact]
    public async Task AnAnswerThatBringsANewLineupIsKeptUnderItAndNotReadTwice()
    {
        var s = new Server();
        using var _ = s.H;
        var list = s.Show(0, 1);
        s.H.Revision = "rev-2";
        list.RefreshBlocks([0]);
        await s.H.Until(() => !list.Current.Stale && Ids(list.Current.Items) == "b0@rev-2 b1@rev-2");
        // Block 0 once to learn of it, block 1 once under the new lineup.
        Assert.Equal(["0", "50", "0", "50"], s.Read);
    }

    [Fact]
    public async Task AHiddenWindowMovesToTheNewLineupOnItsReturn()
    {
        var s = new Server();
        using var _ = s.H;
        var list = s.Show(0);
        s.H.Reads.WindowShown = false;
        s.H.Revision = "rev-2";
        s.H.Event("tv.collections_changed", "rev-2");
        await s.H.Rest();
        Assert.Single(s.Read);
        s.H.Reads.WindowShown = true;
        await s.H.Until(() => Ids(list.Current.Items) == "b0@rev-2");
        Assert.Equal(2, s.Read.Count);
    }

    [Fact]
    public void ABlockThatFailedSaysSoAndIsAskedAgainAlone()
    {
        var s = new Server { Fails = { 1 } };
        using var _ = s.H;
        var list = s.Show(0, 1, 2);
        // The list's own run stops at the block not in; what each block read holds is there past it.
        Assert.Equal("b0@rev-1", Ids(list.Current.Items));
        Assert.Equal("b0@rev-1 b2@rev-1", Ids(list.Current.ReadItems));
        Assert.Equal(1, list.Current.FailedBlock);
        Assert.NotNull(list.Current.FailedError);
        Assert.Null(list.Current.Error);

        s.Fails.Clear();
        s.Read.Clear();
        list.RetryFailed();
        s.H.Pump();
        Assert.Equal("b0@rev-1 b1@rev-1 b2@rev-1", Ids(list.Current.Items));
        Assert.Equal(["50"], s.Read);
        Assert.Null(list.Current.FailedBlock);
    }

    [Fact]
    public void TheFirstBlocksFailureIsTheListsWhateverALaterOneHolds()
    {
        var s = new Server { Fails = { 0 } };
        using var _ = s.H;
        var list = s.Show(0, 1);
        Assert.NotNull(list.Current.Error);
        // Nothing to show is not an empty list.
        Assert.Null(list.Current.Items);
        Assert.Equal("b1@rev-1", Ids(list.Current.ReadItems));
    }

    [Fact]
    public async Task APageCutShortGoesOnByItsCursorAndTheClockIsTheFirstPages()
    {
        var s = new Server { Cut = true, HeldCursor = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var _ = s.H;
        var list = s.Show(0);
        Assert.Equal(["0", "c0"], s.Read);
        // The rest comes two seconds later, and the server's clock and this one agree.
        s.H.Advance(2);
        s.HeldCursor.SetResult();
        await s.H.Until(() => list.Current.Items?.Count == 2);
        Assert.Equal("b0@rev-1 b0+@rev-1", Ids(list.Current.Items));
        Assert.Equal(TimeSpan.Zero, s.H.Clock.Offset);
    }

    [Fact]
    public void BlocksOfTwoSearchResultsAreADriftAndOnlyTheFirstsAreGiven()
    {
        var s = new Server { Search = block => block == 0 ? "s1" : "s2" };
        using var _ = s.H;
        var list = s.Show(0, 1);
        Assert.True(list.Current.Drifted);
        Assert.Equal("b0@rev-1", Ids(list.Current.ReadItems));
    }

    [Fact]
    public async Task WhateverOrderAnswersAndEventsComeInTheListEndsWholeOnTheLastLineup()
    {
        // Answers arrive on other threads, late and out of order, while the lineup moves and the view scrolls.
        using var h = new TvHarness();
        var delays = new Random(20261225);
        h.Respond = async request =>
        {
            var revision = h.Revision;
            int wait;
            lock (delays) wait = delays.Next(4);
            await Task.Delay(wait).ConfigureAwait(false);
            return TvHarness.Json(request.Path.EndsWith("on-now")
                ? TvJson.OnNow(revision, h.Time.GetUtcNow(), [TvJson.Item($"b{request.Offset / 50}@{revision}")], request.Offset, 500)
                : request.Path.EndsWith("channels") ? TvJson.Channels(revision, 500) : """{"state":"available","allowed":true}""");
        };
        h.Snapshot("rev-0");
        h.Revision = "rev-0";
        using var count = h.Reads.Count(TvListFilter.Everything).Watch();
        using var list = new OnNowBlocks(h.Reads, TvListFilter.Everything, h.Post);
        var mixed = 0;
        list.Changed += () => { if (list.Current.ReadItems?.Select(item => item.Channel.Id.Split('@')[1]).Distinct().Count() > 1) mixed++; };
        list.Show(0, 1);
        for (var step = 1; step <= 60; step++)
        {
            if (step % 3 == 0) h.Revision = $"rev-{step}";
            if (step % 5 != 0) h.Event(step % 2 == 0 ? "tv.guide_changed" : "tv.collections_changed", h.Revision);
            list.Show(step % 4, step % 4 + 1);
            h.Pump();
            await Task.Delay(1);
        }
        h.Event("tv.collections_changed", h.Revision);
        list.Show(0, 1);
        await h.Until(() => list.Current is { Stale: false, IsFetching: false } && Ids(list.Current.Items) == "b0@rev-60 b1@rev-60");
        await count.Read.RefreshAsync();
        Assert.Equal(500, count.Read.State.Data!.Total);
        Assert.Equal(("rev-60", 0), (h.Reads.LineupRevision!, mixed));
    }

    [Fact]
    public async Task ALeftListHearsNothingMore()
    {
        var s = new Server();
        using var _ = s.H;
        var list = s.Show(0);
        list.Changed += () => Assert.Fail("A list that was left still speaks.");
        list.Dispose();
        s.H.Event("tv.guide_changed", "rev-2");
        await s.H.Rest();
        Assert.Single(s.Read);
    }

    [Fact]
    public void ShelvesAreTheFavoritesEachCollectionInOrderAndTheRest()
    {
        TvCollection Collection(string id, int count) => new() { Id = id, Name = id, ChannelCount = count };
        TvCollection[] collections = [Collection("b", 3), Collection("empty", 0), Collection("a", 20)];
        Assert.Equal(["favorites 2", "b 3", "a 20", "other 5"], OnNowShelves.Of(2, collections, 5).Select(shelf => $"{shelf.Id} {shelf.Count}"));
        Assert.Equal(["b", "a"], OnNowShelves.Of(0, collections, 0).Select(shelf => shelf.Id));
        Assert.True(OnNowShelves.Of(0, [], 5).Single().IsOther);
        Assert.False(OnNowShelves.Any(0, [Collection("empty", 0)]));
        Assert.True(OnNowShelves.Any(1, []));
    }
}
