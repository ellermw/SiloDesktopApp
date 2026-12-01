using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

public sealed class CollectionPageLoadingBehaviorTests
{
    [Fact]
    public async Task FailedServerRefreshRetainsPreviouslyLoadedCards()
    {
        using var wire = new Wire(); var client = wire.Client();
        var vm = new CollectionsViewModel(new CollectionsApi(client), new CatalogApi(client), requestClient: client);
        await vm.LoadCollectionsCommand.ExecuteAsync(null);
        Assert.Single(vm.ServerLibraries);
        wire.FailServer = true;
        await vm.LoadCollectionsCommand.ExecuteAsync(null);
        Assert.Single(vm.ServerLibraries);
        Assert.False(vm.IsLoadingServerCollections);
    }

    [Fact]
    public async Task LateServerResponseFromPreviousProfileCannotPopulateCurrentPage()
    {
        using var wire = new Wire { HoldServer = true }; var client = wire.Client(); client.SetProfile("old");
        var vm = new CollectionsViewModel(new CollectionsApi(client), new CatalogApi(client), requestClient: client);
        var load = vm.LoadCollectionsCommand.ExecuteAsync(null);
        await wire.ServerStarted.Task;
        client.SetProfile("current");
        wire.Server.SetResult(Wire.Success(Wire.ServerBody));
        await load;
        Assert.Empty(vm.ServerLibraries);
    }

    [Fact]
    public async Task ReturningAndRenamingReadPersonalCollectionsWithoutRebuildingTheServerWall()
    {
        using var wire = new Wire();
        var client = wire.Client();
        var vm = new CollectionsViewModel(new CollectionsApi(client), new CatalogApi(client), requestClient: client);
        await vm.LoadCollectionsOnVisitAsync();
        var serverLibrary = Assert.Single(vm.ServerLibraries);
        await vm.LoadCollectionsOnVisitAsync();
        Assert.True(await vm.RenameGroupAsync(new() { Id = "group", Name = "Before" }, "After"));

        Assert.Equal(1, wire.ServerRequests);
        Assert.Equal(3, wire.PersonalRequests);
        Assert.Same(serverLibrary, Assert.Single(vm.ServerLibraries));
    }

    [Fact]
    public async Task ReturningAfterDeletingAnIncludedCollectionElsewhereRefreshesTheServerWall()
    {
        using var wire = new Wire { IncludePersonalCollection = true };
        var client = wire.Client();
        var api = new CollectionsApi(client);
        var vm = new CollectionsViewModel(api, new CatalogApi(client), requestClient: client);
        await vm.LoadCollectionsOnVisitAsync();
        Assert.Equal("one", Assert.Single(vm.Collections).Id);
        Assert.Equal("one", Assert.Single(vm.GetServerCollectionCards()).Collection.Id);

        await vm.LoadCollectionsOnVisitAsync();
        Assert.Equal(1, wire.ServerRequests);

        await api.DeleteCollectionAsync("one"); // The browse and editor routes write directly through the API.
        await vm.LoadCollectionsOnVisitAsync();

        Assert.Empty(vm.Collections);
        Assert.Empty(vm.GetServerCollectionCards());
        Assert.Equal(0, Assert.Single(vm.ServerLibraries).TotalCount);
        Assert.Equal(2, wire.ServerRequests);
    }

    [Fact]
    public async Task ReturningAfterRemovingAnItemRefreshesTheServerCardCountAndPoster()
    {
        using var wire = new Wire { IncludePersonalCollection = true };
        var client = wire.Client();
        var api = new CollectionsApi(client);
        var vm = new CollectionsViewModel(api, new CatalogApi(client), requestClient: client);
        await vm.LoadCollectionsOnVisitAsync();
        var original = Assert.Single(vm.GetServerCollectionCards()).Collection;
        Assert.Equal(1, original.ItemCount);
        Assert.Equal("/poster-movie.png", original.PosterUrl);
        await vm.LoadCollectionsOnVisitAsync();
        Assert.Equal(1, wire.ServerRequests);

        await api.RemoveCollectionItemAsync("one", "movie");
        await vm.LoadCollectionsOnVisitAsync();

        Assert.Equal(2, wire.ServerRequests);
        var card = Assert.Single(vm.GetServerCollectionCards()).Collection;
        Assert.Equal(0, card.ItemCount);
        Assert.Equal("/poster-empty.png", card.PosterUrl);
    }

