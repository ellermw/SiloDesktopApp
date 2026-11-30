using System.Net;
using SiloPlayer.Core.Api;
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

    [Fact]
    public async Task MountedCollectionsRefreshDoesNotWaitForRetiredServerRead()
    {
        using var wire = new Wire { HoldServer = true, HoldCapabilities = true }; var client = wire.Client();
        var vm = new CollectionsViewModel(new CollectionsApi(client), new CatalogApi(client), requestClient: client);
        var firstLoad = vm.LoadCollectionsCommand.ExecuteAsync(null);
        try
        {
            await wire.ServerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            wire.HoldServer = false;
            wire.HoldCapabilities = false;
            client.LocalizedReads.NotifySettingChanged("catalog.metadata_language");

            // The mounted page dispatches the replacement while the old request is still held.
            await vm.RefreshLocalizedCollectionsAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await vm.RefreshLocalizedCollectionsAsync();
            Assert.True(vm.PersonalLoaded);
            Assert.True(vm.ServerLoaded);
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

    private sealed class Wire : HttpMessageHandler
    {
        public const string ServerBody = "{\"libraries\":[{\"library_id\":1,\"library_name\":\"Movies\",\"total_count\":1,\"collections\":[{\"id\":\"one\",\"title\":\"One\"}]}]}";
        public bool FailServer, HoldServer, HoldCapabilities, HangCollectionReads;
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
            if (path == "/api/v2/collections") PersonalRequests++;
            if (path == "/api/v2/collections/server") ServerRequests++;
            if (path == "/api/v2/collections/capabilities" && HoldCapabilities) return Capabilities.Task;
            if (HangCollectionReads && path is ("/api/v2/collections" or "/api/v2/collections/server"))
            {
                (path.EndsWith("/server") ? ServerStarted : PersonalStarted).TrySetResult();
                return new TaskCompletionSource<HttpResponseMessage>().Task.WaitAsync(ct);
            }
            if (path.EndsWith("/server"))
            {
                var hold = HoldServer;
                ServerStarted.TrySetResult();
                if (hold) return Server.Task;
                if (FailServer) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"message\":\"unavailable\"}") });
                return Task.FromResult(Success(ServerBody));
            }
            return Task.FromResult(Success("{\"items\":[],\"groups\":[],\"import_sources\":[],\"item_reorder\":true}"));
        }
    }
}
