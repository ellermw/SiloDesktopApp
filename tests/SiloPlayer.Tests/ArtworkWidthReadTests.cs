using System.Collections.ObjectModel;
using System.Net;
using System.Text;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>Which reads carry the drawn widths, and that no server receives them unasked.</summary>
public sealed class ArtworkWidthReadTests
{
    private const string Server = "https://widths.invalid";

    [Fact]
    public async Task EveryArtworkReadAsksForItsOwnSurface()
    {
        using var wire = new Wire(); var client = wire.Client(widths: true);
        var catalog = new CatalogApi(client); var home = new HomeApi(client); var recommendations = new RecommendationsApi(client);
        var identity = client.CaptureIdentityContext(); var context = client.CaptureContext();
        var row = "poster_width=176&backdrop_width=300"; var hero = "backdrop_width=1368&logo_width=456";
        var detail = "poster_width=209&backdrop_width=1368&logo_width=456&photo_width=105";
        async Task Sends(string path, string expected, Func<Task> read)
        {
            wire.Requests.Clear();
            await read();
            var request = Assert.Single(wire.Requests);
            Assert.Equal(path, request.AbsolutePath);
            Assert.Equal(expected, Widths(request));
        }

        await Sends("/api/v2/home/sections/a/items", row, () => home.GetSectionItemsAsync("a"));
        await Sends("/api/v2/home/sections/a/items", hero, () => home.GetSectionItemsAsync(context, home.LanguageGeneration, "a", default, hero: true));
        await Sends("/api/v2/home/sections/a/items", hero, () => home.GetWholeSectionItemsAsync(context, home.LanguageGeneration, "a", 20, default, hero: true));
        await Sends("/api/v2/home/sections", "poster_width=181&backdrop_width=181", () => home.GetSectionsAsync());
        await Sends("/api/v2/library/2/sections/a/items", row, () => catalog.GetLibrarySectionItemsAsync(2, "a"));
        await Sends("/api/v2/library/2/sections/a/items", hero, () => catalog.GetLibrarySectionItemsAsync(2, "a", default, hero: true));
        await Sends("/api/v2/catalog", "poster_width=115", () => catalog.GetCatalogAsync(1));
        await Sends("/api/v2/catalog", "poster_width=115", () => catalog.SearchAsync("heat"));
        await Sends("/api/v2/catalog", "poster_width=38", () => catalog.SearchAsync("heat", artwork: ArtworkSurface.SearchThumb));
        await Sends("/api/v2/catalog", "poster_width=115", () => catalog.GetPersonFilmographyAsync("7"));
        await Sends("/api/v2/catalog/items/a", detail, () => catalog.GetItemDetailAsync("a"));
        await Sends("/api/v2/catalog/items/a", detail, () => catalog.GetItemDetailAsync("a", 3));
        await Sends("/api/v2/catalog/items/a", "poster_width=342", () => catalog.GetItemDetailAsync("a", 3, default, ArtworkSurface.AudiobookPlayer));
        await Sends("/api/v2/catalog/items/a", detail, () => catalog.GetItemDetailAsync(identity, "a", default));
        await Sends("/api/v2/catalog/items/a", detail, () => catalog.GetItemDetailAsync(identity, "a", 3, default));
        await Sends("/api/v2/catalog/series/a/seasons", "poster_width=162", () => catalog.GetSeasonsAsync("a"));
        await Sends("/api/v2/catalog/series/a/seasons", "poster_width=162", () => catalog.GetSeasonsAsync("a", 3));
        await Sends("/api/v2/catalog/series/a/seasons/1/episodes", "still_width=232", () => catalog.GetEpisodesAsync("a", 1));
        await Sends("/api/v2/catalog/series/a/seasons/1/episodes", "still_width=232", () => catalog.GetEpisodesAsync("a", 1, 3));
        await Sends("/api/v2/catalog/series/a/seasons/1/episodes", "still_width=517", () => catalog.GetEpisodesAsync("a", 1, 3, default, ArtworkSurface.UpNext));
        await Sends("/api/v2/catalog/items/a/episodes", "still_width=232", () => catalog.GetItemEpisodesAsync("a"));
        await Sends("/api/v2/catalog/items/a/episodes", "still_width=232", () => catalog.GetItemEpisodesAsync("a", 3));
        await Sends("/api/v2/catalog/items/a/unavailable-episodes", "still_width=232", () => catalog.GetUnavailableEpisodesAsync("a", 3));
        await Sends("/api/v2/favorites", "poster_width=115", () => catalog.GetFavoritesAsync());
        await Sends("/api/v2/watchlist", "poster_width=115", () => catalog.GetWatchlistAsync());
        await Sends("/api/v2/history", "poster_width=76", () => catalog.GetHistoryAsync());
        await Sends("/api/v2/not-interested", "poster_width=38", () => catalog.GetNotInterestedAsync(context));
        await Sends("/api/v2/recommendations/similar/a", row, () => catalog.GetSimilarAsync("a"));
        await Sends("/api/v2/recommendations/for-you/rows", row, () => recommendations.GetForYouRowsAsync());
        await Sends("/api/v2/recommendations/discover", row, () => recommendations.GetDiscoverAsync());
        await Sends("/api/v2/recommendations/section/popular", "poster_width=115", () => recommendations.GetSectionAsync("popular", "k"));
        await Sends("/api/v2/recommendations/taste-seed/items", "poster_width=140", () => recommendations.GetTasteSeedPageAsync(identity, 30, null));
        // Reads that refuse the parameters keep refusing nothing.
        await Sends("/api/v2/home/layout", "", () => home.GetLayoutAsync());
        await Sends("/api/v2/catalog/filters", "", () => catalog.GetFiltersAsync(1));
        await Sends("/api/v2/catalog/items/a/request-state", "", () => catalog.GetSeasonRequestStateAsync("a", 3));
    }

