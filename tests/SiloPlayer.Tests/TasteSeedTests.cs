using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class TasteSeedRoundTests
{
    private static MediaItem Item(string id, string genre, string type = "movie", int year = 2001, string? language = null)
        => new() { ContentId = id, Title = id, Type = type, Year = year, Genres = [genre], OriginalLanguage = language };

    [Fact]
    public void AnimeIsAnimeOrJapaneseAnimation()
    {
        Assert.True(TasteSeedRanking.IsAnime(Item("a", " Anime ")));
        Assert.True(TasteSeedRanking.IsAnime(Item("b", "Animation", language: "ja")));
        Assert.True(TasteSeedRanking.IsAnime(Item("c", "Animation", language: "JPN")));
        Assert.False(TasteSeedRanking.IsAnime(Item("d", "Animation", language: "en")));
        Assert.False(TasteSeedRanking.IsAnime(Item("e", "Drama", language: "ja")));
    }

    [Fact]
    public void ExcessAnimeIsSetAsideUnlessAnAnimeIsPicked()
    {
        var candidates = Enumerable.Range(0, 30).Select(i => Item("c" + i, i < 10 ? "Anime" : "Drama")).ToList();
        Assert.Equal(3, TasteSeedRanking.Pool(candidates, [], 30).Count(TasteSeedRanking.IsAnime));
        Assert.Equal(1, TasteSeedRanking.Pool(candidates, [], 12).Count(TasteSeedRanking.IsAnime));
        Assert.Equal(10, TasteSeedRanking.Pool(candidates, [Item("p", "Anime")], 30).Count(TasteSeedRanking.IsAnime));
    }

    [Fact]
    public void ARoundIsTwelveWithTwoMatchesThenOneDiscovery()
    {
        var picks = new[] { Item("p1", "Drama"), Item("p2", "Drama"), Item("p3", "Drama") };
        // The comedies share neither genre, decade nor type with the picks.
        var candidates = Enumerable.Range(0, 20).Select(i => Item("d" + i, "Drama"))
            .Concat(Enumerable.Range(0, 20).Select(i => Item("k" + i, "Comedy", "series", 1975))).ToList();

        var round = TasteSeedRanking.Round(candidates, picks, []);

        Assert.Equal(TasteSeedRanking.RoundSize, round.Ids.Count);
        Assert.Equal(["Drama"], round.Genres);
        Assert.Equal(12, round.Ids.Distinct().Count());
        Assert.Equal(new[] { 2, 5, 8, 11 }, round.Ids.Select((id, i) => (id, i)).Where(entry => entry.id.StartsWith('k')).Select(entry => entry.i));
    }

    [Fact]
    public void NoThirdTitleOfTheSameGenreInARowAndAnimeIsSpaced()
    {
        var candidates = Enumerable.Range(0, 6).Select(i => Item("d" + i, "Drama"))
            .Concat(Enumerable.Range(0, 6).Select(i => Item("k" + i, "Comedy"))).ToList();
        var batch = TasteSeedRanking.BrowseBatch(candidates, [], 9);
        Assert.Equal(["d0", "d1", "k0", "d2", "d3", "k1", "d4", "d5", "k2"], batch.Select(item => item.ContentId));

        var anime = Enumerable.Range(0, 3).Select(i => Item("a" + i, "Anime"))
            .Concat(Enumerable.Range(0, 27).Select(i => Item("m" + i, "Genre" + i))).ToList();
        var spaced = TasteSeedRanking.BrowseBatch(anime, [], 30).Select((item, i) => (item, i))
            .Where(entry => TasteSeedRanking.IsAnime(entry.item)).Select(entry => entry.i).ToList();
        Assert.Equal([0, 10, 20], spaced);
    }

    [Fact]
    public void ASmallLibraryStillOffersEveryTitle()
    {
        var candidates = Enumerable.Range(0, 8).Select(i => Item("a" + i, "Anime")).ToList();
        Assert.Equal(8, TasteSeedRanking.BrowseBatch(candidates, [], 30).Count);
    }
}

