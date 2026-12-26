using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>Official #6930 / #6941: a library's "Process dialogue" consent and the facts its card states.</summary>
public sealed class AdminLibraryDialogueTests
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private static string LibraryJson(string extra = "") =>
        "{\"id\":\"1\",\"name\":\"Movies\",\"type\":\"movies\",\"paths\":[\"/m\"],\"enabled\":true,\"metadata_language\":\"en\",\"auto_translate_metadata\":false," +
        "\"chapter_thumbnails_enabled\":false,\"chapter_thumbnails_supported\":true,\"intro_detection_enabled\":false,\"trickplay_enabled\":false,\"trickplay_supported\":true," +
        "\"box_sets_enabled\":false,\"box_set_min_movies\":2,\"box_sets_in_search\":true,\"trailer_kinds\":[],\"realtime_monitoring\":true,\"sort_order\":1,\"poster_url\":\"/p.png\"" + extra + "}";

    private static AdminLibrary Library(string extra = "") => JsonSerializer.Deserialize<AdminLibrary>(LibraryJson(extra), Json)!;

    private sealed class Harness : IDisposable
    {
        internal readonly AdminMonitorKit Kit = AdminMonitorKit.Create();
        internal readonly AdminMonitorAuthority Authority;
        internal readonly AdminLibrariesController Controller;
        internal string Companion = """{"state":"available","allowed":true,"just_said":true,"recaps":true,"text_provider":"set","revision":"r"}""";
        internal HttpStatusCode CompanionStatus = HttpStatusCode.OK;
        internal Task CompanionReady = Task.CompletedTask;
        internal HttpStatusCode ProvidersStatus = HttpStatusCode.OK;
        internal bool RejectChain;
        internal string PatchResult = LibraryJson(",\"dialogue_processing_enabled\":true");
        internal string? Patch;
        internal long Now;

        internal Harness()
        {
            Authority = new AdminMonitorAuthority(Kit.Client, Kit.Auth);
            Kit.Http.Respond = async (request, _) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == CompanionRoute) await CompanionReady;
                if (request.Method == HttpMethod.Patch)
                {
                    Patch = await request.Content!.ReadAsStringAsync();
                    return AdminMonitorKit.Json(PatchResult);
                }
                if (request.Method == HttpMethod.Put && path == "/api/v2/libraries/1/providers")
                    return RejectChain ? AdminMonitorKit.Json("""{"title":"Invalid chain","status":422}""", HttpStatusCode.UnprocessableEntity)
                        : new HttpResponseMessage(HttpStatusCode.NoContent);
                if (request.Method == HttpMethod.Delete) return new HttpResponseMessage(HttpStatusCode.NoContent);
                return path switch
                {
                    "/api/v2/capabilities/watch-companion" => AdminMonitorKit.Json(Companion, CompanionStatus),
                    "/api/v2/admin/ai/providers" => AdminMonitorKit.Json(
                        """{"providers":[{"id":"a","type":"openai","name":"Vectors","base_url":"https://example.invalid/v1","has_api_key":true,"capabilities":["embeddings"],"used_by":["embeddings"]},{"id":"b","type":"openai","name":"Writer","base_url":"https://example.invalid/v1","has_api_key":true,"capabilities":["chat"],"used_by":["text"]}],"types":[]}""",
                        ProvidersStatus),
                    "/api/v2/libraries" => AdminMonitorKit.Json("{\"items\":[" + LibraryJson() + "],\"page\":{\"has_more\":false}}"),
                    _ => AdminMonitorKit.Json("{}", HttpStatusCode.NotFound),
                };
            };
            Controller = new AdminLibrariesController(new AdminLibrariesApi(Kit.Client), Authority, integrations: new AdminIntegrationsApi(Kit.Client))
            {
                Clock = () => Now,
            };
        }

        internal int Reads(string route) => Kit.Http.Requests.Count(request => request == "GET " + route);
        public void Dispose() { Controller.Dispose(); Authority.Dispose(); Kit.Dispose(); }
    }

    private const string CompanionRoute = "/api/v2/capabilities/watch-companion";
    private const string ProvidersRoute = "/api/v2/admin/ai/providers";

    [Theory]
    [InlineData("movies", true)]
    [InlineData("series", true)]
    [InlineData("mixed", true)]
    [InlineData("ebooks", false)]
    [InlineData("audiobooks", false)]
    public void TheCardBelongsToMoviesAndShows(string type, bool expected) =>
        Assert.Equal(expected, AdminLibraryPresentation.Support(type).Dialogue);

    [Fact]
    public void ConsentIsSentOnlyWhenItDiffersAndTheServerOffersIt()
    {
        var off = new AdminLibraryEditorState { Library = Library(), Name = "Movies", Paths = ["/m"], Type = "movies" };
        Assert.Null(AdminLibraryEditorSession.BuildBody(off, true).DialogueProcessingEnabled);
        var on = off with { DialogueEnabled = true };
        Assert.True(AdminLibraryEditorSession.BuildBody(on, true).DialogueProcessingEnabled);
        Assert.Null(AdminLibraryEditorSession.BuildBody(on).DialogueProcessingEnabled);
        Assert.True(AdminLibraryEditorSession.BuildBody(on, true).ToCreateBody().ContainsKey("dialogue_processing_enabled"));
        Assert.True(AdminLibraryEditorSession.BuildBody(on, true).ToUpdateBody().ContainsKey("dialogue_processing_enabled"));
        Assert.False(AdminLibraryEditorSession.BuildBody(off, true).ToUpdateBody().ContainsKey("dialogue_processing_enabled"));
        Assert.Null(Library().DialogueProcessingEnabled);
    }

    [Fact]
    public async Task EditingSavesConsentAndAPosterRemovalKeepsItAndATypeWithoutRecapsTurnsItOff()
    {
        using var h = new Harness();
        await h.Controller.OpenAsync();
        using var session = AdminLibraryEditorSession.Begin(h.Controller, Library(",\"dialogue_processing_enabled\":true"));
        Assert.True(session.State.DialogueEnabled);
        Assert.False(session.State.IsDirty);
        await session.DeletePosterAsync();
        Assert.Null(session.State.Library!.PosterUrl);
        Assert.True(session.State.Library!.DialogueProcessingEnabled);
        Assert.False(AdminLibraryEditorSession.BuildBody(session.State with { Type = "ebooks" }, true).DialogueProcessingEnabled);
        session.SetDialogue(false);
        Assert.True(session.State.IsDirty);
        await session.SubmitAsync();
        using var sent = JsonDocument.Parse(h.Patch!);
        Assert.False(sent.RootElement.GetProperty("dialogue_processing_enabled").GetBoolean());
    }

    [Fact]
    public async Task RetryingARejectedProviderChainDoesNotRestoreRevokedConsent()
    {
        using var h = new Harness { RejectChain = true, PatchResult = LibraryJson(",\"dialogue_processing_enabled\":false") };
        await h.Controller.OpenAsync();
        using var session = AdminLibraryEditorSession.Begin(h.Controller, Library(",\"dialogue_processing_enabled\":true"));
        session.ReorderLevel("movie", [new("11", "metadata", "tmdb", true, false)]);
        await session.SubmitAsync();
        using var first = JsonDocument.Parse(h.Patch!);
        Assert.False(first.RootElement.TryGetProperty("dialogue_processing_enabled", out _));
        Assert.Contains("PUT /api/v2/libraries/1/providers", h.Kit.Http.Requests);
        Assert.True(session.State.CanSave);
        Assert.False(session.State.DialogueEnabled);

        h.RejectChain = false;
        h.Patch = null;
        await session.SubmitAsync();
        Assert.True(session.State.Saved);
        using var retry = JsonDocument.Parse(h.Patch!);
        Assert.False(retry.RootElement.TryGetProperty("dialogue_processing_enabled", out _));
    }

    [Fact]
    public async Task ChangingToEbooksClearsConsentWhileTheCompanionReadIsPending()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new Harness { CompanionReady = ready.Task, PatchResult = LibraryJson(",\"dialogue_processing_enabled\":false") };
        var opening = h.Controller.OpenAsync();
        try
        {
            using var session = AdminLibraryEditorSession.Begin(h.Controller, Library(",\"dialogue_processing_enabled\":true"));
            Assert.Null(h.Controller.State.Dialogue);
            Assert.Null(AdminLibraryEditorSession.BuildBody(session.State).DialogueProcessingEnabled);
            session.SetType("ebooks");
            await session.SubmitAsync();
            Assert.False(opening.IsCompleted);
            using var sent = JsonDocument.Parse(h.Patch!);
            Assert.Equal("ebooks", sent.RootElement.GetProperty("type").GetString());
            Assert.False(sent.RootElement.GetProperty("dialogue_processing_enabled").GetBoolean());
        }
        finally
        {
            ready.SetResult();
            await opening;
        }
        Assert.NotNull(h.Controller.State.Dialogue);
    }

    [Fact]
    public async Task TheCardNamesTheTextProviderAndIsReadAgainOnlyOnceStale()
    {
        using var h = new Harness();
        await h.Controller.OpenAsync();
        Assert.Equal(new AdminLibraryDialogue(false, "Writer"), h.Controller.State.Dialogue);
        h.Now = 59_000;
        await h.Controller.RefreshDialogueAsync();
        Assert.Equal(1, h.Reads(CompanionRoute));
        h.Now = 61_000;
        h.ProvidersStatus = HttpStatusCode.ServiceUnavailable;
        await h.Controller.RefreshDialogueAsync();
        Assert.Equal(2, h.Reads(CompanionRoute));
        Assert.Equal(new AdminLibraryDialogue(false, null), h.Controller.State.Dialogue);
        h.Now = 200_000;
        h.CompanionStatus = HttpStatusCode.ServiceUnavailable;
        await h.Controller.RefreshDialogueAsync();
        Assert.Equal(new AdminLibraryDialogue(false, null), h.Controller.State.Dialogue);
    }

    [Fact]
    public async Task NoTextProviderIsSaidWithoutReadingProviders()
    {
        using var h = new Harness { Companion = """{"state":"available","text_provider":"none"}""" };
        await h.Controller.OpenAsync();
        Assert.Equal(new AdminLibraryDialogue(true, null), h.Controller.State.Dialogue);
        Assert.Equal(0, h.Reads(ProvidersRoute));
    }

    [Theory]
    [InlineData("""{"state":"disabled","text_provider":"set"}""", HttpStatusCode.OK)]
    [InlineData("""{"state":"not_configured","text_provider":"unknown"}""", HttpStatusCode.OK)]
    [InlineData("{}", HttpStatusCode.NotFound)]
    [InlineData("{}", HttpStatusCode.MethodNotAllowed)]
    [InlineData("{}", HttpStatusCode.NotImplemented)]
    public async Task AServerThatDoesNotOfferItHasNoCard(string body, HttpStatusCode status)
    {
        using var h = new Harness { Companion = body, CompanionStatus = status };
        await h.Controller.OpenAsync();
        Assert.Null(h.Controller.State.Dialogue);
        Assert.Equal(0, h.Reads(ProvidersRoute));
    }
}