    [Fact]
    public async Task ReturningAfterAnAdminCollectionWriteRefreshesTheServerWallButPreviewDoesNot()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var serverRequests = 0;
        kit.Http.Respond = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v2/collections/server")
            {
                serverRequests++;
                return Task.FromResult(AdminMonitorKit.Json(Wire.ServerBody));
            }
            if (path == "/api/v2/admin/collections/one/items/movie" && request.Method == HttpMethod.Put)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            return Task.FromResult(AdminMonitorKit.Json("""{"items":[],"total":0}"""));
        };
        var admin = new AdminCollectionsApi(kit.Client);
        var vm = new CollectionsViewModel(new CollectionsApi(kit.Client), new CatalogApi(kit.Client), requestClient: kit.Client);
        await vm.LoadCollectionsOnVisitAsync();
        var original = Assert.Single(vm.ServerLibraries);
        await admin.PreviewAsync(lease, new());
        await admin.ApplyBundleAsync(lease, "starter", ["1"], preview: true, replace: false);
        await vm.LoadCollectionsOnVisitAsync();
        Assert.Equal(1, serverRequests);
        Assert.Same(original, Assert.Single(vm.ServerLibraries));

        await admin.MembershipAsync(lease, "one", "movie", add: true);
        await vm.LoadCollectionsOnVisitAsync();

        Assert.Equal(2, serverRequests);
        Assert.NotSame(original, Assert.Single(vm.ServerLibraries));
    }

    [Fact]
    public async Task AWriteDuringLoadAwaitsANewerPersonalCollectionRead()
    {
        using var wire = new Wire { HoldPersonal = true };
        var client = wire.Client();
        var vm = new CollectionsViewModel(new CollectionsApi(client), new CatalogApi(client), requestClient: client);
        var initial = vm.LoadCollectionsCommand.ExecuteAsync(null);
        await wire.PersonalStarted.Task;
        var create = vm.CreateGroupAsync("New group");
        await wire.Created.Task;
        Assert.False(create.IsCompleted);
        wire.Personal.SetResult(Wire.Success("""{"items":[],"groups":[]}"""));

        Assert.True(await create);
        await initial;
        Assert.Equal("New group", Assert.Single(vm.Groups).Name);
        Assert.Equal(2, wire.PersonalRequests);
        Assert.Equal(1, wire.ServerRequests);
    }

    [Fact]
    public async Task LanguageChangeDefersBothCollectionReadsWithoutErrors()
    {
        using var wire = new Wire { HangCollectionReads = true }; var client = wire.Client();
        var vm = new CollectionsViewModel(new CollectionsApi(client), new CatalogApi(client), requestClient: client);
        var load = vm.LoadCollectionsCommand.ExecuteAsync(null);
        await Task.WhenAll(wire.PersonalStarted.Task, wire.ServerStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));
        client.LocalizedReads.NotifySettingChanged("catalog.metadata_language");
        await load.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(vm.ErrorMessage);
        Assert.Null(vm.ServerCollectionsErrorMessage);
        Assert.False(vm.PersonalLoaded);
        Assert.False(vm.ServerLoaded);
        Assert.False(vm.IsLoading);
        Assert.False(vm.IsLoadingServerCollections);

        wire.HangCollectionReads = false;
        await vm.LoadCollectionsCommand.ExecuteAsync(null);
        Assert.True(vm.PersonalLoaded);
        Assert.True(vm.ServerLoaded);
        Assert.Single(vm.ServerLibraries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MountedCollectionsRefreshDoesNotWaitForRetiredServerRead(bool queueWrite)
    {
        using var wire = new Wire { HoldServer = true, HoldCapabilities = true }; var client = wire.Client();
        var vm = new CollectionsViewModel(new CollectionsApi(client), new CatalogApi(client), requestClient: client);
        var firstLoad = vm.LoadCollectionsCommand.ExecuteAsync(null);
        try
        {
            await wire.ServerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var write = queueWrite ? vm.CreateGroupAsync("New group") : null;
            if (write != null)
            {
                await wire.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(write.IsCompleted);
            }
            wire.HoldServer = false;
            wire.HoldCapabilities = false;
            client.LocalizedReads.NotifySettingChanged("catalog.metadata_language");

            // The mounted page dispatches the replacement while the old request is still held.
            await vm.RefreshLocalizedCollectionsAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await vm.RefreshLocalizedCollectionsAsync();
            Assert.True(vm.PersonalLoaded);
            Assert.True(vm.ServerLoaded);
            if (write != null)
            {
                Assert.True(await write.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal("New group", Assert.Single(vm.Groups).Name);
            }
        }
        finally
        {
            wire.Server.TrySetResult(Wire.Success("{\"libraries\":[]}"));
            wire.Capabilities.TrySetResult(Wire.Success("{\"item_reorder\":false}"));
            await firstLoad.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Single(vm.ServerLibraries);
        Assert.Null(vm.ErrorMessage);
        Assert.Null(vm.ServerCollectionsErrorMessage);
        Assert.False(vm.IsLoading);
        Assert.False(vm.IsLoadingServerCollections);
        Assert.True(vm.Capabilities?.ItemReorder == true);
        Assert.Equal(2, wire.PersonalRequests);
        Assert.Equal(2, wire.ServerRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LanguageChangeRefreshesAFreshServerWall(bool mounted)
    {
        using var wire = new Wire();
        var client = wire.Client();
        var vm = new CollectionsViewModel(new CollectionsApi(client), new CatalogApi(client), requestClient: client);
        await vm.LoadCollectionsOnVisitAsync();
        var original = Assert.Single(vm.ServerLibraries);

        client.LocalizedReads.NotifySettingChanged("catalog.metadata_language");
        await (mounted ? vm.RefreshLocalizedCollectionsAsync() : vm.LoadCollectionsOnVisitAsync());
        var refreshed = Assert.Single(vm.ServerLibraries);
        Assert.NotSame(original, refreshed);

        await vm.LoadCollectionsOnVisitAsync();
        Assert.Same(refreshed, Assert.Single(vm.ServerLibraries));
        Assert.Equal(2, wire.ServerRequests);
        Assert.Equal(3, wire.PersonalRequests);
    }

    [Fact]
    public async Task CurrentCollectionReadTimeoutsShowErrors()
    {
        using var wire = new Wire { TimeOutCollectionReads = true };
        var client = wire.Client();
        var vm = new CollectionsViewModel(new CollectionsApi(client), new CatalogApi(client), requestClient: client);
        await vm.LoadCollectionsCommand.ExecuteAsync(null);

        Assert.StartsWith("Failed to load collections:", vm.ErrorMessage);
        Assert.StartsWith("Couldn't load server collections:", vm.ServerCollectionsErrorMessage);
        Assert.False(vm.PersonalLoaded);
        Assert.False(vm.ServerLoaded);
    }

    private sealed class Wire : HttpMessageHandler
    {
        public const string ServerBody = """{"libraries":[{"library_id":1,"library_name":"Movies","total_count":1,"collections":[{"id":"one","title":"One","item_count":1,"poster_url":"/poster-movie.png"}]}]}""";
        public bool FailServer, HoldServer, HoldPersonal, HoldCapabilities, HangCollectionReads, TimeOutCollectionReads;
        public bool IncludePersonalCollection;
        private bool _created, _deleted, _itemRemoved;
        public TaskCompletionSource Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpResponseMessage> Personal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PersonalRequests { get; private set; }
        public int ServerRequests { get; private set; }
        public TaskCompletionSource PersonalStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ServerStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpResponseMessage> Server { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpResponseMessage> Capabilities { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SiloApiClient Client() { var result = new SiloApiClient(new HttpClient(this)); result.SetBaseUrl("https://collection-page.invalid"); return result; }
        public static HttpResponseMessage Success(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var personalRead = path == "/api/v2/collections" && request.Method == HttpMethod.Get;
            if (personalRead) PersonalRequests++;
            if (path == "/api/v2/collections/server") ServerRequests++;
            if (path == "/api/v2/collections/capabilities" && HoldCapabilities) return Capabilities.Task;
            if (personalRead || path == "/api/v2/collections/server")
            {
                if (TimeOutCollectionReads)
                    return Task.FromException<HttpResponseMessage>(new TaskCanceledException("The request timed out.", new TimeoutException()));
                if (HangCollectionReads)
                {
                    (personalRead ? PersonalStarted : ServerStarted).TrySetResult();
                    return new TaskCompletionSource<HttpResponseMessage>().Task.WaitAsync(ct);
                }
            }
            if (path.EndsWith("/server"))
            {
                var hold = HoldServer;
                ServerStarted.TrySetResult();
                if (hold) return Server.Task;
                if (FailServer) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"message\":\"unavailable\"}") });
                return Task.FromResult(Success(_deleted
                    ? """{"libraries":[{"library_id":1,"library_name":"Movies","total_count":0,"collections":[]}]}"""
                    : _itemRemoved
                        ? """{"libraries":[{"library_id":1,"library_name":"Movies","total_count":1,"collections":[{"id":"one","title":"One","item_count":0,"poster_url":"/poster-empty.png"}]}]}"""
                        : ServerBody));
            }
            if (path == "/api/v2/collections/one/items/movie" && request.Method == HttpMethod.Delete)
            {
                _itemRemoved = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            if (IncludePersonalCollection && path == "/api/v2/collections/one")
            {
                if (request.Method == HttpMethod.Delete)
                {
                    _deleted = true;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
                }
                var response = Success("""{"id":"one","name":"One","include_in_server_collections":true}""");
                response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"collection-v1\"");
                return Task.FromResult(response);
            }
            if (path == "/api/v2/collections/groups/group")
            {
                var response = Success("""{"id":"group","name":"Before"}""");
                response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"group-v1\"");
                return Task.FromResult(response);
            }
            if (path == "/api/v2/collections/groups" && request.Method == HttpMethod.Post)
            {
                _created = true;
                Created.TrySetResult();
                return Task.FromResult(Success("""{"id":"new","name":"New group"}"""));
            }
            if (personalRead)
            {
                if (HoldPersonal && PersonalRequests == 1)
                {
                    PersonalStarted.TrySetResult();
                    return Personal.Task;
                }
                if (IncludePersonalCollection && !_deleted)
                    return Task.FromResult(Success("""{"items":[{"id":"one","name":"One","include_in_server_collections":true}],"groups":[]}"""));
                if (_created)
                    return Task.FromResult(Success("""{"items":[],"groups":[{"id":"new","name":"New group"}]}"""));
            }
            return Task.FromResult(Success("{\"items\":[],\"groups\":[],\"import_sources\":[],\"item_reorder\":true}"));
        }
    }
}