public sealed class TasteSeedSessionTests
{
    private sealed class Wire : HttpMessageHandler
    {
        public readonly List<(string Method, string Path, string? Body)> Requests = [];
        public List<object[]> Pages = [Enumerable.Range(0, 12).Select(i => Card("m" + i)).ToArray()];
        public Task? PageGate;
        public Func<string, HttpResponseMessage?>? Answer;
        public bool Membership = true;
        public readonly HashSet<string> Favorites = [];

        public static object Card(string id, bool favorite = false, string genre = "Drama") => new
        {
            content_id = id, type = "movie", title = id.ToUpperInvariant(), year = 2001, genres = new[] { genre }, status = "matched",
            user_state = new { is_favorite = favorite },
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            var key = request.Method.Method + " " + path;
            Requests.Add((request.Method.Method, path, request.Content == null ? null : await request.Content.ReadAsStringAsync(ct)));
            if (Answer?.Invoke(key) is { } answer) return answer;
            if (path.StartsWith("/api/v2/recommendations/taste-seed/items", StringComparison.Ordinal))
            {
                if (PageGate is { } gate) await gate.WaitAsync(ct);
                var index = path.Contains("cursor=c", StringComparison.Ordinal) ? int.Parse(path[(path.IndexOf("cursor=c", StringComparison.Ordinal) + 8)..]) : 0;
                return Json(new { items = Pages[index], page = new { has_more = index + 1 < Pages.Count, next_cursor = index + 1 < Pages.Count ? "c" + (index + 1) : null } });
            }
            if (key == "POST /api/v2/recommendations/taste-seed")
                return Json(new { added = JsonDocument.Parse(Requests[^1].Body!).RootElement.GetProperty("item_ids").GetArrayLength() });
            if (request.Method == HttpMethod.Delete) return new(HttpStatusCode.NoContent);
            if (path == "/api/v2/capabilities/personal-lists") return Json(new { membership_supported = Membership });
            if (path.EndsWith("/membership", StringComparison.Ordinal))
            {
                var id = path.Split('/')[^2];
                return Json(new { item_id = id, is_member = Favorites.Contains(id) });
            }
            if (path.StartsWith("/api/v2/favorites?", StringComparison.Ordinal))
                return Json(new { items = Favorites.Select(id => new { content_id = id }).ToArray() });
            return new(HttpStatusCode.NotFound);
        }

        public static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

        public IEnumerable<string> Writes => Requests.Where(request => request.Method != "GET").Select(request => request.Method + " " + request.Path);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (SiloApiClient Client, RecommendationsApi Api) Connect(Wire wire)
    {
        var client = new SiloApiClient(new HttpClient(wire));
        client.SetBaseUrl("https://taste.example.test");
        client.SetProfile("viewer");
        return (client, new RecommendationsApi(client));
    }

    private static async Task<TasteSeedSession> Open(RecommendationsApi api)
    {
        var session = new TasteSeedSession(api);
        await session.LoadAsync();
        return session;
    }

    private static IEnumerable<string> Ids(IEnumerable<MediaItem> items) => items.Select(item => item.ContentId);

    private static object[] Cards(int from, int count) => Enumerable.Range(from, count).Select(i => Wire.Card("m" + i)).ToArray();

    [Fact]
    public async Task TheFirstReadIsThirtyLaterOnesSixtyAndShownCardsNeverMove()
    {
        var wire = new Wire { Pages = [Cards(0, 30), Cards(30, 60), Cards(90, 5)] };
        var session = await Open(Connect(wire).Api);
        var first = Ids(session.Browsed).ToList();
        Assert.Equal(30, first.Count);
        session.Toggle("m4", true);

        await session.BrowseMoreAsync();

        Assert.Equal(60, session.Browsed.Count);
        Assert.Equal(first, Ids(session.Browsed).Take(30));
        Assert.Equal(["/api/v2/recommendations/taste-seed/items?limit=30", "/api/v2/recommendations/taste-seed/items?limit=60&cursor=c1"],
            wire.Requests.Select(request => request.Path));
        while (session.MoreToBrowse) await session.BrowseMoreAsync();
        Assert.Equal(95, session.Browsed.Count);
        Assert.Equal(95, Ids(session.Browsed).Distinct().Count());
        Assert.Equal(first, Ids(session.Browsed).Take(30));
    }

