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
    [InlineData("reason")]
    [InlineData("expected group")]
    [InlineData("managed")]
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
            case "reason": state["provider"]!["reason"] = "no_match"; break;
            case "expected group": state["provider"]!["expected_access_group_id"] = "3"; break;
            case "managed": state["provider"]!["managed"] = false; break;
        }
        await Assert.ThrowsAsync<AdminUsersReviewRequiredException>(() => api.WriteAsync(lease, review, Change(review, displayed)));
        Assert.DoesNotContain(kit.Http.Requests, request => request.StartsWith("PUT ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LastActivityChangesDoNotRefusePinOrUnpin(bool pin)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var activity = "2026-08-01T12:00:00Z";
        kit.Http.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath == AdminUsersGroupManagement.Path("2")
            ? AdminMonitorKit.Json(State(request.Method == HttpMethod.Put ? pin : !pin).ToJsonString()) : Reply(request, active: activity));
        var api = new AdminUsersApi(kit.Client);
        var review = await api.ReviewAsync(lease, "2");
        activity = "2026-08-01T12:01:00Z";
        await api.WriteAsync(lease, review, Change(review, State(!pin), pin));
        Assert.Single(kit.Http.Requests, request => request == "PUT " + AdminUsersGroupManagement.Path("2"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGroupOrRevisionChangeDuringTheCapabilityProbeStopsThePut(bool moveGroup)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var group = "2";
        var revision = 1;
        kit.Http.Respond = async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == AdminUsersGroupManagement.CapabilitiesPath)
            {
                probe.SetResult();
                await release.Task.WaitAsync(token);
            }
            return Reply(request, group: group, revision: revision);
        };
        var api = new AdminUsersApi(kit.Client);
        var review = await api.ReviewAsync(lease, "2");
        var state = await api.ReadGroupManagementAsync(lease, "2");
        var write = api.WriteAsync(lease, review, Change(review, state));
        await probe.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (moveGroup) group = "3";
        else revision++;
        release.SetResult();
        await Assert.ThrowsAsync<AdminUsersReviewRequiredException>(() => write);
        Assert.DoesNotContain(kit.Http.Requests, request => request.StartsWith("PUT ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PinIsNotSentWithoutAStrongAccountValidator(bool weak, bool confirmingReadOnly)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var targetReads = 0;
        const string account = "2";
        kit.Http.Respond = (request, _) =>
        {
            var reply = Reply(request);
            if (request.RequestUri!.AbsolutePath == AdminUsersApi.UserPath(account) && (++targetReads == 3 || !confirmingReadOnly))
                reply.Headers.ETag = weak ? new EntityTagHeaderValue("\"account-v1\"", isWeak: true) : null;
            return Task.FromResult(reply);
        };
        var api = new AdminUsersApi(kit.Client);
        var review = await api.ReviewAsync(lease, account);
        var state = await api.ReadGroupManagementAsync(lease, account);
        await Assert.ThrowsAsync<AdminUsersAccountValidatorUnavailableException>(() => api.WriteAsync(lease, review, Change(review, state)));
        Assert.Equal(confirmingReadOnly ? 3 : 2, targetReads);
        Assert.DoesNotContain(kit.Http.Requests, request => request.StartsWith("PUT ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MissingStrongValidatorDuringRecoveryOffersSeparateVerification(bool weak, bool confirmingReadOnly)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        using var workspace = new AdminUsersWorkspace(authority);
        var generation = workspace.Activate();
        const string account = "2";
        var pinned = false;
        var stripValidator = true;
        var recoveryAccountReads = 0;
        kit.Http.Respond = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == AdminUsersGroupManagement.Path(account))
            {
                if (request.Method == HttpMethod.Put) pinned = true;
                return Task.FromResult(AdminMonitorKit.Json(State(pinned).ToJsonString()));
            }
            var reply = Reply(request);
            if (pinned && stripValidator && path == AdminUsersApi.UserPath(account) && (++recoveryAccountReads == 2 || !confirmingReadOnly))
                reply.Headers.ETag = weak ? new EntityTagHeaderValue("\"account-v1\"", isWeak: true) : null;
            return Task.FromResult(reply);
        };
        var api = new AdminUsersApi(kit.Client);
        var review = await api.ReviewAsync(lease, account);
        var write = Change(review, State());
        await workspace.WriteAsync(generation, api, review, write);
        var reader = new AdminUsersGroupManagementReader();
        var unavailable = await workspace.ReadGroupManagementAsync(generation, api, reader, account, isAdmin: false);
        Assert.Equal(GroupManagementReadKind.AccountValidatorUnavailable, unavailable.Management.Kind);
        Assert.False(unavailable.Management.Unsupported);
        Assert.Null(unavailable.Receipt);
        var pending = Assert.IsType<AdminUsersReconciliation>(workspace.ReceiptReview(account, write.Operation));
        Assert.True(pending.GroupReadUnavailable);
        var edit = new AdminUsersWrite(AdminUsersOperation.UpdatePolicy, new JsonObject { ["access_group_id"] = "3" });
        Assert.True(workspace.NeedsGroupReviewFor(account, edit));
        workspace.AcceptVerifiedOutcome(generation, pending);
        Assert.False(workspace.NeedsGroupReviewFor(account, edit));
        Assert.True(workspace.NeedsGroupReviewFor(account, write));

        stripValidator = false;
        var recovered = await workspace.ReadGroupManagementAsync(generation, api, reader, account, isAdmin: false);
        Assert.Equal(GroupManagementReadKind.Ready, recovered.Management.Kind);
        Assert.True(workspace.AcceptGroupReadback(generation, Assert.IsType<AdminUsersReconciliation>(recovered.Receipt)));
        Assert.Single(kit.Http.Requests, request => request == "PUT " + AdminUsersGroupManagement.Path(account));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task PendingGroupWriteSurvivesPageReplacementAndRequiresBothReads(bool leaveDuringPut, bool confirmingReadTimesOut)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        using var first = new AdminUsersWorkspace(authority);
        using var replacement = new AdminUsersWorkspace(authority);
        var generation = first.Activate();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var group = "2";
        var pinned = true;
        var unavailable = false;
        var transientFailure = false;
        var failAccount = false;
        var failConfirmingManagement = false;
        var recoveryManagementReads = 0;
        kit.Http.Respond = async (request, token) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == AdminUsersGroupManagement.Path("2"))
            {
                if (request.Method == HttpMethod.Put)
                {
                    arrived.SetResult();
                    await release.Task.WaitAsync(token);
                    pinned = false;
                    group = "3";
                    throw new HttpRequestException("Unpin applied but the response was lost.");
                }
                if (failConfirmingManagement && ++recoveryManagementReads >= 2)
                {
                    if (confirmingReadTimesOut) throw new TaskCanceledException("Confirming management GET timed out.");
                    return AdminMonitorKit.Json("{}", HttpStatusCode.ServiceUnavailable);
                }
                return transientFailure ? AdminMonitorKit.Json("{}", HttpStatusCode.ServiceUnavailable) :
                    unavailable ? AdminMonitorKit.Json("{}", HttpStatusCode.NotFound) : AdminMonitorKit.Json(State(pinned).ToJsonString());
            }
            if (path == AdminUsersApi.UserPath("2") && failAccount) throw new TaskCanceledException("Account GET timed out.");
            if (request.Method == HttpMethod.Put) return AdminMonitorKit.Json("{}");
            return Reply(request, group: group);
        };
        var api = new AdminUsersApi(kit.Client);
        var review = await api.ReviewAsync(lease, "2");
        var reader = new AdminUsersGroupManagementReader();
        var write = first.WriteAsync(generation, api, review, Change(review, State(true), pinned: false));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        unavailable = true;
        var next = replacement.Activate();
        var managementReads = kit.Http.Requests.Count(request => request == StateRequest);
        Task<GroupManagementReadback>? inFlightRecovery = null;
        if (leaveDuringPut)
        {
            first.Suspend();
            first.Dispose();
            inFlightRecovery = replacement.ReadGroupManagementAsync(next, api, reader, "2", isAdmin: false);
            Assert.False(inFlightRecovery.IsCompleted);
            Assert.Equal(managementReads, kit.Http.Requests.Count(request => request == StateRequest));
        }
        release.SetResult();
        await Assert.ThrowsAsync<HttpRequestException>(() => write);
        if (inFlightRecovery != null) Assert.True((await inFlightRecovery).Management.Unsupported);
        else
        {
            Assert.True((await first.ReadGroupManagementAsync(generation, api, reader, "2", isAdmin: false)).Management.Unsupported);
            first.Suspend();
            first.Dispose();
        }

        Assert.True(replacement.NeedsGroupReadback("2"));
        Assert.False(replacement.NeedsGroupReadback("3"));
        Assert.False(replacement.NeedsReloadReview);
        var fresh = await api.ReviewAsync(lease, "2");
        Assert.True(replacement.NeedsGroupReadback("2")); // An ordinary account GET is not proof of the pin.
        await Assert.ThrowsAsync<AdminUsersReviewRequiredException>(() => replacement.WriteAsync(next, api, fresh, Change(fresh, State())));
        var editGroup = new AdminUsersWrite(AdminUsersOperation.UpdatePolicy, new JsonObject { ["access_group_id"] = "4" });
        await Assert.ThrowsAsync<AdminUsersReviewRequiredException>(() => replacement.WriteAsync(next, api, fresh, editGroup));
        await replacement.WriteAsync(next, api, fresh, new(AdminUsersOperation.UpdateAccount, new JsonObject { ["email"] = "fresh@example.test" }));
        var other = await api.ReviewAsync(lease, "3");
        await replacement.WriteAsync(next, api, other, new(AdminUsersOperation.UpdatePolicy, new JsonObject { ["access_group_id"] = "4" }));
        Assert.Contains("PUT /api/v2/admin/users/2", kit.Http.Requests);
        Assert.Contains("PUT /api/v2/admin/users/3", kit.Http.Requests);

        var pending = Assert.IsType<AdminUsersReconciliation>(replacement.ReceiptReview("2", AdminUsersOperation.SetGroupManagement));
        Assert.True(pending.GroupReadUnavailable);
        replacement.AcceptVerifiedOutcome(next, pending);
        Assert.False(replacement.NeedsGroupReviewFor("2", editGroup));
        transientFailure = true;
        Assert.Equal(GroupManagementReadKind.Failed, (await replacement.ReadGroupManagementAsync(next, api, reader, "2", isAdmin: false)).Management.Kind);
        var verified = Assert.IsType<AdminUsersReconciliation>(replacement.ReceiptReview("2", AdminUsersOperation.SetGroupManagement));
        Assert.True(verified.GroupReadUnavailable && verified.GroupEditsVerified);
        Assert.False(replacement.NeedsGroupReviewFor("2", editGroup));
        transientFailure = false;
        await replacement.WriteAsync(next, api, fresh, editGroup);
        Assert.Equal(2, kit.Http.Requests.Count(request => request == "PUT /api/v2/admin/users/2"));
        Assert.True(replacement.NeedsGroupReadback("2"));
        await Assert.ThrowsAsync<AdminUsersReviewRequiredException>(() => replacement.WriteAsync(next, api, fresh, Change(fresh, State())));

        unavailable = false;
        failAccount = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replacement.ReadGroupManagementAsync(next, api, reader, "2", isAdmin: false));
        Assert.Same(verified, replacement.ReceiptReview("2", AdminUsersOperation.SetGroupManagement));
        Assert.False(replacement.NeedsGroupReviewFor("2", editGroup));
        failAccount = false;
        failConfirmingManagement = true;
        var partial = await replacement.ReadGroupManagementAsync(next, api, reader, "2", isAdmin: false);
        Assert.True(recoveryManagementReads >= 2);
        Assert.Equal(GroupManagementReadKind.Failed, partial.Management.Kind);
        Assert.Null(partial.Account);
        Assert.Null(partial.Receipt);
        Assert.Same(verified, replacement.ReceiptReview("2", AdminUsersOperation.SetGroupManagement));
        Assert.False(replacement.NeedsGroupReviewFor("2", editGroup));
        failConfirmingManagement = false;
        var recovered = await replacement.ReadGroupManagementAsync(next, api, reader, "2", isAdmin: false);
        Assert.Equal(GroupManagementReadKind.Ready, recovered.Management.Kind);
        Assert.False(recovered.Management.State.Flag("pinned"));
        Assert.Equal("3", recovered.Account?.User.Text("access_group_id"));
        var receipt = Assert.IsType<AdminUsersReconciliation>(recovered.Receipt);
        Assert.False(receipt.RequestedPinned ?? true);
        Assert.Equal("2", receipt.ReviewedGroupId);
        Assert.Equal("5", receipt.ReviewedProviderInstallationId);
        Assert.Null(AdminUsersGroupManagement.OutcomeMismatch(receipt, recovered.Management.State!, recovered.Account!.User));
        Assert.Same(verified, receipt);
        Assert.False(replacement.NeedsGroupReviewFor("2", editGroup));
        Assert.True(replacement.NeedsGroupReadback("2"));
        var retired = next;
        next = replacement.Activate(); // The returned account snapshot was discarded before publication.
        Assert.Throws<MonitorAuthorityRetiredException>(() => { replacement.AcceptGroupReadback(retired, receipt); });
        Assert.True(replacement.NeedsGroupReadback("2"));
        var published = await replacement.ReadGroupManagementAsync(next, api, reader, "2", isAdmin: false);
        Assert.Equal("3", published.Account?.User.Text("access_group_id"));
        Assert.True(replacement.AcceptGroupReadback(next, Assert.IsType<AdminUsersReconciliation>(published.Receipt)));
        Assert.False(replacement.NeedsGroupReadback("2"));
        Assert.Single(kit.Http.Requests, request => request == "PUT " + AdminUsersGroupManagement.Path("2"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadbackRetriesWhenManagementChangesAroundTheAccountRead(bool keepsChanging)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        using var workspace = new AdminUsersWorkspace(authority);
        var generation = workspace.Activate();
        var pinned = true;
        var group = "2";
        var recovering = false;
        var reads = 0;
        kit.Http.Respond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath != AdminUsersGroupManagement.Path("2")) return Task.FromResult(Reply(request, group: group));
            if (request.Method == HttpMethod.Put)
            {
                pinned = false; group = "3"; recovering = true;
                return Task.FromResult(AdminMonitorKit.Json(State(false).ToJsonString()));
            }
            var response = AdminMonitorKit.Json(State(pinned).ToJsonString());
            if (recovering && (++reads == 1 || keepsChanging))
            {
                // Another administrator's assignment pins the account after the first management GET.
                pinned = !pinned; group = "4";
            }
            return Task.FromResult(response);
        };
        var api = new AdminUsersApi(kit.Client);
        var review = await api.ReviewAsync(lease, "2");
        await workspace.WriteAsync(generation, api, review, Change(review, State(true), pinned: false));
        var recovered = await workspace.ReadGroupManagementAsync(generation, api, new(), "2", isAdmin: false);
        Assert.Equal(3, reads);
        Assert.True(workspace.NeedsGroupReadback("2"));
        if (keepsChanging)
        {
            Assert.Equal(GroupManagementReadKind.Failed, recovered.Management.Kind);
            Assert.Null(recovered.Account);
        }
        else
        {
            Assert.Equal(GroupManagementReadKind.Ready, recovered.Management.Kind);
            Assert.Equal("4", recovered.Account?.User.Text("access_group_id"));
            Assert.True(recovered.Management.State.Flag("pinned"));
        }
    }

    [Theory]
    [InlineData(null, true, "unpinProviderMissing")]
    [InlineData("6", true, "unpinProviderChanged")]
    [InlineData("5", true, "unpinRulesOff")]
    [InlineData("5", false, null)]
    public async Task UnpinRequiresAcknowledgmentIfTheReviewedHandoffDidNotOccur(string? installation, bool reviewedMappingOn, string? expectedMismatch)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        using var workspace = new AdminUsersWorkspace(authority);
        var generation = workspace.Activate();
        var before = State(pinned: true);
        before["provider"]!["mapping_state"] = reviewedMappingOn ? "on" : "off";
        before["provider"]!["managed"] = reviewedMappingOn;
        var after = State();
        if (installation == null) after.Remove("provider");
        else
        {
            after["provider"]!["installation_id"] = installation;
            after["provider"]!["mapping_state"] = "off";
            after["provider"]!["managed"] = false;
        }
        var wrote = false;
        var unavailable = true;
        kit.Http.Respond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath != AdminUsersGroupManagement.Path("2")) return Task.FromResult(Reply(request));
            if (request.Method == HttpMethod.Put)
            {
                wrote = true;
                return Task.FromResult(AdminMonitorKit.Json(State().ToJsonString()));
            }
            return Task.FromResult(wrote && unavailable ? AdminMonitorKit.Json("{}", HttpStatusCode.NotFound) :
                AdminMonitorKit.Json((wrote ? after : before).ToJsonString()));
        };
        var api = new AdminUsersApi(kit.Client);
        var review = await api.ReviewAsync(lease, "2");
        await workspace.WriteAsync(generation, api, review, Change(review, before, pinned: false));
        var reader = new AdminUsersGroupManagementReader();
        Assert.True((await workspace.ReadGroupManagementAsync(generation, api, reader, "2", isAdmin: false)).Management.Unsupported);
        workspace.AcceptVerifiedOutcome(generation, workspace.ReceiptReview("2", AdminUsersOperation.SetGroupManagement)!);
        unavailable = false;
        var readback = await workspace.ReadGroupManagementAsync(generation, api, reader, "2", isAdmin: false);
        var receipt = Assert.IsType<AdminUsersReconciliation>(readback.Receipt);
        Assert.Equal("5", receipt.ReviewedProviderInstallationId);
        Assert.Equal(reviewedMappingOn, receipt.ReviewedMappingOn);
        Assert.True(receipt.GroupEditsVerified);
        Assert.False(readback.Management.State.Flag("pinned"));
        Assert.Equal(expectedMismatch, AdminUsersGroupManagement.OutcomeMismatch(receipt, readback.Management.State!, readback.Account!.User));
        if (expectedMismatch != null)
        {
            receipt = Assert.IsType<AdminUsersReconciliation>(workspace.PresentGroupMismatch(generation, receipt));
            Assert.False(receipt.GroupReadUnavailable);
            Assert.False(receipt.GroupEditsVerified);
            Assert.True(workspace.NeedsGroupReadback("2"));
        }
        Assert.True(workspace.AcceptGroupReadback(generation, receipt));
        Assert.False(workspace.NeedsGroupReadback("2"));
        Assert.Single(kit.Http.Requests, request => request == "PUT " + AdminUsersGroupManagement.Path("2"));
    }

    [Theory]
    [InlineData(true, false, null)]
    [InlineData(false, false, null)]
    [InlineData(true, true, null)]
    [InlineData(false, false, "group")]
    [InlineData(false, false, "account")]
    [InlineData(false, false, "server")]
    public async Task ReadbackDiscardsFiguresWhenAssignmentOrQuotaChangesDuringUsage(bool moveGroup, bool keepMoving, string? changedQuotaLayer)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        using var workspace = new AdminUsersWorkspace(authority);
        var generation = workspace.Activate();
        var moveQuota = changedQuotaLayer != null;
        var pinned = moveQuota;
        var group = "2";
        var revision = 1;
        var groupLimit = 10;
        var accountLimit = 10;
        var serverLimit = 10;
        var groupQuotaRevision = 1;
        var accountQuotaRevision = 1;
        var settingsRevision = 1;
        var usageReads = 0;
        var moveAgain = false;
        kit.Http.Respond = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == AdminUsersGroupManagement.Path("2"))
            {
                if (request.Method == HttpMethod.Put) pinned = !moveQuota;
                return Task.FromResult(AdminMonitorKit.Json(State(pinned).ToJsonString()));
            }
            if (path == "/api/v2/admin/request-users/2/usage")
            {
                if (++usageReads == 1 || keepMoving || moveAgain)
                {
                    switch (changedQuotaLayer)
                    {
                        case "group": groupLimit = 2; groupQuotaRevision++; break;
                        case "account": accountLimit = 2; accountQuotaRevision++; break;
                        case "server": serverLimit = 2; settingsRevision++; break;
                        default:
                            if (moveGroup) group = group == "2" ? "3" : "2";
                            else revision++;
                            break;
                    }
                }
                var max = changedQuotaLayer switch { "account" => accountLimit, "server" => serverLimit, _ => group == "2" ? groupLimit : 2 };
                return Task.FromResult(AdminMonitorKit.Json($$"""{"requests_enabled":true,"allowed":true,"unlimited":false,"max_requests":{{max}},"window_days":7,"used":1}"""));
            }
            if (path == "/api/v2/admin/request-users/2/limit")
            {
                var reply = AdminMonitorKit.Json(changedQuotaLayer == "account"
                    ? $$"""{"user_id":"2","limit_mode":"custom","max_requests":{{accountLimit}},"window_days":7,"approval_mode":"inherit"}"""
                    : """{"user_id":"2","limit_mode":"inherit","max_requests":null,"window_days":null,"approval_mode":"inherit"}""");
                reply.Headers.ETag = new EntityTagHeaderValue($"\"account-limit-v{accountQuotaRevision}\"");
                return Task.FromResult(reply);
            }
            if (path == "/api/v2/admin/request-settings")
            {
                var reply = AdminMonitorKit.Json($$"""{"requests_enabled":true,"global_max_requests":{{serverLimit}},"global_window_days":7,"global_auto_approval_enabled":false}""");
                reply.Headers.ETag = new EntityTagHeaderValue($"\"settings-v{settingsRevision}\"");
                return Task.FromResult(reply);
            }
            if (path.StartsWith("/api/v2/admin/request-groups/", StringComparison.Ordinal))
            {
                var id = path.Split('/')[5];
                var reply = AdminMonitorKit.Json(changedQuotaLayer == "server"
                    ? $$"""{"group_id":"{{id}}","limit_mode":"inherit","max_requests":null,"window_days":null,"approval_mode":"inherit"}"""
                    : $$"""{"group_id":"{{id}}","limit_mode":"custom","max_requests":{{(id == "2" ? groupLimit : 2)}},"window_days":7,"approval_mode":"manual"}""");
                reply.Headers.ETag = new EntityTagHeaderValue($"\"group-{id}-limit-v{groupQuotaRevision}\"");
                return Task.FromResult(reply);
            }
            return Task.FromResult(Reply(request, group: group, revision: revision));
        };
        var api = new AdminUsersApi(kit.Client);
        var review = await api.ReviewAsync(lease, "2");
        await workspace.WriteAsync(generation, api, review, Change(review, State(pinned), pinned: !pinned));
        var readback = await workspace.ReadGroupManagementAsync(generation, api, new(), "2", isAdmin: false);
        Assert.Equal(moveQuota ? 1 : 2, usageReads);
        Assert.True(workspace.NeedsGroupReadback("2"));
        if (keepMoving)
        {
            Assert.Equal(GroupManagementReadKind.Failed, readback.Management.Kind);
            Assert.Null(readback.Account);
            Assert.Null(readback.Receipt);
            Assert.Null(readback.GroupQuota);
            Assert.Null(readback.Usage);
            Assert.Null(readback.AccountQuota);
            Assert.Null(readback.RequestDefaults);
        }
        else if (moveQuota)
        {
            Assert.Equal(GroupManagementReadKind.Ready, readback.Management.Kind);
            Assert.False(readback.Management.State.Flag("pinned"));
            Assert.Equal(review.ETag, readback.Account?.ETag);
            Assert.Null(Assert.IsType<GroupManagementFigureRead>(readback.GroupQuota).Document);
            Assert.Null(Assert.IsType<GroupManagementFigureRead>(readback.Usage).Document);
            Assert.Null(Assert.IsType<GroupManagementFigureRead>(readback.AccountQuota).Document);
            Assert.Null(Assert.IsType<GroupManagementFigureRead>(readback.RequestDefaults).Document);
            Assert.Equal($"\"account-limit-v{accountQuotaRevision}\"", readback.AccountQuotaBaseline?.Document?.ETag);
            workspace.AcceptGroupFiguresReadback(generation, readback);
            Assert.True(workspace.AcceptGroupReadback(generation, Assert.IsType<AdminUsersReconciliation>(readback.Receipt)));
            Assert.False(workspace.NeedsGroupReadback("2"));

            using var replacement = new AdminUsersWorkspace(authority);
            var reload = replacement.Activate();
            Assert.True(replacement.NeedsGroupFiguresRefresh("2"));
            Assert.False(replacement.NeedsGroupFiguresRefresh("3"));
            moveAgain = true;
            var retry = await replacement.ReadGroupManagementAsync(reload, api, new(), "2", isAdmin: false);
            Assert.Null(retry.Receipt);
            Assert.Null(Assert.IsType<GroupManagementFigureRead>(retry.RequestDefaults).Document);
            Assert.Null(Assert.IsType<GroupManagementFigureRead>(retry.Usage).Document);
            replacement.AcceptGroupFiguresReadback(reload, retry);
            Assert.True(replacement.NeedsGroupFiguresRefresh("2"));

            moveAgain = false;
            var stable = await replacement.ReadGroupManagementAsync(reload, api, new(), "2", isAdmin: false);
            Assert.Null(stable.Receipt);
            Assert.NotNull(stable.RequestDefaults?.Document);
            Assert.Equal(2L, stable.Usage?.Document?.Body.Count("max_requests"));
            Assert.True(replacement.NeedsGroupFiguresRefresh("2"));
            replacement.AcceptGroupFiguresReadback(reload, stable);
            Assert.False(replacement.NeedsGroupFiguresRefresh("2"));
        }
        else
        {
            Assert.NotNull(readback.Receipt);
            Assert.Equal(group, readback.Account?.User.Text("access_group_id"));
            Assert.Equal($"\"account-v{revision}\"", readback.Account?.ETag);
            Assert.Equal(group, readback.GroupQuota?.Document?.Body.Text("group_id"));
            Assert.Equal("inherit", readback.AccountQuota?.Document?.Body.Text("limit_mode"));
            Assert.Equal(10L, readback.RequestDefaults?.Document?.Body.Count("global_max_requests"));
            Assert.Equal(moveGroup ? 2L : 10L, readback.Usage?.Document?.Body.Count("max_requests"));
        }
        Assert.Single(kit.Http.Requests, request => request == "PUT " + AdminUsersGroupManagement.Path("2"));
    }

    [Fact]
    public async Task ReadbackChecksInterleavedAccountAndServerLimitsEvenWithoutUsage()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        using var workspace = new AdminUsersWorkspace(authority);
        var generation = workspace.Activate();
        var firstAccountLimitRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pinned = false;
        var accountLimit = 0;
        var serverLimit = 10;
        kit.Http.Respond = async (request, token) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/v2/admin/users/capabilities":
                    return AdminMonitorKit.Json("""{"available":true,"allowed":true,"state":"available","guarded_configuration":true,"request_usage":false}""");
                case "/api/v2/admin/users/2/access-group-management":
                    if (request.Method == HttpMethod.Put) pinned = true;
                    return AdminMonitorKit.Json(State(pinned).ToJsonString());
                case "/api/v2/admin/request-users/2/limit":
                    var response = Tagged(accountLimit == 0
                        ? """{"user_id":"2","limit_mode":"inherit","max_requests":null,"window_days":null,"approval_mode":"inherit"}"""
                        : """{"user_id":"2","limit_mode":"custom","max_requests":3,"window_days":7,"approval_mode":"inherit"}""", $"account-limit-{accountLimit}");
                    firstAccountLimitRead.TrySetResult();
                    return response;
                case "/api/v2/admin/request-settings":
                    await firstAccountLimitRead.Task.WaitAsync(token);
                    accountLimit = 3;
                    serverLimit = 2;
                    return Tagged($$"""{"requests_enabled":true,"global_max_requests":{{serverLimit}},"global_window_days":7,"global_auto_approval_enabled":false}""", $"server-limit-{serverLimit}");
                default:
                    return Reply(request, group: "");
            }
        };
        var api = new AdminUsersApi(kit.Client);
        var reader = new AdminUsersGroupManagementReader();
        var review = await api.ReviewAsync(lease, "2");
        await workspace.WriteAsync(generation, api, review, Change(review, State()));
        var readback = await workspace.ReadGroupManagementAsync(generation, api, reader, "2", isAdmin: false);
        Assert.Null(readback.GroupQuota);
        Assert.Null(readback.Usage);
        Assert.Null(Assert.IsType<GroupManagementFigureRead>(readback.AccountQuota).Document);
        Assert.Null(Assert.IsType<GroupManagementFigureRead>(readback.RequestDefaults).Document);
        Assert.Equal(3L, readback.AccountQuotaBaseline?.Document?.Body.Count("max_requests"));
        var receipt = Assert.IsType<AdminUsersReconciliation>(readback.Receipt);
        Assert.Null(AdminUsersGroupManagement.OutcomeMismatch(receipt, readback.Management.State!, readback.Account!.User));
        workspace.AcceptGroupFiguresReadback(generation, readback);
        Assert.True(workspace.AcceptGroupReadback(generation, receipt));

        var stable = await workspace.ReadGroupManagementAsync(generation, api, reader, "2", isAdmin: false);
        Assert.Null(stable.Usage);
        Assert.Equal(3L, stable.AccountQuota?.Document?.Body.Count("max_requests"));
        Assert.Equal(2L, stable.RequestDefaults?.Document?.Body.Count("global_max_requests"));
        Assert.DoesNotContain("GET /api/v2/admin/request-users/2/usage", kit.Http.Requests);
        Assert.Single(kit.Http.Requests, request => request == "PUT " + AdminUsersGroupManagement.Path("2"));
    }

    [Fact]
    public async Task UsageFailureKeepsGuardedLegacyLimitAndAllowsQuotaWriteReviewDespiteGroupMismatch()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        using var workspace = new AdminUsersWorkspace(authority);
        var generation = workspace.Activate();
        const string limitPath = "/api/v2/admin/request-users/2/limit";
        const string savedLimit = """{"user_id":"2","limit_mode":"blocked","max_requests":null,"window_days":null,"approval_mode":"inherit"}""";
        kit.Http.Respond = (request, _) => request.RequestUri!.AbsolutePath switch
        {
            limitPath when request.Method == HttpMethod.Put => Task.FromException<HttpResponseMessage>(new HttpRequestException("Synthetic lost quota response.")),
            limitPath => Task.FromResult(Tagged(savedLimit, "limit-v1")),
            "/api/v2/admin/request-users/2/usage" => Task.FromResult(AdminMonitorKit.Json("{}", HttpStatusCode.GatewayTimeout)),
            "/api/v2/admin/request-settings" => Task.FromResult(Tagged("""{"requests_enabled":true,"global_max_requests":10,"global_window_days":7,"global_auto_approval_enabled":false}""", "settings-v1")),
            _ => Task.FromResult(Reply(request, group: "")),
        };
        var api = new AdminUsersApi(kit.Client);
        var review = await api.ReviewAsync(lease, "2");
        var reader = new AdminUsersGroupManagementReader();
        var management = await reader.ReadAsync(api, lease, "2");
        await workspace.WriteAsync(generation, api, review, Change(review, management.State!));
        var saved = JsonNode.Parse(savedLimit)!.AsObject();
        var reset = new AdminUsersWrite(AdminUsersOperation.Quota, AdminUserRequestTerms.ClearLegacy(saved),
            Readbacks: [new(limitPath, saved, "\"limit-v1\"", true)]);
        await Assert.ThrowsAsync<HttpRequestException>(() => workspace.WriteAsync(generation, api, review, reset));
        generation = workspace.Activate(preserveReview: true);
        Assert.True(workspace.NeedsReloadReview);
        Assert.True(workspace.OutcomeUnknownFor("2", AdminUsersOperation.Quota));

        var readback = await workspace.ReadGroupManagementAsync(generation, api, reader, "2", isAdmin: false);
        var receipt = Assert.IsType<AdminUsersReconciliation>(readback.Receipt);
        Assert.Equal("pinNotObserved", AdminUsersGroupManagement.OutcomeMismatch(receipt, readback.Management.State!, readback.Account!.User));
        Assert.Null(Assert.IsType<GroupManagementFigureRead>(readback.Usage).Document);
        Assert.Null(Assert.IsType<GroupManagementFigureRead>(readback.AccountQuota).Document);
        Assert.Null(Assert.IsType<GroupManagementFigureRead>(readback.RequestDefaults).Document);
        var baseline = Assert.IsType<GroupManagementFigureRead>(readback.AccountQuotaBaseline);
        Assert.Equal(limitPath, baseline.Path);
        Assert.Equal("\"limit-v1\"", baseline.Document?.ETag);
        Assert.Equal("blocked", baseline.Document?.Body.Text("limit_mode"));
        workspace.AcceptReloadReadback(generation, "2", baseline.Path);
        Assert.Same(receipt, workspace.PresentGroupMismatch(generation, receipt));
        Assert.False(workspace.NeedsReviewFor("2", AdminUsersOperation.Quota));
        Assert.True(workspace.NeedsGroupReadback("2"));
        Assert.Single(kit.Http.Requests, request => request == "PUT " + limitPath);
    }

    private static HttpResponseMessage Tagged(string body, string tag)
    {
        var response = AdminMonitorKit.Json(body);
        response.Headers.ETag = new EntityTagHeaderValue($"\"{tag}\"");
        return response;
    }

    private static AdminUsersWrite Change(AdminUserReview review, JsonObject reviewed, bool pinned = true) =>
        new(AdminUsersOperation.SetGroupManagement, AdminUsersGroupManagement.Body(pinned),
            Readbacks: [new(AdminUsersGroupManagement.Path(review.User.Text("id")), reviewed)]);

    private static JsonObject State(bool pinned = false) => new()
    {
        ["pinned"] = pinned, ["pending"] = false,
        ["provider"] = new JsonObject { ["installation_id"] = "5", ["plugin_id"] = "silo.auth.oidc", ["managed"] = true, ["expected_access_group_id"] = "2", ["reason"] = "rule" },
    };

    private static HttpResponseMessage Reply(HttpRequestMessage request, bool supported = true, string targetRole = "user", string viewerId = "1", string group = "2",
        string? active = null, int revision = 1)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/v2/admin/users/capabilities")
            return AdminMonitorKit.Json("""{"available":true,"allowed":true,"state":"available","guarded_configuration":true,"access_groups":true,"request_usage":true}""");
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
        if (active != null) account["last_active_at"] = active;
        var reply = AdminMonitorKit.Json(account.ToJsonString());
        reply.Headers.ETag = new EntityTagHeaderValue($"\"account-v{revision}\"");
        return reply;
    }
}
