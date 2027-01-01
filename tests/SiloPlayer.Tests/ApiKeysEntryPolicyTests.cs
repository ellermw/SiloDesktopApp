using System.Net;
using System.Text;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>
/// Whether Settings lists "API Keys" (official silo-server #5840): while the server lets profiles create keys, or while the
/// profile still holds some. The key list is read only when the answer needs it, and a read that belongs to a profile the
/// user has left changes nothing. Every value is made up.
/// </summary>
public sealed class ApiKeysEntryPolicyTests
{
    private static PersonalApiKeyScopes Scopes(bool available, bool enabled) => new() { Available = available, UserKeysEnabled = enabled };

    // ---------- the pure rule ----------

    [Theory]
    [InlineData(true, true, null, true)]      // keys on: listed, the list is not even read
    [InlineData(true, true, false, true)]     // keys on, no keys: listed
    [InlineData(true, false, true, true)]     // keys off and holds keys: listed so they can be revoked
    [InlineData(true, false, false, false)]   // keys off and no keys: hidden
    [InlineData(true, false, null, false)]    // keys off, list not answered yet: hidden
    [InlineData(false, false, null, false)]   // keys unavailable on the server: hidden
    public void ListedWhenUserKeysAreOnOrTheProfileHoldsKeys(bool available, bool enabled, bool? holds, bool expected)
        => Assert.Equal(expected, ApiKeysEntryPolicy.IsListed(true, Scopes(available, enabled), holds));

    [Fact]
    public void EnabledWithoutAvailableIsNotKeysOn()
        => Assert.False(ApiKeysEntryPolicy.UserKeysEnabled(Scopes(available: false, enabled: true)));

    [Fact]
    public void NothingIsListedBeforeTheScopesReadSettles()
    {
        Assert.False(ApiKeysEntryPolicy.IsListed(false, null, null));
        Assert.False(ApiKeysEntryPolicy.IsListed(false, Scopes(true, true), true));
        Assert.False(ApiKeysEntryPolicy.ShouldReadKeys(false, null));
    }

    [Fact]
    public void AFailedScopesReadStillAsksWhetherTheProfileHoldsKeys()
    {
        Assert.True(ApiKeysEntryPolicy.ShouldReadKeys(true, null));
        Assert.True(ApiKeysEntryPolicy.IsListed(true, null, true));
        Assert.False(ApiKeysEntryPolicy.IsListed(true, null, false));
        Assert.False(ApiKeysEntryPolicy.IsListed(true, null, null));
    }

    [Theory]
    [InlineData(true, true, false)]   // keys on: the list is not needed
    [InlineData(true, false, true)]   // keys off: the list decides
    [InlineData(false, false, false)] // unavailable: no list read
    [InlineData(false, true, false)]
    public void TheKeyListIsReadOnlyWhenItDecidesTheAnswer(bool available, bool enabled, bool expected)
        => Assert.Equal(expected, ApiKeysEntryPolicy.ShouldReadKeys(true, Scopes(available, enabled)));

    // ---------- the reads ----------

    private sealed record Seen(HttpMethod Method, string Path);

    private sealed class Server
    {
        public readonly List<Seen> Requests = [];
        public Func<Seen, HttpResponseMessage> Handle = _ => new(HttpStatusCode.NotFound);
        public int Count(string path) => Requests.Count(request => request.Path == path);
    }

    private sealed class Handler(Server server) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var seen = new Seen(request.Method, request.RequestUri!.AbsolutePath);
            lock (server.Requests) server.Requests.Add(seen);
            return Task.FromResult(server.Handle(seen));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string KeyPage(int keys)
        => "{\"items\":[" + string.Join(",", Enumerable.Range(1, keys).Select(i =>
            "{\"id\":\"" + i + "\",\"user_id\":\"1\",\"label\":\"Fixture key\",\"key_prefix\":\"silo_fixt\",\"rate_tier\":\"standard\",\"scopes\":[\"watch:read\"],\"created_at\":\"2026-11-01T10:00:00.000Z\"}")) + "],\"page\":{\"has_more\":false}}";

    private static (SiloApiClient Client, Server Server, ApiKeysEntryProbe Probe) Setup(string scopes, int keys)
    {
        var server = new Server();
        var client = new SiloApiClient(new HttpClient(new Handler(server)));
        client.SetBaseUrl("https://fixture.invalid");
        client.SetAccessToken("fixture-access");
        client.SetProfile("p1");
        server.Handle = seen => seen.Path switch
        {
            "/api/v2/api-keys/scopes" => scopes.Length == 0 ? Json(HttpStatusCode.NotFound, "{}") : Json(HttpStatusCode.OK, scopes),
            "/api/v2/api-keys" => Json(HttpStatusCode.OK, KeyPage(keys)),
            _ => new(HttpStatusCode.NotFound),
        };
        return (client, server, new ApiKeysEntryProbe(new ApiKeysApi(client)));
    }

