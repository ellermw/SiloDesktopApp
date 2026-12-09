using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models;
using SiloPlayer.Core.Models.DirectConnections;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.DirectConnections;
using static SiloPlayer.Tests.DirectConnectionSamples;

namespace SiloPlayer.Tests;

/// <summary>The parts under the service: API, key store, rules, gateway pipe, instance lock, protocol, redaction and job object.</summary>
public sealed class DirectConnectionComponentTests
{
    /// <summary>Every wait in this class ends: a hang fails the test that caused it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    // ---- API ----

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Authority, Dictionary<string, string> Headers, string? Body)> Requests { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage> Respond = _ => new(HttpStatusCode.NotFound);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var uri = request.RequestUri!;
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method, uri.AbsolutePath, uri.Authority, headers, body));
            return Respond(request);
        }
    }

    private static HttpResponseMessage JsonAnswer(string json, string? etag = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (etag != null) response.Headers.ETag = new(etag);
        return response;
    }

    private static (DirectConnectionsApi Api, ScriptedHandler Handler, DirectConnectionSession Session) Api()
    {
        var handler = new ScriptedHandler();
        var client = new SiloApiClient(new HttpClient(handler));
        client.SetBaseUrl("https://dc-fixture.invalid");
        client.SetAccessToken("fixture-only");
        client.SetDeviceMetadata("device-fixture", "Fixture", "windows");
        var api = new DirectConnectionsApi(client);
        return (api, handler, api.CaptureSession("account-1")!);
    }

    private const string CapabilityJson = """
        {"revision":"7","state":"available","allowed":true,"protocol_revision":"1","coordination_url":"/api/v2/direct-connections",
         "tls_pin":"q83vEjRWeJCrze8SNFZ4kKvN7xI0VniQq83vEjRWeJA=","stun_servers":["stun.example:3478"],"ack_decimation":true,
         "receive_window_mib":16,"hosts":[{"host_id":"api","node_key":"nodekey:1111111111111111111111111111111111111111111111111111111111111111","state":"available"}],
         "added_later":{"x":1}}
        """;

    [Fact]
    public async Task DirectConnectionApiReadsTheCapabilityConditionallyWithTheDeviceHeader()
    {
        var (api, handler, session) = Api();
        handler.Respond = request => request.Headers.IfNoneMatch.Count > 0 ? new(HttpStatusCode.NotModified) : JsonAnswer(CapabilityJson, "\"v7\"");
        var read = await api.GetCapabilityAsync(session, null, default).WaitAsync(Bound);
        Assert.Equal(DirectConnectionsCapabilityOutcome.Document, read.Outcome);
        Assert.Equal("\"v7\"", read.ETag);
        Assert.Equal(ApiNodeKey, read.Capability!.ApiHost!.NodeKey);
        Assert.Equal(DirectConnectionsApi.CapabilityPath, handler.Requests[0].Path);
        Assert.Equal("device-fixture", handler.Requests[0].Headers["X-Silo-Device-Id"]);

        var again = await api.GetCapabilityAsync(session, "\"v7\"", default).WaitAsync(Bound);
        Assert.Equal(DirectConnectionsCapabilityOutcome.NotModified, again.Outcome);
        Assert.Equal("\"v7\"", handler.Requests[1].Headers["If-None-Match"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task DirectConnectionApiTreatsAMissingEndpointAsUnsupported(HttpStatusCode status)
    {
        var (api, handler, session) = Api();
        handler.Respond = _ => new(status);
        Assert.Equal(DirectConnectionsCapabilityOutcome.Unsupported, (await api.GetCapabilityAsync(session, null, default).WaitAsync(Bound)).Outcome);
        Assert.Equal(0, handler.Requests.Count(r => r.Path == DirectConnectionsApi.ServerIdentityPath));
    }

    [Fact]
    public async Task DirectConnectionApiReadsTheServerIdentity()
    {
        var (api, handler, session) = Api();
        handler.Respond = _ => JsonAnswer("{\"server_id\":\"" + ServerId + "\",\"name\":\"x\"}");
        var read = await api.GetServerIdentityAsync(session, default).WaitAsync(Bound);
        Assert.Equal(DirectConnectionServerIdentityOutcome.Identity, read.Outcome);
        Assert.Equal(ServerId, read.ServerId);
        Assert.Equal(DirectConnectionsApi.ServerIdentityPath, Assert.Single(handler.Requests).Path);

        handler.Respond = _ => JsonAnswer("{\"server_id\":\"\"}");
        Assert.Equal(DirectConnectionServerIdentityOutcome.Failed, (await api.GetServerIdentityAsync(session, default).WaitAsync(Bound)).Outcome);
        handler.Respond = _ => new(HttpStatusCode.NotFound);
        Assert.Equal(DirectConnectionServerIdentityOutcome.Failed, (await api.GetServerIdentityAsync(session, default).WaitAsync(Bound)).Outcome);
    }

    [Theory]
    [InlineData("{\"server_id\":\"abc-123\"}", "abc-123")]
    [InlineData("{\"server_id\":\"\"}", null)]
    [InlineData("{\"server_id\":\"has space\"}", null)]
    [InlineData("{\"server_id\":42}", null)]
    [InlineData("{}", null)]
    [InlineData("[]", null)]
    [InlineData("not json", null)]
    public void DirectConnectionServerIdentityIsValidated(string body, string? expected)
        => Assert.Equal(expected, DirectConnectionsApi.ParseServerId(Encoding.UTF8.GetBytes(body)));

    [Fact]
    public void DirectConnectionServerIdentityLongerThanTheLimitIsRefused()
        => Assert.Null(DirectConnectionsApi.ParseServerId(Encoding.UTF8.GetBytes("{\"server_id\":\"" + new string('a', 129) + "\"}")));

    [Fact]
    public async Task DirectConnectionApiEnrollsWithExactlyTheContractMembersAndWithdrawsWithoutRefresh()
    {
        var (api, handler, session) = Api();
        handler.Respond = request => request.Method == HttpMethod.Post
            ? JsonAnswer("{\"ticket\":\"" + Ticket(1) + "\",\"expires_at\":\"2026-12-09T13:00:00Z\",\"coordination_url\":\"/api/v2/direct-connections\"}")
            : new(HttpStatusCode.NoContent);
        var result = await api.EnrollAsync(session, DeviceNodeKey, "direct_only", default).WaitAsync(Bound);
        Assert.Equal(DirectConnectionEnrollOutcome.Enrolled, result.Outcome);
        Assert.Equal(Ticket(1), result.Enrollment!.Ticket);
        Assert.DoesNotContain(Ticket(1), result.ToString());
        var post = handler.Requests[0];
        Assert.Equal(DirectConnectionsApi.EnrollmentPath, post.Path);
        Assert.Equal("device-fixture", post.Headers["X-Silo-Device-Id"]);
        var body = JsonDocument.Parse(post.Body!).RootElement;
        Assert.Equal(new[] { "connection_path", "node_key" }, body.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(DeviceNodeKey, body.GetProperty("node_key").GetString());
        Assert.Equal("direct_only", body.GetProperty("connection_path").GetString());

        // Withdrawal uses the ending session as it is: a 401 is not refreshed and replayed.
        var refreshes = 0;
        var (api2, handler2, session2) = Api();
        handler2.Respond = _ => new(HttpStatusCode.Unauthorized);
        GetClient(api2).SetTokenRefresher(_ => { refreshes++; return Task.FromResult(true); });
        Assert.Equal(DirectConnectionWithdrawOutcome.Failed, await api2.WithdrawAsync(session2, default).WaitAsync(Bound));
        Assert.Equal(0, refreshes);
        Assert.Equal(HttpMethod.Delete, Assert.Single(handler2.Requests).Method);
    }

    [Theory]
    [InlineData("logout")]
    [InlineData("logout_async")]
    [InlineData("refresh_failure")]
    [InlineData("account_change")]
    [InlineData("server_change")]
    public async Task DirectConnectionAuthBindingWithdrawsUsingTheEndingSession(string transition)
    {
        const string prefix = "/base";
        const string logoutPath = prefix + "/api/v2/auth/logout";
        var handler = new ScriptedHandler
        {
            Respond = request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
            {
                ("GET", prefix + DirectConnectionsApi.CapabilityPath) => JsonAnswer(CapabilityJson),
                ("GET", prefix + DirectConnectionsApi.ServerIdentityPath) => JsonAnswer("{\"server_id\":\"" + ServerId + "\"}"),
                ("POST", prefix + DirectConnectionsApi.EnrollmentPath) =>
                    JsonAnswer("{\"ticket\":\"" + Ticket(1) + "\",\"expires_at\":\"2026-12-09T12:10:00Z\"}"),
                ("DELETE", prefix + DirectConnectionsApi.EnrollmentPath) or ("POST", logoutPath) => new(HttpStatusCode.NoContent),
                ("POST", prefix + "/api/v2/auth/refresh") => new(HttpStatusCode.Unauthorized),
                _ => new(HttpStatusCode.NotFound),
            },
        };
        using var http = new HttpClient(handler);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://dc-fixture.invalid" + prefix);
        client.SetDeviceMetadata("device-fixture", "Fixture", "windows");
        var credentials = new DirectConnectionMemoryCredentials();
        using var auth = new AuthService(client, new AuthApi(client), credentials);
        var api = new DirectConnectionsApi(client);
        var engine = new FakeDirectEngineHost();
        await using var service = new DirectConnectionService(api, engine, new DirectConnectionNodeKeyStore(credentials),
            time: new DirectConnectionTestClock(), log: new DirectConnectionCaptureLog(), instanceLock: new FakeDirectConnectionInstanceLock());
        using var binding = new DirectConnectionAuthBinding(auth, api, service);
        auth.SetTokens("ending-access", "ending-refresh", expiresIn: 0);
        auth.SelectProfile("ending-profile", "ending-proof");
        auth.SetCurrentUser(new() { Id = "account-1" });
        await service.SettleAsync().WaitAsync(Bound);
        engine.RaiseStarted();
        await service.SettleAsync().WaitAsync(Bound);
        Assert.True(service.CanRequestDirect);

        switch (transition)
        {
            case "logout": auth.Logout(); break;
            case "logout_async": await auth.LogoutAsync().WaitAsync(Bound); break;
            case "refresh_failure": Assert.False(await auth.TryRefreshAsync().WaitAsync(Bound)); break;
            case "account_change":
                auth.SetTokens("replacement-access", "replacement-refresh", expiresIn: 0);
                auth.SetCurrentUser(new() { Id = "account-2" });
                break;
            case "server_change": auth.ConfigureServer("https://replacement.invalid"); break;
        }
        await service.SettleAsync().WaitAsync(Bound);

        var withdrawal = Assert.Single(handler.Requests, request => request.Method == HttpMethod.Delete);
        Assert.Equal(prefix + DirectConnectionsApi.EnrollmentPath, withdrawal.Path);
        Assert.Equal("dc-fixture.invalid", withdrawal.Authority);
        Assert.Equal("Bearer ending-access", withdrawal.Headers["Authorization"]);
        Assert.Equal("device-fixture", withdrawal.Headers["X-Silo-Device-Id"]);
        Assert.Equal("ending-profile", withdrawal.Headers["X-Profile-Id"]);
        Assert.Equal("ending-proof", withdrawal.Headers["X-Profile-Token"]);
        Assert.False(service.CanRequestDirect);
        if (transition == "logout_async")
            Assert.Equal(new[] { withdrawal.Path, logoutPath }, handler.Requests.TakeLast(2).Select(request => request.Path));
        if (transition == "account_change")
        {
            Assert.Equal("replacement-access", client.AccessToken);
            Assert.Equal(2, engine.Starts.Count);
        }
        else Assert.Null(client.AccessToken);
    }

    private static SiloApiClient GetClient(DirectConnectionsApi api)
        => (SiloApiClient)typeof(DirectConnectionsApi).GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Single(field => field.FieldType == typeof(SiloApiClient)).GetValue(api)!;

    [Fact]
    public async Task DirectConnectionApiRefusesARequestForAnEndedSession()
    {
        var (api, handler, session) = Api();
        var stale = session with { AuthenticationGeneration = session.AuthenticationGeneration - 1 };
        Assert.Equal(DirectConnectionsCapabilityOutcome.SessionChanged, (await api.GetCapabilityAsync(stale, null, default).WaitAsync(Bound)).Outcome);
        Assert.Equal(DirectConnectionServerIdentityOutcome.SessionChanged, (await api.GetServerIdentityAsync(stale, default).WaitAsync(Bound)).Outcome);
        Assert.Equal(DirectConnectionEnrollOutcome.SessionChanged, (await api.EnrollAsync(stale, DeviceNodeKey, "automatic", default).WaitAsync(Bound)).Outcome);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("direct_device_limit", 409, DirectConnectionEnrollOutcome.DeviceLimit)]
    [InlineData("direct_node_key_conflict", 409, DirectConnectionEnrollOutcome.NodeKeyConflict)]
    [InlineData("capability_disabled", 409, DirectConnectionEnrollOutcome.CapabilityDisabled)]
    [InlineData("session_expired", 401, DirectConnectionEnrollOutcome.SessionExpired)]
    [InlineData("permission_denied", 403, DirectConnectionEnrollOutcome.PermissionDenied)]
    [InlineData("dependency_unavailable", 503, DirectConnectionEnrollOutcome.DependencyUnavailable)]
    [InlineData("not_found", 404, DirectConnectionEnrollOutcome.NotFound)]
    [InlineData("conflict", 409, DirectConnectionEnrollOutcome.Failed)]
    public void DirectConnectionEnrollProblemsMapToOutcomes(string code, int status, DirectConnectionEnrollOutcome outcome)
        => Assert.Equal(outcome, DirectConnectionsApi.MapEnrollProblem(new ApiException(code, "problem", status)).Outcome);

    [Fact]
    public void DirectConnectionEnrollProblemRetryAfterIsClamped()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), DirectConnectionsApi.MapEnrollProblem(new ApiException("dependency_unavailable", "x", 503)).RetryAfter);
        Assert.Equal(TimeSpan.FromSeconds(1), DirectConnectionsApi.MapEnrollProblem(new ApiException("dependency_unavailable", "x", 503, retryAfterSeconds: 0)).RetryAfter);
        Assert.Equal(TimeSpan.FromMinutes(5), DirectConnectionsApi.MapEnrollProblem(new ApiException("dependency_unavailable", "x", 503, retryAfterSeconds: 86400)).RetryAfter);
        Assert.Equal(DirectConnectionEnrollOutcome.InvalidNodeKey,
            DirectConnectionsApi.MapEnrollProblem(new ApiException("validation_failed", "x", 422) { FieldErrors = [new("body.node_key", "invalid", null)] }).Outcome);
    }

    [Fact]
    public void DirectConnectionCapabilityStunListFollowsTheHelperLimits()
    {
        static string With(IEnumerable<string> stun) => CapabilityJson.Replace("[\"stun.example:3478\"]", JsonSerializer.Serialize(stun));
        Assert.NotNull(DirectConnectionsApi.ParseCapability(Encoding.UTF8.GetBytes(With(Enumerable.Repeat("stun.example:3478", 16)))));
        Assert.Null(DirectConnectionsApi.ParseCapability(Encoding.UTF8.GetBytes(With(Enumerable.Repeat("stun.example:3478", 17)))));
        Assert.NotNull(DirectConnectionsApi.ParseCapability(Encoding.UTF8.GetBytes(With([new string('s', 256) + ":3478"]))));
        Assert.Null(DirectConnectionsApi.ParseCapability(Encoding.UTF8.GetBytes(With([new string('s', 257) + ":3478"]))));
    }

    [Fact]
    public void DirectConnectionCapabilityWithADrainingHostParses()
    {
        var capability = DirectConnectionsApi.ParseCapability(Encoding.UTF8.GetBytes(CapabilityJson.Replace("\"state\":\"available\"}]", "\"state\":\"draining\"}]")))!;
        Assert.Equal("draining", capability.ApiHost!.State);
        Assert.True(DirectConnectionRules.IsDraining(capability));
    }

    // ---- Node key store and Credential Manager ----

    [Fact]
    public void DirectConnectionNodeKeyIsScopedByServerIdentityAndAccount()
    {
        var credentials = new DirectConnectionMemoryCredentials();
        var store = new DirectConnectionNodeKeyStore(credentials);
        string Hex(DirectNodePrivateKey key) { using (key) return key.ToHex(); }
        var a = Hex(store.GetOrCreate("https://one.example", ServerId, "account-1"));
        Assert.Equal(a, Hex(store.GetOrCreate("https://two.example", ServerId, "account-1")));
        Assert.NotEqual(a, Hex(store.GetOrCreate("https://one.example", OtherServerId, "account-1")));
        Assert.NotEqual(a, Hex(store.GetOrCreate("https://one.example", ServerId, "account-2")));
        // The address remembers both identities it reached, each once.
        Assert.Equal(new[] { ServerId, OtherServerId },
            DirectConnectionNodeKeyStore.ReadIdentities(credentials.LoadCredential("https://one.example", DirectConnectionNodeKeyStore.ServerIdentityKey)));
        Assert.Equal(new[] { ServerId },
            DirectConnectionNodeKeyStore.ReadIdentities(credentials.LoadCredential("https://two.example", DirectConnectionNodeKeyStore.ServerIdentityKey)));
        var replaced = Hex(store.Replace("https://one.example", ServerId, "account-1"));
        Assert.NotEqual(a, replaced);
        store.Delete(ServerId, "account-1");
        Assert.Null(credentials.LoadCredential(DirectConnectionNodeKeyStore.ServerScope(ServerId), DirectConnectionNodeKeyStore.KeyName("account-1")));
        // Escaping keeps an id from reaching another scope or account.
        Assert.DoesNotContain(':', DirectConnectionNodeKeyStore.ServerScope("a:b*c")[DirectConnectionNodeKeyStore.ServerScopePrefix.Length..]);
        Assert.DoesNotContain('*', DirectConnectionNodeKeyStore.ServerScope("a:b*c"));
        Assert.Equal("direct_node_key:a%3Ab", DirectConnectionNodeKeyStore.KeyName("a:b"));
        Assert.Equal("DirectNodePrivateKey <redacted>", DirectNodePrivateKey.Generate().ToString());
    }

    [Fact]
    public void DirectConnectionDeleteAllForServerRemovesTheIdentityKeysInWindowsCredentialManager()
    {
        // Synthetic entries only: an .invalid address and a random identity, removed in finally.
        var run = Guid.NewGuid().ToString("N");
        var url = $"https://dc-test-{run}.invalid";
        var otherUrl = $"https://dc-test-other-{run}.invalid";
        var serverId = "dc-test-" + run;
        var otherServerId = "dc-test-other-" + run;
        var vault = new CredentialStore();
        var keys = new DirectConnectionNodeKeyStore(vault);
        try
        {
            keys.GetOrCreate(url, serverId, "account-a").Dispose();
            keys.GetOrCreate(url, serverId, "account-b").Dispose();
            keys.GetOrCreate(otherUrl, otherServerId, "account-a").Dispose();
            // The same address later reached a second identity: forgetting the address removes both.
            var secondId = "dc-test-second-" + run;
            keys.GetOrCreate(url, secondId, "account-a").Dispose();
            Assert.NotNull(vault.LoadCredential(DirectConnectionNodeKeyStore.ServerScope(serverId), DirectConnectionNodeKeyStore.KeyName("account-a")));

            vault.DeleteAllForServer(url);
            Assert.Null(vault.LoadCredential(DirectConnectionNodeKeyStore.ServerScope(serverId), DirectConnectionNodeKeyStore.KeyName("account-a")));
            Assert.Null(vault.LoadCredential(DirectConnectionNodeKeyStore.ServerScope(serverId), DirectConnectionNodeKeyStore.KeyName("account-b")));
            Assert.Null(vault.LoadCredential(DirectConnectionNodeKeyStore.ServerScope(secondId), DirectConnectionNodeKeyStore.KeyName("account-a")));
            Assert.Null(vault.LoadCredential(url, DirectConnectionNodeKeyStore.ServerIdentityKey));
            Assert.NotNull(vault.LoadCredential(DirectConnectionNodeKeyStore.ServerScope(otherServerId), DirectConnectionNodeKeyStore.KeyName("account-a")));
        }
        finally
        {
            vault.DeleteAllForServer(url);
            vault.DeleteAllForServer(otherUrl);
        }
        Assert.Null(vault.LoadCredential(DirectConnectionNodeKeyStore.ServerScope(otherServerId), DirectConnectionNodeKeyStore.KeyName("account-a")));
    }

    [Fact]
    public void DirectConnectionPathSettingIsClientLocalAndDefaultsToAutomatic()
    {
        var settings = new AppSettings();
        Assert.Null(settings.PlaybackConnectionPath);
        Assert.Equal("automatic", DirectConnectionValues.NormalizeConnectionPath(settings.PlaybackConnectionPath));
        Assert.Equal("direct_only", DirectConnectionValues.NormalizeConnectionPath("direct_only"));
        Assert.Equal("automatic", DirectConnectionValues.NormalizeConnectionPath("DIRECT_ONLY"));
    }

    // ---- Rules ----

    [Theory]
    [InlineData("https://silo.example/base", "silo.example")]
    [InlineData("https://Silo.Example:8443/base/", "silo.example:8443")]
    [InlineData("https://silo.example:443", "silo.example")]
    [InlineData("https://[::1]:9443/", "[::1]:9443")]
    [InlineData("https://bücher.example/", "xn--bcher-kva.example")]
    [InlineData("http://silo.example", null)]
    public void DirectConnectionAuthorityIsTheSavedHostAndPort(string savedBaseUrl, string? expected)
        => Assert.Equal(expected, DirectConnectionRules.Authority(savedBaseUrl));

    [Fact]
    public void DirectConnectionDrainingIsRefusedOnlyWithoutARunningHelper()
    {
        var draining = Capability(hostState: "draining");
        Assert.Equal("host_draining", DirectConnectionRules.Refusal(draining, ServerUrl, null));
        Assert.Null(DirectConnectionRules.Refusal(draining, ServerUrl, ["1"], helperRunning: true));
        Assert.Equal("host_unavailable", DirectConnectionRules.Refusal(Capability(hostState: "unavailable"), ServerUrl, ["1"], helperRunning: true));
    }

    [Theory]
    [InlineData("stun.example:3478", true)]
    [InlineData("192.0.2.1:19302", true)]
    [InlineData("[2001:db8::1]:3478", true)]
    [InlineData("stun.example", false)]
    [InlineData("stun.example:0", false)]
    [InlineData("stun.example:65536", false)]
    [InlineData("2001:db8::1:3478", false)]
    [InlineData("stun.example:34a", false)]
    [InlineData("user@stun.example:3478", false)]
    public void DirectConnectionStunServersMustBeHostAndPort(string value, bool valid)
    {
        Assert.Equal(valid, DirectConnectionRules.IsStunServer(value));
        Assert.Equal(valid ? null : "invalid_document", DirectConnectionRules.Refusal(Capability(stun: [value]), ServerUrl, null));
    }

    [Fact]
    public void DirectConnectionApiCallsUseWindowsTrustWithoutACertificateOverride()
        => Assert.Null(SiloHttpClientFactory.CreateHandler().SslOptions.RemoteCertificateValidationCallback);

    // ---- Gateway pipe ----

    [Fact]
    public async Task DirectConnectionGatewayConnectsOnlyToThePipeOfTheHelperProcess()
    {
        var name = DirectEngineHost.NewPipeName();
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var accepted = server.WaitForConnectionAsync();
        var gateway = new DirectConnectionGateway(name, GatewayToken, Environment.ProcessId, 3, ServerUrl);
        await using var stream = await gateway.ConnectAsync(default).AsTask().WaitAsync(Bound);
        await accepted.WaitAsync(Bound);
        // A pipe with no buffer completes a write only once it is read: start the read first.
        var buffer = new byte[16];
        var read = server.ReadAtLeastAsync(buffer, 16).AsTask();
        await stream.WriteAsync("GET / HTTP/1.1\r\n"u8.ToArray()).AsTask().WaitAsync(Bound);
        Assert.Equal(16, await read.WaitAsync(Bound));
        Assert.Equal(3, gateway.Generation);
        Assert.DoesNotContain(GatewayToken, gateway.ToString());
    }

    [Fact]
    public async Task DirectConnectionGatewayRefusesAPipeServedByAnotherProcess()
    {
        var name = DirectEngineHost.NewPipeName();
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accepted = server.WaitForConnectionAsync();
        var gateway = new DirectConnectionGateway(name, GatewayToken, Environment.ProcessId + 4, 1, ServerUrl);
        var refused = await Assert.ThrowsAsync<DirectConnectionGatewayException>(() => gateway.ConnectAsync(default).AsTask().WaitAsync(Bound));
        Assert.Equal("gateway_process_mismatch", refused.Reason);
        await accepted.WaitAsync(TimeSpan.FromSeconds(10));
        // The client end was closed: the server reads the end of the stream.
        Assert.Equal(0, await server.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task DirectConnectionGatewayWithoutAServerIsUnreachable()
    {
        var gateway = new DirectConnectionGateway(DirectEngineHost.NewPipeName(), GatewayToken, Environment.ProcessId, 1, ServerUrl);
        var refused = await Assert.ThrowsAsync<DirectConnectionGatewayException>(() => gateway.ConnectAsync(default).AsTask().WaitAsync(Bound));
        Assert.Equal("gateway_unreachable", refused.Reason);
    }

    [Theory]
    [InlineData("other.pipe.name")]
    [InlineData("SiloPlayer.DirectEngine.\\..\\x")]
    [InlineData("SiloPlayer.DirectEngine.a/b")]
    public void DirectConnectionGatewayRefusesForeignPipeNames(string name)
        => Assert.Throws<ArgumentException>(() => new DirectConnectionGateway(name, GatewayToken, 1, 1, ServerUrl));

    // ---- Instance lock ----

    [Fact]
    public async Task DirectConnectionNamedMutexAllowsOneHolderPerServerIdentityAndAccount()
    {
        var lockProvider = new NamedMutexDirectConnectionInstanceLock();
        var server = "dc-test-" + Guid.NewGuid().ToString("N");
        var first = lockProvider.TryAcquire(server, "account-1");
        Assert.NotNull(first);
        try
        {
            Assert.Null(lockProvider.TryAcquire(server, "account-1"));
            using (var other = lockProvider.TryAcquire(server, "account-2")) Assert.NotNull(other);
        }
        finally { first!.Dispose(); }

        IDisposable? again = null;
        await DirectConnectionWait.UntilAsync(() => (again = lockProvider.TryAcquire(server, "account-1")) != null, "lock after release");
        again!.Dispose();
    }

    [Fact]
    public void DirectConnectionMutexNameHidesTheIds()
    {
        var name = NamedMutexDirectConnectionInstanceLock.MutexName("server-abc", "account-xyz");
        Assert.Matches("^Local\\\\SiloPlayer\\.DirectConnection\\.[0-9a-f]{32}$", name);
        Assert.DoesNotContain("server-abc", name);
        Assert.DoesNotContain("account-xyz", name);
        Assert.Equal(name, NamedMutexDirectConnectionInstanceLock.MutexName("server-abc", "account-xyz"));
        Assert.NotEqual(NamedMutexDirectConnectionInstanceLock.MutexName("ab", "c"), NamedMutexDirectConnectionInstanceLock.MutexName("a", "bc"));
    }

    // ---- Protocol ----

    [Theory]
    [InlineData("{\"ev\":\"path\",\"state\":\"direct\",\"port_mapped\":true}", "direct", true)]
    [InlineData("{\"ev\":\"path\",\"state\":\"direct\",\"port_mapped\":false}", "direct", false)]
    [InlineData("{\"ev\":\"path\",\"state\":\"none\"}", "none", false)]
    [InlineData("{\"ev\":\"path\",\"state\":\"something_new\",\"port_mapped\":true}", "none", true)]
    public void DirectConnectionPathEventHasStateAndPortMapped(string line, string state, bool mapped)
        => Assert.Equal(new DirectEnginePath(state, mapped), DirectEngineProtocol.ParseEvent(Encoding.UTF8.GetBytes(line)));

    [Fact]
    public void DirectConnectionPongAndCoordinationEventsParse()
    {
        Assert.Equal(new DirectEnginePong(ulong.MaxValue), DirectEngineProtocol.ParseEvent("{\"ev\":\"pong\",\"id\":18446744073709551615}"u8));
        Assert.Equal(new DirectEngineCoordination("host_mismatch", null, null), DirectEngineProtocol.ParseEvent("{\"ev\":\"coordination\",\"state\":\"host_mismatch\"}"u8));
        Assert.Equal("invalid_event", Assert.Throws<DirectEngineProtocolException>(() => DirectEngineProtocol.ParseEvent("{\"ev\":\"pong\"}"u8)).Reason);
        Assert.Equal("invalid_event", Assert.Throws<DirectEngineProtocolException>(() => DirectEngineProtocol.ParseEvent("{\"ev\":\"pong\",\"id\":-1}"u8)).Reason);
        Assert.Null(DirectEngineProtocol.ParseEvent("{\"ev\":\"later\"}"u8));
        var started = Assert.IsType<DirectEngineStarted>(DirectEngineProtocol.ParseEvent(
            Encoding.UTF8.GetBytes("{\"ev\":\"started\",\"protocol\":1,\"node_key\":\"" + DeviceNodeKey + "\",\"udp_port\":5,\"protocol_revisions\":[\"1\"]}")));
        Assert.Equal(DeviceNodeKey, started.NodeKey);
    }

    [Fact]
    public void DirectConnectionPingAndStopCarryOnlyTheirMembers()
    {
        Assert.Equal("{\"op\":\"ping\",\"id\":42}\n", Encoding.UTF8.GetString(DirectEngineProtocol.BuildPing(42)));
        Assert.Equal("{\"op\":\"stop\"}\n", Encoding.UTF8.GetString(DirectEngineProtocol.BuildStop()));
        Assert.Equal("{\"op\":\"update\",\"policy\":{\"receive_window_mib\":32}}\n",
            Encoding.UTF8.GetString(DirectEngineProtocol.BuildUpdate(new(null, new(null, 32), null))));
    }

    [Fact]
    public async Task DirectConnectionLineReaderSplitsLinesAndRefusesAnOverlongOne()
    {
        var buffer = new DirectEngineProtocol.LineBuffer();
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":1}\r\n{\"b\":2}\npartial"));
        Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString((await DirectEngineProtocol.ReadLineAsync(input, buffer, default))!));
        Assert.Equal("{\"b\":2}", Encoding.UTF8.GetString((await DirectEngineProtocol.ReadLineAsync(input, buffer, default))!));
        Assert.Null(await DirectEngineProtocol.ReadLineAsync(input, buffer, default));

        using var longLine = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', DirectEngineProtocol.MaxLineBytes) + "\n"));
        Assert.Equal(DirectEngineProtocol.MaxLineBytes, (await DirectEngineProtocol.ReadLineAsync(longLine, new(), default))!.Length);
        using var tooLong = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', DirectEngineProtocol.MaxLineBytes + 1) + "\n"));
        Assert.Equal("line_too_long", (await Assert.ThrowsAsync<DirectEngineProtocolException>(
            () => DirectEngineProtocol.ReadLineAsync(tooLong, new(), default))).Reason);
    }

    [Fact]
    public void DirectConnectionStartParametersPrintNoKey()
    {
        var parameters = new DirectEngineStartParameters(new Uri("https://silo.example/dc"), "silo.example", new string('a', 64),
            new(ApiNodeKey, TlsPin), [], new(null, null), true);
        Assert.DoesNotContain(new string('a', 64), parameters.ToString());
    }

    // ---- Redaction ----

    [Fact]
    public void DirectConnectionLogRedactionRemovesSecretsAndQueries()
    {
        var text = "key " + new string('b', 64) + " nodekey:" + new string('c', 64) + " ticket=" + Ticket(9) +
            " url https://silo.example/a?api_key=zzz tok eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.abcdEFGH\u0007";
        var redacted = DirectConnectionLogRedaction.Redact(text, ["literal-secret-value"]);
        Assert.DoesNotContain(new string('b', 64), redacted);
        Assert.DoesNotContain(new string('c', 64), redacted);
        Assert.DoesNotContain(Ticket(9), redacted);
        Assert.DoesNotContain("api_key=zzz", redacted);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", redacted);
        Assert.DoesNotContain('\u0007', redacted);
        Assert.Equal("<redacted> here", DirectConnectionLogRedaction.Redact("literal-secret-value here", ["literal-secret-value"]));
        Assert.True(DirectConnectionLogRedaction.Redact(new string('x', 10_000) + " y").Length <= DirectConnectionLogRedaction.MaxLength + 1);
    }

    // ---- Job object (a real child process) ----

    [Fact]
    public async Task DirectConnectionJobObjectGivesTheChildOnlyItsEnvironmentNoChildrenAndEndsItWithTheJob()
    {
        const string marker = "SILO_DC_JOB_TEST_MARKER";
        Environment.SetEnvironmentVariable(marker, "visible-only-to-the-app");
        IDirectEngineProcess? process = null;
        try
        {
            var environment = DirectEngineHost.BuildEnvironment(Environment.GetEnvironmentVariable);
            var system = Environment.SystemDirectory;
            var spec = new DirectEngineLaunchSpec(Path.Combine(system, "cmd.exe"), system, environment)
            {
                Arguments = "/d /c echo {\"ev\":\"log\",\"level\":\"info\",\"msg\":\"from-job\"}& cmd /d /c echo nested-child& echo after-child& set& set /p x=",
            };
            process = JobObjectDirectEngineProcessLauncher.Instance.Start(spec);
            Assert.True(process.Id > 0);
            Assert.NotEqual(Environment.ProcessId, process.Id);

            using var output = new StreamReader(process.StandardOutput, Encoding.UTF8);
            var lines = new List<string>();
            while (true)
            {
                var line = await output.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
                Assert.NotNull(line);
                lines.Add(line!);
                if (line!.StartsWith("windir=", StringComparison.OrdinalIgnoreCase)) break;
            }

            // The first line is a control-protocol event, read as the host reads it.
            Assert.Equal(new DirectEngineLog("info", "from-job"), DirectEngineProtocol.ParseEvent(Encoding.UTF8.GetBytes(lines[0])));
            // One active process: the nested cmd could not start, the next command ran.
            Assert.DoesNotContain("nested-child", lines);
            Assert.Contains("after-child", lines);
            var names = lines.Where(l => l.Contains('=')).Select(l => l[..l.IndexOf('=')]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains("SystemRoot", names);
            Assert.Contains("windir", names);
            Assert.DoesNotContain(marker, names);
            Assert.DoesNotContain("USERPROFILE", names);
            Assert.DoesNotContain("APPDATA", names);
            Assert.DoesNotContain("PATH", names);
            Assert.False(process.Exited.IsCompleted);

            // Closing the job handle (what happens when the app ends) ends the child.
            JobObjectDirectEngineProcessLauncher.CloseJobForTest(process);
            await process.Exited.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            Environment.SetEnvironmentVariable(marker, null);
            if (process is { Exited.IsCompleted: false }) process.Kill();
            process?.Dispose();
        }
    }

    [Fact]
    public void DirectConnectionJobProcessCanBeDisposedWhileItsExitCallbackIsPending()
    {
        var system = Environment.SystemDirectory;
        var spec = new DirectEngineLaunchSpec(Path.Combine(system, "cmd.exe"), system,
            DirectEngineHost.BuildEnvironment(Environment.GetEnvironmentVariable)) { Arguments = "/d /c set /p x=" };
        for (var i = 0; i < 16; i++)
        {
            using var process = JobObjectDirectEngineProcessLauncher.Instance.Start(spec);
            process.Kill();
            process.Dispose();
            Assert.True(process.Exited.IsCompleted);
        }
    }

    [Fact]
    public void DirectConnectionEnvironmentBlockIsSortedAndDoubleTerminated()
    {
        var block = JobObjectDirectEngineProcessLauncher.EnvironmentBlock(new Dictionary<string, string> { ["windir"] = "W", ["TMP"] = "T", ["SystemRoot"] = "S" });
        Assert.Equal("SystemRoot=S\0TMP=T\0windir=W\0\0", block);
    }
}
