using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

/// <summary>One search per history entry: what Back restores, what a new search starts with, and when a request is already on screen.</summary>
public sealed class SearchVisitTests
{
    [Fact]
    public void ARequestIsOnScreenOnlyWhileItsQueryIsTheOneInTheBox()
    {
        var visit = new SearchVisit("heat", "heat");
        Assert.True(visit.Shows(new("heat", " heat ")));
        Assert.False(visit.Shows(new("heat", "heat") { FromQuickSearch = true }));
        visit.Query = "bar ";
        Assert.False(visit.Shows(new("heat", "heat")));
        Assert.True(visit.Shows(new("bar", "bar")));
        // Search in the sidebar asks for the empty page.
        Assert.False(visit.Shows(new(null, null)));
        Assert.True(new SearchVisit(null, null).Shows(new(null, null)));
    }

    [Fact]
    public void TheSameQueryForAnotherKindOrLibraryIsAnotherSearch()
    {
        var visit = new SearchVisit(null, "heat", "movie", 3);
        Assert.True(visit.Shows(new(null, "heat", "movie", 3)));
        Assert.False(visit.Shows(new(null, "heat", "series", 3)));
        Assert.False(visit.Shows(new(null, "heat", "movie")));
    }

    [Theory]
    [InlineData(SearchResultsView.Library, true, false, false, 60, 900, 0, true)]
    [InlineData(SearchResultsView.Library, true, false, false, 60, 900, 24, true)]
    // Once it scrolls, scrolling reads the next titles.
    [InlineData(SearchResultsView.Library, true, false, false, 60, 900, 25, false)]
    [InlineData(SearchResultsView.Overview, true, false, false, 60, 900, 0, false)]
    [InlineData(SearchResultsView.Library, false, false, false, 60, 900, 0, false)]
    [InlineData(SearchResultsView.Library, true, true, false, 60, 900, 0, false)]
    // A failed read waits for Retry.
    [InlineData(SearchResultsView.Library, true, false, true, 60, 900, 0, false)]
    [InlineData(SearchResultsView.Library, true, false, false, 0, 900, 0, false)]
    // Not laid out yet.
    [InlineData(SearchResultsView.Library, true, false, false, 60, 0, 0, false)]
    public void ALibraryPageWithNothingToScrollReadsOn(SearchResultsView view, bool more, bool loading, bool failed, int titles, double viewport, double scrollable, bool expected)
        => Assert.Equal(expected, SearchResultsPresentation.LibraryPageNeedsMore(view, more, loading, failed, titles, viewport, scrollable));

    [Theory]
    [InlineData(true, false, 0, true)]
    // People or box sets alone must not pass for the whole answer.
    [InlineData(true, false, 3, true)]
    [InlineData(false, true, 0, true)]
    [InlineData(false, true, 3, false)]
    [InlineData(false, false, 0, false)]
    public void ThePreviewSaysWhenItsTitlesFailed(bool titlesFailed, bool peopleFailed, int results, bool expected)
        => Assert.Equal(expected, SearchResultsPresentation.PreviewFailed(titlesFailed, peopleFailed, results));

    [Fact]
    public async Task ANewSearchDropsTheLastOnesFiltersAndReturnsToTheSavedScope()
    {
        using var wire = new Wire { Scope = "all" }; var vm = wire.Model();
        await vm.LoadMediaScopeAsync();
        await vm.SetMediaTypeAsync("movie", remember: false);
        vm.SortField = "title"; vm.SortOrder = "asc"; vm.RelevanceChosen = true; vm.Genre = "Drama"; vm.Country = "US";
        vm.AdvancedQuery.Match = "any";
        vm.AdvancedQuery.Groups.Add(new() { Rules = [new() { Field = "genre", Op = "is", Value = "Crime" }] });

        vm.ResetFilters();

        Assert.Equal("all", vm.MediaScope); Assert.Null(vm.MediaType);
        Assert.True(vm.SortsByRelevance);
        Assert.Equal(("desc", false), (vm.SortOrder, vm.RelevanceChosen));
        Assert.Null(vm.Genre); Assert.Null(vm.Country);
        Assert.Empty(vm.AdvancedQuery.Groups);
        Assert.Equal("all", vm.AdvancedQuery.Match);
        Assert.Null(vm.AdvancedQuery.MediaScope);

        vm.Query = "Fixture"; await vm.SearchCommand.ExecuteAsync(null);
        var sent = wire.LastCatalog();
        Assert.DoesNotContain("sort=", sent); Assert.DoesNotContain("type=", sent); Assert.DoesNotContain("groups=", sent); Assert.DoesNotContain("genre=", sent);
    }

