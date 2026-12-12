using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class Oct24QueryCapabilityTests
{
    [Theory]
    [InlineData("{\"show_title_rules\":true,\"extended_query_rules\":false}", true)]
    [InlineData("{\"extended_query_rules\":true}", false)]
    [InlineData("{}", false)]
    [InlineData(null, false)]
    public async Task EpisodeParentTitleUsesItsOwnCurrentServerCapability(string? body, bool expected)
    {
        using var wire = new Wire(body); var client = wire.Client();
        var capabilities = await new CatalogApi(client).GetQueryEditorCapabilitiesAsync();
        Assert.Equal(expected, capabilities.ShowTitleRules);
    }

    [Theory]
    [InlineData("{\"keyword_rules\":true,\"extended_query_rules\":false}", true)]
    [InlineData("{\"keyword_rules\":false,\"show_title_rules\":true}", false)]
    [InlineData("{}", false)]
    [InlineData(null, false)]
    public async Task KeywordRulesUseTheirOwnServerCapability(string? body, bool expected)
    {
        using var wire = new Wire(body); var client = wire.Client();
        var capabilities = await new CatalogApi(client).GetQueryEditorCapabilitiesAsync();
        Assert.Equal(expected, capabilities.KeywordRules);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RatingsTimeoutKeepsAdvertisedKeywordRules(bool admin)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        TimeoutRatings(kit);
        var capabilities = admin
            ? await new AdminCollectionsApi(kit.Client).QueryCapabilitiesAsync(lease, CancellationToken.None)
            : await new CatalogApi(kit.Client).GetQueryEditorCapabilitiesAsync();
        Assert.Contains("GET /api/v2/capabilities/ratings", kit.Http.Requests);
        Assert.True(capabilities.KeywordRules);
        Assert.Empty(capabilities.ShownRatingSources);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RatingsFailureStillPropagatesCancellationOrRetirement(bool admin, bool retire)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        using var caller = new CancellationTokenSource();
        var catalog = new CatalogApi(kit.Client);
        TimeoutRatings(kit, () =>
        {
            if (!retire) caller.Cancel();
            else if (admin) authority.Retire();
            else catalog.InvalidateRatingCapability();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => admin
            ? new AdminCollectionsApi(kit.Client).QueryCapabilitiesAsync(lease, caller.Token)
            : catalog.GetQueryEditorCapabilitiesAsync(caller.Token));
    }

    private static void TimeoutRatings(AdminMonitorKit kit, Action? onRatings = null)
    {
        kit.Http.Respond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v2/catalog/search/capabilities")
                return Task.FromResult(AdminMonitorKit.Json("{\"keyword_rules\":true}"));
            onRatings?.Invoke();
            throw new TaskCanceledException("Ratings timed out.", new TimeoutException());
        };
    }

    private sealed class Wire(string? body) : HttpMessageHandler
    {
        public SiloApiClient Client() { var client = new SiloApiClient(new HttpClient(this)); client.SetBaseUrl("https://query-oct24.fixture.invalid"); return client; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(request.RequestUri!.AbsolutePath.EndsWith("/search/capabilities") && body == null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
                { Content = new StringContent(request.RequestUri.AbsolutePath.EndsWith("/search/capabilities") ? body ?? "{}" : "{\"items\":[],\"settings\":[]}") });
    }
}