    [Fact]
    public async Task FailedLookaheadStillShowsBufferedTitlesAndKeepsTheCursorRetryable()
    {
        var wire = new Wire { Pages = [Cards(0, 30), Cards(30, 60), Cards(90, 5)] };
        var session = await Open(Connect(wire).Api);
        session.Toggle("m0", true);
        await session.BrowseMoreAsync();
        var shown = Ids(session.Browsed).ToList();
        Assert.Equal(60, shown.Count);
        wire.Answer = _ => new(HttpStatusCode.ServiceUnavailable);

        await session.BrowseMoreAsync();

        Assert.Equal(shown, Ids(session.Browsed).Take(60));
        Assert.Equal(90, Ids(session.Browsed).Distinct().Count());
        Assert.NotNull(session.LoadError);
        Assert.True(session.HasNextPage);
        wire.Answer = null;
        await session.RetryLoadAsync();
        Assert.Null(session.LoadError);
        Assert.Equal(95, session.Browsed.Count);
        Assert.Equal(wire.Requests[^2].Path, wire.Requests[^1].Path);
    }

    [Fact]
    public async Task PagesThatShowNothingAreReadPast()
    {
        var wire = new Wire { Pages = [[], [], Cards(0, 3)] };
        var session = await Open(Connect(wire).Api);
        Assert.Equal(3, session.Browsed.Count);
        Assert.False(session.IsEmpty);
        Assert.Equal(3, wire.Requests.Count);
    }

    [Fact]
    public async Task AFailedFirstReadCanBeRetried()
    {
        var wire = new Wire { Answer = _ => new(HttpStatusCode.ServiceUnavailable) };
        var session = await Open(Connect(wire).Api);
        Assert.NotNull(session.LoadError);
        Assert.False(session.IsEmpty);
        wire.Answer = null;
        await session.RetryLoadAsync();
        Assert.Null(session.LoadError);
        Assert.Equal(12, session.Browsed.Count);
    }