    private const string On = "{\"available\":true,\"user_keys_enabled\":true,\"max_user_keys\":3,\"scopes\":[]}";
    private const string Off = "{\"available\":true,\"user_keys_enabled\":false,\"max_user_keys\":3,\"scopes\":[]}";
    private const string Unavailable = "{\"available\":false,\"user_keys_enabled\":false,\"max_user_keys\":0,\"scopes\":[]}";
    private const string Missing = "";

    [Theory]
    [InlineData(On, true)]
    [InlineData(Off, false)]
    [InlineData(Missing, false)]
    public async Task AKeyHolderCanSearchForCreateOnlyWhenEnabled(string scopes, bool create)
    {
        var (client, _, probe) = Setup(scopes, keys: 1);
        Assert.Equal((true, create), await probe.ReadEntryAsync(client.CaptureIdentityContext()));
    }

    [Fact]
    public async Task KeysOnListsTheEntryWithoutReadingTheKeyList()
    {
        var (client, server, probe) = Setup(On, keys: 0);
        Assert.True(await probe.ReadListedAsync(client.CaptureIdentityContext()));
        Assert.Equal(0, server.Count("/api/v2/api-keys"));
    }

    [Fact]
    public async Task KeysOffAndHoldingKeysListsTheEntry()
    {
        var (client, server, probe) = Setup(Off, keys: 2);
        Assert.True(await probe.ReadListedAsync(client.CaptureIdentityContext()));
        Assert.Equal(1, server.Count("/api/v2/api-keys"));
    }

    [Fact]
    public async Task KeysOffAndNoKeysHidesTheEntry()
    {
        var (client, server, probe) = Setup(Off, keys: 0);
        Assert.False(await probe.ReadListedAsync(client.CaptureIdentityContext()));
        Assert.Equal(1, server.Count("/api/v2/api-keys"));
    }

    [Fact]
    public async Task AServerWithoutTheScopesRouteStillListsTheEntryForAKeyHolder()
    {
        var (client, server, probe) = Setup(Missing, keys: 1);
        Assert.True(await probe.ReadListedAsync(client.CaptureIdentityContext()));
        Assert.Equal(1, server.Count("/api/v2/api-keys"));
    }

    [Fact]
    public async Task AServerWithoutTheScopesRouteHidesTheEntryWithNoKeys()
    {
        var (client, _, probe) = Setup(Missing, keys: 0);
        Assert.False(await probe.ReadListedAsync(client.CaptureIdentityContext()));
    }

    [Fact]
    public async Task AFailedScopesReadWithKeysStillListsTheEntry()
    {
        var (client, server, probe) = Setup(On, keys: 1);
        server.Handle = seen => seen.Path == "/api/v2/api-keys/scopes" ? Json(HttpStatusCode.InternalServerError, "{\"status\":500}") : Json(HttpStatusCode.OK, KeyPage(1));
        Assert.True(await probe.ReadListedAsync(client.CaptureIdentityContext()));
    }

    [Fact]
    public async Task AFailedScopesReadWithoutKeysHidesTheEntry()
    {
        var (client, server, probe) = Setup(On, keys: 0);
        server.Handle = seen => seen.Path == "/api/v2/api-keys/scopes" ? Json(HttpStatusCode.InternalServerError, "{\"status\":500}") : Json(HttpStatusCode.OK, KeyPage(0));
        Assert.False(await probe.ReadListedAsync(client.CaptureIdentityContext()));
    }

    [Fact]
    public async Task AFailedKeyListReadsAsNoKeys()
    {
        var (client, server, probe) = Setup(Off, keys: 1);
        server.Handle = seen => seen.Path == "/api/v2/api-keys/scopes" ? Json(HttpStatusCode.OK, Off) : Json(HttpStatusCode.InternalServerError, "{\"status\":500}");
        Assert.False(await probe.ReadListedAsync(client.CaptureIdentityContext()));
    }

    [Fact]
    public async Task UnavailableKeysNeverReadTheKeyList()
    {
        var (client, server, probe) = Setup(Unavailable, keys: 3);
        Assert.False(await probe.ReadListedAsync(client.CaptureIdentityContext()));
        Assert.Equal(0, server.Count("/api/v2/api-keys"));
    }

    [Fact]
    public async Task AProfileSwitchDuringTheReadStopsTheSecondRequestAndTheCallerCanTellTheOwnerChanged()
    {
        var (client, server, probe) = Setup(Off, keys: 2);
        var owner = client.CaptureIdentityContext();
        server.Handle = seen =>
        {
            if (seen.Path == "/api/v2/api-keys/scopes") client.SetProfile("p2");
            return seen.Path == "/api/v2/api-keys/scopes" ? Json(HttpStatusCode.OK, Off) : Json(HttpStatusCode.OK, KeyPage(2));
        };
        var listed = await probe.ReadListedAsync(owner);
        Assert.False(listed);
        Assert.Equal(0, server.Count("/api/v2/api-keys"));
        Assert.False(client.IsCurrentIdentityContext(owner));
    }

    [Fact]
    public async Task CancellingTheReadThrows()
    {
        var (client, _, probe) = Setup(Off, keys: 1);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.ReadListedAsync(client.CaptureIdentityContext(), cts.Token));
    }
}
