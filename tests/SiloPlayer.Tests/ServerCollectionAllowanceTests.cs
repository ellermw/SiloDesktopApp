using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>Official #5951: a visible server collection allowed live for a restricted profile.</summary>
public sealed class ServerCollectionAllowanceTests
{
    [Fact]
    public async Task ServerCollectionAllowanceUsesItsOwnPathsAndBodilessWrites()
    {
        using var wire = new Wire(); var client = Client(wire); var api = new TitleAllowancesApi(client); var owner = client.CaptureContext();
        wire.Json = "{\"items\":[{\"collection_id\":\"srv-1\",\"name\":\"Staff picks\",\"item_count\":12,\"live\":false,\"allowed_at\":\"2026-12-07T10:00:00Z\"}]}";
        var listed = (await api.GetAllowedServerCollectionsAsync(owner, "kid/1")).Items.Single();
        Assert.Equal("srv-1", listed.CollectionId); Assert.Equal(12, listed.ItemCount); Assert.False(listed.Live);
        await api.SetServerCollectionAsync(owner, "kid/1", "srv/1", true);
        await api.SetServerCollectionAsync(owner, "kid/1", "srv/1", false);
        Assert.Equal(new[]
        {
            "GET /api/v2/profiles/kid%2F1/allowed-server-collections",
            "PUT /api/v2/profiles/kid%2F1/allowed-server-collections/srv%2F1",
            "DELETE /api/v2/profiles/kid%2F1/allowed-server-collections/srv%2F1",
        }, wire.Calls.Select(call => call.Method + " " + call.Path));
        Assert.All(wire.Calls, call => { Assert.Null(call.Body); Assert.Equal("primary", call.Profile); Assert.Equal("fixture-proof", call.Proof); });
    }

    [Theory]
    [InlineData(404)] [InlineData(405)] [InlineData(501)]
    public async Task AServerWithoutTheRouteReadsAsAnEmptyList(int status)
    {
        using var wire = new Wire { Status = (HttpStatusCode)status }; var client = Client(wire);
        Assert.Empty((await new TitleAllowancesApi(client).GetAllowedServerCollectionsAsync(client.CaptureContext(), "kid")).Items);
    }

    [Fact]
    public async Task ATransientListFailureStaysAnError()
    {
        using var wire = new Wire { Status = HttpStatusCode.InternalServerError }; var client = Client(wire);
        await Assert.ThrowsAsync<ApiException>(() => new TitleAllowancesApi(client).GetAllowedServerCollectionsAsync(client.CaptureContext(), "kid"));
    }

    [Fact]
    public async Task ARetiredOwnerCannotPublishTheListOrSendTheWrite()
    {
        using var wire = new Wire(); var client = Client(wire); var api = new TitleAllowancesApi(client);
        var owner = client.CaptureContext(); wire.After = () => client.InvalidateAccessContext();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.GetAllowedServerCollectionsAsync(owner, "kid"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.SetServerCollectionAsync(owner, "kid", "srv", true));
        Assert.Single(wire.Calls);
    }

    [Theory]
    [InlineData("{\"state\":\"available\",\"server_collections\":true}", true, true)]
    [InlineData("{\"state\":\"available\",\"server_collections\":false}", true, false)]
    [InlineData("{\"state\":\"available\"}", true, false)]
    [InlineData("{\"state\":\"unsupported\",\"server_collections\":true}", false, false)]
    public async Task OnlyTheCapabilityMemberOffersServerCollections(string capability, bool available, bool server)
    {
        using var wire = new Wire { Capability = capability }; var client = Client(wire);
        var session = new TitleAllowanceSession(client, new() { Id = "primary", IsPrimary = true }, () => true);
        Assert.Equal(available, await session.LoadAsync());
        Assert.Equal(server, session.ServerCollectionsAvailable);
        // The household and the capability are the only reads: an older server is never sent a server collection request.
        Assert.Equal(new[] { "GET /api/v2/profiles", "GET /api/v2/capabilities/title-allowances" }, wire.Calls.Select(call => call.Method + " " + call.Path));
    }

    [Fact]
    public async Task ReloadingAnOlderServerClearsAnEarlierYes()
    {
        using var wire = new Wire { Capability = "{\"state\":\"available\",\"server_collections\":true}" }; var client = Client(wire);
        var session = new TitleAllowanceSession(client, new() { Id = "primary", IsPrimary = true }, () => true);
        await session.LoadAsync(); Assert.True(session.ServerCollectionsAvailable);
        wire.Capability = "{\"state\":\"available\"}";
        await session.LoadAsync(); Assert.False(session.ServerCollectionsAvailable);
    }

