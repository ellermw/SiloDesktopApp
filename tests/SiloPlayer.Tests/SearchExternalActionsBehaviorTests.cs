using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

public sealed class SearchExternalActionsBehaviorTests
{
    [Fact]
    public async Task SeriesRequestFromSearchSubmitsWholeSeriesAndUpdatesCardAfterSuccess()
    {
        using var wire = new Wire(); var vm = wire.Model(); await vm.SetOutsidePageAsync(1);
        var title = Assert.Single(vm.OutsideLibraryResults);
        await vm.RequestOutsideTitleAsync(title);
        Assert.Equal(1, wire.RequestWrites);
        using var body = JsonDocument.Parse(wire.RequestBody!);
        Assert.Equal("series", body.RootElement.GetProperty("media_type").GetString());
        Assert.Equal(7, body.RootElement.GetProperty("tmdb_id").GetInt32());
        Assert.False(body.RootElement.TryGetProperty("season_numbers", out _));
        Assert.False(title.Request.Requestable);
        Assert.Equal("fixture-created", title.Request.RequestId);
    }

    [Fact]
    public async Task WatchlistCapabilityGatesActionAndSavedTitleIsDeletedInsteadOfAdded()
    {
        using var wire = new Wire(); var vm = wire.Model();
        Assert.False(vm.OutsideWatchlistTitlesSupported);
        await vm.SetOutsidePageAsync(1);
        Assert.True(vm.OutsideWatchlistTitlesSupported);
        vm.CancelPendingSearch(retainingResults: true);
        await vm.RefreshRetainedOutsideAsync();
        Assert.True(vm.OutsideWatchlistTitlesSupported);
        var title = Assert.Single(vm.OutsideLibraryResults);
        await vm.ToggleOutsideWatchlistAsync(title);
        Assert.Equal("DELETE /api/v2/watchlist/titles/series/7", Assert.Single(wire.BookmarkWrites));
        Assert.False(title.InWatchlist);
        wire.WatchlistSupported = false; await vm.SetOutsidePageAsync(1);
        Assert.False(vm.OutsideWatchlistTitlesSupported);
        await vm.ToggleOutsideWatchlistAsync(Assert.Single(vm.OutsideLibraryResults));
        Assert.Single(wire.BookmarkWrites);
    }

    [Fact]
    public async Task BackReloadsRetainedCardsAfterADetailPageBookmarkChange()
    {
        using var wire = new Wire(); var vm = wire.Model();
        await vm.SetOutsidePageAsync(1);
        Assert.True(Assert.Single(vm.OutsideLibraryResults).InWatchlist);
        vm.CancelPendingSearch(retainingResults: true);
        await wire.Requests.RemoveWatchlistTitleAsync("series", 7);
        await vm.RefreshRetainedOutsideAsync();
        var refreshed = Assert.Single(vm.OutsideLibraryResults);
        Assert.False(refreshed.InWatchlist);
        await vm.ToggleOutsideWatchlistAsync(refreshed);
        Assert.Equal("PUT /api/v2/watchlist/titles/series/7", wire.BookmarkWrites.Last());
    }

    [Fact]
    public async Task FailedBookmarkRefreshKeepsPageOneAndRetriesOnNextBack()
    {
        using var wire = new Wire(); var vm = wire.Model();
        await vm.SetOutsidePageAsync(1);
        var retained = Assert.Single(vm.OutsideLibraryResults);
        vm.CancelPendingSearch(retainingResults: true);
        await wire.Requests.RemoveWatchlistTitleAsync("series", 7);
        wire.FailSearch = true;
        await vm.RefreshRetainedOutsideAsync();
        Assert.True(wire.SearchFailed);
        Assert.Null(vm.OutsideError);
        Assert.True(vm.OutsideSettled && vm.HasRequestResults && !vm.IsOutsideLoading);
        Assert.Same(retained, Assert.Single(vm.OutsideLibraryResults));

        vm.CancelPendingSearch(retainingResults: true);
        wire.FailSearch = false;
        await vm.RefreshRetainedOutsideAsync();
        Assert.False(Assert.Single(vm.OutsideLibraryResults).InWatchlist);
    }

    [Fact]
    public async Task RejectedRequestPreservesRequestableStateAndAllowsRetry()
    {
        using var wire = new Wire { RejectRequest = true }; var vm = wire.Model(); await vm.SetOutsidePageAsync(1);
        var title = Assert.Single(vm.OutsideLibraryResults);
        await Assert.ThrowsAsync<ApiException>(() => vm.RequestOutsideTitleAsync(title));
        Assert.True(title.Request.Requestable);
        Assert.True(string.IsNullOrEmpty(title.Request.RequestId));
        wire.RejectRequest = false; await vm.RequestOutsideTitleAsync(title);
        Assert.Equal(2, wire.RequestWrites);
        Assert.False(title.Request.Requestable);
    }

    private sealed class Wire : HttpMessageHandler
    {
        public bool WatchlistSupported = true;
        public bool RejectRequest;
        public bool FailSearch, SearchFailed;
        public int RequestWrites;
        public string? RequestBody;
        public List<string> BookmarkWrites { get; } = [];
        public RequestsApi Requests { get; private set; } = null!;
        public SearchViewModel Model()
        {
            var api = new SiloApiClient(new HttpClient(this)); api.SetBaseUrl("https://search-actions.invalid");
            Requests = new RequestsApi(api);
            return new(new CatalogApi(api), new PeopleApi(api), Requests, new SettingsApi(api)) { Query = "Fixture" };
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var status = HttpStatusCode.OK; var body = "{}";
            if (path == "/api/v2/requests/status") body = $"{{\"requests_enabled\":true,\"watchlist_titles_supported\":{WatchlistSupported.ToString().ToLowerInvariant()}}}";
            else if (path == "/api/v2/requests/search" && FailSearch) { SearchFailed = true; status = HttpStatusCode.BadGateway; }
            else if (path.StartsWith("/api/v2/requests/search")) body = JsonSerializer.Serialize(new
            {
                page = 1, total_pages = 1, results = new[] { new { tmdb_id = 7, media_type = "series", title = "Fixture series",
                    in_watchlist = BookmarkWrites.LastOrDefault()?.StartsWith("DELETE") != true, request = new { requestable = true } } }
            });
            else if (path == "/api/v2/requests" && request.Method == HttpMethod.Post)
            {
                RequestWrites++; RequestBody = await request.Content!.ReadAsStringAsync(ct);
                status = RejectRequest ? HttpStatusCode.Conflict : HttpStatusCode.Created;
                body = RejectRequest ? "{\"message\":\"Fixture rejected\"}" : "{\"id\":\"fixture-created\",\"status\":\"pending\"}";
            }
            else if (path.StartsWith("/api/v2/watchlist/titles/")) BookmarkWrites.Add($"{request.Method} {path}");
            return new(status) { Content = new StringContent(body) };
        }
    }
}
