using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using Xunit;

namespace SiloPlayer.Tests;

public sealed class SeriesUnavailableEpisodesApiTests
{
    [Theory]
    [InlineData(404, "{}", false)]
    [InlineData(200, "{\"state\":\"disabled\"}", false)]
    [InlineData(200, "{\"state\":\"available\",\"allowed\":false}", false)]
    [InlineData(200, "{\"state\":\"available\"}", true)]
    public async Task OldAndDisabledServersDoNotOfferUnavailableEpisodes(int status, string body, bool available)
    {
        using var transport = new Wire((status, body));
        using var http = new HttpClient(transport);
        var api = new CatalogApi(Client(http));
        Assert.Equal(available, await api.CanShowUnavailableEpisodesAsync());
        Assert.Equal(available, await api.CanShowUnavailableEpisodesAsync());
        Assert.Equal("/api/v2/capabilities/unavailable-episodes", Assert.Single(transport.Paths));
    }

    [Fact]
    public async Task UnavailableCapabilityIsReadAgainWhenTheRequestContextChanges()
    {
        using var transport = new Wire((404, "{}"), (200, """{"state":"available"}"""));
        using var http = new HttpClient(transport);
        var client = Client(http);
        var api = new CatalogApi(client);
        Assert.False(await api.CanShowUnavailableEpisodesAsync());
        client.SetBaseUrl("https://other-catalog.fixture");
        Assert.True(await api.CanShowUnavailableEpisodesAsync());
        Assert.Equal(2, transport.Paths.Count);
    }

    [Fact]
    public async Task UnavailableCapabilityIsReadAgainAfterAMinuteAndNeverRemembersAFailure()
    {
        using var transport = new Wire((200, """{"state":"disabled"}"""), (503, "{}"), (200, """{"state":"available"}"""));
        using var http = new HttpClient(transport);
        var clock = new Clock();
        var api = new CatalogApi(Client(http)) { UnavailableCapabilityClock = clock };
        Assert.False(await api.CanShowUnavailableEpisodesAsync());
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(await api.CanShowUnavailableEpisodesAsync());
        Assert.Single(transport.Paths);
        clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ApiException>(() => api.CanShowUnavailableEpisodesAsync());
        Assert.True(await api.CanShowUnavailableEpisodesAsync());
        Assert.Equal(3, transport.Paths.Count);
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    [Fact]
    public async Task CatalogOfferAndFollowKeepLibraryAndSeasonIdentity()
    {
        const string body = """{"catalog_season_id":"show:season:2","media_type":"series","tmdb_id":42,"seasons":[2],"future_field":"preserved"}""";
        using var transport = new Wire(
            (200, """{"items":[{"content_id":"unavailable","episode_number":6,"season_number":2,"air_date":"2040-01-01","files":[]}]}"""),
            (200, $$"""{"state":"requestable","season_number":2,"request":{{body}} }"""),
            (201, """{"id":"request"}"""), (200, "{}"), (204, ""));
        using var http = new HttpClient(transport);
        var client = Client(http);
        var catalog = new CatalogApi(client);
        var requests = new RequestsApi(client);
        var episode = Assert.Single((await catalog.GetUnavailableEpisodesAsync("show:season:2", 8)).Episodes);
        Assert.Empty(episode.Files);
        Assert.Equal("2040-01-01", episode.AirDate);
        var response = await catalog.GetSeasonRequestStateAsync("show:season:2", 8);
        Assert.Equal(2, response.SeasonNumber);
        var owner = requests.CaptureIdentityContext();
        await requests.CreateCatalogSeasonRequestAsync(response.Request, owner, default);
        await requests.SetCatalogSeasonFollowAsync("show:season:2", 42, true, owner, default);
        await requests.SetCatalogSeasonFollowAsync("show:season:2", 42, false, owner, default);

        Assert.Equal("/api/v2/catalog/items/show%3Aseason%3A2/unavailable-episodes?library_id=8", transport.Paths[0]);
        Assert.Equal("/api/v2/catalog/items/show%3Aseason%3A2/request-state?library_id=8", transport.Paths[1]);
        Assert.Equal("/api/v2/requests", transport.Paths[2]);
        Assert.True(JsonElement.DeepEquals(response.Request, JsonSerializer.Deserialize<JsonElement>(transport.Bodies[2]!)));
        Assert.All(transport.Paths.Skip(3), path => Assert.Equal("/api/v2/requests/follows/series/42?catalog_season_id=show%3Aseason%3A2", path));
        Assert.Equal(["GET", "GET", "POST", "PUT", "DELETE"], transport.Methods);
    }

    [Fact]
    public async Task ConflictDoesNotResendAnUnscopedMutation()
    {
        using var transport = new Wire((409, "{}"), (409, "{}"));
        using var http = new HttpClient(transport);
        var requests = new RequestsApi(Client(http));
        var owner = requests.CaptureIdentityContext();
        var offer = JsonSerializer.SerializeToElement(new { catalog_season_id = "season-2", media_type = "series" });
        var post = await Assert.ThrowsAsync<ApiException>(() => requests.CreateCatalogSeasonRequestAsync(offer, owner, default));
        var follow = await Assert.ThrowsAsync<ApiException>(() => requests.SetCatalogSeasonFollowAsync("season-2", 42, true, owner, default));
        Assert.Equal(409, post.StatusCode);
        Assert.Equal(409, follow.StatusCode);
        Assert.Equal(["POST", "PUT"], transport.Methods);
        Assert.EndsWith("?catalog_season_id=season-2", transport.Paths[1]);
    }

    private static SiloApiClient Client(HttpClient http)
    {
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://catalog.fixture");
        return client;
    }

    private sealed class Wire(params (int Status, string Body)[] replies) : HttpMessageHandler
    {
        private readonly Queue<(int Status, string Body)> _replies = new(replies);
        public List<string> Paths { get; } = [];
        public List<string> Methods { get; } = [];
        public List<string?> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            Methods.Add(request.Method.Method);
            Bodies.Add(request.Content == null ? null : await request.Content.ReadAsStringAsync(ct));
            var (status, body) = _replies.Dequeue();
            return new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }
}
