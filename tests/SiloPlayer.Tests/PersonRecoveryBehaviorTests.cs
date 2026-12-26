using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

public sealed class PersonRecoveryBehaviorTests
{
    [Fact]
    public async Task MissingViewReadOutranksCachedPersonAndClearsOldFilmography()
    {
        using var wire = new Wire { PersonStatus = HttpStatusCode.NotFound }; var vm = wire.Model();
        vm.Person = new Person { Id = "person-fixture", Name = "Cached person" };
        vm.Filmography.Add(new() { ContentId = "stale-film" });
        await vm.LoadCommand.ExecuteAsync("person-fixture");
        Assert.Null(vm.Person); Assert.Empty(vm.Filmography);
        Assert.Equal(SiloPlayer.Core.Services.DetailFailureKind.NotFound, vm.Failure);
        foreach (var language in new[] { "de", "ar", "ja" })
        {
            using var locale = SiloPlayer.Core.Localization.AppStrings.UseForCurrentFlow(new SiloPlayer.Core.Localization.LocaleService().Create(
                SiloPlayer.Core.Localization.AppLocaleResolution.Resolve(language, [], "en-US")));
            vm.RefreshLocalization();
            Assert.Equal(SiloPlayer.Core.Localization.AppStrings.Get("web.person.notFoundTitle"), vm.ErrorMessage);
            Assert.Equal(SiloPlayer.Core.Services.DetailFailureKind.NotFound, vm.Failure);
        }
        vm.Cancel();
    }

    [Fact]
    public async Task FilmographyFailureDoesNotTurnSuccessfulPersonReadIntoMissingPerson()
    {
        using var wire = new Wire { FilmographyStatus = HttpStatusCode.NotFound }; var vm = wire.Model();
        await vm.LoadCommand.ExecuteAsync("person-fixture");
        Assert.Equal("Fixture person", vm.Person?.Name);
        Assert.NotNull(vm.ErrorMessage); Assert.NotEqual(SiloPlayer.Core.Services.DetailFailureKind.NotFound, vm.Failure);
        Assert.False(vm.IsLoading); vm.Cancel();
    }

    [Fact]
    public async Task TryingTheFilmographyAgainKeepsThePersonThroughAnotherNotFound()
    {
        // Complete metadata: the first load then has no queued refresh of its own to read the person again.
        using var wire = new Wire { FilmographyStatus = HttpStatusCode.NotFound, Photo = true }; var vm = wire.Model();
        await vm.LoadCommand.ExecuteAsync("person-fixture");
        await vm.RetryFilmographyCommand.ExecuteAsync(null);
        Assert.Equal("Fixture person", vm.Person?.Name);
        Assert.True(vm.FilmographyFailed); Assert.NotNull(vm.ErrorMessage);
        wire.FilmographyStatus = HttpStatusCode.OK;
        await vm.RetryFilmographyCommand.ExecuteAsync(null);
        Assert.Equal("Fixture person", vm.Person?.Name);
        Assert.Null(vm.ErrorMessage); Assert.True(vm.FilmographyWindowLoaded);
        Assert.Equal(1, wire.PersonReads);
        vm.Cancel();
    }

