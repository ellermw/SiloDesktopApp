using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>Official 8ae4f4f5a: environment-managed (#4499) and deployment-managed (#4654) nodes, the server's reasons, plain text and the card presentation. Synthetic values only.</summary>
public sealed class AdminNodesParityRefreshTests
{
    private static AdminPlaybackNode Node(string type = "transcode", string? managed = null) => new()
    {
        Id = "synthetic-node", Name = "Node", Type = type, Url = "https://worker.invalid", ConfigETag = "\"one\"", Enabled = true, Healthy = true, KeyIssued = type == "transcode",
        EnvManaged = managed == null ? null : managed.Split(',', StringSplitOptions.RemoveEmptyEntries),
    };
    private static string Row(string extra = "") => "{\"id\":\"synthetic-node\",\"name\":\"Node\",\"type\":\"transcode\",\"url\":\"https://worker.invalid\",\"config_etag\":\"\\\"one\\\"\"" + extra + "}";

    // ---- contract ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ManagedFieldsAreReadWhenPresentAndMeanNotManagedWhenAbsent()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("{\"items\":[" + Row(",\"deployment_managed\":true,\"env_managed\":[\"name\",\"max_jobs\"]") + "," + Row(",\"id\":\"older\"").Replace("\"id\":\"synthetic-node\",", "") + "]}"));
        var window = await new AdminPlaybackAdministrationApi(kit.Client).ListNodesAsync(owner, default);
        var managed = window.Items[0]; var older = window.Items[1];
        Assert.True(managed.IsDeploymentManaged); Assert.True(managed.IsEnvManaged("name")); Assert.True(managed.IsEnvManaged("max_jobs")); Assert.False(managed.IsEnvManaged("url"));
        Assert.False(older.IsDeploymentManaged); Assert.False(older.IsEnvManaged("name")); Assert.Null(older.DeploymentManaged); Assert.Null(older.EnvManaged);
    }
    [Fact]
    public async Task EmptyOrNullEnvironmentDeclarationIsNotManaged()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("{\"items\":[" + Row(",\"deployment_managed\":false,\"env_managed\":[]") + "]}"));
        var node = Assert.Single((await new AdminPlaybackAdministrationApi(kit.Client).ListNodesAsync(owner, default)).Items);
        Assert.False(node.IsDeploymentManaged); Assert.False(node.IsEnvManaged("name"));
    }
    [Theory]
    [InlineData(",\"deployment_managed\":\"yes\"")]
    [InlineData(",\"deployment_managed\":1")]
    [InlineData(",\"env_managed\":\"name\"")]
    [InlineData(",\"env_managed\":[1]")]
    [InlineData(",\"env_managed\":[null]")]
    [InlineData(",\"env_managed\":[\"\"]")]
    [InlineData(",\"env_managed\":[\"has\\ncontrol\"]")]
    [InlineData(",\"env_managed\":[\"a\",\"b\",\"c\",\"d\",\"e\",\"f\",\"g\",\"h\",\"i\",\"j\",\"k\",\"l\",\"m\",\"n\",\"o\",\"p\",\"q\"]")]
    public async Task MalformedManagedFieldsRefuseTheWholePage(string extra)
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("{\"items\":[" + Row(extra) + "]}"));
        await Assert.ThrowsAnyAsync<Exception>(() => new AdminPlaybackAdministrationApi(kit.Client).ListNodesAsync(owner, default));
    }
    [Fact]
    public async Task CapabilitiesCarryTheNewFlagsAndDefaultToFalseOnAnOlderServer()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("{\"allowed\":true,\"state\":\"available\",\"node_keys\":true,\"env_declarations\":true,\"deployment_nodes\":true}"));
        var current = await new AdminPlaybackAdministrationApi(kit.Client).CapabilitiesAsync(owner, default); Assert.True(current.EnvDeclarations && current.DeploymentNodes);
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("{\"allowed\":true,\"state\":\"available\",\"node_keys\":true}"));
        var older = await new AdminPlaybackAdministrationApi(kit.Client).CapabilitiesAsync(owner, default); Assert.False(older.EnvDeclarations || older.DeploymentNodes); Assert.True(older.NodeKeys);
    }
    [Fact]
    public async Task ProbeReasonAndPciAddressAreReadUnderTheOfficialNames()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("{\"items\":[" + Row(",\"capabilities\":{\"resolved\":\"qsv\",\"detected_backends\":[{\"backend\":\"qsv\",\"verified\":false,\"reason\":\"driver missing\"}],\"render_device_details\":[{\"path\":\"/dev/dri/renderD128\",\"pci_address\":\"0000:03:00.0\",\"description\":\"Synthetic GPU\"}]}") + "]}"));
        var node = Assert.Single((await new AdminPlaybackAdministrationApi(kit.Client).ListNodesAsync(owner, default)).Items);
        Assert.Equal("driver missing", node.Capabilities!.DetectedBackends![0].Reason); Assert.Equal("0000:03:00.0", node.Capabilities.RenderDeviceDetails![0].PciAddress);
    }

    // ---- editor: a managed field is never part of a write ---------------------------------------------------------------

    private static readonly string[] TranscodeFields = ["name", "url", "group", "max_jobs", "max_bandwidth_kbps", "hw_accel_override", "hw_device_override", "source_access"];
    [Theory]
    [InlineData("name")] [InlineData("url")] [InlineData("group")] [InlineData("max_jobs")] [InlineData("max_bandwidth_kbps")] [InlineData("hw_accel_override")] [InlineData("hw_device_override")] [InlineData("source_access")]
    public void ALockedTranscodeFieldIsNeverSentButTheRestAre(string field)
    {
        var editor = new AdminPlaybackNodeEditor("transcode", Node("transcode", field)) { Name = "Changed", Group = "other", MaxJobs = "9", HwAccelOverride = "qsv", HwDeviceOverride = "/dev/dri/renderD129" };
        editor.Url = "https://changed.invalid"; editor.SourceAccess = "core";
        var body = editor.Capture(true);
        Assert.DoesNotContain(field, body.Keys);
        foreach (var other in TranscodeFields.Where(name => name != field)) Assert.Contains(other, body.Keys);
        Assert.True(editor.IsLocked(field)); Assert.False(editor.IsLocked(TranscodeFields.First(name => name != field)));
    }
    [Theory]
    [InlineData("public_url")] [InlineData("group")] [InlineData("max_jobs")] [InlineData("max_bandwidth_kbps")]
    public void ALockedProxyFieldIsNeverSent(string field)
    {
        var target = Node("proxy", field); target.PublicUrl = "https://public.invalid";
        var editor = new AdminPlaybackNodeEditor("proxy", target) { PublicUrl = "https://other.invalid", Group = "x", MaxJobs = "3", MaxBandwidthMbps = "5" };
        Assert.DoesNotContain(field, editor.Capture(true).Keys);
    }
    [Fact]
    public void EveryFieldLockedLeavesNothingToSend()
    {
        var editor = new AdminPlaybackNodeEditor("transcode", Node("transcode", string.Join(',', TranscodeFields)));
        Assert.Empty(editor.Capture(true));
    }
    [Fact]
    public void AStoredValueTheFormWouldRefuseDoesNotBlockSavingWhenTheNodeOwnsIt()
    {
        var target = Node("transcode", "url,name,max_jobs"); target.Url = "https://user:secret@worker.invalid"; target.Name = "";
        var editor = new AdminPlaybackNodeEditor("transcode", target) { MaxJobs = "-1" };
        var body = editor.Capture(true); Assert.DoesNotContain("url", body.Keys); Assert.DoesNotContain("name", body.Keys); Assert.DoesNotContain("max_jobs", body.Keys);
        Assert.Contains("group", body.Keys);
    }
    [Fact]
    public void AnUnmanagedNodeStillSendsTheWholeForm()
    {
        var body = new AdminPlaybackNodeEditor("transcode", Node("transcode")) { Name = "Node", Url = "https://worker.invalid" }.Capture(true);
        Assert.All(TranscodeFields, field => Assert.Contains(field, body.Keys));
    }

    // ---- API: nothing the page does not offer is sent ------------------------------------------------------------------

    [Fact]
    public async Task UpdateNeverSendsAFieldTheNodeDeclares()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        await Assert.ThrowsAsync<AdminPlaybackNodeActionNotOfferedException>(() => new AdminPlaybackAdministrationApi(kit.Client).UpdateNodeAsync(owner, Node("transcode", "group"), new Dictionary<string, object?> { ["group"] = "x" }, default));
        Assert.Empty(kit.Http.Requests);
        // The enabled switch is not a declarable field, so it stays available on a managed node.
        kit.Http.Respond = (_, _) => { var response = AdminMonitorKit.Json(Row()); response.Headers.ETag = new("\"one\""); return Task.FromResult(response); };
        await new AdminPlaybackAdministrationApi(kit.Client).UpdateNodeAsync(owner, Node("transcode", "name,group"), new Dictionary<string, object?> { ["enabled"] = false }, default); Assert.Single(kit.Http.Requests);
    }
    [Fact]
    public async Task DeleteAndKeyAreNeverSentForADeploymentManagedNode()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        var node = Node(); node.DeploymentManaged = true; var api = new AdminPlaybackAdministrationApi(kit.Client);
        await Assert.ThrowsAsync<AdminPlaybackNodeActionNotOfferedException>(() => api.DeleteNodeAsync(owner, node, default));
        await Assert.ThrowsAsync<AdminPlaybackNodeActionNotOfferedException>(() => api.IssueKeyAsync(owner, node, _ => throw new InvalidOperationException(), default));
        Assert.Empty(kit.Http.Requests);
    }

    // Official #6444: a proxy takes a key too. No capability says so, so the line is left off only where it could mislead.
    [Theory]
    [InlineData("transcode", false, true, true)]
    [InlineData("transcode", true, true, true)]
    [InlineData("proxy", true, true, true)]
    [InlineData("proxy", true, false, true)]
    [InlineData("proxy", false, false, true)]
    [InlineData("proxy", false, true, false)] // an older server's working proxy: it reports no key and needs none
    [InlineData("proxy", null, false, false)]
    [InlineData("proxy", false, true, true, false)] // disabled before the upgrade, still showing its last healthy sample
    [InlineData("proxy", null, true, false, false)]
    public void TheKeyLineShowsWhereAKeyMatters(string type, bool? issued, bool healthy, bool shown, bool enabled = true)
    {
        var node = Node(type); node.KeyIssued = issued; node.Healthy = healthy; node.Enabled = enabled;
        Assert.Equal(shown, AdminPlaybackNodePresentation.ShowsKeyLine(node));
    }

    [Fact]
    public async Task AKeyIsIssuedForAProxyNode()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("{\"node_key\":\"synthetic-key\"}", HttpStatusCode.Created));
        string? shown = null;
        await new AdminPlaybackAdministrationApi(kit.Client).IssueKeyAsync(owner, Node("proxy"), key => shown = key, default);
        Assert.Equal("synthetic-key", shown);
        Assert.Equal("POST /api/v2/admin/nodes/synthetic-node/key", Assert.Single(kit.Http.Requests));
    }

    // ---- controller -------------------------------------------------------------------------------------------------------

    private static Task<HttpResponseMessage> Reads(HttpRequestMessage request, string row) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("capabilities")
        ? AdminMonitorKit.Json("{\"allowed\":true,\"state\":\"available\",\"node_keys\":true,\"drain\":true}") : AdminMonitorKit.Json("{\"items\":[" + row + "]}"));

    [Fact]
    public async Task AcknowledgedProxyKeySurvivesAFailedRefreshAndRejectsTheOldOffer()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var keys = 0;
        kit.Http.Respond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/key"))
            {
                keys++;
                return Task.FromResult(AdminMonitorKit.Json("{\"node_key\":\"synthetic-key\"}", HttpStatusCode.Created));
            }
            if (keys > 0 && request.RequestUri.AbsolutePath.EndsWith("/nodes")) throw new HttpRequestException("refresh failed");
            return Reads(request, Row(",\"key_issued\":false").Replace("transcode", "proxy"));
        };
        using var controller = new AdminPlaybackNodesController(new(kit.Client), authority); await controller.OpenAsync();
        var offer = Assert.Single(controller.State.Window.Items);
        Assert.True(await controller.IssueKeyAsync(offer, key => Assert.Equal("synthetic-key", key)));
        Assert.NotNull(controller.State.Error); Assert.True(controller.State.CanWrite);
        Assert.True(Assert.Single(controller.State.Window.Items).KeyIssued);
        Assert.False(offer.KeyIssued);
        Assert.Equal(AdminPlaybackNodeOutcome.NotSent, await controller.IssueKeyOutcomeAsync(offer, _ => throw new InvalidOperationException()));
        Assert.Equal(1, keys);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task OnlyTheImmediateCreateOfferCanIssueOutsideATruncatedWindow(bool more, bool reload, bool allowed)
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var pages = 0; var keys = 0;
        kit.Http.Respond = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/capabilities")) return Reads(request, "");
            if (path.EndsWith("/check")) return Task.FromResult(AdminMonitorKit.Json("{\"healthy\":false,\"health_persisted\":true,\"active_jobs\":0,\"egress_kbps\":0}"));
            if (path.EndsWith("/synthetic-node/key"))
            {
                keys++;
                return Task.FromResult(AdminMonitorKit.Json("{\"node_key\":\"synthetic-key\"}", HttpStatusCode.Created));
            }
            if (request.Method == HttpMethod.Post)
            {
                var response = AdminMonitorKit.Json(Row(",\"key_issued\":false").Replace("transcode", "proxy"), HttpStatusCode.Created);
                response.Headers.ETag = new("\"one\""); return Task.FromResult(response);
            }
            if (!more) return Reads(request, "");
            var page = ++pages;
            var row = Row().Replace("synthetic-node", "earlier-" + page).Replace("transcode", "proxy");
            return Task.FromResult(AdminMonitorKit.Json("{\"items\":[" + row + "],\"page\":{\"next_cursor\":\"next-" + page + "\"}}"));
        };
        using var controller = new AdminPlaybackNodesController(new(kit.Client), authority); await controller.OpenAsync();
        Assert.True(await controller.CreateAsync(new Dictionary<string, object?> { ["name"] = "Node", ["url"] = "https://worker.invalid", ["type"] = "proxy" }));
        var created = Assert.IsType<AdminPlaybackNode>(controller.State.CreatedNode);
        Assert.Equal(more, controller.State.Window.HasMore);
        Assert.DoesNotContain(controller.State.Window.Items, row => row.Id == created.Id);
        if (reload) await controller.ReloadAsync();
        if (allowed) Assert.Same(created, controller.State.CreatedKeyTarget); else Assert.Null(controller.State.CreatedKeyTarget);
        var before = kit.Http.Requests.Count;
        Assert.False(await controller.DeleteAsync(created));
        Assert.False(await controller.IssueKeyAsync(Node("proxy"), _ => throw new InvalidOperationException()));
        Assert.Equal(before, kit.Http.Requests.Count);
        Assert.Equal(allowed, await controller.IssueKeyAsync(created, _ => { }));
        Assert.False(await controller.IssueKeyAsync(created, _ => throw new InvalidOperationException()));
        Assert.Equal(allowed ? 1 : 0, keys);
    }

    [Fact]
    public async Task DeletingADeploymentManagedNodeShowsTheOfficialNoteAndSendsNothing()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        kit.Http.Respond = (request, _) => Reads(request, Row(",\"deployment_managed\":true"));
        using var controller = new AdminPlaybackNodesController(new(kit.Client), authority); await controller.OpenAsync();
        var node = Assert.Single(controller.State.Window.Items); var before = kit.Http.Requests.Count;
        Assert.False(await controller.DeleteAsync(node));
        Assert.Equal(before, kit.Http.Requests.Count); Assert.Equal("Set by the server\u2019s deployment configuration. Remove it there and restart the API servers to delete it here.", controller.State.Feedback);
        Assert.False(controller.State.Busy); Assert.False(controller.State.ReviewRequired); Assert.Null(controller.State.Error);
        Assert.False(await controller.IssueKeyAsync(node, _ => throw new InvalidOperationException())); Assert.Equal(before, kit.Http.Requests.Count);
    }
    [Fact]
    public async Task EditingADeclaredFieldIsNotSentEvenIfACallerTriesIt()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        kit.Http.Respond = (request, _) => Reads(request, Row(",\"env_managed\":[\"group\"]"));
        using var controller = new AdminPlaybackNodesController(new(kit.Client), authority); await controller.OpenAsync();
        var node = Assert.Single(controller.State.Window.Items); var before = kit.Http.Requests.Count;
        Assert.False(await controller.UpdateAsync(node, new Dictionary<string, object?> { ["group"] = "x" }));
        Assert.Equal(before, kit.Http.Requests.Count); Assert.False(controller.State.ReviewRequired);
    }
    [Fact]
    public async Task ADefiniteRefusalShowsTheServersReasonKeepsWritesOpenAndIsNeverReplayed()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var deletes = 0;
        kit.Http.Respond = (request, _) =>
        {
            if (request.Method == HttpMethod.Delete) { deletes++; return Task.FromResult(AdminMonitorKit.Json("{\"type\":\"https://silo.invalid/problems/node_deployment_managed\",\"status\":409,\"title\":\"Managed\",\"detail\":\"This node is set by the deployment.\\u202e hidden\\n\"}", HttpStatusCode.Conflict)); }
            return Reads(request, Row());
        };
        using var controller = new AdminPlaybackNodesController(new(kit.Client), authority); await controller.OpenAsync();
        Assert.False(await controller.DeleteAsync(Assert.Single(controller.State.Window.Items)));
        Assert.Equal(1, deletes); Assert.Equal("This node is set by the deployment. hidden", controller.State.Error); Assert.False(controller.State.ReviewRequired); Assert.False(controller.State.Busy);
    }
    [Fact]
    public async Task AManagedFieldRefusalNamesTheNodesEnvironment()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        kit.Http.Respond = (request, _) => request.Method == HttpMethod.Put
            ? Task.FromResult(AdminMonitorKit.Json("{\"type\":\"https://silo.invalid/problems/validation_failed\",\"status\":422,\"title\":\"Invalid\",\"detail\":\"Set by the node\\u2019s environment. Change it there and restart the node.\",\"errors\":[{\"location\":\"body.group\",\"code\":\"managed_by_environment\",\"detail\":\"Set by the node\\u2019s environment. Change it there and restart the node.\"}]}", HttpStatusCode.UnprocessableEntity))
            : Reads(request, Row());
        using var controller = new AdminPlaybackNodesController(new(kit.Client), authority); await controller.OpenAsync();
        Assert.False(await controller.UpdateAsync(Assert.Single(controller.State.Window.Items), new Dictionary<string, object?> { ["group"] = "x" }));
        Assert.Equal("Set by the node\u2019s environment. Change it there and restart the node.", controller.State.Error); Assert.False(controller.State.ReviewRequired);
    }
    [Fact]
    public async Task ARefusalWithoutAReasonFallsBackToTheGenericLine()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        kit.Http.Respond = (request, _) => request.Method == HttpMethod.Put ? Task.FromResult(AdminMonitorKit.Json("{\"status\":422}", HttpStatusCode.UnprocessableEntity)) : Reads(request, Row());
        using var controller = new AdminPlaybackNodesController(new(kit.Client), authority); await controller.OpenAsync();
        Assert.False(await controller.UpdateAsync(Assert.Single(controller.State.Window.Items), new Dictionary<string, object?> { ["enabled"] = false }));
        Assert.Contains("refused", controller.State.Error);
    }
    [Fact]
    public async Task ALostKeyAnswerIsUnknownAndBlocksRepeatsUntilTheNodesAreReadAgain()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var keys = 0;
        kit.Http.Respond = (request, _) => { if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/key")) { keys++; throw new HttpRequestException("lost"); } return Reads(request, Row()); };
        using var controller = new AdminPlaybackNodesController(new(kit.Client), authority); await controller.OpenAsync(); var node = Assert.Single(controller.State.Window.Items);
        Assert.False(await controller.IssueKeyAsync(node, _ => throw new InvalidOperationException())); Assert.True(controller.State.ReviewRequired);
        Assert.False(await controller.IssueKeyAsync(node, _ => throw new InvalidOperationException())); Assert.Equal(1, keys);
        await controller.ReloadAsync(); Assert.False(controller.State.ReviewRequired);
    }

    // ---- plain text and copy ---------------------------------------------------------------------------------------------

    [Fact]
    public void PlainTextNeutralizesControlSeparatorAndDirectionCharactersAndBoundsLength()
    {
        Assert.Equal("a b c d e", AdminPlaybackNodeText.Plain("a\nb\r\nc\u2028d\u2029e"));
        Assert.Equal("ab", AdminPlaybackNodeText.Plain("\u202Ea\u2066b\u2069\u200F"));
        Assert.Equal("x y", AdminPlaybackNodeText.Plain("  x \t\u0000 y  "));
        var bounded = AdminPlaybackNodeText.Plain(new string('n', 500), 40); Assert.Equal(41, bounded.Length); Assert.EndsWith("\u2026", bounded);
        Assert.Equal("", AdminPlaybackNodeText.Plain(null));
        Assert.Equal("\uD83D\uDE00\uD83D\uDE00", AdminPlaybackNodeText.Plain("\uD83D\uDE00\uD83D\uDE00"));
    }
    [Fact]
    public void KeySettingsAreExactlyTheVisibleValuesWithNoInvisibleCharacters()
    {
        var settings = AdminPlaybackNodeText.KeySettings(" https://core.invalid:8080/// ", "snk1_synthetic");
        Assert.Equal("SILO_CORE_URL=https://core.invalid:8080\nSILO_NODE_KEY=snk1_synthetic", settings);
        Assert.All(settings!, character => Assert.False(AdminPlaybackNodeText.IsDirectionCharacter(character) || char.IsControl(character) && character != '\n'));
    }
    [Theory]
    [InlineData("\u2068https://core.invalid\u2069", "snk1_x")]
    [InlineData("https://core.invalid", "snk1_\u200Ex")]
    [InlineData("https://user:pw@core.invalid", "snk1_x")]
    [InlineData("https://core.invalid?token=x", "snk1_x")]
    [InlineData("", "snk1_x")]
    [InlineData("https://core.invalid", "")]
    [InlineData("https://core.invalid/\nSILO_NODE_KEY=evil", "snk1_x")]
    public void NothingIsCopiedWhenAValueCouldCarryAnInvisibleCharacterOrCredential(string core, string key) => Assert.Null(AdminPlaybackNodeText.KeySettings(core, key));
    [Fact]
    public void ReasonIsBoundedPlainAndRedacted()
    {
        var error = new ApiException("x", "m", 422) { ProblemDetail = new string('d', 900) + "\u202E" };
        var text = AdminPlaybackNodeText.Reason(error, "fallback"); Assert.True(text.Length <= 301); Assert.DoesNotContain('\u202E', text);
        Assert.Equal("fallback", AdminPlaybackNodeText.Reason(new ApiException("x", "m", 422), "fallback"));
        Assert.Equal("field detail", AdminPlaybackNodeText.Reason(new ApiException("x", "m", 422) { ProblemDetail = "summary", FieldErrors = [new("body.group", "managed_by_environment", "field detail")] }, "fallback"));
    }

    // ---- presentation ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task EveryPresentationAnswersForAFullyReportedNodeWithoutThrowing()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        var sampled = DateTimeOffset.UtcNow.ToString("O");
        var capabilities = ",\"capabilities\":{\"resolved\":\"qsv\",\"render_devices\":[\"/dev/dri/renderD128\"],\"render_device_details\":[{\"path\":\"/dev/dri/renderD128\",\"description\":\"Synthetic GPU\"}],\"detected_backends\":[{\"backend\":\"qsv\",\"verified\":true,\"device\":\"/dev/dri/renderD128\"},{\"backend\":\"vaapi\",\"verified\":false,\"skipped\":true}]},\"physical_gpu_keys\":[\"k\"],\"capability_drift\":\"lost vaapi\",\"hw_accel_override\":\"qsv\",\"hw_device_override\":\"/dev/dri/renderD128\"";
        var stats = ",\"last_health_check\":\"" + sampled + "\",\"last_stats\":{\"sampled_at\":\"" + sampled + "\",\"build\":{\"display\":\"v1\"},\"system\":{\"cpu_pct\":12,\"cores\":4,\"load1\":0.5,\"mem_used_mb\":512,\"mem_total_mb\":2048,\"net_rx_bps\":1000000,\"net_tx_bps\":2000,\"disks\":[{\"role\":\"scratch\",\"used_gb\":5,\"total_gb\":100}]},\"attribution\":{\"sample_interval_seconds\":5,\"process\":{\"resident_bytes\":1048576}},\"gpu\":[{\"device\":\"/dev/dri/renderD128\",\"source\":\"i915\",\"video_busy_pct\":33,\"render_busy_pct\":10,\"total_busy_pct\":40,\"vram_used_mb\":100,\"vram_total_mb\":1000,\"sessions\":2}]}";
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("{\"items\":[" + Row(",\"enabled\":true,\"healthy\":true" + capabilities + stats + ",\"key_issued\":true,\"capabilities_refreshed_at\":\"" + sampled + "\",\"advertised_capabilities_hash\":\"a\",\"capabilities_hash\":\"b\"") + "]}"));
        var node = Assert.Single((await new AdminPlaybackAdministrationApi(kit.Client).ListNodesAsync(owner, default)).Items); var now = DateTimeOffset.UtcNow; node.PhysicalGpuKeys = ["k"];
        var other = Node(); other.Id = "other"; other.PhysicalGpuKeys = ["k"]; IReadOnlyList<AdminPlaybackNode> all = [node, other];
        _ = AdminPlaybackNodePresentation.Gpu(node, now); _ = AdminPlaybackNodePresentation.Host(node, now); _ = AdminPlaybackNodePresentation.Jobs(node); _ = AdminPlaybackNodePresentation.Egress(node);
        Assert.NotNull(AdminPlaybackNodePresentation.SharedGpu(node, all)); Assert.NotNull(AdminPlaybackNodePresentation.Drift(node)); Assert.NotNull(AdminPlaybackNodePresentation.Override(node));
        Assert.NotNull(AdminPlaybackNodePresentation.EffectiveAcceleration(node)); Assert.Equal("contradicted", AdminPlaybackNodePresentation.Staleness(node, now));
        _ = AdminPlaybackNodePresentation.StaleTitle("contradicted", node, at => at.ToString("g")); _ = AdminPlaybackNodePresentation.StaleTitle("unconfirmed", node, at => at.ToString("g")); _ = AdminPlaybackNodePresentation.StateLabel(node); _ = AdminPlaybackNodePresentation.DeviceRows(node, "/dev/dri/renderD128");
        var live = Assert.Single(AdminPlaybackNodePresentation.Gpu(node, now).Live); Assert.Equal("33%", live.Busy); Assert.Equal("renderD128", live.Label);
    }
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-21T12:00:00Z");
    [Fact]
    public void ReprobeAndAccelerationFollowTheOfficialRules()
    {
        Assert.True(AdminPlaybackNodePresentation.ReportsAcceleration(Node("transcode"))); Assert.False(AdminPlaybackNodePresentation.ReportsAcceleration(Node("proxy")));
        var node = Node(); node.CapabilitiesHash = "sha256:a";
        var unchanged = AdminPlaybackNodePresentation.ReprobeOutcome(node, new() { Status = "ok", NodeName = "Node", CapabilityHash = "sha256:a", CapabilitiesRefreshed = true, Resolved = "qsv" });
        var changed = AdminPlaybackNodePresentation.ReprobeOutcome(node, new() { Status = "ok", CapabilityHash = "sha256:b", CapabilitiesRefreshed = true });
        var failed = AdminPlaybackNodePresentation.ReprobeOutcome(node, new() { Status = "error", Error = "no\nprobe" });
        Assert.True(unchanged.Ok && changed.Ok); Assert.NotEqual(unchanged.Message, changed.Message); Assert.False(failed.Ok); Assert.Contains("no probe", failed.Message);
    }
    [Fact]
    public void DrainStateAndGroupDegradationMatchTheOfficialPage()
    {
        var draining = Node(); draining.DrainRequested = true; draining.DrainState = "draining"; draining.ActiveJobs = 3;
        Assert.Equal("draining", AdminPlaybackNodePresentation.Drain(draining)!.Phase); Assert.Equal(DashboardNodeState.Draining, AdminPlaybackNodePresentation.State(draining));
        draining.DrainState = "drained"; Assert.Equal("drained", AdminPlaybackNodePresentation.Drain(draining)!.Phase);
        draining.Enabled = false; Assert.Equal(DashboardNodeState.Disabled, AdminPlaybackNodePresentation.State(draining));
        Assert.Null(AdminPlaybackNodePresentation.Drain(Node("proxy")));
        var ungrouped = Node(); var sick = Node(); sick.Id = "b"; sick.Group = "rack"; sick.Healthy = false; var well = Node("proxy"); well.Id = "c"; well.Group = "rack"; var off = Node(); off.Id = "d"; off.Group = "z"; off.Enabled = false; off.Healthy = false;
        var groups = AdminPlaybackNodePresentation.Groups([ungrouped, sick, well, off]);
        Assert.Equal(["rack", "z", ""], groups.Select(group => group.Value)); Assert.True(groups[0].Degraded); Assert.False(groups[1].Degraded); Assert.False(groups[2].Degraded);
    }
    [Fact]
    public void AccelerationStalenessAndOverrideFollowTheOfficialRules()
    {
        var node = Node(); node.CapabilitiesRefreshedAt = "2026-11-21T11:59:00Z"; node.LastHealthCheck = "2026-11-21T11:59:30Z"; node.CapabilitiesHash = "h"; node.AdvertisedCapabilitiesHash = "h";
        Assert.Null(AdminPlaybackNodePresentation.Staleness(node, Now));
        node.AdvertisedCapabilitiesHash = ""; Assert.Equal("unreported", AdminPlaybackNodePresentation.Staleness(node, Now));
        node.AdvertisedCapabilitiesHash = "other"; Assert.Equal("contradicted", AdminPlaybackNodePresentation.Staleness(node, Now));
        node.AdvertisedCapabilitiesHash = null; node.LastHealthCheck = "2026-11-21T11:00:00Z"; Assert.Equal("unconfirmed", AdminPlaybackNodePresentation.Staleness(node, Now));
        node.Healthy = false; Assert.Null(AdminPlaybackNodePresentation.Staleness(node, Now));
        Assert.Null(AdminPlaybackNodePresentation.Override(Node()));
        var pinned = Node(); pinned.HwAccelOverride = "none"; pinned.HwDeviceOverride = "/dev/dri/renderD128";
        Assert.Contains("software", AdminPlaybackNodePresentation.Override(pinned)!.Label); Assert.Contains("/dev/dri/renderD128", AdminPlaybackNodePresentation.Override(pinned)!.Label);
    }
    [Fact]
    public void BackendBadgeAndDevicePickerFollowTheReportedInventory()
    {
        var node = Node(); node.Capabilities = new() { Resolved = "qsv", DetectedBackends = [new() { Backend = "qsv", Verified = false, Reason = "driver\nmissing" }, new() { Backend = "vaapi", Verified = false, Reason = "bad" }],
            RenderDeviceDetails = [new() { Path = "/dev/dri/renderD128", Description = "Synthetic GPU" }, new() { Path = "/dev/dri/renderD129", Description = "Synthetic GPU" }] };
        var gpu = AdminPlaybackNodePresentation.Gpu(node, Now);
        Assert.Equal(AdminPlaybackBackendState.Failed, gpu.Backend!.State); Assert.Contains("driver missing", gpu.Backend.Title); Assert.Equal("VAAPI", Assert.Single(gpu.Failures).Label); Assert.Contains("2", gpu.DeviceSummary);
        var rows = AdminPlaybackNodePresentation.DeviceRows(node, "/dev/dri/renderD129,/dev/dri/gone");
        Assert.Equal(3, rows.Count); Assert.True(rows[1].Selected); Assert.False(rows[0].Selected); Assert.False(rows[2].Reported); Assert.True(rows[2].Selected);
        Assert.False(AdminPlaybackNodePresentation.HasDeviceInventory(Node()));
        Assert.True(AdminPlaybackNodePresentation.UsesCudaDevices(node, "nvenc", null)); Assert.False(AdminPlaybackNodePresentation.UsesCudaDevices(node, "qsv", "nvenc"));
        Assert.True(AdminPlaybackNodePresentation.UsesCudaDevices(node, "inherit", "nvenc")); Assert.True(AdminPlaybackNodePresentation.DeviceSyntaxChanges(node, "qsv", "nvenc", null));
    }
    [Fact]
    public void ASampleThatIsStaleOrFromAnUnhealthyNodeIsNotShownAsLive()
    {
        var node = Node(); node.LastHealthCheck = Now.AddSeconds(-5).ToString("O");
        node.LastStats = new() { SampledAt = Now.AddSeconds(-6).ToString("O"), System = new() { CpuPct = 40, MemUsedMb = 100, MemTotalMb = 200, NetRxBps = 2_000_000, NetTxBps = 500 } };
        var live = AdminPlaybackNodePresentation.Host(node, Now); Assert.True(live.Reported); Assert.Contains(live.Rows, row => row.Label == "Net" && row.Value.Contains('\u2193'));
        node.LastHealthCheck = Now.AddMinutes(-5).ToString("O"); Assert.False(AdminPlaybackNodePresentation.Host(node, Now).Reported);
        node.LastHealthCheck = Now.AddSeconds(-5).ToString("O"); node.Healthy = false; Assert.False(AdminPlaybackNodePresentation.Host(node, Now).Reported);
    }

    // ---- review of 72e3d0c08: redaction order, outcomes, copy refusals, raw values -------------------------------------------

    [Theory]
    [InlineData("see https\u200E://user:hunter2pw@host.invalid/path now", "hunter2pw")]
    [InlineData("Authorization: Bearer\u0001abcSECRETtoken123 failed", "abcSECRETtoken123")]
    [InlineData("Authorization:\u200B Bearer abcSECRETtoken123 failed", "abcSECRETtoken123")]
    [InlineData("pass\u200Bword=hunter2pw", "hunter2pw")]
    [InlineData("password=\u202Ehunter2pw", "hunter2pw")]
    public void ReasonCleansBeforeItRedactsSoAHiddenCharacterCannotKeepACredentialOnScreen(string detail, string secret)
    {
        var text = AdminPlaybackNodeText.Reason(new ApiException("x", "m", 409) { ProblemDetail = detail }, "fallback");
        Assert.DoesNotContain(secret, text); Assert.DoesNotContain("hunter", text);
        Assert.All(text, character => Assert.False(AdminPlaybackNodeText.IsDirectionCharacter(character) || char.IsControl(character)));
    }
    [Fact]
    public void ACredentialThatStraddlesTheCutIsRedactedBeforeTheCut()
    {
        var detail = new string('a', 290) + "\u0001password=hunter2straddle and more";
        var text = AdminPlaybackNodeText.Reason(new ApiException("x", "m", 409) { ProblemDetail = detail }, "fallback");
        Assert.True(text.Length <= 301); Assert.DoesNotContain("hunter", text); Assert.DoesNotContain("straddle", text);
        Assert.Equal("fallback", AdminPlaybackNodeText.Reason(new ApiException("x", "m", 409) { ProblemDetail = "\u202E\u200B \u0001" }, "fallback"));
    }

    [Fact]
    public async Task PressingAManagedDeleteKeepsAnErrorThatIsAlreadyShowing()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var failList = false;
        kit.Http.Respond = (request, _) => failList && !request.RequestUri!.AbsolutePath.EndsWith("capabilities") ? Task.FromResult(AdminMonitorKit.Json("{\"status\":500}", HttpStatusCode.InternalServerError)) : Reads(request, Row(",\"deployment_managed\":true"));
        using var controller = new AdminPlaybackNodesController(new(kit.Client), authority); await controller.OpenAsync(); var node = Assert.Single(controller.State.Window.Items);
        failList = true; await controller.ReloadAsync(); var error = controller.State.Error; Assert.Contains("could not be refreshed", error); var before = kit.Http.Requests.Count;
        Assert.False(await controller.DeleteAsync(node));
        Assert.Equal(error, controller.State.Error); Assert.Equal(AdminPlaybackNodesController.DeploymentManagedNote, controller.State.Feedback); Assert.False(controller.State.ReviewRequired); Assert.False(controller.State.Busy);
        Assert.False(await controller.IssueKeyAsync(node, _ => throw new InvalidOperationException())); Assert.Equal(error, controller.State.Error); Assert.Equal(before, kit.Http.Requests.Count);
    }

    [Fact]
    public async Task AKeyOutcomeTellsNothingSentFromRefusedFromUnknown()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var keys = 0; var mode = "refuse"; var keyCapability = true;
        kit.Http.Respond = (request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/key"))
            {
                keys++; if (mode == "drop") throw new HttpRequestException("lost");
                return Task.FromResult(mode == "refuse" ? AdminMonitorKit.Json("{\"status\":409,\"detail\":\"Only transcode nodes take a node key.\"}", HttpStatusCode.Conflict) : AdminMonitorKit.Json("{\"node_key\":\"synthetic-key\"}", HttpStatusCode.Created));
            }
            return request.RequestUri!.AbsolutePath.EndsWith("capabilities") ? Task.FromResult(AdminMonitorKit.Json("{\"allowed\":true,\"state\":\"available\",\"node_keys\":" + (keyCapability ? "true" : "false") + "}")) : Reads(request, Row());
        };
        using var controller = new AdminPlaybackNodesController(new(kit.Client), authority); await controller.OpenAsync(); var node = Assert.Single(controller.State.Window.Items);
        // The row changed under the confirmation: nothing is sent, nothing needs review.
        var stale = Node(); stale.ConfigETag = "\"older\"";
        Assert.Equal(AdminPlaybackNodeOutcome.NotSent, await controller.IssueKeyOutcomeAsync(stale, _ => throw new InvalidOperationException()));
        Assert.Equal(0, keys); Assert.False(controller.State.ReviewRequired); Assert.Null(controller.State.Error);
        Assert.Equal(AdminPlaybackNodeOutcome.Refused, await controller.IssueKeyOutcomeAsync(node, _ => throw new InvalidOperationException()));
        Assert.Equal(1, keys); Assert.False(controller.State.ReviewRequired); Assert.Equal("Only transcode nodes take a node key.", controller.State.Error);
        mode = "drop"; Assert.Equal(AdminPlaybackNodeOutcome.Unknown, await controller.IssueKeyOutcomeAsync(node, _ => throw new InvalidOperationException()));
        Assert.Equal(2, keys); Assert.True(controller.State.ReviewRequired);
        // Blocked until the nodes are read again: that refusal to send is not an unknown outcome either.
        Assert.Equal(AdminPlaybackNodeOutcome.NotSent, await controller.IssueKeyOutcomeAsync(node, _ => throw new InvalidOperationException())); Assert.Equal(2, keys);
        await controller.ReloadAsync(); mode = "ok"; string? shown = null;
        Assert.Equal(AdminPlaybackNodeOutcome.Done, await controller.IssueKeyOutcomeAsync(Assert.Single(controller.State.Window.Items), key => shown = key)); Assert.Equal("synthetic-key", shown); Assert.Equal(3, keys);
        // A capability the server does not offer is a guard before any request: nothing sent, no review lock.
        keyCapability = false; await controller.ReloadAsync();
        Assert.Equal(AdminPlaybackNodeOutcome.NotSent, await controller.IssueKeyOutcomeAsync(Assert.Single(controller.State.Window.Items), _ => throw new InvalidOperationException()));
        Assert.Equal(3, keys); Assert.False(controller.State.ReviewRequired);
    }

    [Theory]
    [InlineData("https://core.invalid", "snk1_x", AdminPlaybackNodeText.CopyRefusal.None)]
    [InlineData("  https://core.invalid:8080//  ", "snk1_x", AdminPlaybackNodeText.CopyRefusal.None)]
    [InlineData("", "snk1_x", AdminPlaybackNodeText.CopyRefusal.AddressMissing)]
    [InlineData("https://core.invalid\u200E", "snk1_x", AdminPlaybackNodeText.CopyRefusal.AddressInvisible)]
    [InlineData("ftp://core.invalid", "snk1_x", AdminPlaybackNodeText.CopyRefusal.AddressNotPlain)]
    [InlineData("https://user:pw@core.invalid", "snk1_x", AdminPlaybackNodeText.CopyRefusal.AddressNotPlain)]
    [InlineData("https://core.invalid", "snk1_\u200Ex", AdminPlaybackNodeText.CopyRefusal.KeyInvisible)]
    [InlineData("https://core.invalid", "", AdminPlaybackNodeText.CopyRefusal.KeyMissing)]
    public void ACopyIsRefusedWithAReasonWhenItWouldNotBeExactlyWhatIsShown(string address, string key, AdminPlaybackNodeText.CopyRefusal expected)
    {
        Assert.Equal(expected, AdminPlaybackNodeText.CheckCopy(address, key));
        Assert.Equal(expected == AdminPlaybackNodeText.CopyRefusal.None, AdminPlaybackNodeText.KeySettings(address, key) != null);
    }
    [Fact]
    public void CopyingTheKeyAloneChecksTheKeyOnly()
    {
        Assert.Equal(AdminPlaybackNodeText.CopyRefusal.None, AdminPlaybackNodeText.CheckCopy("", "snk1_x", addressNeeded: false));
        Assert.Equal(AdminPlaybackNodeText.CopyRefusal.KeyInvisible, AdminPlaybackNodeText.CheckCopy("", "snk1_\u200Bx", addressNeeded: false));
        Assert.Equal(AdminPlaybackNodeText.CopyRefusal.KeyInvisible, AdminPlaybackNodeText.CheckCopy("", "snk1_\u0007x", addressNeeded: false));
    }

    [Fact]
    public void ABackendNameTheNodeReportsIsBoundedAndPlainEverywhere()
    {
        var node = Node(); var hostile = "q\u202Es\nv" + new string('x', 200);
        node.Capabilities = new() { Resolved = hostile, DetectedBackends = [new() { Backend = hostile, Verified = false, Reason = "bad" }, new() { Backend = "va\u202Eapi\n" + new string('y', 200), Verified = false, Reason = "bad" }] };
        var gpu = AdminPlaybackNodePresentation.Gpu(node, Now);
        Assert.True(gpu.Backend!.Label.Length <= 65); Assert.StartsWith("QS V", gpu.Backend.Label); Assert.DoesNotContain('\n', gpu.Backend.Label); Assert.DoesNotContain('\u202E', gpu.Backend.Title);
        var failure = Assert.Single(gpu.Failures); Assert.True(failure.Label.Length <= 65); Assert.DoesNotContain('\n', failure.Label);
        var effective = AdminPlaybackNodePresentation.EffectiveAcceleration(node)!; Assert.DoesNotContain('\u202E', effective); Assert.DoesNotContain('\n', effective);
        var outcome = AdminPlaybackNodePresentation.ReprobeOutcome(node, new() { Status = "ok", Resolved = hostile, CapabilityHash = "a", CapabilitiesRefreshed = true }).Message;
        Assert.DoesNotContain('\u202E', outcome); Assert.DoesNotContain('\n', outcome); Assert.DoesNotContain(new string('X', 100), outcome);
    }

    [Fact]
    public void TheStaleInventoryTitleUsesTheSharedDateFormatterAndShowsUnreadableTextAsPlainText()
    {
        var node = Node(); node.CapabilitiesRefreshedAt = "2026-11-21T11:59:00Z"; node.LastHealthCheck = "2026-11-21T11:00:00Z";
        var formatted = AdminPlaybackNodePresentation.StaleTitle("unconfirmed", node, at => "<" + at.UtcDateTime.ToString("HH:mm") + ">");
        Assert.Contains("<11:59>", formatted); Assert.Contains("<11:00>", formatted); Assert.DoesNotContain("2026-11-21T", formatted);
        Assert.Contains("<11:59>", AdminPlaybackNodePresentation.StaleTitle("contradicted", node, at => "<" + at.UtcDateTime.ToString("HH:mm") + ">"));
        node.CapabilitiesRefreshedAt = "not\na time\u202E"; var unreadable = AdminPlaybackNodePresentation.StaleTitle("contradicted", node, _ => "formatted");
        Assert.Contains("not a time", unreadable); Assert.DoesNotContain("formatted", unreadable); Assert.DoesNotContain('\u202E', unreadable);
    }
}
