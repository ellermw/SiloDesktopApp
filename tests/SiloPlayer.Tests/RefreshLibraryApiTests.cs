using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Tests;

/// <summary>Official #6268: an item refresh stays in the library the item was opened in.</summary>
public sealed class RefreshLibraryApiTests
{
    [Theory]
    [InlineData("quick")]
    [InlineData("complete")]
    [InlineData("reset")]
    public async Task RefreshNamesTheLibraryTheItemWasOpenedIn(string mode)
    {
        using var wire = new Wire(); var api = new MediaMaintenanceApi(Client(wire));
        await api.RefreshMetadataAsync("movie", mode, 7);
        Assert.Equal($$"""{"mode":"{{mode}}","library_id":"7"}""", Assert.Single(wire.Bodies));
    }

    [Theory]
    [InlineData("quick")]
    [InlineData("complete")]
    [InlineData("reset")]
    public async Task RefreshOutsideALibraryNamesNone(string mode)
    {
        using var wire = new Wire(); var api = new MediaMaintenanceApi(Client(wire));
        await api.RefreshMetadataAsync("movie", mode);
        await api.RefreshMetadataAsync("movie", mode, libraryId: null);
        await api.RefreshMetadataAsync("movie", mode, 0);
        Assert.Equal(Enumerable.Repeat($$"""{"mode":"{{mode}}"}""", 3), wire.Bodies);
    }

    [Fact]
    public async Task EditorResetNamesTheLibrary()
    {
        using var wire = new Wire(); var client = Client(wire);
        Assert.False(await new MediaMaintenanceApi(client).ResetToProviderAndWaitAsync(new(client.CaptureContext(), true), "item", [], 7, default));
        Assert.Equal("""{"mode":"reset","library_id":"7"}""", Assert.Single(wire.Bodies));
    }

    [Theory]
    [InlineData("quick")]
    [InlineData("complete")]
    [InlineData("reset")]
    public async Task ServerWithoutTheMemberGetsTheSameRefreshWithoutItAndIsNotAskedAgain(string mode)
    {
        using var wire = new Wire { OldServer = true }; var client = Client(wire); var api = new MediaMaintenanceApi(client);
        var receipt = await api.RefreshMetadataAsync("movie", mode, 7);
        Assert.Equal("queued", receipt.Status);
        await api.RefreshMetadataAsync("movie", mode, 7);
        var without = $$"""{"mode":"{{mode}}"}""";
        Assert.Equal(new[] { $$"""{"mode":"{{mode}}","library_id":"7"}""", without, without }, wire.Bodies);

        // Another server may accept it, so it is asked.
        wire.OldServer = false; wire.Bodies.Clear();
        client.SetBaseUrl("https://upgraded.fixture.invalid"); client.SetAccessToken("fixture-only"); client.SetProfile("original", "fixture-proof");
        await api.RefreshMetadataAsync("movie", mode, 7);
        Assert.Equal($$"""{"mode":"{{mode}}","library_id":"7"}""", Assert.Single(wire.Bodies));
    }

    [Theory]
    [InlineData("body.library_id", "invalid")]
    [InlineData("body.mode", "unknown_field")]
    public async Task OtherRefusalsKeepTheLibraryAndAreNotRepeated(string location, string code)
    {
        using var wire = new Wire { Refusal = (location, code) }; var api = new MediaMaintenanceApi(Client(wire));
        for (var i = 0; i < 2; i++)
            Assert.Equal(422, (await Assert.ThrowsAsync<ApiException>(() => api.RefreshMetadataAsync("movie", "quick", 7))).StatusCode);
        Assert.Equal(Enumerable.Repeat("""{"mode":"quick","library_id":"7"}""", 2), wire.Bodies);
    }

    [Fact]
    public async Task LegacyResetOnAnOlderServerUnlocksOnceAndStillQueues()
    {
        using var wire = new Wire { OldServer = true, AtomicReset = false }; var api = new MediaMaintenanceApi(Client(wire));
        await api.RefreshMetadataAsync("movie", "reset", 7);
        Assert.Equal(1, wire.Patches);
        Assert.Equal(new[] { """{"mode":"quick","library_id":"7"}""", """{"mode":"quick"}""" }, wire.Bodies);
    }

    [Fact]
    public async Task ReconnectBeforeTheRepeatDoesNotDropTheRefresh()
    {
        using var wire = new Wire { OldServer = true }; var client = Client(wire);
        wire.Refused = () => Assert.True(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true));
        await new MediaMaintenanceApi(client).RefreshMetadataAsync("movie", "quick", 7);
        Assert.Equal(2, wire.Bodies.Count);
    }

    [Fact]
    public async Task ProfileChangeBeforeTheRepeatSendsNothingMore()
    {
        using var wire = new Wire { OldServer = true }; var client = Client(wire);
        wire.Refused = () => client.SetProfile("replacement", "fixture-new-proof");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new MediaMaintenanceApi(client).RefreshMetadataAsync("movie", "quick", 7));
        Assert.Single(wire.Bodies);
    }

    [Fact]
    public async Task ApplyConflictKeepsTheServersText()
    {
        const string detail = "The match requires available files in both the selected library and another library";
        using var wire = new Wire { ApplyConflict = detail }; var client = Client(wire);
        var error = await Assert.ThrowsAsync<ApiException>(() => new MediaMaintenanceApi(client).ApplyMatchAsync(
            client.CaptureContext(), "movie", new() { LibraryId = 7 }, default));
        Assert.Equal(409, error.StatusCode);
        Assert.Equal(detail, SiloPlayer.Core.Localization.ApiProblemText.Display(error));
        Assert.Single(wire.Bodies);
    }

    private static SiloApiClient Client(Wire wire)
    {
        var client = new SiloApiClient(new HttpClient(wire)); client.SetBaseUrl("https://refresh-library.fixture.invalid");
        client.SetAccessToken("fixture-only"); client.SetProfile("original", "fixture-proof"); return client;
    }

    private sealed class Wire : HttpMessageHandler
    {
        internal bool OldServer, AtomicReset = true;
        internal (string Location, string Code)? Refusal;
        internal string? ApplyConflict;
        internal Action? Refused;
        internal List<string> Bodies = [];
        internal int Patches;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { item_metadata_reset = AtomicReset }));
            if (request.Method == HttpMethod.Patch) { Patches++; return Json(HttpStatusCode.OK, "{}"); }
            var body = await request.Content!.ReadAsStringAsync(ct);
            Bodies.Add(body);
            if (ApplyConflict != null)
                return Json(HttpStatusCode.Conflict, JsonSerializer.Serialize(new { type = "/docs/api/v2/problems/conflict", title = "Conflict", status = 409, detail = ApplyConflict }));
            var refusal = Refusal ?? (OldServer && body.Contains("library_id") ? ("body.library_id", "unknown_field") : ((string, string)?)null);
            if (refusal is { } refused)
            {
                Refused?.Invoke();
                return Json(HttpStatusCode.UnprocessableEntity, JsonSerializer.Serialize(new
                {
                    type = "/docs/api/v2/problems/validation_failed", title = "Validation failed", status = 422,
                    detail = "The request is invalid", errors = new[] { new { location = refused.Item1, code = refused.Item2, detail = "unexpected property" } },
                }));
            }
            return Json(HttpStatusCode.Accepted, """{"id":"fixture-job","state":"queued"}""");
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body) };
    }
}
