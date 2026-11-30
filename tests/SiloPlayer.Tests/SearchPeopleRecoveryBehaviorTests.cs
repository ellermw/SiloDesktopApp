using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

public sealed class SearchPeopleRecoveryBehaviorTests
{
    [Fact]
    public async Task PeopleFailureShowsIndependentRetryAndRetryKeepsCatalogResults()
    {
        using var wire = new Wire(); var client = wire.Client();
        var vm = new SearchViewModel(new CatalogApi(client), new PeopleApi(client), new RequestsApi(client), new SettingsApi(client)) { Query = "Heat" };
        await vm.SearchCommand.ExecuteAsync(null);
        await Task.Delay(50);
        Assert.NotNull(vm.PeopleError);
        Assert.Single(vm.Results);
        wire.FailPeople = false;
        await vm.RetryPeopleAsync();
        Assert.Null(vm.PeopleError);
        Assert.Equal("person-1", Assert.Single(vm.PeopleResults).Id);
        Assert.Equal(1, wire.CatalogRequests);
    }

    [Fact]
    public async Task CatalogTimeoutShowsSearchFailure()
    {
        using var wire = new Wire { HangCatalog = true };
        using var http = new HttpClient(wire) { Timeout = TimeSpan.FromSeconds(1) };
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://search-timeout.invalid");
        var vm = new SearchViewModel(new CatalogApi(client), new PeopleApi(client),
            new RequestsApi(client), new SettingsApi(client)) { Query = "Heat" };

        await vm.SearchCommand.ExecuteAsync(null);

        Assert.True(vm.SearchFailed);
        Assert.NotNull(vm.ErrorMessage);
        Assert.False(vm.IsLoading);
    }

    [Fact]
    public async Task LanguageChangeDefersInFlightCatalogSearchUntilBack()
    {
        using var wire = new Wire { HangCatalog = true };
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://search-language.invalid");
        var vm = new SearchViewModel(new CatalogApi(client), new PeopleApi(client),
            new RequestsApi(client), new SettingsApi(client)) { Query = "Heat" };

        var search = vm.SearchCommand.ExecuteAsync(null);
        await wire.CatalogStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        client.LocalizedReads.NotifySettingChanged("catalog.metadata_language");
        await search.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(vm.ErrorMessage);
        Assert.False(vm.SearchFailed);
        Assert.False(vm.IsLoading);
        Assert.False(vm.LibraryResultsKnown);
        wire.HangCatalog = false;
        vm.CancelPendingSearch();
        await vm.ResumeRetainedSearchAsync();
        Assert.True(vm.LibraryResultsKnown);
        Assert.Single(vm.Results);
        Assert.Equal(2, wire.CatalogRequests);
    }

    [Fact]
    public async Task PeopleTimeoutShowsIndependentRetryAndKeepsCatalogResults()
    {
        using var wire = new Wire { HangPeople = true, FailPeople = false };
        using var http = new HttpClient(wire) { Timeout = TimeSpan.FromSeconds(1) };
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://people-timeout.invalid");
        var vm = new SearchViewModel(new CatalogApi(client), new PeopleApi(client),
            new RequestsApi(client), new SettingsApi(client)) { Query = "Heat" };
        var peopleFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SearchViewModel.IsPeopleSearching) && !vm.IsPeopleSearching)
                peopleFinished.TrySetResult();
        };

        await vm.SearchCommand.ExecuteAsync(null);
        await peopleFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(vm.PeopleError);
        Assert.Null(vm.ErrorMessage);
        Assert.Single(vm.Results);
        wire.HangPeople = false;
        await vm.RetryPeopleAsync();
        Assert.Null(vm.PeopleError);
        Assert.Equal("person-1", Assert.Single(vm.PeopleResults).Id);
        Assert.Equal(1, wire.CatalogRequests);
    }

    [Fact]
    public async Task CatalogMetadataRefreshTimeoutShowsFailureOnEmptySearch()
    {
        using var wire = new Wire { EmptyCatalog = true };
        using var http = new HttpClient(wire) { Timeout = TimeSpan.FromSeconds(1) };
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://search-refresh-timeout.invalid");
        var vm = new SearchViewModel(new CatalogApi(client), new PeopleApi(client),
            new RequestsApi(client), new SettingsApi(client)) { Query = "Heat" };
        await vm.SearchCommand.ExecuteAsync(null);
        Assert.True(vm.LibraryResultsKnown);
        Assert.Empty(vm.Results);

        wire.HangCatalog = true;
        Assert.False(await vm.RefreshCatalogMetadataAsync());

        Assert.NotNull(vm.ErrorMessage);
        Assert.True(vm.SearchFailed);
        Assert.False(vm.IsLoading);
    }

    private sealed class Wire : HttpMessageHandler
    {
        public bool HangCatalog { get; set; }
        public bool HangPeople { get; set; }
        public bool EmptyCatalog { get; init; }
        public TaskCompletionSource CatalogStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool FailPeople { get; set; } = true;
        public int CatalogRequests { get; private set; }
        public SiloApiClient Client() { var client = new SiloApiClient(new HttpClient(this)); client.SetBaseUrl("https://people-recovery.invalid"); return client; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var status = HttpStatusCode.OK;
            var body = "{\"requests_enabled\":false}";
            if (path == "/api/v2/catalog/search/capabilities") body = "{\"people_media_scope\":true}";
            if (path == "/api/v2/catalog")
            {
                CatalogRequests++;
                CatalogStarted.TrySetResult();
                if (HangCatalog) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                body = EmptyCatalog ? "{\"items\":[],\"page\":{\"has_more\":false}}"
                    : "{\"items\":[{\"content_id\":\"movie-1\",\"title\":\"Heat\"}],\"page\":{\"has_more\":false}}";
            }
            if (path == "/api/v2/catalog/people")
            {
                if (HangPeople) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                status = FailPeople ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
                body = FailPeople ? "{\"message\":\"Unavailable\"}" : "{\"items\":[{\"id\":\"person-1\",\"name\":\"Al Pacino\"}]}";
            }
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }
}
