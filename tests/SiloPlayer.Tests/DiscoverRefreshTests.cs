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
        Assert.Empty(vm.Rows);
        Assert.Null(vm.ErrorMessage);
        Assert.Null(vm.RefreshError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyDetailFailuresOfferRetryAndPartialRecoveryShowsTheAvailableCard(bool timeout)
    {
        using var fixture = new Fixture();
        var vm = fixture.ViewModel;
        var wire = fixture.Wire;
        wire.Status = 405;
        wire.TimeoutDetails = timeout;
        wire.LegacyRows = """{"items":[{"type":"cluster","title":"Drama","items":[{"content_id":"1"},{"content_id":"2"}]}]}""";
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Equal(2, wire.DetailReads);
        Assert.Empty(vm.Rows);
        Assert.NotNull(vm.ErrorMessage);
        Assert.Null(vm.RefreshError);
        Assert.True(vm.LoadCommand.CanExecute(null));

        wire.FirstDetail = """{"content_id":"1","title":"First"}""";
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Equal(4, wire.DetailReads);
        Assert.Equal("1", Assert.Single(Assert.Single(vm.Rows).Items).ContentId);
        Assert.Null(vm.ErrorMessage);
        Assert.Null(vm.RefreshError);
    }

    [Fact]
    public async Task SuspendingDuringLegacyDetailsCancelsTheReadWithoutPublishingPartialRows()
    {
        using var fixture = new Fixture();
        var vm = fixture.ViewModel;
        var wire = fixture.Wire;
        wire.Status = 405;
        wire.LegacyRows = """{"items":[{"type":"cluster","title":"Drama","items":[{"content_id":"1"},{"content_id":"2"}]}]}""";
        wire.FirstDetail = """{"content_id":"1","title":"First"}""";
        wire.WaitForDetailCancellation = true;
        var pending = vm.LoadCommand.ExecuteAsync(null);
        await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        vm.Suspend();
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(vm.Rows);
        Assert.False(vm.IsLoading);
        Assert.Null(vm.ErrorMessage);
        Assert.Null(vm.RefreshError);
    }

    [Fact]
    public async Task FilteredLegacyDetailsAreNotFailures()
    {
        using var fixture = new Fixture();
        var vm = fixture.ViewModel;
        fixture.Wire.Status = 501;
        fixture.Wire.LegacyRows = """{"items":[{"type":"cluster","title":"Drama","items":[{"content_id":"1"}]}]}""";
        fixture.Wire.FirstDetail = """{"content_id":"1","user_state":{"not_interested":true}}""";
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Equal(1, fixture.Wire.DetailReads);
        Assert.Empty(vm.Rows);
        Assert.Null(vm.ErrorMessage);
        Assert.Null(vm.RefreshError);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("same")]
    public async Task SupersededUnscopedSuccessKeepsRowsMountedButCannotConfirmQueuedFailure(string? initialScope)
    {
        using var fixture = new Fixture();
        var vm = fixture.ViewModel;
        var wire = fixture.Wire;
        wire.Scope = initialScope;
        await vm.LoadCommand.ExecuteAsync(null);
        var mounted = Assert.Single(vm.Rows);
        wire.Scope = null;
        var first = wire.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = fixture.RefreshAsync();
        await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        WeakReferenceMessenger.Default.Send(new RecommendationsInvalidated(fixture.Client.CaptureIdentityContext()));
        wire.Status = 503;
        wire.Scope = "same";
        wire.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        first.SetResult();
        await pending;
        Assert.Equal(3, wire.DiscoverReads);
        Assert.Same(mounted, Assert.Single(vm.Rows));
        Assert.False(vm.IsLoading);
        wire.Hold.SetResult();
        await UntilAsync(() => vm.LoadCommand.CanExecute(null));
        Assert.Empty(vm.Rows);
        Assert.NotNull(vm.ErrorMessage);
        Assert.Null(vm.RefreshError);
    }

    [Theory]
    [InlineData(403, "same")]
    [InlineData(503, "changed")]
    [InlineData(503, null)]
    [InlineData(200, "changed")]
    public async Task QueuedRefreshCannotReviveRowsRejectedByThePendingRead(int status, string? scope)
    {
        using var fixture = new Fixture();
        var vm = fixture.ViewModel;
        var wire = fixture.Wire;
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Single(vm.Rows);
        wire.Status = status;
        wire.Scope = scope;
        var first = wire.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = fixture.RefreshAsync();
        await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        WeakReferenceMessenger.Default.Send(new RecommendationsInvalidated(fixture.Client.CaptureIdentityContext()));
        wire.Status = 503;
        wire.Scope = "same";
        wire.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        first.SetResult();
        await pending;
        Assert.Equal(3, wire.DiscoverReads);
        Assert.Empty(vm.Rows);
        Assert.True(vm.IsLoading);
        wire.Hold.SetResult();
        await UntilAsync(() => !vm.IsLoading);
        Assert.Empty(vm.Rows);
        Assert.NotNull(vm.ErrorMessage);
        Assert.Null(vm.RefreshError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AccessChangeAtLoadAdmissionRetiresRowsAndProfileBeforeTheNewReadCompletes(bool afterCapture)
    {
        using var fixture = new Fixture();
        var vm = fixture.ViewModel;
        await vm.LoadCommand.ExecuteAsync(null);
        vm.Suspend();
        WeakReferenceMessenger.Default.Send(new RecommendationsInvalidated(fixture.Client.CaptureIdentityContext()));
        vm.BeginVisit();
        Assert.Single(vm.Rows);
        Assert.NotNull(vm.TasteProfile);

        // Advance access on either side of owner capture, before a page notification can run.
        void ChangeAccess(object? sender, EventArgs args)
        {
            vm.LoadCommand.CanExecuteChanged -= ChangeAccess;
            fixture.Client.InvalidateAccessContext();
        }
        if (afterCapture) vm.LoadCommand.CanExecuteChanged += ChangeAccess;
        else fixture.Client.InvalidateAccessContext();
        fixture.Wire.HoldProfile = true;
        fixture.Wire.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = vm.LoadCommand.ExecuteAsync(null);
        await fixture.Wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(vm.Rows);
        Assert.Null(vm.TasteProfile);
        Assert.True(vm.IsLoading);
        fixture.Wire.Hold.SetResult();
        await pending;
        await UntilAsync(() => !vm.IsLoading && vm.TasteProfile != null);
        Assert.Single(vm.Rows);
        Assert.Equal(2, fixture.Wire.DiscoverReads);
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
        public int FallbackReads, DiscoverReads, DetailReads;
        public string LegacyRows = """{"items":[]}""";
        public string? FirstDetail;
        public bool TimeoutDetails, WaitForDetailCancellation;
        public bool HoldProfile;
        public string? Scope = "same";
        public TaskCompletionSource? Hold;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/taste-profile"))
            {
                if (HoldProfile && Hold != null) await Hold.Task;
                return new(HttpStatusCode.OK) { Content = new StringContent("{}") };
            }
            if (path.EndsWith("/for-you/rows"))
            {
                ++FallbackReads;
                return new(HttpStatusCode.OK) { Content = new StringContent(LegacyRows) };
            }
            if (path.StartsWith("/api/v2/catalog/items/"))
            {
                Interlocked.Increment(ref DetailReads);
                if (path.EndsWith("/1") && FirstDetail != null)
                    return new(HttpStatusCode.OK) { Content = new StringContent(FirstDetail) };
                if (WaitForDetailCancellation)
                {
                    Started.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }
                if (TimeoutDetails) throw new TaskCanceledException("Detail timed out.", new TimeoutException());
                return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
            }
            Assert.EndsWith("/recommendations/discover", path);
            ++DiscoverReads;
            var status = Status;
            var scope = Scope;
            if (Hold is { } hold) { Started.TrySetResult(); await hold.Task; }
            if (status == 0) throw new HttpRequestException("Offline");
            var result = new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(status == 200
                    ? """{"items":[{"type":"genre","title":"Drama","items":[{"content_id":"1","title":"A movie"}]}]}"""
                    : """{"title":"Read failed","type":"temporarily_unavailable"}""")
            };
            if (scope != null) result.Headers.TryAddWithoutValidation("X-Silo-Discover-Scope", scope);
            if (scope == "double") result.Headers.TryAddWithoutValidation("X-Silo-Discover-Scope", scope);
            return result;
        }
    }
}
