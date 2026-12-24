using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

public sealed class PersonFilmographyPagingBehaviorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonAdvancingPageRetainsRowsAndStopsAutomaticRetry(bool repeats)
    {
        using var wire = new Wire { RepeatPage = repeats }; var vm = wire.Model();
        await vm.FilterCommand.ExecuteAsync("all");
        await vm.LoadMoreFilmographyCommand.ExecuteAsync(null);
        await vm.LoadMoreFilmographyCommand.ExecuteAsync(null);
        Assert.Equal(2, wire.Reads);
        Assert.Single(vm.Filmography);
        Assert.False(vm.FilmographyHasMore);
        Assert.NotNull(vm.ErrorMessage);
        wire.Exhausted = true;
        await vm.FilterCommand.ExecuteAsync("series");
        Assert.Null(vm.ErrorMessage);
        Assert.False(vm.FilmographyHasMore);
        vm.Cancel();
    }

    [Fact]
    public async Task LateContinuationCannotAppendUnderAnotherProfile()
    {
        using var wire = new Wire { HoldMore = true }; var vm = wire.Model();
        await vm.FilterCommand.ExecuteAsync("all");
        var pending = vm.LoadMoreFilmographyCommand.ExecuteAsync(null);
        try
        {
            await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            wire.Client!.SetProfile("other"); wire.Release.TrySetResult(); await pending;
            Assert.Single(vm.Filmography);
            Assert.Null(vm.ErrorMessage);
        }
        finally { wire.Release.TrySetResult(); await pending; vm.Cancel(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryKeepsTheBlockedContinuationWhenRetainedRefreshFails(bool inFlight)
    {
        using var wire = new Wire(); var vm = wire.Model();
        await vm.FilterCommand.ExecuteAsync("movie");
        wire.Fail = true;
        await vm.LoadMoreFilmographyCommand.ExecuteAsync(null);
        var held = Assert.Single(vm.Filmography);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = vm.RefreshInPlaceAsync(ct => gate.Task.WaitAsync(ct), () => 7);
        if (!inFlight)
        {
            gate.SetResult();
            Assert.Null(await refresh);
        }

        var reads = wire.Reads;
        var retry = vm.RetryFilmographyCommand.ExecuteAsync(null);
        if (inFlight)
        {
            Assert.False(retry.IsCompleted);
            gate.SetResult();
            Assert.Null(await refresh);
        }
        await retry;
        Assert.True(wire.Reads > reads);
        Assert.True(vm.FilmographyFailed);
        Assert.Equal("Some items couldn't be loaded.", vm.ErrorMessage);
        Assert.False(vm.FilmographyHasMore);
        Assert.Same(held, Assert.Single(vm.Filmography));
        reads = wire.Reads;
        await vm.LoadMoreFilmographyCommand.ExecuteAsync(null);
        Assert.Equal(reads, wire.Reads);
        vm.Cancel();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryAgainRereadsOnlyTheFailedFilmographyPage(bool later)
    {
        using var wire = new Wire { Fail = !later, SecondPage = true }; var vm = wire.Model();
        await vm.FilterCommand.ExecuteAsync("all");
        if (later) { wire.Fail = true; await vm.LoadMoreFilmographyCommand.ExecuteAsync(null); }
        Assert.True(vm.FilmographyFailed);
        Assert.Equal(later ? "Some items couldn't be loaded." : "Could not load catalog results.", vm.ErrorMessage);
        Assert.Equal(later ? 1 : 0, vm.Filmography.Count);

        wire.Fail = false;
        var reads = wire.Reads;
        await vm.RetryFilmographyCommand.ExecuteAsync(null);

        Assert.Equal(reads + 1, wire.Reads);
        Assert.Contains(later ? "seek=1" : "seek=0", wire.LastQuery);
        Assert.Equal(later ? new[] { "first", "second" } : new[] { "first" }, vm.Filmography.Select(item => item.ContentId));
        Assert.Null(vm.ErrorMessage);
        Assert.False(vm.FilmographyFailed);
        vm.Cancel();
    }

    private sealed class Wire : HttpMessageHandler
    {
        internal bool RepeatPage, Exhausted, HoldMore, Fail, SecondPage;
        internal string LastQuery = "";
        internal int Reads;
        internal SiloApiClient? Client;
        internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private HttpClient? _http;
        internal PersonDetailViewModel Model()
        {
            _http = new HttpClient(this, false); Client = new(_http); Client.SetBaseUrl("https://person-paging.invalid"); Client.SetProfile("original");
            return new(new PeopleApi(Client), new CatalogApi(Client), Client) { Person = new Person { Id = "fixture", Name = "Fixture" } };
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host != "person-paging.invalid") throw new InvalidOperationException("External fixture request.");
            Reads++; var more = !request.RequestUri.Query.Contains("seek=0");
            LastQuery = request.RequestUri.Query;
            if (Fail) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"message\":\"fixture unavailable\"}") };
            if (more && SecondPage) return new(HttpStatusCode.OK) { Content = new StringContent("{\"items\":[{\"content_id\":\"second\",\"title\":\"Second\"}],\"total\":3}") };
            if (more && HoldMore) { Started.TrySetResult(); await Release.Task.WaitAsync(ct); }
            var items = more ? HoldMore ? "[{\"content_id\":\"later\",\"title\":\"Late\"}]" : RepeatPage ? "[{\"content_id\":\"first\",\"title\":\"First\"}]" : "[]" : "[{\"content_id\":\"first\",\"title\":\"First\"}]";
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"items\":" + items + ",\"total\":" + (Exhausted ? 1 : 3) + "}") };
        }
        protected override void Dispose(bool disposing) { if (disposing) { Release.TrySetResult(); _http?.Dispose(); } base.Dispose(disposing); }
    }
}
