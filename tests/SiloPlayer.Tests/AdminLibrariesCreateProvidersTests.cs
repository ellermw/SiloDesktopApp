using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Tests.AdminLibrariesTests;

namespace SiloPlayer.Tests;

/// <summary>Official #6268: a new library's edited provider chain goes in the create request.</summary>
public sealed partial class AdminLibrariesControllerTests
{
    private const string Reordered = """{"levels":[{"content_level":"movie","entries":[{"plugin_installation_id":"8","capability_id":"meta","priority":0,"enabled":true},{"plugin_installation_id":"9","capability_id":"meta","priority":1,"enabled":true}]}]}""";

    [Fact]
    public async Task UnchangedChainCreatesTheLibraryExactlyAsBefore()
    {
        var run = await CreateLibraries(editChain: false, oldServer: false);
        var body = Assert.Single(run.Creates);
        Assert.Null(body["providers"]);
        Assert.Equal(["chapter_thumbnails_enabled", "intro_detection_enabled", "metadata_language", "name", "paths", "realtime_monitoring", "trailer_kinds", "type"],
            body.Select(member => member.Key).Order(StringComparer.Ordinal));
        Assert.Empty(run.ChainWrites);
    }

    [Fact]
    public async Task ChangedChainIsSentWithTheCreateAndNotWrittenAgain()
    {
        var run = await CreateLibraries(editChain: true, oldServer: false);
        var body = Assert.Single(run.Creates);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Reordered), body["providers"]));
        Assert.Empty(run.ChainWrites);
    }

    [Fact]
    public async Task ServerWithoutProvidersOnCreateGetsTheTwoStepSaveAfterEachRefusal()
    {
        var run = await CreateLibraries(editChain: true, oldServer: true, libraries: 2);
        Assert.Equal(4, run.Creates.Count);
        for (var i = 0; i < run.Creates.Count; i += 2)
        {
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Reordered), run.Creates[i]["providers"]));
            Assert.False(run.Creates[i + 1].ContainsKey("providers"));
            run.Creates[i].Remove("providers");
            Assert.True(JsonNode.DeepEquals(run.Creates[i], run.Creates[i + 1]));
        }
        Assert.Equal(2, run.ChainWrites.Count);
        Assert.All(run.ChainWrites, write => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Reordered), write)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(60)]
    public async Task UpgradedServerGetsInlineProvidersWithoutSigningInAgain(int upgradeDelaySeconds)
    {
        var run = await CreateLibraries(editChain: true, oldServer: true, libraries: 2, upgradeDelaySeconds: upgradeDelaySeconds);
        Assert.Equal(3, run.Creates.Count);
        Assert.NotNull(run.Creates[0]["providers"]);
        Assert.Null(run.Creates[1]["providers"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Reordered), run.Creates[2]["providers"]));
        Assert.Single(run.ChainWrites);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryAfterRejectedFollowUpPatchOnlyWritesProvidersIfEditedAgain(bool editAgain)
    {
        var (kit, authority, controller, server, _, _) = Create();
        using (kit) using (authority) using (controller)
        {
            await controller.OpenAsync();
            var patches = 0;
            JsonNode? written = null;
            server.Override = request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/api/v2/libraries/provider-defaults") return AdminMonitorKit.Json(Defaults);
                if (path == "/api/v2/libraries" && request.Method == HttpMethod.Post)
                    return AdminMonitorKit.Json(Library("9", "New"), HttpStatusCode.Created);
                if (path == "/api/v2/libraries/9" && request.Method == HttpMethod.Patch)
                    return ++patches == 1 ? Refusal("body.auto_translate_metadata", "invalid")
                        : AdminMonitorKit.Json(Library("9", "New").Replace("\"auto_translate_metadata\":false", "\"auto_translate_metadata\":true"));
                if (path != "/api/v2/libraries/9/providers" || request.Method != HttpMethod.Put) return null;
                written = JsonNode.Parse(request.Content!.ReadAsStringAsync().Result);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            };
            using var session = AdminLibraryEditorSession.Begin(controller, null);
            await session.LoadAsync();
            session.SetName("New"); session.UpdatePath(0, "/media/new"); session.SetAutoTranslate(true);
            session.MoveProvider("movie", 0, 1);
            await session.SubmitAsync();

            Assert.Equal("9", session.State.Library?.Id);
            Assert.NotNull(session.State.Failure);
            Assert.True(session.State.CanSave);
            Assert.False(session.State.ChainDirty);
            Assert.False(session.State.ChainLoading);
            Assert.Equal(["omdb", "tmdb"], session.State.RemoteChains["movie"].Select(item => item.ProviderSlug));
            Assert.Null(written);
            if (editAgain) session.ToggleProvider("movie", 0);
            Assert.Equal(editAgain, session.State.ChainDirty);
            await session.SubmitAsync();

            Assert.True(session.State.Saved);
            Assert.Equal(2, patches);
            Assert.Equal(1, kit.Http.Requests.Count(request => request == "POST /api/v2/libraries"));
            Assert.Equal(editAgain ? 1 : 0, kit.Http.Requests.Count(request => request == "PUT /api/v2/libraries/9/providers"));
            if (editAgain)
            {
                var expected = JsonNode.Parse(Reordered)!;
                expected["levels"]![0]!["entries"]![0]!["enabled"] = false;
                Assert.True(JsonNode.DeepEquals(expected, written));
            }
        }
    }

    [Fact]
    public async Task ARefusedChainIsNotRepeatedWithoutIt()
    {
        var (kit, authority, controller, server, _, _) = Create();
        using (kit) using (authority) using (controller)
        {
            await controller.OpenAsync();
            server.Override = request => request.RequestUri!.AbsolutePath switch
            {
                "/api/v2/libraries/provider-defaults" => AdminMonitorKit.Json(Defaults),
                "/api/v2/libraries" when request.Method == HttpMethod.Post => Refusal("body.providers.levels[0].entries[0].capability_id", "invalid"),
                _ => null,
            };
            using var session = AdminLibraryEditorSession.Begin(controller, null);
            await session.LoadAsync();
            session.SetName("New"); session.UpdatePath(0, "/media/new"); session.MoveProvider("movie", 0, 1);
            await session.SubmitAsync();
            Assert.False(session.State.Saved);
            Assert.False(session.State.IsEditing);
            Assert.NotNull(session.State.Failure);
            Assert.Equal(1, kit.Http.Requests.Count(request => request == "POST /api/v2/libraries"));
        }
    }

    private static HttpResponseMessage Refusal(string location, string code) => AdminMonitorKit.Json(JsonSerializer.Serialize(new
    {
        type = "https://siloserver.org/docs/api/v2/problems/validation_failed", title = "Validation failed", status = 422,
        detail = "The request is invalid", errors = new[] { new { location, code, detail = "unexpected property" } },
    }), HttpStatusCode.UnprocessableEntity);

    private async Task<(List<JsonObject> Creates, List<JsonNode> ChainWrites)> CreateLibraries(bool editChain, bool oldServer, int libraries = 1, int? upgradeDelaySeconds = null)
    {
        var creates = new List<JsonObject>();
        var chainWrites = new List<JsonNode>();
        var (kit, authority, controller, server, _, scheduler) = Create();
        using (kit) using (authority) using (controller)
        {
            await controller.OpenAsync();
            server.Override = request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/api/v2/libraries/provider-defaults") return AdminMonitorKit.Json(Defaults);
                if (path == "/api/v2/libraries" && request.Method == HttpMethod.Post)
                {
                    var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().Result)!.AsObject();
                    creates.Add(body);
                    return oldServer && body["providers"] != null ? Refusal("body.providers", "unknown_field")
                        : AdminMonitorKit.Json(Library("9", "New"), HttpStatusCode.Created);
                }
                if (path != "/api/v2/libraries/9/providers" || request.Method != HttpMethod.Put) return null;
                chainWrites.Add(JsonNode.Parse(request.Content!.ReadAsStringAsync().Result)!);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            };
            for (var index = 0; index < libraries; index++)
            {
                if (index == 1 && upgradeDelaySeconds is int seconds)
                {
                    scheduler.Advance(TimeSpan.FromSeconds(seconds));
                    oldServer = false;
                }
                using var session = AdminLibraryEditorSession.Begin(controller, null);
                await session.LoadAsync();
                session.SetName("New"); session.UpdatePath(0, "/media/new");
                if (editChain) session.MoveProvider("movie", 0, 1);
                Assert.Null(await session.SubmitAsync());
                Assert.True(session.State.Saved);
                Assert.Null(session.State.Failure);
            }
        }
        return (creates, chainWrites);
    }
}
