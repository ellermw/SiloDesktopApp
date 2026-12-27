using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>Admin Appearance &gt; Custom overlays (official CustomOverlaysManager.tsx, #6447).</summary>
public sealed class AdminAppearanceCustomOverlayTests
{
    private sealed class Server
    {
        public string Capabilities = """{"api_version":1,"manifest_revision":38,"supports_batched_effective":true,"supports_custom_overlays":true}""";
        public string Rows = "[" + Row("top-250", "\"t1\"") + "," + Row("staff-picks", "\"s1\"") + "]";
        public Func<HttpRequestMessage, Task<HttpResponseMessage>?>? Intercept;

        public static string Row(string slug, string? etag, string position = "top-left", bool enabled = true) =>
            "{\"id\":\"custom:" + slug + "\",\"slug\":\"" + slug + "\",\"name\":\"" + slug + "\",\"source\":\"items\",\"managed_by\":\"kometa\",\"item_count\":1200," +
            "\"default_enabled\":" + (enabled ? "true" : "false") + ",\"default_position\":\"" + position + "\",\"last_error_code\":\"collection_deleted\"" +
            (etag == null ? "" : ",\"etag\":" + JsonSerializer.Serialize(etag)) + "}";

        public Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken cancellation)
        {
            if (Intercept?.Invoke(request) is { } answer) return answer;
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/admin/settings/effective", StringComparison.Ordinal))
            {
                var response = AdminMonitorKit.Json("""{"overlays.enabled":"true"}""");
                response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
                return Task.FromResult(response);
            }
            var body = path switch
            {
                "/api/v2/admin/settings/sensitive-status" => """{"configured":[],"managed_by_env":[]}""",
                "/api/v2/admin/settings/restart-keys" => """{"keys":[],"prefixes":[]}""",
                "/api/v2/theme/branding" => """{"storage_available":true}""",
                "/api/v2/settings/overlay-config" => """{"enabled":true,"images":[]}""",
                "/api/v2/settings/contract/capabilities" => Capabilities,
                "/api/v2/settings/values/effective" => """{"items":[],"revision":1}""",
                "/api/v2/admin/overlays" => "{\"items\":" + Rows + "}",
                _ => throw new InvalidOperationException("Unexpected synthetic request " + request.Method + " " + path),
            };
            return Task.FromResult(AdminMonitorKit.Json(body));
        }
    }

    private sealed class Page : IDisposable
    {
        public readonly AdminMonitorKit Kit = AdminMonitorKit.Create();
        public readonly Server Server = new();
        public readonly AdminMonitorAuthority Authority;
        public readonly AdminAppearanceSettingsController Controller;
        public int Written;
        public readonly List<string> Failures = [];

        public Page()
        {
            Kit.Http.Respond = Server.Respond;
            Authority = new(Kit.Client, Kit.Auth);
            Controller = new(new(Kit.Client), new(Kit.Client), Authority, new SettingsApi(Kit.Client));
            Controller.CustomOverlaysWritten += () => Written++;
            Controller.CustomOverlayFailed += Failures.Add;
        }

        public AdminCustomOverlaysState Custom => Controller.State.CustomOverlays;
        public string[] OverlayRequests => Kit.Http.Requests.Where(request => request.Contains("/admin/overlays", StringComparison.Ordinal)).ToArray();

        public async Task OpenAsync()
        {
            await Controller.OpenAsync();
            await Controller.CustomOverlaysRead;
        }

        public void Dispose()
        {
            Controller.Dispose();
            Authority.Dispose();
            Kit.Dispose();
        }
    }

    private static HttpResponseMessage Problem(HttpStatusCode status, string detail)
    {
        var response = AdminMonitorKit.Json(JsonSerializer.Serialize(new { title = "Refused", status = (int)status, detail }), status);
        response.Content.Headers.ContentType = new("application/problem+json");
        return response;
    }

    [Theory]
    [InlineData("""{"api_version":1,"manifest_revision":38,"supports_batched_effective":true}""")]
    [InlineData("""{"api_version":1,"manifest_revision":37,"supports_batched_effective":true,"supports_custom_overlays":true}""")]
    [InlineData("""{"api_version":1,"manifest_revision":38,"supports_custom_overlays":true}""")]
    [InlineData("""{"api_version":2,"manifest_revision":38,"supports_batched_effective":true,"supports_custom_overlays":true}""")]
    public async Task AServerThatDoesNotOfferThemIsNeverAsked(string capabilities)
    {
        using var page = new Page();
        page.Server.Capabilities = capabilities;
        await page.OpenAsync();
        Assert.False(page.Custom.Supported);
        Assert.Empty(page.OverlayRequests);
    }

    [Fact]
    public async Task TheListIsReadWithItsRowsAndTags()
    {
        using var page = new Page();
        await page.OpenAsync();
        Assert.True(page.Custom.Supported);
        Assert.False(page.Custom.Failed);
        Assert.False(page.Custom.Reading);
        Assert.Equal(["top-250", "staff-picks"], page.Custom.Items!.Select(row => row.Slug));
        var row = page.Custom.Items![0];
        Assert.Equal(("\"t1\"", "kometa", 1200L, "collection_deleted", "top-left", true),
            (row.ETag, row.ManagedBy, row.ItemCount, row.LastErrorCode, row.DefaultPosition, row.DefaultEnabled));
        Assert.Equal(["GET /api/v2/admin/overlays"], page.OverlayRequests);
    }

    [Fact]
    public async Task AChangeSendsOnlyThatFieldUnderTheRowsTagAndTheNextOneUsesTheNewTag()
    {
        using var page = new Page();
        var tags = new List<string>();
        var bodies = new List<string>();
        page.Server.Intercept = request => request.Method == HttpMethod.Patch ? Patched(request) : null;
        async Task<HttpResponseMessage> Patched(HttpRequestMessage request)
        {
            tags.Add(request.Headers.IfMatch.ToString());
            bodies.Add(await request.Content!.ReadAsStringAsync());
            var row = Server.Row("top-250", "\"t" + (tags.Count + 1) + "\"", "left-edge", tags.Count < 2);
            // The list that follows each write agrees with the answer to it.
            page.Server.Rows = "[" + row + "," + Server.Row("staff-picks", "\"s1\"") + "]";
            return AdminMonitorKit.Json(row);
        }
        await page.OpenAsync();
        await page.Controller.UpdateCustomOverlayAsync("top-250", new(DefaultPosition: "left-edge"));
        await page.Controller.CustomOverlaysRead;
        await page.Controller.UpdateCustomOverlayAsync("top-250", new(DefaultEnabled: false));
        await page.Controller.CustomOverlaysRead;
        Assert.Equal(["\"t1\"", "\"t2\""], tags);
        Assert.Equal(["""{"default_position":"left-edge"}""", """{"default_enabled":false}"""], bodies);
        Assert.Equal(("left-edge", false, "\"t3\""), (page.Custom.Items![0].DefaultPosition, page.Custom.Items[0].DefaultEnabled, page.Custom.Items[0].ETag));
        Assert.Null(page.Custom.PendingSlug);
        Assert.Equal(2, page.Written);
        Assert.Empty(page.Failures);
        Assert.Equal(["GET /api/v2/admin/overlays", "PATCH /api/v2/admin/overlays/top-250", "GET /api/v2/admin/overlays",
            "PATCH /api/v2/admin/overlays/top-250", "GET /api/v2/admin/overlays"], page.OverlayRequests);
    }

    [Fact]
    public async Task AListWithoutATagReadsTheRowFirst()
    {
        using var page = new Page();
        page.Server.Rows = "[" + Server.Row("top-250", null) + "]";
        string? tag = null;
        page.Server.Intercept = request =>
        {
            if (request.RequestUri!.AbsolutePath != "/api/v2/admin/overlays/top-250") return null;
            if (request.Method == HttpMethod.Delete)
            {
                tag = request.Headers.IfMatch.ToString();
                page.Server.Rows = "[]";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            var response = AdminMonitorKit.Json(Server.Row("top-250", null));
            response.Headers.ETag = new EntityTagHeaderValue("\"from-header\"");
            return Task.FromResult(response);
        };
        await page.OpenAsync();
        await page.Controller.DeleteCustomOverlayAsync(Assert.Single(page.Custom.Items!));
        await page.Controller.CustomOverlaysRead;
        Assert.Equal("\"from-header\"", tag);
        Assert.Empty(page.Custom.Items!);
        Assert.Equal(1, page.Written);
        Assert.Equal(["GET /api/v2/admin/overlays", "GET /api/v2/admin/overlays/top-250", "DELETE /api/v2/admin/overlays/top-250",
            "GET /api/v2/admin/overlays"], page.OverlayRequests);
    }

    [Fact]
    public async Task ARefreshDuringConfirmationCannotDeleteASameSlugReplacement()
    {
        using var page = new Page();
        await page.OpenAsync();
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Server.Intercept = request => request.RequestUri!.AbsolutePath == "/api/v2/admin/overlays" ? held.Task : null;
        var reading = page.Controller.RetryCustomOverlaysAsync();
        Assert.True(page.Custom.Reading);
        var confirmed = page.Custom.Items![0];
        Assert.Equal("\"t1\"", confirmed.ETag);

        page.Server.Rows = "[" + Server.Row(confirmed.Slug, "\"t2\"") + "]";
        held.SetResult(AdminMonitorKit.Json("{\"items\":" + page.Server.Rows + "}"));
        await reading;
        page.Server.Intercept = null;
        Assert.Equal("\"t2\"", Assert.Single(page.Custom.Items!).ETag);
        await page.Controller.DeleteCustomOverlayAsync(confirmed);
        await page.Controller.CustomOverlaysRead;

        Assert.DoesNotContain(page.OverlayRequests, request => request.StartsWith("DELETE", StringComparison.Ordinal));
        Assert.Single(page.Failures);
        Assert.Equal(0, page.Written);
        Assert.Null(page.Custom.PendingSlug);
        Assert.Equal("\"t2\"", Assert.Single(page.Custom.Items!).ETag);
    }

    [Fact]
    public async Task ATaglessConfirmationCannotUseTheTagOfAChangedDefinition()
    {
        using var page = new Page();
        page.Server.Rows = "[" + Server.Row("top-250", null) + "]";
        await page.OpenAsync();
        var confirmed = Assert.Single(page.Custom.Items!);
        var changed = Server.Row(confirmed.Slug, "\"t2\"", "bottom-left");
        page.Server.Rows = "[" + changed + "]";
        page.Server.Intercept = request => request.RequestUri!.AbsolutePath == "/api/v2/admin/overlays/top-250"
            ? Task.FromResult(AdminMonitorKit.Json(changed)) : null;
        await page.Controller.DeleteCustomOverlayAsync(confirmed);
        await page.Controller.CustomOverlaysRead;

        Assert.Equal(["GET /api/v2/admin/overlays", "GET /api/v2/admin/overlays/top-250", "GET /api/v2/admin/overlays"], page.OverlayRequests);
        Assert.Single(page.Failures);
        Assert.Equal(0, page.Written);
        Assert.Null(page.Custom.PendingSlug);
        Assert.Equal("bottom-left", Assert.Single(page.Custom.Items!).DefaultPosition);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusalSaysTheServersWordsAndReadsTheListAgain(bool delete)
    {
        using var page = new Page();
        page.Server.Intercept = request => request.Method == HttpMethod.Get ? null
            : Task.FromResult(Problem(HttpStatusCode.PreconditionFailed, "The overlay changed on the server."));
        await page.OpenAsync();
        page.Server.Rows = "[" + Server.Row("top-250", "\"t9\"", "bottom-left") + "]";
        if (delete) await page.Controller.DeleteCustomOverlayAsync(page.Custom.Items![0]);
        else await page.Controller.UpdateCustomOverlayAsync("top-250", new(DefaultEnabled: false));
        await page.Controller.CustomOverlaysRead;
        Assert.Equal(["The overlay changed on the server."], page.Failures);
        Assert.Equal(0, page.Written);
        Assert.Equal("bottom-left", Assert.Single(page.Custom.Items!).DefaultPosition);
        Assert.Null(page.Custom.PendingSlug);
        Assert.Equal(3, page.OverlayRequests.Length);
    }

    [Theory]
    [InlineData(false, "Failed to update custom overlay.")]
    [InlineData(true, "Failed to delete custom overlay.")]
    public async Task AFailureWithoutAProblemUsesTheOfficialSentenceAndSendsOnce(bool delete, string sentence)
    {
        using var page = new Page();
        page.Server.Intercept = request => request.Method == HttpMethod.Get ? null
            : Task.FromException<HttpResponseMessage>(new HttpRequestException("synthetic"));
        await page.OpenAsync();
        if (delete) await page.Controller.DeleteCustomOverlayAsync(page.Custom.Items![0]);
        else await page.Controller.UpdateCustomOverlayAsync("top-250", new(DefaultEnabled: false));
        await page.Controller.CustomOverlaysRead;
        Assert.Equal([sentence], page.Failures);
        Assert.Equal(2, page.Custom.Items!.Count);
        Assert.Single(page.OverlayRequests, request => !request.StartsWith("GET", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingThePageKeepsAnIssuedDeleteBoundToAdminAuthority(bool revokeAccess)
    {
        using var page = new Page();
        await page.OpenAsync();
        var sent = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Kit.Http.Respond = (request, token) =>
        {
            sent.TrySetResult(token);
            return response.Task.WaitAsync(token);
        };
        var write = page.Controller.DeleteCustomOverlayAsync(page.Custom.Items![0]);
        var cancellation = await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        page.Controller.Dispose();
        Assert.False(cancellation.IsCancellationRequested);
        if (revokeAccess)
        {
            page.Kit.SetRole("user");
            Assert.True(cancellation.IsCancellationRequested);
            Assert.Null(await write.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        else
        {
            response.SetResult(Problem(HttpStatusCode.PreconditionFailed, "The overlay changed on the server."));
            Assert.Equal("The overlay changed on the server.", await write);
        }
        Assert.Null(page.Custom.Items);
        Assert.Equal(["GET /api/v2/admin/overlays", "DELETE /api/v2/admin/overlays/top-250"], page.OverlayRequests);
    }

    [Fact]
    public async Task OneEditAtATimeAndItsChoiceShowsWhilePending()
    {
        using var page = new Page();
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Server.Intercept = request => request.Method == HttpMethod.Patch ? held.Task : null;
        await page.OpenAsync();
        var first = page.Controller.UpdateCustomOverlayAsync("top-250", new(DefaultEnabled: false));
        Assert.Equal("top-250", page.Custom.PendingSlug);
        Assert.False(page.Custom.PendingPatch!.DefaultEnabled);
        await page.Controller.UpdateCustomOverlayAsync("staff-picks", new(DefaultEnabled: false));
        await page.Controller.DeleteCustomOverlayAsync(page.Custom.Items![1]);
        held.SetResult(AdminMonitorKit.Json(Server.Row("top-250", "\"t2\"", enabled: false)));
        await first;
        await page.Controller.CustomOverlaysRead;
        Assert.Single(page.OverlayRequests, request => !request.StartsWith("GET", StringComparison.Ordinal));
        Assert.Null(page.Custom.PendingSlug);
    }

    [Fact]
    public async Task AReadThatStartedBeforeAChangeDoesNotBringTheOldValuesBack()
    {
        using var page = new Page();
        var stale = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = false;
        page.Server.Intercept = request =>
        {
            if (request.Method == HttpMethod.Patch)
            {
                page.Server.Rows = "[" + Server.Row("top-250", "\"t2\"", "right-edge") + "]";
                return Task.FromResult(AdminMonitorKit.Json(Server.Row("top-250", "\"t2\"", "right-edge")));
            }
            if (!hold || request.RequestUri!.AbsolutePath != "/api/v2/admin/overlays") return null;
            hold = false;
            return stale.Task;
        };
        await page.OpenAsync();
        hold = true;
        var reading = page.Controller.RetryCustomOverlaysAsync();
        await page.Controller.UpdateCustomOverlayAsync("top-250", new(DefaultPosition: "right-edge"));
        await page.Controller.CustomOverlaysRead;
        stale.SetResult(AdminMonitorKit.Json("{\"items\":[" + Server.Row("top-250", "\"t1\"") + "]}"));
        await reading;
        Assert.Equal(("right-edge", "\"t2\""), (page.Custom.Items!.Single().DefaultPosition, page.Custom.Items![0].ETag));
    }

    [Fact]
    public async Task AFailedReadOffersRetryAndRecovers()
    {
        using var page = new Page();
        var fail = true;
        page.Server.Intercept = request => fail && request.RequestUri!.AbsolutePath == "/api/v2/admin/overlays"
            ? Task.FromResult(Problem(HttpStatusCode.ServiceUnavailable, "Down.")) : null;
        await page.OpenAsync();
        Assert.True(page.Custom.Failed);
        Assert.Null(page.Custom.Items);
        Assert.Null(page.Controller.State.Error);
        fail = false;
        await page.Controller.RetryCustomOverlaysAsync();
        Assert.False(page.Custom.Failed);
        Assert.Equal(2, page.Custom.Items!.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task AMissingRouteHidesTheGroup(HttpStatusCode status)
    {
        using var page = new Page();
        page.Server.Intercept = request => request.RequestUri!.AbsolutePath == "/api/v2/admin/overlays"
            ? Task.FromResult(Problem(status, "No such route.")) : null;
        await page.OpenAsync();
        Assert.False(page.Custom.Supported);
        Assert.False(page.Custom.Failed);
        Assert.Null(page.Controller.State.Error);
    }

    [Fact]
    public async Task ASlugOutsideTheServersRuleNeverBecomesAPath()
    {
        using var page = new Page();
        page.Server.Rows = "[" + Server.Row("../settings", "\"x\"") + "," + Server.Row("top-250", "\"t1\"") + "]";
        await page.OpenAsync();
        Assert.Equal("top-250", Assert.Single(page.Custom.Items!).Slug);
        using var lease = page.Authority.Capture();
        await Assert.ThrowsAsync<ArgumentException>(() => new AdminAppearanceApi(page.Kit.Client).DeleteCustomOverlayAsync(lease, "../settings", "\"x\""));
        Assert.Single(page.OverlayRequests);
    }

    [Fact]
    public async Task LosingAdminAccessClearsTheRows()
    {
        using var page = new Page();
        await page.OpenAsync();
        page.Kit.SetRole("user");
        Assert.False(page.Custom.Supported);
        Assert.Null(page.Custom.Items);
        await page.Controller.UpdateCustomOverlayAsync("top-250", new(DefaultEnabled: false));
        Assert.Single(page.OverlayRequests);
    }
}