    [Fact]
    public async Task NothingIsSentUntilTheServerAndTheWindowAreKnown()
    {
        using var wire = new Wire(); var client = wire.Client(widths: false); var catalog = new CatalogApi(client);
        await catalog.GetCatalogAsync(1);
        client.Artwork.SetCapabilities(Server, ArtworkWidthSelectorTests.Capabilities());
        client.Artwork.Window = null;
        await catalog.GetCatalogAsync(1);
        client.Artwork.Window = new(1440, 900, 1);
        client.SetBaseUrl("https://other.invalid");
        await catalog.GetCatalogAsync(1);
        Assert.All(wire.Requests, request => Assert.Equal("", Widths(request)));
        client.SetBaseUrl(Server + "/");
        await catalog.GetCatalogAsync(1);
        Assert.Equal("poster_width=115", Widths(wire.Requests[^1]));
    }

    [Theory]
    [InlineData("disabled", true, true)]
    [InlineData("available", false, true)]
    [InlineData("available", true, false)]
    [InlineData("unsupported", true, true)]
    public void AServerWithoutUsableWidthsGetsNone(string state, bool allowed, bool widths)
    {
        var artwork = new ArtworkWidths(() => Server) { Window = new(1440, 900, 1) };
        Assert.False(artwork.IsRefused);
        Assert.Null(artwork.SetCapabilities(Server, ArtworkWidthSelectorTests.Capabilities(state, allowed, widths)));
        Assert.True(artwork.IsRefused);
        Assert.Equal("", artwork.Query(ArtworkSurface.Row));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task AnOlderServerStopsTheWidthsAndTheWatchBackdrop(HttpStatusCode status)
    {
        using var wire = new Wire { CapabilityStatus = status }; var client = wire.Client(widths: true);
        var (server, ladders) = await new ImagesApi(client).ReadCapabilitiesAsync();
        Assert.Equal((Server, null), (server, ladders));
        await new CatalogApi(client).GetCatalogAsync(1);
        await new PlaybackApi(client).GetWatchDetailAsync("a", 7, backdropWidth: 1920);
        Assert.Equal("", Widths(wire.Requests[^2]));
        Assert.Equal("?library_id=7", wire.Requests[^1].Query);
    }

    [Fact]
    public async Task ACapableServerIsReadOnceAndKeptForTheNextStart()
    {
        using var wire = new Wire(); var client = wire.Client(widths: false);
        var (server, ladders) = await new ImagesApi(client).ReadCapabilitiesAsync();
        Assert.Equal("/api/v2/images/capabilities", Assert.Single(wire.Requests).AbsolutePath);
        Assert.Equal(1000, ladders!.Widths["poster"].Large);
        Assert.Equal("poster_width=176&backdrop_width=300", client.Artwork.Query(ArtworkSurface.Row));

        var folder = Directory.CreateTempSubdirectory("artwork-widths-");
        try
        {
            var settings = new SettingsService(folder.FullName);
            var saved = settings.Load(); saved.ArtworkLadders[server] = ladders; settings.Save(saved);
            var next = new ArtworkWidths(() => Server) { Window = new(1440, 900, 1) };
            next.Restore(new SettingsService(folder.FullName).Load().ArtworkLadders);
            Assert.Equal("poster_width=176&backdrop_width=300", next.Query(ArtworkSurface.Row));
            // This run's answer wins over the saved one.
            next.SetCapabilities(Server, null);
            next.Restore(saved.ArtworkLadders);
            Assert.True(next.IsRefused);
            // A damaged file does not stop the start.
            File.WriteAllText(Path.Combine(folder.FullName, "settings.json"), "{\"artworkLadders\":{\"a\":null,\"b\":{\"slotWidthParams\":null}}}");
            Assert.Empty(new SettingsService(folder.FullName).Load().ArtworkLadders);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task AFailedReadKeepsWhatIsKnown()
    {
        using var wire = new Wire { CapabilityStatus = HttpStatusCode.ServiceUnavailable }; var client = wire.Client(widths: true);
        await Assert.ThrowsAsync<ApiException>(() => new ImagesApi(client).ReadCapabilitiesAsync());
        Assert.Equal(2, wire.Requests.Count);
        Assert.Equal("poster_width=115", client.Artwork.Query(ArtworkSurface.Grid));
    }

    [Fact]
    public async Task ATransientCapabilityFailureIsRetried()
    {
        using var wire = new Wire { FailFirstCapability = true }; var client = wire.Client(widths: false);
        await new ImagesApi(client).ReadCapabilitiesAsync();
        Assert.Equal(2, wire.Requests.Count);
        Assert.Equal("poster_width=115", client.Artwork.Query(ArtworkSurface.Grid));
    }

    [Fact]
    public async Task ARejectedWidthRechecksTheServerAndBindsThePlainRetryCursors()
    {
        using var wire = new Wire { RejectWidths = true, CapabilityStatus = HttpStatusCode.NotFound };
        var client = wire.Client(widths: true); var catalog = new CatalogApi(client);
        var first = await catalog.GetCatalogAsync(1, q: "a&b");
        Assert.True(client.Artwork.IsRefused);
        Assert.Single(wire.Requests, request => request.AbsolutePath == "/api/v2/images/capabilities");
        var reads = wire.Requests.Where(request => request.AbsolutePath == "/api/v2/catalog").ToArray();
        Assert.Equal(2, reads.Length);
        Assert.Equal("poster_width=115", Widths(reads[0]));
        Assert.Equal(reads[0].Query.Replace("&poster_width=115", ""), reads[1].Query);
        client.Artwork.SetCapabilities(Server, ArtworkWidthSelectorTests.Capabilities());
        await catalog.GetCatalogAsync(1, q: "a&b", snapshot: first.Snapshot, offset: 40);
        await catalog.GetCatalogAsync(1, q: "a&b", nextCursor: first.Page!.NextCursor);
        Assert.Equal(5, wire.Requests.Count);
        Assert.Equal("", Widths(wire.Requests[^2]));
        Assert.Equal("", Widths(wire.Requests[^1]));
    }

    [Fact]
    public async Task LibraryMeasurementsAreLocalToTheQueryAndItsPages()
    {
        using var wire = new Wire(); var client = wire.Client(widths: true); var catalog = new CatalogApi(client);
        client.Artwork.Window = new(1440, 900, 1.5);
        var first = await catalog.GetCatalogAsync(1, gridPosterWidth: 325);
        await catalog.GetCatalogAsync(1, snapshot: first.Snapshot, offset: 40, gridPosterWidth: 150);
        await catalog.GetCatalogAsync(null, q: "heat");
        Assert.Equal("poster_width=464", Widths(wire.Requests[0]));
        Assert.Equal("poster_width=464", Widths(wire.Requests[1]));
        Assert.Equal("poster_width=172", Widths(wire.Requests[2]));
    }

    [Theory]
    [InlineData("{\"error\":\"invalid_cursor\"}", 1)]
    [InlineData("{\"error\":\"bad_request\",\"errors\":[{\"location\":\"query.sort\"}]}", 1)]
    [InlineData("{\"error\":\"bad_request\"}", 2)]
    public async Task ValidationAndFailedPlainRetriesKeepWidths(string problem, int expectedReads)
    {
        using var wire = new Wire { CatalogProblem = problem }; var client = wire.Client(widths: true);
        var error = await Assert.ThrowsAsync<ApiException>(() => new CatalogApi(client).GetCatalogAsync(1));
        Assert.Equal(400, error.StatusCode);
        Assert.Equal(expectedReads, wire.Requests.Count);
        Assert.Equal("poster_width=115", client.Artwork.Query(ArtworkSurface.Grid));
    }

    [Fact]
    public async Task LaterPagesRepeatTheWidthsTheirCursorWasIssuedFor()
    {
        using var wire = new Wire(); var client = wire.Client(widths: true); var catalog = new CatalogApi(client);
        var first = await catalog.GetCatalogAsync(1);
        client.Artwork.Window = new(2560, 1440, 2);
        await catalog.GetCatalogAsync(1, offset: 40, snapshot: first.Snapshot);
        await catalog.GetCatalogAsync(1, snapshot: first.Snapshot, nextCursor: first.Page!.NextCursor);
        Assert.Equal("poster_width=115", Widths(wire.Requests[1]));
        Assert.Equal("poster_width=115", Widths(wire.Requests[2]));
        await catalog.GetCatalogAsync(1);
        Assert.NotEqual("poster_width=115", Widths(wire.Requests[3]));
        // A page read before the server was known was issued without widths, and so are the pages after it.
        client.Artwork.Remember("early", "");
        await catalog.GetCatalogAsync(1, offset: 40, snapshot: "early");
        Assert.Equal("", Widths(wire.Requests[4]));
    }

    [Theory]
    [InlineData(true, false, "poster_width=140")]
    [InlineData(false, false, "")]
    [InlineData(true, true, "")]
    public async Task TasteSeedPagesRepeatTheSuccessfulWidth(bool widthsKnown, bool rejectWidths, string expected)
    {
        using var wire = new Wire { RejectWidths = rejectWidths };
        var client = wire.Client(widthsKnown); var recommendations = new RecommendationsApi(client);
        var identity = client.CaptureIdentityContext();
        var first = await recommendations.GetTasteSeedPageAsync(identity, 30, null);
        Assert.Equal("seed-next", first.NextCursor);
        if (!widthsKnown || rejectWidths) client.Artwork.SetCapabilities(Server, ArtworkWidthSelectorTests.Capabilities());
        else client.Artwork.Window = new(1440, 900, 1.5);
        Assert.NotEqual(expected, client.Artwork.Query(ArtworkSurface.TasteSeed));

        await recommendations.GetTasteSeedPageAsync(identity, 60, first.NextCursor);
        var reads = wire.Requests.Where(request => request.AbsolutePath == "/api/v2/recommendations/taste-seed/items").ToArray();
        Assert.Equal(rejectWidths ? 3 : 2, reads.Length);
        if (rejectWidths) Assert.Equal("poster_width=140", Widths(reads[0]));
        Assert.Equal(expected, Widths(reads[^2]));
        Assert.Contains("cursor=seed-next", reads[^1].Query);
        Assert.Equal(expected, Widths(reads[^1]));
    }

    [Fact]
    public async Task ALargeQueryCarriesTheSameWidthsOnEveryPage()
    {
        using var wire = new Wire(); var client = wire.Client(widths: true);
        var rules = Enumerable.Range(0, 900).Select(i => new QueryRule { Field = "genre", Op = "is", Value = "genre with a long name " + i }).ToArray();
        await new CatalogApi(client).GetCatalogAsync(1, limit: 150, extraRules: rules);
        Assert.True(wire.Requests.Count > 1);
        Assert.All(wire.Requests, request => Assert.Equal("/api/v2/catalog/query", request.AbsolutePath));
        Assert.All(wire.Requests, request => Assert.Equal("poster_width=115", Widths(request)));
    }

    [Fact]
    public async Task RejectedLargeQueryReplaysItsBodyAndContinuesWithoutWidths()
    {
        using var wire = new Wire { RejectWidths = true, CapabilityStatus = HttpStatusCode.NotFound };
        var client = wire.Client(widths: true);
        var rules = Enumerable.Range(0, 900).Select(i => new QueryRule { Field = "genre", Op = "is", Value = "genre with a long name " + i }).ToArray();
        await new CatalogApi(client).GetCatalogAsync(1, limit: 150, extraRules: rules);
        var reads = wire.Requests.Where(request => request.AbsolutePath == "/api/v2/catalog/query").ToArray();
        Assert.Equal(3, reads.Length);
        Assert.Equal("poster_width=115", Widths(reads[0]));
        Assert.All(reads.Skip(1), request => Assert.Equal("", Widths(request)));
        Assert.Equal(3, wire.QueryBodies.Count);
        Assert.Equal(wire.QueryBodies[0], wire.QueryBodies[1]);
    }

    [Fact]
    public async Task RetainedSearchCursorsOutliveTheRecentValueCache()
    {
        using var wire = new Wire(); var client = wire.Client(widths: true); var catalog = new CatalogApi(client);
        var search = await catalog.GetCatalogAsync(null, q: "heat");
        for (var i = 0; i < 513; i++) client.Artwork.Remember("other-" + i, "poster_width=200");
        client.Artwork.Window = new(2560, 1440, 2);
        await catalog.GetCatalogAsync(null, q: "heat", offset: 40, snapshot: search.Snapshot);
        await catalog.GetCatalogAsync(null, q: "heat", nextCursor: search.Page!.NextCursor);
        Assert.All(wire.Requests, request => Assert.Equal("poster_width=115", Widths(request)));
    }

    [Fact]
    public void OnlyRecentCursorsAreRemembered()
    {
        var artwork = new ArtworkWidths(() => Server);
        artwork.Remember("kept", "poster_width=1");
        for (var i = 0; i < 511; i++) artwork.Remember("c" + i, "poster_width=2");
        Assert.Equal("poster_width=1", artwork.QueryFor("kept", ArtworkSurface.Grid)); // used, so it is recent again
        artwork.Remember("one more", "poster_width=3");
        Assert.Equal("poster_width=1", artwork.QueryFor("kept", ArtworkSurface.Grid));
        Assert.Equal("", artwork.QueryFor("c0", ArtworkSurface.Grid));
    }

    [Fact]
    public void ARefreshAtAnotherWidthKeepsTheCardAndTellsIt()
    {
        MediaItem Card(string size, string revision = "r1") => new()
        {
            ContentId = "movie", Type = "movie", Title = "Heat", PosterUrl = $"{Server}/a/poster/{size}.{revision}.webp?sig={size}",
        };
        var mounted = Card("w300");
        var row = new ObservableCollection<MediaItem>([mounted]);
        var told = 0; mounted.ArtworkUrlsChanged += (_, _) => told++;
        MediaItemCollectionReconciler.Apply(row, [Card("w500")]);
        Assert.Same(mounted, row[0]);
        Assert.Equal(1, told);
        Assert.Contains("w500", mounted.PosterUrl);
        Assert.False(LibraryPosterBinding.RequiresReload(Card("w300"), Card("w500")));

        var replaced = Card("w500", "r2");
        MediaItemCollectionReconciler.Apply(row, [replaced]);
        Assert.Same(replaced, row[0]);
        Assert.True(LibraryPosterBinding.RequiresReload(Card("w500"), replaced));
    }

    private static string Widths(Uri request) => string.Join('&', request.Query.TrimStart('?').Split('&').Where(pair => pair.Contains("_width=")));

    private sealed class Wire : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public List<byte[]> QueryBodies { get; } = [];
        public HttpStatusCode CapabilityStatus { get; init; } = HttpStatusCode.OK;
        public bool FailFirstCapability { get; init; }
        public bool RejectWidths { get; init; }
        public string? CatalogProblem { get; init; }

        public SiloApiClient Client(bool widths)
        {
            var client = new SiloApiClient(new HttpClient(this));
            client.SetBaseUrl(Server); client.SetAccessToken("fixture"); client.SetProfile("p1");
            client.Artwork.Window = new(1440, 900, 1);
            if (widths) client.Artwork.SetCapabilities(Server, ArtworkWidthSelectorTests.Capabilities());
            return client;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            if (uri.AbsolutePath == "/api/v2/catalog/query" && request.Method == HttpMethod.Post && request.Content != null)
            {
                using var bodyStream = new MemoryStream();
                request.Content.CopyTo(bodyStream, null, ct);
                QueryBodies.Add(bodyStream.ToArray());
            }
            var status = HttpStatusCode.OK;
            string body;
            if (uri.AbsolutePath == "/api/v2/images/capabilities")
            {
                status = FailFirstCapability && Requests.Count == 1 ? HttpStatusCode.ServiceUnavailable : CapabilityStatus;
                body = status == HttpStatusCode.OK
                    ? """{"state":"available","allowed":true,"slot_width_params":{"poster":"poster_width","backdrop":"backdrop_width"},"widths":{"poster":{"small":300,"medium":500,"large":1000}},"revision":"1"}"""
                    : """{"error":"unavailable","message":"no"}""";
            }
            else if (uri.AbsolutePath == "/api/v2/catalog" && CatalogProblem is { } problem)
            {
                status = HttpStatusCode.BadRequest;
                body = problem;
            }
            else if (RejectWidths && Widths(uri).Length != 0)
            {
                status = HttpStatusCode.BadRequest;
                body = """{"error":"bad_request","message":"unsupported width"}""";
            }
            else if (uri.AbsolutePath == "/api/v2/recommendations/taste-seed/items" && !uri.Query.Contains("cursor="))
                body = """{"items":[],"page":{"has_more":true,"next_cursor":"seed-next"}}""";
            else if (uri.AbsolutePath is "/api/v2/catalog" or "/api/v2/catalog/query")
            {
                var items = string.Join(',', Enumerable.Range(0, 100).Select(i => "{\"content_id\":\"m" + i + "\",\"type\":\"movie\",\"title\":\"M\"}"));
                body = "{\"items\":[" + items + "],\"total\":400,\"window_cursor\":\"window-" + Requests.Count
                    + "\",\"page\":{\"has_more\":true,\"next_cursor\":\"next-" + Requests.Count + "\"}}";
            }
            else body = """{"items":[],"sections":[],"content_id":"a","page":{"has_more":false}}""";
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json"), RequestMessage = request });
        }
    }
}