    [Fact]
    public void ListsMergeNewestAllowanceFirstWithAStableTieBreak()
    {
        AllowedCollection Row(string id, string at) => new() { CollectionId = id, Name = id, AllowedAt = at, Live = true };
        var merged = AllowedCollectionList.Merge(
            [Row("personal-old", "2026-12-01T00:00:00Z"), Row("same-b", "2026-12-05T00:00:00Z"), Row("bad-time", "not a time")],
            [Row("server-new", "2026-12-07T10:00:00Z"), Row("same-a", "2026-12-05T00:00:00Z"), Row("same-z", "2026-12-05T00:00:00.000Z")]);
        Assert.Equal(new[] { "server-new", "same-z", "same-b", "same-a", "personal-old", "bad-time" }, merged.Select(entry => entry.Collection.CollectionId));
        Assert.Equal(AllowedCollectionScope.Server, merged[0].Scope);
        Assert.Equal(AllowedCollectionScope.Personal, merged[2].Scope);
    }

    [Fact]
    public void AMissingListMergesAsEmptyAndAPersonalAndServerIdNeverShareARowKey()
    {
        Assert.Empty(AllowedCollectionList.Merge(null, null));
        var same = new AllowedCollection { CollectionId = "same", AllowedAt = "2026-12-07T10:00:00Z" };
        var merged = AllowedCollectionList.Merge([same], [same]);
        Assert.Equal(2, merged.Select(entry => entry.Key).Distinct().Count());
    }

    [Theory]
    [InlineData(true, 1, "Server collection · 1 title")]
    [InlineData(true, 12, "Server collection · 12 titles")]
    [InlineData(true, 1234, "Server collection · 1,234 titles")]
    [InlineData(false, 1, "Server collection · 1 title · Paused: this server collection is hidden")]
    [InlineData(false, 0, "Server collection · 0 titles · Paused: this server collection is hidden")]
    public void ServerRowsSayTheirCountAndWhenTheyArePaused(bool live, int count, string expected)
    {
        using var _ = English();
        var entry = new AllowedCollectionEntry(AllowedCollectionScope.Server, new() { CollectionId = "s", ItemCount = count, Live = live });
        Assert.Equal(expected, AllowedCollectionList.Subtitle(entry));
    }

    [Theory]
    [InlineData(true, 5, "5 titles")]
    [InlineData(false, 1, "1 title · Paused: only a manual collection the primary profile made can allow titles")]
    public void PersonalRowsKeepTheirOwnText(bool live, int count, string expected)
    {
        using var _ = English();
        var entry = new AllowedCollectionEntry(AllowedCollectionScope.Personal, new() { CollectionId = "p", ItemCount = count, Live = live });
        Assert.Equal(expected, AllowedCollectionList.Subtitle(entry));
    }

    /// <summary>Official #5951 maps a smart collection's unreadable query to field code <c>invalid</c> at the collection.</summary>
    [Fact]
    public void AnUnreadableQueryRefusalShowsItsReason()
    {
        using var _ = English();
        var refusal = new ApiException("validation_failed", "The request is not valid.", 422)
        { ProblemType = "validation_failed", FieldErrors = [new ApiFieldError("path.collection_id", "invalid", "This collection's query cannot be read.")] };
        Assert.Equal("This collection's query cannot be read.", TitleAllowanceSession.RefusalText(refusal));
    }

    [Fact]
    public void ARefusalAtAnotherCodeStaysUnnamedAndTheCapabilityKeepsItsDefaults()
    {
        var other = new ApiException("validation_failed", "The request is not valid.", 422)
        { FieldErrors = [new ApiFieldError("path.collection_id", "required", "collection_id is required")] };
        Assert.Null(TitleAllowanceSession.RefusalText(other));
        Assert.False(new TitleAllowanceCapability().ServerCollections);
    }

    private static IDisposable English()
        => AppStrings.UseForCurrentFlow(new LocaleService().Create(AppLocaleResolution.Resolve("en", [], "en-US")));

    private static SiloApiClient Client(Wire wire)
    {
        var client = new SiloApiClient(new HttpClient(wire)); client.SetBaseUrl("https://allowances.fixture.invalid"); client.SetProfile("primary", "fixture-proof"); return client;
    }

    private sealed record Call(string Method, string Path, string? Body, string Profile, string Proof);
    private sealed class Wire : HttpMessageHandler
    {
        internal string Json = "{\"items\":[]}", Capability = "{\"state\":\"available\"}";
        internal HttpStatusCode Status = HttpStatusCode.OK; internal Action? After; internal List<Call> Calls = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add(new(request.Method.Method, request.RequestUri.PathAndQuery, request.Content == null ? null : await request.Content.ReadAsStringAsync(ct),
                request.Headers.GetValues("X-Profile-Id").Single(), request.Headers.GetValues("X-Profile-Token").Single()));
            After?.Invoke();
            if (Status != HttpStatusCode.OK) return new(Status) { Content = new StringContent("{\"title\":\"Refused\",\"status\":" + (int)Status + "}") };
            if (request.Method != HttpMethod.Get) return new(HttpStatusCode.NoContent);
            var body = path == "/api/v2/capabilities/title-allowances" ? Capability
                : path == "/api/v2/profiles" ? "{\"items\":[{\"id\":\"primary\",\"is_primary\":true},{\"id\":\"kid\",\"max_content_rating\":\"PG\"}]}" : Json;
            return new(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }
}
