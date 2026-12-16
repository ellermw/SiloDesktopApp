using System.Net;
using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Messaging;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

public sealed class DiscoverRefreshTests
{
    [Theory]
    [InlineData(429, "same", "same", true)]
    [InlineData(500, "same", "same", true)]
    [InlineData(501, "same", "same", true)]
    [InlineData(599, "same", "same", true)]
    [InlineData(503, "same", "Same", false)]
    [InlineData(503, "same", null, false)]
    [InlineData(503, null, "same", false)]
    [InlineData(503, " ", " ", false)]
    [InlineData(503, "same,same", "same,same", false)]
    [InlineData(503, "double", "double", false)]
    [InlineData(403, "same", "same", false)]
    [InlineData(404, "same", "same", false)]
    [InlineData(408, "same", "same", false)]
    [InlineData(0, "same", "same", false)]
    public async Task OnlyConfirmedTransientErrorsCanKeepDiscoverRows(int status, string? first, string? next, bool retain)
    {
        using var fixture = new Fixture();
        var vm = fixture.ViewModel;
        fixture.Wire.Scope = first;
        await vm.LoadCommand.ExecuteAsync(null);
        var mounted = Assert.Single(vm.Rows);
        fixture.Wire.Scope = next;
        fixture.Wire.Status = status;
        await fixture.RefreshAsync();
        Assert.Equal(retain, vm.Rows.Any());
        Assert.Equal(retain, !string.IsNullOrEmpty(vm.RefreshError));
        Assert.Equal(!retain, !string.IsNullOrEmpty(vm.ErrorMessage));
        if (retain) Assert.Same(mounted, Assert.Single(vm.Rows));
        Assert.Equal(0, fixture.Wire.FallbackReads);

        fixture.Wire.Status = 200;
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Null(vm.RefreshError);
        Assert.Null(vm.ErrorMessage);
        Assert.Single(vm.Rows);
        Assert.Equal(3, fixture.Wire.DiscoverReads);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("same-profile-new-session")]
    [InlineData("access")]
    [InlineData("transport")]
    [InlineData("no-profile")]
    public async Task MatchingValueDoesNotAuthorizeChangedOrMissingViewer(string change)
    {
        using var fixture = new Fixture();
        var vm = fixture.ViewModel;
        var client = fixture.Client;
        if (change == "no-profile") client.ClearProfile();
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Single(vm.Rows);
        if (change == "profile") client.SetProfile("other");
        if (change == "same-profile-new-session") client.SetProfile("viewer");
        if (change == "access") client.InvalidateAccessContext();
        if (change == "transport") Assert.True(client.TryInvalidateAccessContext(client.CaptureContext(), out _, true));
        fixture.Wire.Status = 503;
        await fixture.RefreshAsync();
        Assert.Empty(vm.Rows);
        Assert.Null(vm.RefreshError);
        Assert.NotNull(vm.ErrorMessage);
    }

    [Fact]
    public async Task InitialFailureCannotCreateRetainedRowsAndLegacyReadsRequireAMissingRoute()
    {
        using var fixture = new Fixture();
        var vm = fixture.ViewModel;
        fixture.Wire.Status = 503;
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Empty(vm.Rows);
        Assert.NotNull(vm.ErrorMessage);
        Assert.Null(vm.RefreshError);
        Assert.Equal(0, fixture.Wire.FallbackReads);
        fixture.Wire.Status = 404;
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Equal(1, fixture.Wire.FallbackReads);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task LeavingDuringAnUnconfirmedRefreshCannotReviveRowsAfterTheLateReply()
    {
        using var fixture = new Fixture();
        var vm = fixture.ViewModel;
        await vm.LoadCommand.ExecuteAsync(null);
        fixture.Wire.Status = 503;
        fixture.Wire.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = fixture.RefreshAsync();
        await fixture.Wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        vm.Suspend();
        Assert.Empty(vm.Rows);
        vm.BeginVisit();
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.IsLoading);
        Assert.Null(vm.ErrorMessage);
        fixture.Wire.Hold.SetResult();
        await pending;
        await UntilAsync(() => !vm.IsLoading);
        Assert.Empty(vm.Rows);
        Assert.NotNull(vm.ErrorMessage);
        Assert.Null(vm.RefreshError);
    }

    [Fact]
    public async Task ANewMetadataLanguageRetiresThePendingReadAndRefreshesWithoutAnError()
    {
        using var fixture = new Fixture();
        var vm = fixture.ViewModel;
        await vm.LoadCommand.ExecuteAsync(null);
        fixture.Wire.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = fixture.RefreshAsync();
        await fixture.Wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Client.LocalizedReads.NotifySettingChanged("catalog.metadata_language");
        fixture.Wire.Hold.SetResult();
        await pending;
        await UntilAsync(() => fixture.Wire.DiscoverReads == 3 && !vm.IsLoading);
        Assert.Single(vm.Rows);
        Assert.Null(vm.RefreshError);
        Assert.Null(vm.ErrorMessage);
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!ready()) await Task.Delay(10, deadline.Token);
    }

    private sealed class Fixture : IDisposable
    {
        public ScopeWire Wire { get; } = new();
        private readonly HttpClient _http;
        public SiloApiClient Client { get; }
        public RecommendationsViewModel ViewModel { get; }

        public Fixture()
        {
            _http = new(Wire);
            Client = new(_http);
            Client.SetBaseUrl("https://discover-refresh.invalid");
            Client.SetProfile("viewer");
            ViewModel = new(new CatalogApi(Client), new RecommendationsApi(Client));
        }

        public Task RefreshAsync()
        {
            ViewModel.Suspend();
            WeakReferenceMessenger.Default.Send(new RecommendationsInvalidated(Client.CaptureIdentityContext()));
            ViewModel.BeginVisit();
            return ViewModel.LoadCommand.ExecuteAsync(null);
        }

        public void Dispose()
        {
            Wire.Hold?.TrySetResult();
            ViewModel.Suspend();
            WeakReferenceMessenger.Default.UnregisterAll(ViewModel);
            _http.Dispose();
        }
    }

    private sealed class ScopeWire : HttpMessageHandler
    {
        public int Status = 200;
        public int FallbackReads, DiscoverReads;
        public string? Scope = "same";
        public TaskCompletionSource? Hold;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/taste-profile")) return new(HttpStatusCode.OK) { Content = new StringContent("{}") };
            if (path.EndsWith("/for-you/rows"))
            {
                ++FallbackReads;
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"items":[]}""") };
            }
            Assert.EndsWith("/recommendations/discover", path);
            ++DiscoverReads;
            if (Hold != null) { Started.TrySetResult(); await Hold.Task; }
            if (Status == 0) throw new HttpRequestException("Offline");
            var result = new HttpResponseMessage((HttpStatusCode)Status)
            {
                Content = new StringContent(Status == 200
                    ? """{"items":[{"type":"genre","title":"Drama","items":[{"content_id":"1","title":"A movie"}]}]}"""
                    : """{"title":"Read failed","type":"temporarily_unavailable"}""")
            };
            if (Scope != null) result.Headers.TryAddWithoutValidation("X-Silo-Discover-Scope", Scope);
            if (Scope == "double") result.Headers.TryAddWithoutValidation("X-Silo-Discover-Scope", Scope);
            return result;
        }
    }
}
