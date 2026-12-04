using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin.Users;

namespace SiloPlayer.Tests;

/// <summary>Who sets an account's access group (official Silo Server #5824), and the older-server gate in front of it.</summary>
public sealed class AdminUsersGroupManagementTests
{
    private const string Prefix = "web.admin.users.detail.access.groupManagement.";
    private const string CapabilitiesRequest = "GET /api/v2/admin/plugins/capabilities";
    private const string StateRequest = "GET /api/v2/admin/users/2/access-group-management";

    [Theory]
    [InlineData(true, true, "rule", "pinned")]
    [InlineData(true, false, "", "pinned")]
    [InlineData(false, false, "rule", "mappingOff")]
    [InlineData(false, true, "rule", "managedByRule")]
    [InlineData(false, true, "source_changed", "sourceChanged")]
    [InlineData(false, true, "no_match", "managedFallback")]
    [InlineData(false, true, "unknown", "managedFallback")]
    [InlineData(false, true, "stale", "managedFallback")]
    [InlineData(false, true, "", "managedFallback")]
    public void StatusSentenceFollowsPinnedThenManagedThenReason(bool pinned, bool managed, string reason, string expected) =>
        Assert.Equal(Prefix + expected, AdminUsersGroupManagement.StatusKey(pinned, managed, reason));

    [Fact]
    public void OfficialSentencesCarryTheProviderAndGroup()
    {
        var args = new (string, object?)[] { ("provider", "Acme"), ("group", "Gold") };
        Assert.Equal("Set by Acme’s group rules: Gold.", AdminUsersText.T(Prefix + "managedByRule", args));
        Assert.Equal("Acme’s group rules give the fallback group: Gold.", AdminUsersText.T(Prefix + "managedFallback", args));
        Assert.Equal("Acme’s group rules are off.", AdminUsersText.T(Prefix + "mappingOff", args));
        Assert.Equal("Let Acme’s groups decide", AdminUsersText.T(Prefix + "unpin", args));
        Assert.Equal("Keep this group", AdminUsersText.T(Prefix + "pin"));
        Assert.Equal("Couldn’t change who sets this group.", AdminUsersText.T(Prefix + "failed"));
    }

    [Theory]
    [InlineData("""{"group_mapping":true}""", true)]
    [InlineData("""{"group_mapping":false}""", false)]
    [InlineData("""{"state":"available"}""", false)]
    [InlineData("""{"group_mapping":"true"}""", false)]
    public void OnlyAnExplicitTrueGroupMappingMeansTheServerHasTheFeature(string json, bool expected) =>
        Assert.Equal(expected, AdminUsersGroupManagement.Supported(JsonNode.Parse(json)!.AsObject()));

    [Fact]
    public void ProviderLabelFollowsTheOfficialOrder()
    {
        static JsonObject Install(string json) => JsonNode.Parse(json)!.AsObject();
        const string capability = """{"type":"auth_provider.v1","display_name":" Capability ","metadata":{"display_name":" Declared "}}""";
        Assert.Equal("Saved", AdminUsersGroupManagement.ProviderLabel(Install($$$"""{"global_configs":[{"key":"display_name","value":{"value":" Saved "}}],"capabilities":[{{{capability}}}]}"""), "plugin"));
        Assert.Equal("Declared", AdminUsersGroupManagement.ProviderLabel(Install($$$"""{"global_configs":[{"key":"display_name","value":{"value":"  "}}],"capabilities":[{{{capability}}}]}"""), "plugin"));
        Assert.Equal("Capability", AdminUsersGroupManagement.ProviderLabel(Install("""{"capabilities":[{"type":"auth_provider.v1","display_name":"Capability","metadata":{"display_name":7}}]}"""), "plugin"));
        Assert.Equal("Presented", AdminUsersGroupManagement.ProviderLabel(Install("""{"presentation":{"display_name":"Presented"},"capabilities":[]}"""), "plugin"));
        Assert.Equal("plugin", AdminUsersGroupManagement.ProviderLabel(Install("{}"), "plugin"));
        Assert.Equal("plugin", AdminUsersGroupManagement.ProviderLabel(null, "plugin"));
    }

    [Fact]
    public void WriteBodyIsExactlyThePinnedFlagAndMatchesTheContract()
    {
        foreach (var pinned in new[] { true, false })
        {
            var body = AdminUsersGroupManagement.Body(pinned);
            Assert.Equal($$"""{"pinned":{{(pinned ? "true" : "false")}}}""", body.ToJsonString());
            AdminUsersContract.Validate(AdminUsersContract.Schema("AdminAccountGroupManagementUpdateInputBody"), body);
        }
        Assert.ThrowsAny<ArgumentException>(() => AdminUsersContract.Validate(AdminUsersContract.Schema("AdminAccountGroupManagementUpdateInputBody"), new JsonObject()));
        Assert.ThrowsAny<ArgumentException>(() => AdminUsersContract.Validate(AdminUsersContract.Schema("AdminAccountGroupManagementUpdateInputBody"), new JsonObject { ["pinned"] = "yes" }));
    }

