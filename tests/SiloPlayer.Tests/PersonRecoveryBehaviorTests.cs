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
        public bool Photo;
        public PersonDetailViewModel Model() => Model(out _);
        public PersonDetailViewModel Model(out SiloApiClient api)
        {
            api = new SiloApiClient(new HttpClient(this)); api.SetBaseUrl("https://person-recovery.invalid");
            return new(new PeopleApi(api), new CatalogApi(api), api);
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var person = request.RequestUri!.AbsolutePath.StartsWith("/api/v2/catalog/people/");
            if (person) PersonReads++;
            var status = person ? PersonStatus : FilmographyStatus;
            var body = status != HttpStatusCode.OK ? "{\"message\":\"Fixture unavailable\"}" : person
                ? "{\"id\":\"person-fixture\",\"photo_url\":" + (Photo ? "\"https://person-recovery.invalid/p.jpg\"" : "null") + ",\"name\":\"Fixture person\",\"bio\":\"Complete biography\",\"birth_date\":\"1980-01-01\",\"birthplace\":\"Fixture\"}"
                : "{\"items\":[],\"page\":{\"has_more\":false}}";
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