    [Fact]
    public async Task DuplicateFavoritesCountOnceInTheGridAndHeader()
    {
        var wire = new Wire { Pages = [[Wire.Card("a", true), Wire.Card("a", true), Wire.Card("b", true), Wire.Card("c")]] };
        var session = await Open(Connect(wire).Api);
        Assert.Equal(["a", "b", "c"], Ids(session.Browsed));
        Assert.Equal(["a", "b"], Ids(session.Selected));
        Assert.False(session.Ready);
        session.Toggle("c", true);
        Assert.Equal(["a", "b", "c"], Ids(session.Selected));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"items\":null}")]
    [InlineData("{\"items\":[{\"content_id\":\"partial\"},null]}")]
    [InlineData("{\"items\":[{\"content_id\":\"partial\"},{\"content_id\":\" \"}]}")]
    public async Task MalformedPagesAreNotImportedOrReused(string json)
    {
        using var response = JsonDocument.Parse(json);
        var wire = new Wire { Answer = _ => Wire.Json(response.RootElement) };
        var session = await Open(Connect(wire).Api);
        Assert.NotNull(session.LoadError);
        Assert.False(session.HasItems);
        Assert.Null(session.Find("partial"));

        wire.Answer = null;
        await session.RetryLoadAsync();
        Assert.Equal(2, wire.Requests.Count);
        Assert.Null(session.LoadError);
        Assert.Equal(12, session.Browsed.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NullGenresOnPicksAndCandidatesDoNotBreakRanking(bool refine)
    {
        static object Title(string id, string?[]? genres) => new { content_id = id, genres };
        var wire = new Wire { Pages = [[Title("a", null), Title("b", [null, "Drama"]), Wire.Card("c")],
            [Title("d", null), Title("e", [null, "Drama"])]] };
        var session = await Open(Connect(wire).Api);
        foreach (var id in new[] { "a", "b", "c" }) session.Toggle(id, true);
        if (refine) Assert.True(await session.RefineAsync());
        else await session.BrowseMoreAsync();
        Assert.Equal(["d", "e"], Ids(refine ? session.RoundCards : session.Browsed.Skip(3)).Order());
        Assert.Empty(session.Find("d")!.Genres);
        Assert.Equal(["Drama"], session.Find("e")!.Genres);
    }

    [Fact]
    public async Task DeselectingAFavoriteRemovesItAndOnlyChangesAreSent()
    {
        var wire = new Wire { Pages = [[Wire.Card("kept", true), Wire.Card("dropped", true), .. Cards(0, 5)]] };
        var session = await Open(Connect(wire).Api);
        Assert.Equal(["kept", "dropped"], Ids(session.Selected));

        session.Toggle("dropped", false);
        session.Toggle("m2", true);
        session.Toggle("m0", true);
        session.Toggle("m1", true);
        session.Toggle("m1", false);
        var outcome = await session.SaveAsync();

        Assert.True(outcome.Saved);
        Assert.Equal((2, 1), (outcome.Added, outcome.Removed));
        Assert.Equal(["POST /api/v2/recommendations/taste-seed", "DELETE /api/v2/favorites/dropped"], wire.Writes);
        using var body = JsonDocument.Parse(wire.Requests.Single(request => request.Method == "POST").Body!);
        Assert.Equal(["m2", "m0"], body.RootElement.GetProperty("item_ids").EnumerateArray().Select(value => value.GetString()));
    }

    [Fact]
    public async Task FavoritesAloneSaveWithoutAWrite()
    {
        var wire = new Wire { Pages = [[Wire.Card("a", true), Wire.Card("b", true), Wire.Card("c", true)]] };
        var session = await Open(Connect(wire).Api);
        var outcome = await session.SaveAsync();
        Assert.True(outcome.Saved);
        Assert.False(outcome.Sent);
        Assert.Empty(wire.Writes);
    }

    [Fact]
    public async Task ARejectionKeepsThePicksAndNeedsNoRecovery()
    {
        var wire = new Wire();
        var session = await Open(Connect(wire).Api);
        foreach (var id in new[] { "m0", "m1", "m2" }) session.Toggle(id, true);
        wire.Answer = key => key.StartsWith("POST", StringComparison.Ordinal)
            ? Wire.Json(new { type = "about:blank/invalid", title = "Refused", detail = "Refused" }, HttpStatusCode.UnprocessableEntity) : null;

        var outcome = await session.SaveAsync();

        Assert.False(outcome.Saved);
        Assert.IsType<ApiException>(outcome.Failure);
        Assert.Null(session.SaveError);
        Assert.Equal(3, session.Selected.Count);
    }

    [Fact]
    public async Task RecoveryWhileBrowsingIsBlockedCanRetryTheFailedRead()
    {
        var wire = new Wire { Pages = [Cards(0, 3), Cards(3, 12)] };
        var session = await Open(Connect(wire).Api);
        foreach (var id in new[] { "m0", "m1", "m2" }) session.Toggle(id, true);
        wire.Answer = _ => new(HttpStatusCode.BadGateway);
        await session.BrowseMoreAsync();
        Assert.NotNull(session.LoadError);
        await session.SaveAsync();
        Assert.True(session.NeedsRefresh);
        wire.Answer = null;
        await session.RetryLoadAsync();
        Assert.Null(session.LoadError);
        Assert.NotNull(session.Find("m3"));
        Assert.True(session.NeedsRefresh);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GatewayTimeoutRequiresMembershipForBothWrites(bool typed, bool removal)
    {
        var wire = new Wire { Pages = [[Wire.Card("a", true), Wire.Card("b", true), Wire.Card("c", true), Wire.Card("target", removal)]] };
        var session = await Open(Connect(wire).Api);
        session.Toggle("target", !removal);
        wire.Answer = _ => typed
            ? Wire.Json(new { type = "about:blank", title = "Gateway Timeout" }, HttpStatusCode.GatewayTimeout)
            : new(HttpStatusCode.GatewayTimeout);

        Assert.False((await session.SaveAsync()).Saved);
        Assert.Equal(["target"], session.PendingIds);
        Assert.True(session.IsLocked("target"));
        Assert.True(session.NeedsRefresh);
        Assert.Equal(removal, session.PendingIsRemoval);

        wire.Answer = null;
        if (!removal) wire.Favorites.Add("target");
        IReadOnlyDictionary<string, bool>? changes = null;
        await session.RefreshPendingAsync(confirmed => changes = confirmed);
        Assert.Equal(!removal, changes!["target"]);
        Assert.True((await session.SaveAsync()).Saved);
        Assert.Single(wire.Writes);
    }

    [Fact]
    public async Task ALostAnswerLocksThePicksUntilMembershipIsRead()
    {
        var wire = new Wire { Pages = [[Wire.Card("old", true), .. Cards(0, 6)]] };
        var session = await Open(Connect(wire).Api);
        session.Toggle("old", false);
        foreach (var id in new[] { "m0", "m1", "m2" }) session.Toggle(id, true);
        wire.Answer = key => key.StartsWith("POST", StringComparison.Ordinal) ? throw new HttpRequestException("lost") : null;

        Assert.False((await session.SaveAsync()).Saved);

        Assert.True(session.NeedsRefresh);
        Assert.True(session.SaveError!.Interrupted);
        Assert.Equal(["m0", "m1", "m2"], session.PendingIds);
        // Nothing else is written or edited until the outcome is known.
        session.Toggle("m3", true);
        Assert.Equal(3, session.Selected.Count);
        Assert.False((await session.SaveAsync()).Saved);
        Assert.Equal(["POST /api/v2/recommendations/taste-seed"], wire.Writes);

        wire.Answer = null;
        wire.Favorites.UnionWith(["m0", "m1", "m2"]);
        Assert.Equal(TasteSeedRecoveryNotice.None, await session.RefreshPendingAsync());
        Assert.Null(session.SaveError);
        Assert.True(session.IsLocked("m0"));

        // Only the removal that was never sent is left.
        var outcome = await session.SaveAsync();
        Assert.True(outcome.Saved);
        Assert.Equal((0, 1), (outcome.Added, outcome.Removed));
        Assert.Equal(["POST /api/v2/recommendations/taste-seed", "DELETE /api/v2/favorites/old"], wire.Writes);
    }

    [Fact]
    public async Task AShortCountIsUnconfirmedAndRetryRepeatsThatRequestOnly()
    {
        var wire = new Wire();
        var session = await Open(Connect(wire).Api);
        foreach (var id in new[] { "m0", "m1", "m2" }) session.Toggle(id, true);
        wire.Answer = key => key.StartsWith("POST", StringComparison.Ordinal) ? Wire.Json(new { added = 2 }) : null;

        Assert.False((await session.SaveAsync()).Saved);
        Assert.False(session.SaveError!.Interrupted);
        Assert.False(session.IsLocked("m0"));

        wire.Answer = null;
        Assert.Equal(TasteSeedRecoveryNotice.Added, (await session.RetryPendingAsync()).Notice);
        Assert.Null(session.SaveError);
        var writes = wire.Writes.Count();
        Assert.True((await session.SaveAsync()).Saved);
        Assert.Equal(writes, wire.Writes.Count());
    }

    [Fact]
    public async Task WithoutMembershipSupportOnlyRetryAndThenSkipAreOffered()
    {
        var wire = new Wire { Membership = false };
        var session = await Open(Connect(wire).Api);
        foreach (var id in new[] { "m0", "m1", "m2" }) session.Toggle(id, true);
        wire.Answer = key => key.StartsWith("POST", StringComparison.Ordinal) ? new(HttpStatusCode.BadGateway) : null;
        await session.SaveAsync();
        Assert.True(session.NeedsRefresh);

        Assert.Equal(TasteSeedRecoveryNotice.RefreshFailed, await session.RefreshPendingAsync());
        Assert.False(session.CanSkipPending);
        Assert.DoesNotContain(wire.Requests, request => request.Path.EndsWith("/membership", StringComparison.Ordinal));
        Assert.Equal(TasteSeedRecoveryNotice.Unknown, (await session.RetryPendingAsync()).Notice);
        Assert.True(session.CanSkipPending);

        session.SkipPending();
        Assert.Null(session.SaveError);
        Assert.Empty(session.Selected);
        Assert.True(session.IsLocked("m2"));
    }

    [Fact]
    public async Task ATitleWithoutReadableMembershipCanBeSkipped()
    {
        var wire = new Wire();
        var session = await Open(Connect(wire).Api);
        foreach (var id in new[] { "m0", "m1", "m2" }) session.Toggle(id, true);
        wire.Answer = key => key.StartsWith("POST", StringComparison.Ordinal) ? throw new HttpRequestException("lost") : null;
        await session.SaveAsync();
        wire.Favorites.UnionWith(["m0", "m1"]);
        wire.Answer = key => key == "GET /api/v2/favorites/m2/membership" ? new(HttpStatusCode.NotFound) : null;

        IReadOnlyDictionary<string, bool>? changes = null;
        await session.RefreshPendingAsync(confirmed => changes = confirmed);

        Assert.Equal(["m0", "m1"], changes!.Keys.Order());
        Assert.All(changes.Values, value => Assert.True(value));
        Assert.True(session.PendingUnavailable);
        Assert.Equal(["m2"], session.MissingIds);
        session.SkipPending();
        Assert.Null(session.SaveError);
        Assert.Equal(["m0", "m1"], Ids(session.Selected));
    }

    [Fact]
    public async Task ManyPendingTitlesAreFoundInTheNewestFavoritesFirst()
    {
        var wire = new Wire();
        var api = Connect(wire).Api;
        var ids = Enumerable.Range(0, 6).Select(i => "m" + i).ToList();
        wire.Favorites.UnionWith(ids.Take(5));

        var membership = await TasteSeedSave.CheckAsync(api, api.CaptureIdentityContext(), ids);

        Assert.Equal(6, membership.Count);
        Assert.False(membership["m5"]);
        Assert.Equal(["/api/v2/favorites?limit=200", "/api/v2/capabilities/personal-lists", "/api/v2/favorites/m5/membership"],
            wire.Requests.Select(request => request.Path));
    }

    [Fact]
    public async Task AdditionsGoInBatchesOfTwoHundred()
    {
        var wire = new Wire();
        var api = Connect(wire).Api;
        var ids = Enumerable.Range(0, 250).Select(i => "m" + i).ToList();

        var (added, removed) = await TasteSeedSave.RunAsync(api, api.CaptureIdentityContext(), ids, []);

        Assert.Equal((250, 0), (added, removed));
        Assert.Equal([200, 50], wire.Requests.Select(request => JsonDocument.Parse(request.Body!).RootElement.GetProperty("item_ids").GetArrayLength()));
    }

    [Fact]
    public async Task RoundsAreFrozenDoNotRepeatAndEndAtTheThird()
    {
        var genres = new[] { "Drama", "Comedy", "Crime" };
        var wire = new Wire { Pages = [Enumerable.Range(0, 30).Select(i => Wire.Card("m" + i, genre: genres[i % 3])).ToArray(),
            Enumerable.Range(30, 60).Select(i => Wire.Card("m" + i, genre: genres[i % 3])).ToArray()] };
        var session = await Open(Connect(wire).Api);
        foreach (var id in new[] { "m0", "m1", "m2" }) session.Toggle(id, true);
        Assert.True(session.CanRefine);

        Assert.True(await session.RefineAsync());
        var one = Ids(session.RoundCards).ToList();
        session.Toggle(one[0], true);
        Assert.Equal(one, Ids(session.RoundCards));
        Assert.True(await session.RefineAsync());
        var two = Ids(session.RoundCards).ToList();
        Assert.True(await session.RefineAsync());
        var three = Ids(session.RoundCards).ToList();

        Assert.Equal((3, 3, true, false), (session.RoundNumber, session.TotalRounds, session.LastRound, session.CanRefine));
        Assert.Equal(36, one.Concat(two).Concat(three).Distinct().Count());
        session.Back();
        Assert.Equal(two, Ids(session.RoundCards));
        session.Back();
        session.Back();
        Assert.Null(session.CurrentRound);
        // The round pick stays in the grid, where it can be reviewed and undone.
        Assert.Contains(one[0], Ids(session.Browsed));
        Assert.Equal(4, session.Selected.Count);
    }

    [Fact]
    public async Task ASmallLibraryPlansFewerRounds()
    {
        var wire = new Wire { Pages = [Cards(0, 12)] };
        var session = await Open(Connect(wire).Api);
        foreach (var id in new[] { "m0", "m1", "m2" }) session.Toggle(id, true);
        Assert.Equal(1, session.TotalRounds);
        Assert.True(await session.RefineAsync());
        Assert.True(session.LastRound);
    }

    [Fact]
    public async Task RefineReadsPastEmptyAndIneligiblePagesWhenThereIsNoFallback()
    {
        var wire = new Wire { Pages = [Cards(0, 3), [], [Wire.Card("old", true)], Cards(3, 12)] };
        var session = await Open(Connect(wire).Api);
        foreach (var id in new[] { "m0", "m1", "m2" }) session.Toggle(id, true);

        Assert.True(await session.RefineAsync());
        Assert.Equal(12, session.RoundCards.Count);
        Assert.DoesNotContain("old", Ids(session.RoundCards));
        Assert.Equal(4, wire.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryAfterBackOrUnpickReadsTheFailedCursorWithoutChangingRounds(bool back)
    {
        var wire = new Wire { Pages = [Cards(0, 3), Cards(3, 24), Cards(27, 12)] };
        var session = await Open(Connect(wire).Api);
        foreach (var id in new[] { "m0", "m1", "m2" }) session.Toggle(id, true);
        Assert.True(await session.RefineAsync());
        Assert.True(await session.RefineAsync());
        wire.Answer = _ => new(HttpStatusCode.ServiceUnavailable);
        Assert.False(await session.RefineAsync());
        Assert.True(session.RoundFailed);
        if (back) session.Back();
        else session.Toggle("m2", false);
        Assert.False(session.RoundFailed);
        var round = session.CurrentRound;
        var notified = false;
        session.Changed += () => notified = session.LoadError == null;
        wire.Answer = null;

        await session.RetryLoadAsync();

        Assert.True(notified);
        Assert.Null(session.LoadError);
        Assert.Same(round, session.CurrentRound);
        Assert.NotNull(session.Find("m27"));
        Assert.Equal(wire.Requests[^2].Path, wire.Requests[^1].Path);
    }

    [Fact]
    public async Task AFailedRoundReadOffersItAgain()
    {
        var wire = new Wire { Pages = [Cards(0, 12), Cards(12, 40)] };
        var session = await Open(Connect(wire).Api);
        foreach (var id in new[] { "m0", "m1", "m2" }) session.Toggle(id, true);
        wire.Answer = key => key.Contains("cursor=", StringComparison.Ordinal) ? new(HttpStatusCode.ServiceUnavailable) : null;

        Assert.False(await session.RefineAsync());
        Assert.True(session.RoundFailed);

        wire.Answer = null;
        Assert.True(await session.RefineAsync());
        Assert.False(session.RoundFailed);
        Assert.Equal(12, session.RoundCards.Count);
    }

    [Fact]
    public async Task ADraftIsNeverSavedForAnotherProfile()
    {
        var wire = new Wire();
        var (client, api) = Connect(wire);
        var session = await Open(api);
        foreach (var id in new[] { "m0", "m1", "m2" }) session.Toggle(id, true);
        client.SetProfile("second");

        var outcome = await session.SaveAsync();

        Assert.False(outcome.Saved);
        Assert.Null(session.SaveError);
        Assert.Empty(wire.Writes);
    }

    [Fact]
    public async Task RetiringAccessDuringRefineDoesNotImportTheLaterPage()
    {
        var wire = new Wire { Pages = [Cards(0, 12), Cards(12, 40)] };
        var (client, api) = Connect(wire);
        var session = await Open(api);
        foreach (var id in new[] { "m0", "m1", "m2" }) session.Toggle(id, true);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.PageGate = gate.Task;
        var refine = session.RefineAsync();
        Assert.True(session.IsFetchingNextPage);
        client.InvalidateAccessContext();
        gate.SetResult();

        Assert.False(await refine);
        Assert.False(session.CanPreserveOnReconnect);
        Assert.Null(session.Find("m12"));
        Assert.Null(session.LoadError);
        Assert.Empty(session.RoundCards);
        Assert.Equal(3, session.Selected.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADelayedSharedPageCannotPopulateARetiredPicker(bool switchProfile)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new Wire { PageGate = gate.Task };
        var (client, api) = Connect(wire);
        var session = new TasteSeedSession(api);
        var published = false;
        session.Changed += () => published |= session.HasItems;
        var read = api.TasteSeedPages.ReadAsync(session.Owner, null);
        var load = session.LoadAsync();
        Assert.Single(wire.Requests);
        Assert.True(session.IsFetching);

        if (switchProfile) client.SetProfile("second");
        else client.InvalidateAccessContext();
        gate.SetResult();

        await load;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.False(published);
        Assert.False(session.HasItems);
        Assert.False(session.IsEmpty);
        Assert.Null(session.LoadError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARetiredPickerCannotReuseCachedCardsOrStartANewRead(bool switchProfile)
    {
        var wire = new Wire();
        var (client, api) = Connect(wire);
        var retired = new TasteSeedSession(api);
        await api.TasteSeedPages.ReadAsync(retired.Owner, null);
        if (switchProfile)
        {
            client.SetProfile("second");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.TasteSeedPages.ReadAsync(retired.Owner, null));
        }
        else client.InvalidateAccessContext();

        await retired.LoadAsync();
        Assert.False(retired.CanPreserveOnReconnect);
        Assert.False(retired.HasItems);
        Assert.Null(retired.LoadError);
        Assert.Single(wire.Requests);

        wire.Pages = [[Wire.Card("current")]];
        Assert.Equal(["current"], Ids((await Open(api)).Browsed));
        Assert.Equal(2, wire.Requests.Count);
    }

    [Fact]
    public async Task TheLineupIsKeptFiveMinutesPerProfileAndDroppedByASave()
    {
        var wire = new Wire();
        var (client, api) = Connect(wire);
        var clock = new ManualClock();
        api.TasteSeedPages.Clock = clock;
        api.TasteSeedPages.Prefetch();
        await Open(api);
        await Open(api);
        Assert.Single(wire.Requests);

        clock.Now += TasteSeedPages.Lifetime;
        var session = await Open(api);
        Assert.Equal(2, wire.Requests.Count);

        foreach (var id in new[] { "m0", "m1", "m2" }) session.Toggle(id, true);
        await session.SaveAsync();
        await Open(api);
        Assert.Equal(3, wire.Requests.Count(request => request.Method == "GET"));

        client.SetProfile("second");
        await Open(api);
        Assert.Equal(4, wire.Requests.Count(request => request.Method == "GET"));
    }
}