    [Fact]
    public async Task ASearchesFiltersComeBackAsTheyWereWithoutSearching()
    {
        using var wire = new Wire(); var vm = wire.Model();
        await vm.LoadMediaScopeAsync();
        await vm.SetMediaTypeAsync("series", remember: false);
        vm.SortField = "title"; vm.SortOrder = "asc";
        vm.AdvancedQuery.Groups.Add(new() { Rules = [new() { Field = "genre", Op = "is", Value = "Crime" }] });
        var kept = vm.CaptureFilters();
        // Later edits belong to the next search, not to the one that was left.
        vm.AdvancedQuery.Groups[0].Rules.Clear();
        vm.ResetFilters();
        vm.Query = "Fixture";

        vm.ApplyFilters(kept);

        Assert.Equal(("video", "series", "title", "asc"), (vm.MediaScope, vm.MediaType, vm.SortField, vm.SortOrder));
        Assert.Equal("genre", Assert.Single(Assert.Single(vm.AdvancedQuery.Groups).Rules).Field);
        Assert.Equal("series", vm.AdvancedQuery.MediaScope);
        Assert.Equal(0, wire.CatalogReads());
        // The kept copy survives edits to the restored search.
        vm.AdvancedQuery.Groups[0].Rules.Clear();
        Assert.Single(kept.Query.Groups[0].Rules);
    }

    [Fact]
    public async Task UnfinishedRulesAreNotSentAfterRestoringFilters()
    {
        using var wire = new Wire(); var vm = wire.Model();
        vm.AdvancedQuery.Groups.Add(new() { Rules = [new() { Field = "genre", Op = "is", Value = "" }] });
        var kept = vm.CaptureFilters();
        vm.ResetFilters();
        vm.ApplyFilters(kept);
        Assert.Empty(QueryEditing.PopulatedGroups(vm.AdvancedQuery));
        vm.Query = "Fixture";
        await vm.SearchCommand.ExecuteAsync(null);
        Assert.DoesNotContain("groups=", wire.LastCatalog());
    }

    [Fact]
    public async Task LeavingDuringTypingDoesNotKeepThePreviousQuerysFailure()
    {
        using var wire = new Wire(); var vm = wire.Model();
        vm.Query = "old"; vm.ErrorMessage = "failed"; vm.SearchFailed = true;
        vm.Query = "edited";
        vm.CancelPendingSearch(retainingResults: true);
        vm.BeginSearchVisit();
        await vm.ResumeRetainedSearchAsync();
        Assert.Contains("q=edited", wire.LastCatalog());
        Assert.True(vm.LibraryResultsKnown);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task OnlyAScopeTheViewerPicksIsSaved()
    {
        using var wire = new Wire(); var vm = wire.Model();
        await vm.LoadMediaScopeAsync();
        await vm.SetMediaTypeAsync("audiobook", remember: false);
        Assert.Equal(0, wire.ScopeWrites());
        vm.ResetFilters();
        Assert.Equal("video", vm.MediaScope);

        await vm.SetMediaScopeAsync("audiobook");
        for (var i = 0; i < 100 && wire.ScopeWrites() == 0; i++) await Task.Delay(20);
        Assert.Equal(1, wire.ScopeWrites());
        vm.ResetFilters();
        Assert.Equal(("audiobook", "audiobook"), (vm.MediaScope, vm.MediaType));
    }

    private sealed class Wire : HttpMessageHandler
    {
        public string Scope = "video";
        private readonly List<(HttpMethod Method, string Path)> _requests = [];

        public SearchViewModel Model()
        {
            var api = new SiloApiClient(new HttpClient(this)); api.SetBaseUrl("https://search-visit.invalid");
            return new(new CatalogApi(api), new PeopleApi(api), new RequestsApi(api), new SettingsApi(api));
        }

        private List<(HttpMethod Method, string Path)> Sent() { lock (_requests) return [.. _requests]; }
        public string LastCatalog() => Sent().Last(request => request.Path.StartsWith("/api/v2/catalog?")).Path;
        public int CatalogReads() => Sent().Count(request => request.Path.StartsWith("/api/v2/catalog?"));
        public int ScopeWrites() => Sent().Count(request => request.Method != HttpMethod.Get && request.Path.Contains("media_scope"));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            lock (_requests) _requests.Add((request.Method, path));
            var body = path.Contains("media_scope") && path.Contains("/settings/") ? "{\"key\":\"search.media_scope\",\"value\":\"" + Scope + "\"}"
                : path.StartsWith("/api/v2/requests/status") ? "{\"requests_enabled\":false}"
                : "{\"items\":[],\"page\":{\"has_more\":false}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
