using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Requests;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

// A person's titles outside the library (official #6929): the capability, the paged list and its cards' slots.
public sealed class PersonMissingTitlesTests
{
    private const string CapabilityPath = "/api/v2/capabilities/person-missing-titles";
    private static readonly PersonMissingKey All = new("person 1", "55", null);

    [Theory]
    [InlineData("available", true, true)]
    [InlineData("available", false, false)]
    [InlineData("disabled", true, false)]
    public async Task CapabilityListsOnlyWhenAvailableAndAllowed(string state, bool allowed, bool expected)
    {
        using var wire = new Wire { Capability = Capability(state, allowed) };
        Assert.Null(wire.People.KnownCanListMissingTitles);
        Assert.Equal(expected, await wire.People.CanListMissingTitlesAsync());
        Assert.Equal(expected, wire.People.KnownCanListMissingTitles);
        Assert.Equal(CapabilityPath, Assert.Single(wire.Paths));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task ServerWithoutTheRouteIsAskedOnce(HttpStatusCode status)
    {
        using var wire = new Wire { CapabilityStatus = status };
        Assert.False(await wire.People.CanListMissingTitlesAsync());
        Assert.False(await wire.People.CanListMissingTitlesAsync());
        Assert.False(wire.People.KnownCanListMissingTitles);
        Assert.Single(wire.Paths);
    }

    [Fact]
    public async Task CallersAtTheSameTimeShareOneCapabilityRead()
    {
        using var wire = new Wire { Hold = true };
        var first = wire.People.CanListMissingTitlesAsync();
        await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = wire.People.CanListMissingTitlesAsync();
        wire.Release.TrySetResult();
        Assert.True(await first);
        Assert.True(await second);
        Assert.Single(wire.Paths);
    }

    [Fact]
    public async Task CapabilityIsReadAgainAfterTwoMinutesAndAFailedRereadKeepsTheAnswer()
    {
        using var wire = new Wire();
        Assert.True(await wire.People.CanListMissingTitlesAsync());
        wire.Clock.Advance(TimeSpan.FromSeconds(119));
        Assert.True(await wire.People.CanListMissingTitlesAsync());
        Assert.Single(wire.Paths);

        wire.Clock.Advance(TimeSpan.FromSeconds(2));
        wire.CapabilityStatus = HttpStatusCode.BadRequest;
        Assert.True(await wire.People.CanListMissingTitlesAsync());
        Assert.Equal(2, wire.Paths.Count);

        wire.CapabilityStatus = HttpStatusCode.OK;
        wire.Capability = Capability("disabled", false);
        Assert.False(await wire.People.CanListMissingTitlesAsync());
        Assert.Equal(3, wire.Paths.Count);
    }

    [Fact]
    public async Task FailedFirstReadIsNotKeptAndAccessChangesForgetTheAnswer()
    {
        using var wire = new Wire { CapabilityStatus = HttpStatusCode.BadRequest };
        Assert.False(await wire.People.CanListMissingTitlesAsync());
        Assert.Null(wire.People.KnownCanListMissingTitles);
        wire.CapabilityStatus = HttpStatusCode.OK;
        Assert.True(await wire.People.CanListMissingTitlesAsync());

        wire.Client.InvalidateAccessContext();
        Assert.Null(wire.People.KnownCanListMissingTitles);
        wire.CapabilityStatus = HttpStatusCode.BadRequest;
        Assert.False(await wire.People.CanListMissingTitlesAsync());
    }

    [Theory]
    [InlineData(null, null, "")]
    [InlineData("movie", null, "?media_type=movie")]
    [InlineData("series", "a+b=/c", "?media_type=series&cursor=a%2Bb%3D%2Fc")]
    [InlineData("all", "next", "?cursor=next")]
    public async Task ListRequestNamesTheFilterAndCursorAndNoLimit(string? type, string? cursor, string query)
    {
        using var wire = new Wire();
        wire.Enqueue(Page([], null));
        await wire.People.GetMissingTitlesAsync("person 1", type, cursor);
        Assert.Equal("/api/v2/catalog/people/person%201/missing-titles" + query, Assert.Single(wire.Paths));
    }

    [Fact]
    public async Task ResponseIsReadWithItsRolesRequestStateAndBookmark()
    {
        using var wire = new Wire();
        wire.Enqueue("""
            {"tmdb_linked":true,"items":[{"media_type":"series","tmdb_id":7,"title":"Seven","year":2024,"release_date":"2024-02-03",
            "availability":"missing","poster_path":"/p.jpg","in_watchlist":true,"roles":["Director"," ","Writer"],
            "request":{"requestable":false,"status":"pending","following":true,"requested_by_viewer":true}}],
            "page":{"next_cursor":"","has_more":false}}
            """);
        var response = await wire.People.GetMissingTitlesAsync("1", null, null);
        var item = Assert.Single(response.Items!);
        Assert.True(response.TmdbLinked);
        Assert.Equal(("series", 7, "Seven", 2024, "/p.jpg"), (item.MediaType, item.TmdbId, item.Title, item.Year, item.PosterPath));
        Assert.Equal("Director, Writer", item.RolesText);
        Assert.True(item.InWatchlist);
        Assert.Equal(("pending", false, true), (item.Request.Status, item.Request.Requestable, item.Request.RequestedByViewer));
    }

    [Fact]
    public async Task PagesAppendBehindCardsBeingReadAndDropRepeatedTitles()
    {
        using var wire = new Wire(); var session = wire.Session();
        wire.Enqueue(Page([1, 2], "c1"));
        wire.Enqueue(Page([2, 3], null));
        wire.Hold = true;
        var show = session.ShowAsync(All);
        Assert.True(session.IsLoading);
        Assert.Equal(PersonMissingTitlesSession.FirstPlaceholders, session.Slots.Count);
        Assert.All(session.Slots, slot => Assert.IsType<PersonMissingPlaceholder>(slot));
        wire.Release.TrySetResult();
        await show;
        var first = session.Slots[0];
        Assert.Equal([1, 2], Ids(session));
        Assert.True(session.HasMore);

        wire.Rearm();
        var more = session.LoadMoreAsync();
        Assert.True(session.IsLoadingMore);
        // As many cards as the last page held.
        Assert.Equal(4, session.Slots.Count);
        Assert.Same(first, session.Slots[0]);
        wire.Release.TrySetResult();
        await more;
        Assert.Equal([1, 2, 3], Ids(session));
        Assert.Equal(3, session.Slots.Count);
        Assert.Same(first, session.Slots[0]);
        Assert.False(session.HasMore);
        Assert.False(session.IsEmpty);
        Assert.EndsWith("?cursor=c1", wire.Paths[^1]);
    }

    [Fact]
    public async Task PagesWithNothingToShowAreFollowed()
    {
        using var wire = new Wire(); var session = wire.Session();
        wire.Enqueue(Page([], "c1"));
        wire.Enqueue(Page([], "c2"));
        wire.Enqueue(Page([9], null));
        await session.ShowAsync(All);
        Assert.Equal([9], Ids(session));
        Assert.Equal(3, wire.Paths.Count);
        Assert.False(session.IsLoadingMore);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyListSaysWhetherThePersonIsLinked(bool linked)
    {
        using var wire = new Wire(); var session = wire.Session();
        wire.Enqueue(Page([], null, linked));
        await session.ShowAsync(All);
        Assert.True(session.IsEmpty);
        Assert.Equal(linked, session.TmdbLinked);
        Assert.Empty(session.Slots);
    }

    [Fact]
    public async Task FailedFirstReadAndFailedPageEachRetry()
    {
        using var wire = new Wire(); var session = wire.Session();
        wire.Fail("dependency_unavailable", HttpStatusCode.BadRequest);
        await session.ShowAsync(All);
        Assert.NotNull(session.Error);
        Assert.Empty(session.Slots);
        Assert.False(session.IsEmpty);

        wire.Enqueue(Page([1], "c1"));
        await session.RetryAsync();
        Assert.Null(session.Error);
        Assert.Equal([1], Ids(session));

        wire.Fail("dependency_unavailable", HttpStatusCode.BadRequest);
        await session.LoadMoreAsync();
        Assert.NotNull(session.MoreError);
        Assert.Null(session.Error);
        Assert.Equal([1], Ids(session));
        Assert.Single(session.Slots);
        var reads = wire.Paths.Count;
        await session.LoadMoreAsync();
        Assert.Equal(reads, wire.Paths.Count);

        wire.Enqueue(Page([2], null));
        await session.RetryAsync();
        Assert.Null(session.MoreError);
        Assert.Equal([1, 2], Ids(session));
        Assert.EndsWith("?cursor=c1", wire.Paths[^1]);
    }

    [Fact]
    public async Task RefusedCursorRetriesFromTheFirstPage()
    {
        using var wire = new Wire(); var session = wire.Session();
        wire.Enqueue(Page([1], "c1"));
        await session.ShowAsync(All);
        wire.Fail("invalid_cursor", HttpStatusCode.BadRequest);
        await session.LoadMoreAsync();
        wire.Enqueue(Page([1], "c9"));
        await session.RetryAsync();
        Assert.Equal("/api/v2/catalog/people/person%201/missing-titles", wire.Paths[^1]);
        Assert.Null(session.MoreError);
        wire.Enqueue(Page([2], null));
        await session.LoadMoreAsync();
        Assert.EndsWith("?cursor=c9", wire.Paths[^1]);
        Assert.Equal([1, 2], Ids(session));
    }

    [Fact]
    public async Task FailedCursorRecoveryKeepsRetryOnPageOne()
    {
        using var wire = new Wire(); var session = wire.Session();
        wire.Enqueue(Page([1], "bad"));
        await session.ShowAsync(All);
        wire.Fail("invalid_cursor", HttpStatusCode.BadRequest);
        await session.LoadMoreAsync();
        wire.Fail("dependency_unavailable", HttpStatusCode.BadRequest);
        await session.RetryAsync();
        Assert.NotNull(session.MoreError);
        Assert.Equal([1], Ids(session));
        var reads = wire.Paths.Count;
        await session.LoadMoreAsync();
        Assert.Equal(reads, wire.Paths.Count);
        wire.Hold = true;
        wire.Enqueue(Page([3], null));
        var retry = session.RetryAsync();
        Assert.True(session.IsRefreshing);
        session.Cancel();
        await retry;
        Assert.NotNull(session.MoreError);
        wire.Hold = false;
        wire.Enqueue(Page([2], null));
        await session.RetryAsync();
        Assert.DoesNotContain("cursor=", wire.Paths[^1]);
        Assert.Null(session.MoreError);
        Assert.Equal([2], Ids(session));
    }

    [Theory]
    [InlineData("[]", "")]
    [InlineData("[{\"tmdb_id\":7}]", ",\"next_cursor\":\"\"")]
    public async Task MissingContinuationNeverCommits(string items, string cursor)
    {
        using var wire = new Wire(); var session = wire.Session();
        var malformed = "{\"tmdb_linked\":true,\"items\":" + items + ",\"page\":{\"has_more\":true" + cursor + "}}";
        wire.Enqueue(malformed);
        await session.ShowAsync(All);
        Assert.NotNull(session.Error);
        Assert.False(session.IsEmpty);
        Assert.Empty(session.Slots);
        wire.Enqueue(Page([1], "c1"));
        await session.RetryAsync();
        wire.Enqueue(malformed);
        await session.LoadMoreAsync();
        Assert.NotNull(session.MoreError);
        Assert.Equal([1], Ids(session));
        wire.Enqueue(Page([2], null));
        await session.RetryAsync();
        Assert.EndsWith("?cursor=c1", wire.Paths[^1]);
        Assert.Equal([1, 2], Ids(session));
    }

    [Fact]
    public async Task RepeatedCursorStopsWithAnError()
    {
        using var wire = new Wire(); var session = wire.Session();
        wire.Enqueue(Page([1], "c1"));
        wire.Enqueue(Page([2], "c1"));
        await session.ShowAsync(All);
        await session.LoadMoreAsync();
        Assert.NotNull(session.MoreError);
        Assert.Equal([1], Ids(session));
    }

    [Theory]
    [InlineData("capability_disabled", HttpStatusCode.Conflict)]
    [InlineData("permission_denied", HttpStatusCode.Forbidden)]
    public async Task RefusalDropsEverythingReadWhileRequestsWereOn(string problem, HttpStatusCode status)
    {
        using var wire = new Wire(); var session = wire.Session();
        var refused = 0;
        session.Refused += () => refused++;
        Assert.True(await wire.People.CanListMissingTitlesAsync());
        wire.Enqueue(Page([1], "c1"));
        await session.ShowAsync(All);
        wire.Fail(problem, status);
        await session.LoadMoreAsync();
        Assert.Equal(1, refused);
        Assert.Empty(session.Slots);
        Assert.Null(session.Key);
        Assert.Null(session.MoreError);
        Assert.Null(wire.People.KnownCanListMissingTitles);
        Assert.Null(wire.People.MissingTitles.Find(wire.People.CaptureMissingTitlesOwner(), All));
    }

    [Fact]
    public async Task AnswerForTheFilterLeftBehindIsDropped()
    {
        using var wire = new Wire { Hold = true }; var session = wire.Session();
        wire.Enqueue(Page([1], null));
        wire.Enqueue(Page([2], null));
        var all = session.ShowAsync(All);
        await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var movies = session.ShowAsync(All with { MediaType = "movie" });
        wire.Release.TrySetResult();
        await Task.WhenAll(all, movies);
        Assert.Equal("movie", session.Key!.MediaType);
        Assert.Equal([2], Ids(session));
    }

    [Fact]
    public async Task ShownAsReadForFiveMinutesThenRereadInPlace()
    {
        using var wire = new Wire(); var session = wire.Session();
        wire.Enqueue(Page([1, 2], "c1"));
        wire.Enqueue(Page([3], null));
        await session.ShowAsync(All);
        await session.LoadMoreAsync();
        var kept = session.Slots.ToArray();

        // Another page of the same person, and back: nothing is read.
        wire.Enqueue(Page([8], null));
        await session.ShowAsync(All with { MediaType = "movie" });
        var reads = wire.Paths.Count;
        wire.Clock.Advance(TimeSpan.FromMinutes(4));
        await session.ShowAsync(All);
        Assert.Equal(reads, wire.Paths.Count);
        Assert.Equal(kept, session.Slots);

        wire.Clock.Advance(TimeSpan.FromMinutes(1));
        wire.Enqueue(Page([1, 2], "c1"));
        wire.Enqueue(Page([3], null, status: "pending"));
        wire.Hold = true;
        var refresh = session.ContinueAsync();
        Assert.True(session.IsRefreshing);
        Assert.Equal(kept, session.Slots);
        wire.Release.TrySetResult();
        await refresh;
        Assert.Equal(reads + 2, wire.Paths.Count);
        // Titles that read the same keep their cards; the one that changed gets a new one.
        Assert.Same(kept[0], session.Slots[0]);
        Assert.Same(kept[1], session.Slots[1]);
        Assert.NotSame(kept[2], session.Slots[2]);
        Assert.Equal("pending", ((PersonMissingTitle)session.Slots[2]).Request.Status);
    }

    [Fact]
    public async Task RefreshRetainsRequestPayloadChangesEvenWhenThePosterIsIdentical()
    {
        using var wire = new Wire(); var session = wire.Session();
        wire.Enqueue(Page([1], null));
        await session.ShowAsync(All);
        wire.Enqueue(Page([1], null, overview: "Corrected", backdrop: "/new.jpg"));
        await session.RefreshAsync();
        var item = Assert.IsType<PersonMissingTitle>(Assert.Single(session.Slots));
        Assert.Equal(("Corrected", "/new.jpg"), (item.Overview, item.BackdropPath));
    }

    [Fact]
    public async Task RefreshRemovesAndReordersWithoutMoveNotifications()
    {
        using var wire = new Wire(); var session = wire.Session();
        wire.Enqueue(Page([1, 2, 3, 4], null));
        await session.ShowAsync(All);
        var moves = 0;
        session.Slots.CollectionChanged += (_, args) => { if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move) moves++; };
        wire.Enqueue(Page([4, 2, 3], null, status: "pending", statusId: 3));
        await session.RefreshAsync();
        Assert.Equal(0, moves);
        Assert.Equal([4, 2, 3], Ids(session));
        Assert.Equal("pending", ((PersonMissingTitle)session.Slots[2]).Request.Status);
    }

    [Fact]
    public async Task RequestConfirmedDuringFirstReadNeverPublishesTheOldOffer()
    {
        using var wire = new Wire(); var session = wire.Session();
        wire.Enqueue(Page([1], null));
        await session.ShowAsync(All);

        wire.Hold = true;
        wire.Enqueue(Page([1], null));
        wire.Enqueue("""
            {"tmdb_linked":true,"items":[{"media_type":"movie","tmdb_id":1,"title":"Title 1",
            "request":{"requestable":false,"status":"pending"}}],"page":{"has_more":false}}
            """);
        var offers = new List<bool>();
        session.Changed += () => offers.AddRange(session.Slots.OfType<PersonMissingTitle>().Select(item => item.Request.Requestable));
        var movies = session.ShowAsync(All with { MediaType = "movie" });
        await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        wire.Revision++;
        wire.Release.TrySetResult();
        await movies;

        Assert.Equal(3, wire.Paths.Count);
        Assert.Equal(wire.Paths[1], wire.Paths[2]);
        Assert.DoesNotContain(true, offers);
        var movie = Assert.IsType<PersonMissingTitle>(Assert.Single(session.Slots));
        Assert.Equal("pending", movie.Request.Status);
        Assert.False(movie.Request.Requestable);
    }

    [Fact]
    public async Task LaterRequestMakesTheListStaleAndAFailedRereadKeepsIt()
    {
        using var wire = new Wire(); var session = wire.Session();
        wire.Enqueue(Page([1], null));
        await session.ShowAsync(All);
        wire.Revision = 1;
        wire.Fail("dependency_unavailable", HttpStatusCode.BadRequest);
        await session.ContinueAsync();
        Assert.Equal(2, wire.Paths.Count);
        Assert.Equal([1], Ids(session));
        Assert.Null(session.Error);
        Assert.False(session.IsRefreshing);
    }

    [Fact]
    public async Task ListsGoAfterTenMinutesAndWithTheViewer()
    {
        using var wire = new Wire(); var session = wire.Session();
        wire.Enqueue(Page([1], null));
        await session.ShowAsync(All);
        var cache = wire.People.MissingTitles;
        var owner = wire.People.CaptureMissingTitlesOwner();
        Assert.NotNull(cache.Find(owner, All));
        wire.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Null(cache.Find(owner, All));

        wire.Enqueue(Page([1], null));
        session.Reset();
        await session.ShowAsync(All);
        wire.Client.SetProfile("other");
        Assert.Null(cache.Find(wire.People.CaptureMissingTitlesOwner(), All));
    }

    [Fact]
    public async Task LeavingThePageEndsTheReadAndReturningAsksAgain()
    {
        using var wire = new Wire { Hold = true }; var session = wire.Session();
        wire.Enqueue(Page([1], null));
        var show = session.ShowAsync(All);
        await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.Cancel();
        await show;
        Assert.False(session.IsLoading);
        wire.Hold = false;
        wire.Enqueue(Page([2], null));
        await session.ShowAsync(All);
        Assert.Equal([2], Ids(session));
    }

    private static int[] Ids(PersonMissingTitlesSession session)
        => session.Slots.OfType<PersonMissingTitle>().Select(title => title.TmdbId).ToArray();

    private static string Capability(string state, bool allowed)
        => $$"""{"state":"{{state}}","allowed":{{(allowed ? "true" : "false")}},"revision":"1"}""";

    private static string Page(int[] ids, string? next, bool linked = true, string status = "", int? statusId = null,
        string overview = "", string backdrop = "")
        => JsonSerializer.Serialize(new
        {
            tmdb_linked = linked,
            items = ids.Select(id => new
            {
                media_type = "movie", tmdb_id = id, title = "Title " + id, availability = "missing",
                overview, backdrop_path = backdrop,
                request = new { requestable = true, status = statusId == null || id == statusId ? status : "" },
            }),
            page = new { next_cursor = next ?? "", has_more = next != null },
        });

    private sealed class ManualClock : TimeProvider
    {
        private long _now = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public void Advance(TimeSpan by) => _now += by.Ticks;
    }

    private sealed class Wire : HttpMessageHandler
    {
        private readonly HttpClient _http;
        private readonly Queue<(HttpStatusCode Status, string Body)> _pages = new();

        public Wire()
        {
            _http = new HttpClient(this, false);
            Client = new SiloApiClient(_http);
            Client.SetBaseUrl("https://person-missing.invalid");
            Client.SetProfile("original");
            People = new PeopleApi(Client) { MissingTitlesClock = Clock };
        }

        public SiloApiClient Client { get; }
        public PeopleApi People { get; }
        public ManualClock Clock { get; } = new();
        public List<string> Paths { get; } = [];
        public HttpStatusCode CapabilityStatus { get; set; } = HttpStatusCode.OK;
        public string Capability { get; set; } = PersonMissingTitlesTests.Capability("available", true);
        public long Revision { get; set; }
        /// <summary>Answers wait for <see cref="Release"/>.</summary>
        public bool Hold { get; set; }
        public TaskCompletionSource Started { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PersonMissingTitlesSession Session() => new(People, () => Revision);
        public void Enqueue(string body) => _pages.Enqueue((HttpStatusCode.OK, body));
        public void Fail(string problem, HttpStatusCode status) => _pages.Enqueue((status,
            $$"""{"type":"https://silo.dev/problems/{{problem}}","title":"Fixture","status":{{(int)status}}}"""));

        public void Rearm()
        {
            Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host != "person-missing.invalid") throw new InvalidOperationException("External fixture request.");
            var path = request.RequestUri.PathAndQuery;
            Paths.Add(path);
            // The answer is decided when the request arrives, so a held read answers with its own page.
            var answer = path == CapabilityPath ? (Status: CapabilityStatus, Body: Capability)
                : _pages.TryDequeue(out var queued) ? queued : throw new InvalidOperationException("No page queued for " + path);
            if (Hold)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
            return new(answer.Status) { Content = new StringContent(answer.Body, System.Text.Encoding.UTF8, "application/json") };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { Release.TrySetResult(); _http.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
