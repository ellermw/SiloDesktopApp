using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminHistoryImportContractTests
{
    private const string Source = """{"id":"3","name":"Fixture","base_url":"https://source.invalid","source_type":"jellyfin","enabled":true,"has_admin_token":true}""";
    private static JsonElement J(string body) { using var doc = JsonDocument.Parse(body); return doc.RootElement.Clone(); }
    private static HttpResponseMessage Reply(string body, string? tag = "\"source-r1\"", HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = AdminMonitorKit.Json(body, status); if (tag != null) response.Headers.TryAddWithoutValidation("ETag", tag); return response;
    }
    [Fact]
    public async Task TokenReplacementAndClearUseSourceDetailValidatorAndDedicatedRoutes()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture(); var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (request, _) =>
        {
            if (request.Method != HttpMethod.Get) Assert.Equal("\"source-r1\"", request.Headers.IfMatch.Single().ToString());
            return Task.FromResult(request.Method == HttpMethod.Delete ? new HttpResponseMessage(HttpStatusCode.NoContent) : Reply(Source));
        };
        var source = await api.GetImportSourceAsync(owner, "3");
        await api.SetImportTokenAsync(owner, source, "synthetic-fixture-credential"); await api.ClearImportTokenAsync(owner, source);
        Assert.Equal(["GET /api/v2/admin/history-import-sources/3", "PUT /api/v2/admin/history-imports/sources/3/token", "DELETE /api/v2/admin/history-imports/sources/3/token"], kit.Http.Requests);
        Assert.Equal("synthetic-fixture-credential", J(kit.Http.Bodies.ElementAt(1)).Text("token"));
    }
    [Fact]
    public async Task ExplicitCredentialClearAllowsAddressChangeAndBlankOmissionPreservesCredential()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture(); var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (_, _) => Task.FromResult(Reply(Source)); var source = await api.GetImportSourceAsync(owner, "3");
        await api.SaveImportSourceAsync(owner, source, J("""{"name":"Fixture","base_url":"https://other.invalid","enabled":true,"admin_token":""}"""));
        Assert.Equal("", J(kit.Http.Bodies.Last()).Text("admin_token", "missing"));
        await api.SaveImportSourceAsync(owner, source, J("""{"name":"Renamed","base_url":"https://source.invalid","enabled":true}"""));
        Assert.Null(J(kit.Http.Bodies.Last()).Member("admin_token"));
    }
    [Theory]
    [InlineData("https://name:pass@source.invalid")]
    [InlineData("https://source.invalid/?api_key=synthetic")]
    [InlineData("https://source.invalid/#credential")]
    [InlineData("file:///C:/source")]
    public async Task UnsafeSourceAddressIsRejectedBeforeSend(string url)
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture(); var api = new AdminUserResourcesApi(kit.Client);
        await Assert.ThrowsAsync<ArgumentException>(() => api.CreateImportSourceAsync(owner, JsonSerializer.SerializeToElement(new { name = "Fixture", base_url = url, source_type = "emby", enabled = true })));
        Assert.Empty(kit.Http.Requests);
    }
    [Fact]
    public async Task MappingBindsSelectedAccountAndProfileAsStringsWithoutProfileHeaderMutation()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture(); var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (request, _) =>
        {
            Assert.Equal("p1", request.Headers.GetValues("X-Profile-Id").Single());
            return Task.FromResult(Reply("""{"id":"9","source_id":"3","external_user_id":"external","silo_user_id":"7","silo_profile_id":"p7"}"""));
        };
        await api.CreateImportMappingAsync(owner, "3", "external", "Fixture External", "7", "p7");
        var body = J(kit.Http.Bodies.Single()); Assert.Equal("7", body.Text("silo_user_id")); Assert.Equal("p7", body.Text("silo_profile_id")); Assert.Equal("p1", kit.Auth.SelectedProfileId);
    }
    private static object Destination(string id, string tag, string source = "3") => new
    {
        id, source_id = source, external_user_id = "member-" + id, silo_user_id = "7",
        silo_username = "viewer", silo_profile_id = "p7", silo_profile_name = "Alex", etag = tag,
    };

    private static HttpResponseMessage MappingPage(params object[] items) =>
        Reply(JsonSerializer.Serialize(new { items, page = new { has_more = false } }), null);

    [Fact]
    public async Task GuardedStartsUseTheRenderedSnapshotAndBindTheFullSetToTheSource()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (request, _) =>
        {
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(MappingPage(Destination("9", "\"first\""), Destination("10", "\"second\"")));
            if (request.RequestUri!.AbsolutePath.EndsWith("/bulk-run"))
                return Task.FromResult(Reply("""{"accepted":0,"active":0,"failed":2,"outcomes":[{"mapping_id":"9","status":"failed"},{"mapping_id":"10","status":"failed"}]}"""));
            var accepted = Reply("""{"id":"r9","mapping_id":"9","profile_id":"p7","terminal":false,"cancelable":true}""", status: HttpStatusCode.Accepted);
            accepted.Headers.Location = new("/api/v2/admin/history-imports/runs/r9", UriKind.Relative);
            return Task.FromResult(accepted);
        };
        var displayed = await api.LoadImportMappingsAsync(owner, "3", true);
        await api.StartImportAsync(owner, "9", "jellyfin", 72, true, 100, displayedMapping: displayed[0]);
        var single = J(kit.Http.Bodies.Last());
        Assert.Equal(72, single.GetProperty("lookback_hours").GetInt32());
        Assert.Equal("\"first\"", Assert.Single(single.Rows("mapping_etags")).GetString());
        await api.BulkImportAsync(owner, "3", "jellyfin", null, true, 100, displayedMappings: displayed);
        var bulk = J(kit.Http.Bodies.Last());
        Assert.False(bulk.TryGetProperty("lookback_hours", out _));
        Assert.Equal(["\"first\"", "\"second\""], bulk.Rows("mapping_etags").Select(row => row.GetString()));
        await Assert.ThrowsAsync<ArgumentException>(() => api.BulkImportAsync(owner, "5", "jellyfin", null, true, 100, displayedMappings: displayed));
        await Assert.ThrowsAsync<MonitorAuthorityRetiredException>(() => api.StartImportAsync(owner, "10", "jellyfin", null, true, 100, displayedMapping: displayed[0]));
        using var otherAuthority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var other = otherAuthority.Capture();
        await Assert.ThrowsAsync<MonitorAuthorityRetiredException>(() => api.UpdateImportMappingProfileAsync(other, displayed[0], "p8", "Sam"));
        Assert.Equal(3, kit.Http.Requests.Count);
    }

    [Theory]
    [InlineData("9", "p8")]
    [InlineData("10", "p7")]
    [InlineData(null, "p7")]
    [InlineData("9", null)]
    public async Task GuardedStartsRequireTheReviewedDestinationOnAcceptedRuns(string? mapping, string? profile)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (_, _) => Task.FromResult(MappingPage(Destination("9", "\"first\"")));
        var displayed = await api.LoadImportMappingsAsync(owner, "3", true);
        var run = new { id = "r9", mapping_id = mapping, profile_id = profile, terminal = false, cancelable = true };
        const string location = "/api/v2/admin/history-imports/runs/r9";
        kit.Http.Respond = (_, _) =>
        {
            var accepted = Reply(JsonSerializer.Serialize(run), status: HttpStatusCode.Accepted);
            accepted.Headers.Location = new(location, UriKind.Relative);
            return Task.FromResult(accepted);
        };
        await Assert.ThrowsAsync<AdminResourceOutcomeUnknownException>(() =>
            api.StartImportAsync(owner, "9", "jellyfin", null, true, 100, displayedMapping: displayed[0]));
        var outcomes = new[] { new { mapping_id = "9", status = "accepted", run, location } };
        kit.Http.Respond = (_, _) => Task.FromResult(Reply(JsonSerializer.Serialize(new { accepted = 1, active = 0, failed = 0, outcomes })));
        await Assert.ThrowsAsync<AdminResourceOutcomeUnknownException>(() =>
            api.BulkImportAsync(owner, "3", "jellyfin", null, true, 100, displayedMappings: displayed));
    }

    [Fact]
    public async Task GuardedBulkRejectsOneAcceptedRunForTwoReviewedDestinations()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (_, _) => Task.FromResult(MappingPage(Destination("9", "\"first\""),
            new { id = "10", source_id = "3", external_user_id = "member-10", silo_user_id = "7", silo_profile_id = "p8", etag = "\"second\"" }));
        var displayed = await api.LoadImportMappingsAsync(owner, "3", true);
        kit.Http.Respond = (_, _) => Task.FromResult(Reply("""
            {"accepted":2,"active":0,"failed":0,"outcomes":[
              {"mapping_id":"9","status":"accepted","location":"/api/v2/admin/history-imports/runs/r1","run":{"id":"r1","mapping_id":"9","profile_id":"p7"}},
              {"mapping_id":"10","status":"accepted","location":"/api/v2/admin/history-imports/runs/r1","run":{"id":"r1","mapping_id":"10","profile_id":"p8"}}
            ]}
            """));
        await Assert.ThrowsAsync<AdminResourceOutcomeUnknownException>(() =>
            api.BulkImportAsync(owner, "3", "jellyfin", null, true, 100, displayedMappings: displayed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GuardedBulkChecksRunIdentityAcrossAcceptedAndActiveOutcomes(bool activeFirst)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (_, _) => Task.FromResult(MappingPage(Destination("9", "\"first\""), Destination("10", "\"second\"")));
        var displayed = await api.LoadImportMappingsAsync(owner, "3", true);
        HttpResponseMessage Bulk(string activeId)
        {
            const string path = "/api/v2/admin/history-imports/runs/";
            var queued = new { mapping_id = "9", status = "accepted", location = path + "r1", run = new { id = "r1", mapping_id = "9", profile_id = "p7" } };
            var existing = new { mapping_id = "10", status = "active", location = path + activeId, run = new { id = activeId, mapping_id = "10", profile_id = "p8" } };
            var outcomes = activeFirst ? new[] { existing, queued } : new[] { queued, existing };
            return Reply(JsonSerializer.Serialize(new { accepted = 1, active = 1, failed = 0, outcomes }));
        }
        kit.Http.Respond = (_, _) => Task.FromResult(Bulk("r1"));
        await Assert.ThrowsAsync<AdminResourceOutcomeUnknownException>(() =>
            api.BulkImportAsync(owner, "3", "jellyfin", null, true, 100, displayedMappings: displayed));

        // A different active run may still target the profile from before the edit.
        kit.Http.Respond = (_, _) => Task.FromResult(Bulk("r2"));
        var result = await api.BulkImportAsync(owner, "3", "jellyfin", null, true, 100, displayedMappings: displayed);
        Assert.Equal(1, result.Number("active"));
    }

    [Theory]
    [InlineData("9")]
    [InlineData("9", "11")]
    public async Task GuardedBulkRequiresExactlyTheReviewedMappingIds(params string[] ids)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (_, _) => Task.FromResult(MappingPage(Destination("9", "\"first\""), Destination("10", "\"second\"")));
        var displayed = await api.LoadImportMappingsAsync(owner, "3", true);
        var outcomes = ids.Select(id => new { mapping_id = id, status = "failed" });
        kit.Http.Respond = (_, _) => Task.FromResult(Reply(JsonSerializer.Serialize(new { accepted = 0, active = 0, failed = ids.Length, outcomes })));
        await Assert.ThrowsAsync<AdminResourceOutcomeUnknownException>(() =>
            api.BulkImportAsync(owner, "3", "jellyfin", null, true, 100, displayedMappings: displayed));
    }

    [Theory]
    [InlineData("W/\"weak\"")]
    [InlineData("*")]
    [InlineData("")]
    [InlineData("\"a\", \"b\"")]
    public async Task AGuardedListCannotSilentlyDowngradeToAnUnconditionalStart(string tag)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (_, _) => Task.FromResult(MappingPage(Destination("9", tag)));
        await Assert.ThrowsAsync<InvalidDataException>(() => api.LoadImportMappingsAsync(owner, "3", true));
        kit.Http.Respond = (_, _) => Task.FromResult(MappingPage(Destination("9", "\"r1\""), Destination("10", "\"r1\"")));
        await Assert.ThrowsAsync<InvalidDataException>(() => api.LoadImportMappingsAsync(owner, "3", true));
        Assert.Throws<ArgumentException>(() => AdminUserResourcesApi.RunBody("plex", null, false, 0, []));
        Assert.Throws<ArgumentException>(() => AdminUserResourcesApi.RunBody("plex", null, false, 0,
            Enumerable.Range(1, 201).Select(i => $"\"row-{i}\"").ToArray()));
        Assert.Null(AdminUserResourcesApi.RunBody("plex", null, false, 0));
    }

    [Fact]
    public async Task MissingListTagUsesTheDisplayedDetailAndEditChecksReceiptNamesAndIds()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        var api = new AdminUserResourcesApi(kit.Client);
        var wrongAccount = false;
        kit.Http.Respond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/mappings"))
                return Task.FromResult(MappingPage(new { id = "9", source_id = "3" }));
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(Reply(JsonSerializer.Serialize(Destination("9", "\"r2\"")), "\"r2\""));
            Assert.Equal("\"r2\"", request.Headers.IfMatch.Single().ToString());
            return Task.FromResult(Reply(JsonSerializer.Serialize(new
            {
                id = "9", source_id = "3", external_user_id = "member-9", silo_user_id = wrongAccount ? "8" : "7",
                silo_profile_id = "p8", silo_profile_name = "Sam",
            }), "\"r3\""));
        };
        var editor = Assert.Single(await api.LoadImportMappingsAsync(owner, "3", true));
        Assert.Equal("Alex", editor.Value.Text("silo_profile_name"));
        var updated = await api.UpdateImportMappingProfileAsync(owner, editor, "p8", "Sam");
        Assert.Equal("\"r3\"", updated.ETag);
        var body = J(kit.Http.Bodies.Last());
        Assert.Equal(2, body.EnumerateObject().Count());
        Assert.Equal("p8", body.Text("silo_profile_id"));
        Assert.Equal("Sam", body.Text("expected_profile_name"));
        wrongAccount = true;
        await Assert.ThrowsAsync<AdminResourceOutcomeUnknownException>(() => api.UpdateImportMappingProfileAsync(owner, editor, "p8", "Sam"));
    }

    [Fact]
    public async Task BulkMixedOutcomesRetainAcceptedActiveAndFailedSeparately()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture(); var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (_, _) => Task.FromResult(Reply("""{"accepted":1,"active":1,"failed":1,"outcomes":[{"mapping_id":"7","status":"accepted","run":{"id":"r7","terminal":false},"location":"/api/v2/admin/history-imports/runs/r7"},{"mapping_id":"8","status":"active","run":{"id":"r8","terminal":false},"location":"/api/v2/admin/history-imports/runs/r8"},{"mapping_id":"9","status":"failed"}]}"""));
        var result = await api.BulkImportAsync(owner, "3", "jellyfin", 24, true, 8760);
        Assert.Equal(["accepted", "active", "failed"], result.Rows("outcomes").Select(x => x.Text("status")));
        Assert.Equal("POST /api/v2/admin/history-imports/sources/3/bulk-run", kit.Http.Requests.Single());
    }
    [Fact]
    public async Task CancellationReceiptRemainsCancelingUntilServerSaysTerminal()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture(); var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (_, _) => { var response = Reply("""{"id":"r7","status":"canceling","terminal":false,"cancelable":true}""", null, HttpStatusCode.Accepted); response.Headers.Location = new Uri("/api/v2/admin/history-imports/runs/r7", UriKind.Relative); return Task.FromResult(response); };
        var result = await api.CancelImportRunAsync(owner, "r7"); Assert.False(result.Value.Flag("terminal")); Assert.Equal("canceling", result.Value.Text("status")); Assert.Single(kit.Http.Requests);
    }
    [Fact]
    public async Task SourceEditorCannotCrossServerAuthorityInstancesWithSameAccountAndEpoch()
    {
        using var first = AdminMonitorKit.Create(); using var second = AdminMonitorKit.Create(); second.Client.SetBaseUrl("https://different.invalid");
        using var a = new AdminMonitorAuthority(first.Client, first.Auth); using var b = new AdminMonitorAuthority(second.Client, second.Auth); using var ownerA = a.Capture(); using var ownerB = b.Capture();
        first.Http.Respond = (_, _) => Task.FromResult(Reply(Source)); var source = await new AdminUserResourcesApi(first.Client).GetImportSourceAsync(ownerA, "3");
        await Assert.ThrowsAsync<MonitorAuthorityRetiredException>(() => new AdminUserResourcesApi(second.Client).DeleteImportSourceAsync(ownerB, source)); Assert.Empty(second.Http.Requests);
    }
    [Fact]
    public async Task CanonicalValueWalkRejectsContractRevisionDrift()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture(); var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (_, _) => Task.FromResult(Reply(kit.Http.Requests.Count == 1 ? """{"revision":28,"items":[],"page":{"has_more":true,"next_cursor":"next"}}""" : """{"revision":29,"items":[],"page":{"has_more":false}}"""));
        await Assert.ThrowsAsync<InvalidDataException>(() => api.GetDeviceValuesAsync(owner, "7")); Assert.Equal(2, kit.Http.Requests.Count);
    }
    [Fact]
    public async Task HistoryImportRatingsTextAndOptionalRunFieldSupportNewAndOlderServers()
    {
        Assert.Equal("Ratings", AdminUserResourceText.T("web.admin.historyImport.runs.stat.ratings"));
        Assert.Equal("Ratings", AdminUserResourceText.T("web.admin.historyImport.plexLimits.ratings"));
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture(); var api = new AdminUserResourcesApi(kit.Client);
        kit.Http.Respond = (_, _) => Task.FromResult(Reply("""{"items":[{"id":"r1","favorites_imported":2,"ratings_imported":5},{"id":"r0","favorites_imported":1}],"page":{"has_more":false}}"""));
        var page = await api.ListImportRunsAsync(owner, "3");
        Assert.Equal(5, page.Items[0].Number("ratings_imported"));
        Assert.NotNull(page.Items[0].Member("ratings_imported"));
        Assert.Null(page.Items[1].Member("ratings_imported"));
    }
}