    [Fact]
    public async Task OlderServerShowsNothingAndNeverReceivesTheAccountRoute()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        kit.Http.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath == "/api/v2/admin/plugins/capabilities"
            ? AdminMonitorKit.Json("""{"type":"not_found","title":"Not found","status":404}""", HttpStatusCode.NotFound) : Reply(request));
        var api = new AdminUsersApi(kit.Client);
        var reader = new AdminUsersGroupManagementReader();
        Assert.Equal(GroupManagementReadKind.Unavailable, (await reader.ReadAsync(api, lease, "2")).Kind);
        Assert.Equal(GroupManagementReadKind.Unavailable, (await reader.ReadAsync(api, lease, "3")).Kind);
        Assert.Equal([CapabilitiesRequest], kit.Http.Requests.ToArray());
    }

    [Theory]
    [InlineData("""{"state":"available","allowed":true,"group_mapping":false}""")]
    [InlineData("""{"state":"available","allowed":true}""")]
    public async Task AFalseOrMissingGroupMappingShowsNothingAndSendsNoAccountRequest(string capabilities)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        kit.Http.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath == "/api/v2/admin/plugins/capabilities" ? AdminMonitorKit.Json(capabilities) : Reply(request));
        Assert.Equal(GroupManagementReadKind.Unavailable, (await new AdminUsersGroupManagementReader().ReadAsync(new(kit.Client), lease, "2")).Kind);
        Assert.Equal([CapabilitiesRequest], kit.Http.Requests.ToArray());
    }

    [Fact]
    public async Task SupportingServerIsAskedOnceAndThenReadPerAccountWithTheInstalledProviderName()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        kit.Http.Respond = (request, _) => Task.FromResult(Reply(request, supported: true));
        var api = new AdminUsersApi(kit.Client);
        var reader = new AdminUsersGroupManagementReader();
        var first = await reader.ReadAsync(api, lease, "2");
        Assert.Equal(GroupManagementReadKind.Ready, first.Kind);
        var provider = Assert.IsType<JsonObject>(first.State!["provider"]);
        Assert.Equal("Acme SSO", await api.ReadProviderLabelAsync(lease, provider.Text("installation_id"), provider.Text("plugin_id")));
        Assert.True(first.State.Flag("pending") == false && first.State.Flag("pinned") == false);
        await reader.ReadAsync(api, lease, "2");
        Assert.Single(kit.Http.Requests, request => request == CapabilitiesRequest);
        Assert.Equal(2, kit.Http.Requests.Count(request => request == StateRequest));
    }

    [Fact]
    public async Task AnAccountWithNoMappedProviderReadsAsReadyWithoutAProvider()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        kit.Http.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/access-group-management")
            ? AdminMonitorKit.Json("""{"pinned":false,"pending":false}""") : Reply(request, supported: true));
        var read = await new AdminUsersGroupManagementReader().ReadAsync(new(kit.Client), lease, "2");
        Assert.Equal(GroupManagementReadKind.Ready, read.Kind);
        Assert.Null(read.State!["provider"]);
    }

    [Fact]
    public async Task FailedCapabilityReadShowsNothingAndIsAskedAgain()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var fail = true;
        kit.Http.Respond = (request, _) => Task.FromResult(fail && request.RequestUri!.AbsolutePath == "/api/v2/admin/plugins/capabilities"
            ? AdminMonitorKit.Json("{}", HttpStatusCode.ServiceUnavailable) : Reply(request, supported: true));
        var api = new AdminUsersApi(kit.Client);
        var reader = new AdminUsersGroupManagementReader();
        Assert.Equal(GroupManagementReadKind.Unavailable, (await reader.ReadAsync(api, lease, "2")).Kind);
        Assert.DoesNotContain(kit.Http.Requests, request => request == StateRequest);
        fail = false;
        Assert.Equal(GroupManagementReadKind.Ready, (await reader.ReadAsync(api, lease, "2")).Kind);
    }

    [Fact]
    public async Task FailedAccountReadOnASupportingServerIsAFailureWithARetry()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var fail = true;
        kit.Http.Respond = (request, _) => Task.FromResult(fail && request.RequestUri!.AbsolutePath.EndsWith("/access-group-management")
            ? AdminMonitorKit.Json("{}", HttpStatusCode.InternalServerError) : Reply(request, supported: true));
        var api = new AdminUsersApi(kit.Client);
        var reader = new AdminUsersGroupManagementReader();
        Assert.Equal(GroupManagementReadKind.Failed, (await reader.ReadAsync(api, lease, "2")).Kind);
        fail = false;
        Assert.Equal(GroupManagementReadKind.Ready, (await reader.ReadAsync(api, lease, "2")).Kind);
        Assert.Single(kit.Http.Requests, request => request == CapabilitiesRequest);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangeIsSentOnceWithTheOfficialBodyAndNoAuthenticationReplay(bool pinned)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var refreshes = 0;
        kit.Client.SetTokenRefresher(_ => { refreshes++; return Task.FromResult(true); });
        var writes = new List<string>();
        kit.Http.Respond = (request, _) =>
        {
            if (request.Method == HttpMethod.Get) return Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/access-group-management")
                ? AdminMonitorKit.Json(State(!pinned).ToJsonString()) : Reply(request, supported: true));
            writes.Add(request.Method + " " + request.RequestUri!.PathAndQuery);
            return Task.FromResult(AdminMonitorKit.Json("""{"pinned":true,"pending":false}""", HttpStatusCode.Unauthorized));
        };
        var api = new AdminUsersApi(kit.Client);
        var review = await api.ReviewAsync(lease, "2");
        await Assert.ThrowsAnyAsync<Exception>(() => api.WriteAsync(lease, review, Change(review, State(!pinned), pinned)));
        Assert.Equal(["PUT /api/v2/admin/users/2/access-group-management"], writes);
        Assert.Equal(0, refreshes);
        Assert.Equal($$"""{"pinned":{{(pinned ? "true" : "false")}}}""", kit.Http.Bodies.Last());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeIsRefusedBeforeSendingWhenTheServerNoLongerHasTheFeature(bool missingRoute)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var supported = true;
        var writes = 0;
        kit.Http.Respond = (request, _) =>
        {
            if (request.Method != HttpMethod.Get) { writes++; return Task.FromResult(AdminMonitorKit.Json("{}")); }
            if (!supported && missingRoute && request.RequestUri!.AbsolutePath == AdminUsersGroupManagement.CapabilitiesPath)
                return Task.FromResult(AdminMonitorKit.Json("{}", HttpStatusCode.NotFound));
            return Task.FromResult(Reply(request, supported));
        };
        var api = new AdminUsersApi(kit.Client);
        var reader = new AdminUsersGroupManagementReader();
        var review = await api.ReviewAsync(lease, "2");
        var displayed = await reader.ReadAsync(api, lease, "2");
        Assert.Equal(GroupManagementReadKind.Ready, displayed.Kind);
        supported = false;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => api.WriteAsync(lease, review, Change(review, displayed.State!)));
        Assert.Equal(AdminUsersGroupManagement.CapabilitiesPath, AdminUsersApi.RefusedReadPath(error));
        reader.MarkUnsupported(lease.Epoch);
        Assert.Equal(GroupManagementReadKind.Unavailable, (await reader.ReadAsync(api, lease, "2")).Kind);
        Assert.Single(kit.Http.Requests, request => request == StateRequest);
        Assert.Equal(0, writes);
        supported = true;
        Assert.Equal(GroupManagementReadKind.Ready, (await reader.ReadAsync(api, lease, "2", reprobeUnsupported: true)).Kind);
        Assert.Equal(2, kit.Http.Requests.Count(request => request == StateRequest));
    }

    [Fact]
    public async Task ChangeIsRefusedForAnAccountTheViewerCannotSetPolicyFor()
    {
        using var kit = AdminMonitorKit.Create(accountId: "9");
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var writes = 0;
        kit.Http.Respond = (request, _) =>
        {
            if (request.Method != HttpMethod.Get) { writes++; return Task.FromResult(AdminMonitorKit.Json("{}")); }
            return Task.FromResult(Reply(request, supported: true, targetRole: "admin", viewerId: "9"));
        };
        var api = new AdminUsersApi(kit.Client);
        var review = await api.ReviewAsync(lease, "2");
        await Assert.ThrowsAnyAsync<Exception>(() => api.WriteAsync(lease, review, Change(review, State())));
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"installation_id\":\"5\",\"managed\":true}")]
    [InlineData("{\"installation_id\":5,\"plugin_id\":\"silo.auth.oidc\",\"managed\":true}")]
    [InlineData("{\"installation_id\":\"5\",\"plugin_id\":\"silo.auth.oidc\",\"managed\":\"false\"}")]
    public async Task IncompleteProviderIsAFailedStateRead(string provider)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        kit.Http.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/access-group-management")
            ? AdminMonitorKit.Json("{\"pinned\":false,\"pending\":false,\"provider\":" + provider + "}") : Reply(request));
        var read = await new AdminUsersGroupManagementReader().ReadAsync(new(kit.Client), lease, "2");
        Assert.Equal(GroupManagementReadKind.Failed, read.Kind);
        Assert.Null(read.State);
    }

    [Fact]
    public async Task InventoryTimeoutKeepsStateWithPluginIdButStateTimeoutFailsTheRead()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var slowState = false;
        kit.Http.Respond = async (request, token) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/plugins/installations")) await Task.Delay(Timeout.Infinite, token);
            if (slowState && path.EndsWith("/access-group-management")) throw new TaskCanceledException("Management request timed out.");
            return Reply(request);
        };
        var api = new AdminUsersApi(kit.Client);
        var reader = new AdminUsersGroupManagementReader();
        var ready = await reader.ReadAsync(api, lease, "2");
        Assert.Equal(GroupManagementReadKind.Ready, ready.Kind);
        var provider = Assert.IsType<JsonObject>(ready.State!["provider"]);
        Assert.DoesNotContain(kit.Http.Requests, request => request.Contains("/plugins/installations"));
        Assert.Equal("silo.auth.oidc", await api.ReadProviderLabelAsync(lease, provider.Text("installation_id"), provider.Text("plugin_id")));
        slowState = true;
        Assert.Equal(GroupManagementReadKind.Failed, (await reader.ReadAsync(api, lease, "2")).Kind);
    }

    [Theory]
    [InlineData("group")]
    [InlineData("pin")]
    [InlineData("provider")]
    public async Task AChangeSinceTheDisplayedReviewStopsThePut(string changed)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var assignedGroup = "2";
        var state = State();
        kit.Http.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/access-group-management")
            ? AdminMonitorKit.Json(state.ToJsonString()) : Reply(request, group: assignedGroup));
        var api = new AdminUsersApi(kit.Client);
        var review = await api.ReviewAsync(lease, "2");
        var displayed = await api.ReadGroupManagementAsync(lease, "2");
        switch (changed)
        {
            case "group": assignedGroup = "3"; break;
            case "pin": state["pinned"] = true; break;
            case "provider": state["provider"]!["installation_id"] = "6"; break;
        }
        await Assert.ThrowsAsync<AdminUsersReviewRequiredException>(() => api.WriteAsync(lease, review, Change(review, displayed)));
        Assert.DoesNotContain(kit.Http.Requests, request => request.StartsWith("PUT ", StringComparison.Ordinal));
    }

    private static AdminUsersWrite Change(AdminUserReview review, JsonObject reviewed, bool pinned = true) =>
        new(AdminUsersOperation.SetGroupManagement, AdminUsersGroupManagement.Body(pinned),
            Readbacks: [new(AdminUsersGroupManagement.Path(review.User.Text("id")), reviewed)]);

    private static JsonObject State(bool pinned = false) => new()
    {
        ["pinned"] = pinned, ["pending"] = false,
        ["provider"] = new JsonObject { ["installation_id"] = "5", ["plugin_id"] = "silo.auth.oidc", ["managed"] = true, ["expected_access_group_id"] = "2", ["reason"] = "rule" },
    };

    private static HttpResponseMessage Reply(HttpRequestMessage request, bool supported = true, string targetRole = "user", string viewerId = "1", string group = "2")
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/v2/admin/users/capabilities")
            return AdminMonitorKit.Json("""{"available":true,"allowed":true,"state":"available","guarded_configuration":true,"access_groups":true}""");
        if (path == "/api/v2/admin/plugins/capabilities")
            return AdminMonitorKit.Json($$"""{"state":"available","allowed":true,"env_declarations":true,"revision":"r","group_mapping":{{(supported ? "true" : "false")}}}""");
        if (path == "/api/v2/admin/plugins/installations")
            return AdminMonitorKit.Json("""{"items":[{"id":"5","plugin_id":"silo.auth.oidc","capabilities":[{"type":"auth_provider.v1","id":"c","display_name":"OIDC"}],"global_configs":[{"key":"display_name","value":{"value":"Acme SSO"}}]}],"page":{"has_more":false,"next_cursor":""}}""");
        if (path.EndsWith("/access-group-management"))
            return AdminMonitorKit.Json("""{"pinned":false,"pending":false,"provider":{"installation_id":"5","plugin_id":"silo.auth.oidc","mapping_state":"on","managed":true,"groups":[],"groups_seen_at":null,"expected_access_group_id":"2","reason":"rule"}}""");
        var id = path.Split('/').Last();
        var account = new JsonObject
        {
            ["id"] = id, ["username"] = "Synthetic" + id, ["email"] = "fixture@example.test", ["role"] = id == viewerId ? "admin" : targetRole,
            ["is_owner"] = id == "1", ["enabled"] = true, ["access_group_id"] = group,
        };
        var reply = AdminMonitorKit.Json(account.ToJsonString());
        reply.Headers.ETag = new EntityTagHeaderValue("\"account-v1\"");
        return reply;
    }
}