    [Fact]
    public async Task FailedAutomaticRefreshDoesNotReplaceFirstFilmographyFailure()
    {
        using var wire = new Wire { FilmographyStatus = HttpStatusCode.ServiceUnavailable, RefreshResponse = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var vm = wire.Model();
        var load = vm.LoadCommand.ExecuteAsync("person-fixture");
        await wire.RefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        wire.RefreshResponse.SetResult(new(HttpStatusCode.ServiceUnavailable));
        await load;
        Assert.True(vm.FilmographyFailed);
        Assert.Equal("Could not load catalog results.", vm.ErrorMessage);
        vm.Cancel();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticRefreshFailureLeavesTheFailedContinuationRetryable(bool metadataLast)
    {
        using var wire = new Wire { Paged = true, RefreshResponse = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var vm = wire.Model();
        var load = vm.LoadCommand.ExecuteAsync("person-fixture");
        await wire.RefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        // An open page also reads its person again after 3 s (official observePersonRefresh), which publishes a new
        // instance. A busy suite can hold this test that long, so that read is stopped: it is not what is under test.
        typeof(PersonDetailViewModel).GetMethod("CancelRefresh", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.Invoke(vm, null);
        await vm.FilterCommand.ExecuteAsync("movie");
        var person = vm.Person;
        var held = Assert.Single(vm.Filmography);
        if (!metadataLast)
        {
            wire.RefreshResponse.SetResult(new(HttpStatusCode.ServiceUnavailable));
            await load;
        }
        wire.FilmographyStatus = HttpStatusCode.ServiceUnavailable;
        await vm.LoadMoreFilmographyCommand.ExecuteAsync(null);
        if (metadataLast)
        {
            wire.RefreshResponse.SetResult(new(HttpStatusCode.ServiceUnavailable));
            await load;
        }
        Assert.True(vm.FilmographyFailed);
        Assert.Equal("Some items couldn't be loaded.", vm.ErrorMessage);
        wire.FilmographyStatus = HttpStatusCode.OK;
        await vm.RetryFilmographyCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
        Assert.Same(person, vm.Person);
        Assert.Equal(1, wire.PersonReads);
        Assert.Equal("movie", vm.SelectedTypeFilter);
        Assert.Same(held, vm.Filmography[0]);
        Assert.Equal("second", vm.Filmography[1].ContentId);
        vm.Cancel();
    }

    [Fact]
    public async Task TemporaryPersonReadFailureKeepsCachedPersonAndRetryRecovers()
    {
        using var wire = new Wire { PersonStatus = HttpStatusCode.ServiceUnavailable }; var vm = wire.Model();
        var cached = new Person { Id = "person-fixture", Name = "Cached person" }; vm.Person = cached;
        await vm.LoadCommand.ExecuteAsync("person-fixture"); Assert.Same(cached, vm.Person); Assert.NotNull(vm.ErrorMessage);
        wire.PersonStatus = HttpStatusCode.OK; await vm.LoadCommand.ExecuteAsync("person-fixture");
        Assert.Equal("Fixture person", vm.Person?.Name); Assert.Null(vm.ErrorMessage); vm.Cancel();
    }

    [Fact]
    public async Task TemporaryPersonReadFailureDoesNotRestoreAnotherProfilesPerson()
    {
        using var wire = new Wire { PersonStatus = HttpStatusCode.ServiceUnavailable }; var vm = wire.Model(out var api);
        api.SetProfile("first-profile");
        vm.Person = new Person { Id = "person-fixture", Name = "Cached person" };
        api.SetProfile("second-profile");

        await vm.LoadCommand.ExecuteAsync("person-fixture");

        Assert.Null(vm.Person); Assert.NotNull(vm.ErrorMessage);
        vm.Cancel();
    }

    private sealed class Wire : HttpMessageHandler
    {
        public HttpStatusCode PersonStatus = HttpStatusCode.OK;
        public HttpStatusCode FilmographyStatus = HttpStatusCode.OK;
        public int PersonReads;
        public bool Photo, Paged;
        public TaskCompletionSource RefreshStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpResponseMessage>? RefreshResponse;
        public PersonDetailViewModel Model() => Model(out _);
        public PersonDetailViewModel Model(out SiloApiClient api)
        {
            api = new SiloApiClient(new HttpClient(this)); api.SetBaseUrl("https://person-recovery.invalid");
            return new(new PeopleApi(api), new CatalogApi(api), api);
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var person = request.RequestUri!.AbsolutePath.StartsWith("/api/v2/catalog/people/");
            if (person && request.Method == HttpMethod.Post && RefreshResponse is not null)
            {
                RefreshStarted.TrySetResult();
                return RefreshResponse.Task.WaitAsync(ct);
            }
            if (person) PersonReads++;
            var status = person ? PersonStatus : FilmographyStatus;
            var body = status != HttpStatusCode.OK ? "{\"message\":\"Fixture unavailable\"}" : person
                ? "{\"id\":\"person-fixture\",\"photo_url\":" + (Photo ? "\"https://person-recovery.invalid/p.jpg\"" : "null") + ",\"name\":\"Fixture person\",\"bio\":\"Complete biography\",\"birth_date\":\"1980-01-01\",\"birthplace\":\"Fixture\"}"
                : !Paged ? "{\"items\":[],\"page\":{\"has_more\":false}}"
                : request.RequestUri.Query.Contains("seek=0") ? "{\"items\":[{\"content_id\":\"first\"}],\"total\":2}"
                : "{\"items\":[{\"content_id\":\"second\"}],\"total\":2}";
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
