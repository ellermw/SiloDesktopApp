using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin.Users;

namespace SiloPlayer.Tests;

/// <summary>Custom tags (official #5820): the stored form, what a field suggests, what a profile or title save sends.</summary>
public sealed class CustomTagTests
{
    private static readonly AdminProfileSupport Supported = new(false, false, false, false, ExcludedTags: true);
    private static readonly AdminProfileSupport Unsupported = new(false, false, false, false);
    private static JsonObject Json(string json) => JsonNode.Parse(json)!.AsObject();

    [Theory]
    [InlineData("  Gore ", "gore")]
    [InlineData("Very \t  Scary", "very scary")]
    [InlineData("   ", "")]
    [InlineData(null, "")]
    public void ATagIsTrimmedCollapsedAndLowercased(string? typed, string stored) => Assert.Equal(stored, CustomTags.Normalize(typed));

    [Fact]
    public void TheListHoldsTheTagsNotAddedThatContainTheTypedText()
    {
        string[] inUse = ["war", "gore", "cold war", "family"];
        Assert.Equal(["war", "gore", "cold war", "family"], CustomTags.Offered(inUse, [], ""));
        Assert.Equal(["cold war"], CustomTags.Offered(inUse, ["war"], " WAR "));
        Assert.Empty(CustomTags.Offered(inUse, [], "horror"));
    }

    [Fact]
    public void AProfileWriteSendsTagsOnlyWhenTheyAreSetOrChanged()
    {
        Assert.Null(CustomTags.ProfileWrite(false, false, ["gore"], null));
        Assert.Null(CustomTags.ProfileWrite(false, true, [], null));
        Assert.Equal(["gore"], CustomTags.ProfileWrite(false, true, ["gore"], null));
        Assert.Null(CustomTags.ProfileWrite(true, true, ["gore"], ["gore"]));
        Assert.Null(CustomTags.ProfileWrite(true, false, [], null));
        Assert.Equal(["gore", "war"], CustomTags.ProfileWrite(true, true, ["gore", "war"], ["gore"]));
        Assert.Empty(CustomTags.ProfileWrite(true, false, ["gore"], ["gore"])!);
    }

    [Theory]
    [InlineData(false, false)] [InlineData(false, true)]
    [InlineData(true, false)] [InlineData(true, true)]
    public async Task TheViewerProfileBodyCarriesTagsOnlyWithAdvertisedSupport(bool supported, bool update)
    {
        using var wire = new Wire(); var api = new AuthApi(Client(wire));
        var draft = new CreateProfileRequest { Name = "Child", ExcludedTagsSupported = supported, ExcludedTags = ["gore"] };
        if (update) await api.UpdateProfileAsync("child", draft); else await api.CreateProfileAsync(draft);
        Assert.Equal(supported, wire.Body.TryGetProperty("excluded_tags", out var tags));
        if (supported) Assert.Equal(["gore"], tags.EnumerateArray().Select(tag => tag.GetString()));
    }

    [Fact]
    public async Task AnUnchangedViewerProfileSaveLeavesTheTagsOut()
    {
        using var wire = new Wire(); var api = new AuthApi(Client(wire));
        await api.UpdateProfileAsync("child", new CreateProfileRequest { Name = "Child", ExcludedTagsSupported = true });
        Assert.False(wire.Body.TryGetProperty("excluded_tags", out _));
    }

    [Fact]
    public void ProfileFlagsAndTagsAreOptionalOnOlderServers()
    {
        var list = JsonSerializer.Deserialize<ProfilesResponse>("{\"items\":[{\"id\":\"a\"}]}", V2Json.Options)!;
        Assert.False(list.ExcludedTagsSupported);
        Assert.Null(list.Profiles[0].ExcludedTags);
        list = JsonSerializer.Deserialize<ProfilesResponse>("{\"excluded_tags_supported\":true,\"items\":[{\"id\":\"a\",\"excluded_tags\":[\"gore\"]}]}", V2Json.Options)!;
        Assert.True(list.ExcludedTagsSupported);
        Assert.Equal(["gore"], list.Profiles[0].ExcludedTags!);
    }

    [Fact]
    public void TheAdminDraftReadsKeepsAndWritesTags()
    {
        var saved = Json("""{"id":"p","name":"Kid","excluded_tags":["gore"]}""");
        var draft = AdminProfileDraft.From(saved);
        Assert.True(draft.ExcludedTagsEnabled);
        Assert.Equal(["gore"], draft.Tags);
        Assert.False(draft.UpdateBody(saved, Supported, false).ContainsKey("excluded_tags"));
        var added = (draft with { ExcludedTags = ["gore", "war"] }).UpdateBody(saved, Supported, false);
        Assert.Equal(["gore", "war"], added["excluded_tags"]!.AsArray().Select(tag => tag!.GetValue<string>()));
        var off = (draft with { ExcludedTagsEnabled = false }).UpdateBody(saved, Supported, false);
        Assert.Empty(off["excluded_tags"]!.AsArray());
        Assert.False((draft with { ExcludedTags = ["war"] }).UpdateBody(saved, Unsupported, false).ContainsKey("excluded_tags"));
        AdminUsersContract.Validate(AdminUsersContract.Schema("ProfileUpdate"), added);
    }

    [Fact]
    public void ANewAdminProfileSendsTagsOnlyWhileTheLimitIsOn()
    {
        var draft = AdminProfileDraft.From(null) with { Name = "Kid", ExcludedTags = ["gore"] };
        Assert.False(draft.CreateBody(Supported, false).ContainsKey("excluded_tags"));
        var on = draft with { ExcludedTagsEnabled = true };
        var body = on.CreateBody(Supported, false);
        Assert.Equal("gore", body["excluded_tags"]![0]!.GetValue<string>());
        AdminUsersContract.Validate(AdminUsersContract.Schema("ProfileCreate"), body);
        Assert.False(on.CreateBody(Unsupported, false).ContainsKey("excluded_tags"));
        Assert.True((on with { ExcludedTags = [] }).TagsMissing(Supported));
        Assert.False((on with { ExcludedTags = [] }).TagsMissing(Unsupported));
        Assert.False(on.TagsMissing(Supported));
    }

    [Fact]
    public void ARereadKeepsTheTagsTheAdminStaged()
    {
        var before = AdminProfileDraft.From(Json("""{"excluded_tags":["gore"]}"""));
        var fresh = AdminProfileDraft.From(Json("""{"excluded_tags":["gore","war"]}"""));
        Assert.Equal(["gore", "war"], before.Rebase(before, fresh).Tags);
        Assert.Equal(["family"], (before with { ExcludedTags = ["family"] }).Rebase(before, fresh).Tags);
    }

    [Fact]
    public void DormantChipsDoNotClearANewRestrictionOnRenameRetry()
    {
        var saved = Json("""{"name":"Kid","excluded_tags":[]}""");
        var before = AdminProfileDraft.From(saved);
        var enabled = before with { ExcludedTagsEnabled = true, ExcludedTags = ["gore"] };
        var draft = enabled with { ExcludedTagsEnabled = false, Name = "Child" };
        Assert.False(draft.UpdateBody(saved, Supported, false).ContainsKey("excluded_tags"));

        var fresh = Json("""{"name":"Kid","excluded_tags":["war"]}""");
        var retry = draft.Rebase(before, AdminProfileDraft.From(fresh));
        Assert.True(retry.ExcludedTagsEnabled);
        Assert.Equal(["war"], retry.Tags);
        var body = retry.UpdateBody(fresh, Supported, false);
        Assert.Equal("Child", body["name"]!.GetValue<string>());
        Assert.False(body.ContainsKey("excluded_tags"));
    }

    [Fact]
    public void ReEnablingAfterReloadKeepsRemoteAdditionsToUneditedChips()
    {
        var before = AdminProfileDraft.From(Json("""{"name":"Kid","excluded_tags":["gore"]}"""));
        var fresh = Json("""{"name":"Kid","excluded_tags":["gore","war"]}""");
        var off = (before with { ExcludedTagsEnabled = false }).Rebase(before, AdminProfileDraft.From(fresh));
        Assert.False(off.ExcludedTagsEnabled);
        Assert.Empty(off.UpdateBody(fresh, Supported, false)["excluded_tags"]!.AsArray());
        var on = off with { ExcludedTagsEnabled = true };
        Assert.Equal(["gore", "war"], on.Tags);
        Assert.False(on.UpdateBody(fresh, Supported, false).ContainsKey("excluded_tags"));

        var edited = on with { ExcludedTags = [.. on.Tags, "family"] };
        var latest = Json("""{"name":"Kid","excluded_tags":["gore","war","horror"]}""");
        var retry = edited.Rebase(AdminProfileDraft.From(fresh), AdminProfileDraft.From(latest));
        Assert.Equal(["gore", "war", "horror", "family"], retry.UpdateBody(latest, Supported, false)["excluded_tags"]!.AsArray().Select(tag => tag!.GetValue<string>()));
    }

    [Fact]
    public void ReEnablingEditedChipsAppliesOnlyLocalChangesToTheFreshRestriction()
    {
        var before = AdminProfileDraft.From(Json("""{"name":"Kid","excluded_tags":["gore"]}"""));
        var fresh = Json("""{"name":"Kid","excluded_tags":["gore","war"]}""");
        var draft = before with { ExcludedTags = ["gore", "family"], ExcludedTagsEnabled = false };
        var off = draft.Rebase(before, AdminProfileDraft.From(fresh));
        Assert.False(off.ExcludedTagsEnabled);
        var on = off with { ExcludedTagsEnabled = true };
        Assert.Equal(["gore", "war", "family"], on.UpdateBody(fresh, Supported, false)["excluded_tags"]!.AsArray().Select(tag => tag!.GetValue<string>()));

        var removed = (draft with { ExcludedTags = ["family"] }).Rebase(before, AdminProfileDraft.From(fresh));
        Assert.Equal(["war", "family"], removed.Tags);
    }

    [Fact]
    public void ReEnabledChipsKeepLocalEditsAndNewExclusionsAcrossAnotherReload()
    {
        var before = AdminProfileDraft.From(Json("""{"name":"Kid","excluded_tags":["gore"]}"""));
        var first = AdminProfileDraft.From(Json("""{"name":"Kid","excluded_tags":["gore","war"]}"""));
        var latest = Json("""{"name":"Kid","excluded_tags":["gore","war","horror"]}""");
        var draft = before with { ExcludedTags = ["gore", "family"], ExcludedTagsEnabled = false };
        var off = draft.Rebase(before, first);
        Assert.False(off.ExcludedTagsEnabled);
        Assert.Equal(["gore", "war", "family"], off.Tags);

        var on = off with { ExcludedTagsEnabled = true };
        var retry = on.Rebase(first, AdminProfileDraft.From(latest));
        Assert.True(retry.ExcludedTagsEnabled);
        Assert.Equal(["gore", "war", "horror", "family"], retry.Tags);
        Assert.Equal(retry.Tags, retry.UpdateBody(latest, Supported, false)["excluded_tags"]!.AsArray().Select(tag => tag!.GetValue<string>()));

        var removed = (on with { ExcludedTags = ["war", "family"] }).Rebase(first, AdminProfileDraft.From(latest));
        Assert.Equal(["war", "horror", "family"], removed.Tags);
    }

    [Fact]
    public void ReEnabledChipsApplyOnlyLocalAdditionsAfterARemoteClear()
    {
        var before = AdminProfileDraft.From(Json("""{"name":"Kid","excluded_tags":["gore"]}"""));
        var first = AdminProfileDraft.From(Json("""{"name":"Kid","excluded_tags":["gore","war"]}"""));
        var cleared = Json("""{"name":"Kid","excluded_tags":[]}""");
        var draft = before with { ExcludedTags = ["gore", "family"], ExcludedTagsEnabled = false };
        var off = draft.Rebase(before, first);
        var retry = (off with { ExcludedTagsEnabled = true }).Rebase(first, AdminProfileDraft.From(cleared));
        Assert.Equal(["family"], retry.Tags);
        Assert.Equal(["family"], retry.UpdateBody(cleared, Supported, false)["excluded_tags"]!.AsArray().Select(tag => tag!.GetValue<string>()));
    }

    [Fact]
    public void RemoteClearSatisfiesAReEnabledRemovalWithoutBlockingARename()
    {
        var before = AdminProfileDraft.From(Json("""{"name":"Kid","excluded_tags":["gore","war"]}"""));
        var draft = before with { Name = "Child", ExcludedTags = ["war"], ExcludedTagsEnabled = false };
        var rated = AdminProfileDraft.From(Json("""{"name":"Kid","max_content_rating":"PG","excluded_tags":["gore","war"]}"""));
        var off = draft.Rebase(before, rated);
        Assert.False(off.ExcludedTagsEnabled);
        Assert.Equal(["war"], off.Tags);

        var cleared = Json("""{"name":"Kid","max_content_rating":"PG","excluded_tags":[]}""");
        var retry = (off with { ExcludedTagsEnabled = true }).Rebase(rated, AdminProfileDraft.From(cleared));
        Assert.False(retry.ExcludedTagsEnabled);
        Assert.Empty(retry.Tags);
        Assert.False(retry.TagsMissing(Supported));
        Assert.Equal((false, false, false), retry.Problems(false));
        var body = retry.UpdateBody(cleared, Supported, false);
        Assert.Equal("Child", body["name"]!.GetValue<string>());
        Assert.False(body.ContainsKey("excluded_tags"));
        AdminUsersContract.Validate(AdminUsersContract.Schema("ProfileUpdate"), body);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void DormantChipsSurviveAnEmptyBaselineReloadAndMergeAfterReEnabling(bool remoteClear, bool reloadBeforeClear)
    {
        var empty = AdminProfileDraft.From(Json("""{"name":"Kid","excluded_tags":[]}"""));
        var before = remoteClear ? AdminProfileDraft.From(Json("""{"name":"Kid","excluded_tags":["gore"]}""")) : empty;
        var edited = before with { ExcludedTagsEnabled = true, ExcludedTags = [.. before.Tags, "family"] };
        var off = edited with { ExcludedTagsEnabled = false, Name = "Child" };
        if (reloadBeforeClear)
        {
            var changed = before with { MaxContentRating = "G" };
            off = off.Rebase(before, changed);
            before = changed;
        }
        if (remoteClear) off = off.Rebase(before, empty);

        var rated = Json("""{"name":"Kid","max_content_rating":"PG","excluded_tags":[]}""");
        var fresh = AdminProfileDraft.From(rated);
        off = off.Rebase(empty, fresh);
        Assert.False(off.ExcludedTagsEnabled);
        Assert.Equal(edited.Tags, off.Tags);
        Assert.False(off.UpdateBody(rated, Supported, false).ContainsKey("excluded_tags"));

        var latest = Json("""{"name":"Kid","max_content_rating":"PG","excluded_tags":["war"]}""");
        var retry = (off with { ExcludedTagsEnabled = true }).Rebase(fresh, AdminProfileDraft.From(latest));
        var body = retry.UpdateBody(latest, Supported, false);
        Assert.Equal("Child", body["name"]!.GetValue<string>());
        Assert.Equal(["war", .. edited.Tags], body["excluded_tags"]!.AsArray().Select(tag => tag!.GetValue<string>()));
    }

    [Fact]
    public void RemoteClearingKeepsTheWholeStagedRestrictionInTheUpdate()
    {
        var before = AdminProfileDraft.From(Json("""{"name":"Kid","excluded_tags":["gore"]}"""));
        var cleared = Json("""{"name":"Kid","excluded_tags":[]}""");
        var fresh = AdminProfileDraft.From(cleared);
        var draft = (before with { ExcludedTags = ["gore", "war"] }).Rebase(before, fresh);
        Assert.True(draft.ExcludedTagsEnabled);
        Assert.Equal(["gore", "war"], draft.UpdateBody(cleared, Supported, false)["excluded_tags"]!.AsArray().Select(tag => tag!.GetValue<string>()));
        Assert.False(before.Rebase(before, fresh).ExcludedTagsEnabled);
        Assert.Equal(["gore"], (before with { ExcludedTagsEnabled = false }).Rebase(before, fresh).Tags);
    }

    [Theory]
    [InlineData("ProfileCreate")]
    [InlineData("ProfileUpdate")]
    public void ProfileExclusionLimitIsSharedByTheFormsAndContract(string schemaName)
    {
        var schema = AdminUsersContract.Schema(schemaName);
        var tags = new JsonArray();
        for (var i = 0; i < 50; i++) tags.Add($"tag{i}");
        var body = new JsonObject { ["name"] = "Kid", ["excluded_tags"] = tags };
        Assert.Null(CustomTags.ProfileError(tags.Count));
        AdminUsersContract.Validate(schema, body);
        tags.Add("one more");
        Assert.Contains("50", CustomTags.ProfileError(tags.Count)!);
        Assert.Throws<ArgumentException>(() => AdminUsersContract.Validate(schema, body));
    }

    [Fact]
    public void ATitlesTagsAreEditedOnlyWhenTheDetailCarriesThem()
    {
        var without = JsonSerializer.Deserialize<MediaItemDetail>("{\"type\":\"movie\"}", V2Json.Options)!;
        Assert.False(new MetadataEditState(without).Fields.ContainsKey("custom_tags"));
        var with = JsonSerializer.Deserialize<MediaItemDetail>("{\"type\":\"movie\",\"custom_tags\":[]}", V2Json.Options)!;
        var state = new MetadataEditState(with);
        Assert.False(state.Changes([]).ContainsKey("custom_tags"));
        state.Set("custom_tags", new[] { "gore" });
        var changes = state.Changes([]);
        Assert.Equal(["gore"], (string[])changes["custom_tags"]!);
        // Official #5820: no provider writes custom tags, so editing them locks nothing.
        Assert.False(changes.ContainsKey("locked_fields"));
        state.Rebase(with);
        Assert.Equal(["gore"], (string[])state.Changes([])["custom_tags"]!);
        state.Set("title", "Unsaved title");
        state.Rebase(without);
        Assert.False(state.Fields.ContainsKey("custom_tags"));
        state.Set("custom_tags", new[] { "late callback" });
        Assert.False(state.Changes([]).ContainsKey("custom_tags"));
        Assert.Equal("Unsaved title", state.Changes([])["title"]);
        state.DiscardChanges();
        Assert.False(state.Fields.ContainsKey("custom_tags"));
        Assert.False(state.HasChanges([]));
    }

    [Fact]
    public async Task SuggestionsAreReadOncePerContextUntilATitleIsSaved()
    {
        using var wire = new Wire(); var client = Client(wire); client.SetProfile("first");
        var api = new CatalogApi(client);
        var reads = await Task.WhenAll(api.GetCustomTagsAsync(), api.GetCustomTagsAsync());
        Assert.Equal(["gore", "war"], reads[0]);
        Assert.Equal(["gore", "war"], reads[1]);
        await api.GetCustomTagsAsync();
        Assert.Single(wire.Paths);
        api.InvalidateCustomTags(); await api.GetCustomTagsAsync();
        Assert.Equal(2, wire.Paths.Count);
        client.SetProfile("second"); await api.GetCustomTagsAsync();
        Assert.Equal(3, wire.Paths.Count);
        Assert.All(wire.Paths, path => Assert.Equal("GET /api/v2/catalog/custom-tags", path));
    }

    [Fact]
    public async Task DeferredSuggestionsNeverDispatchAsAReplacementProfile()
    {
        using var wire = new Wire(); var client = Client(wire); client.SetProfile("first");
        var owner = client.CaptureContext();
        client.SetProfile("second");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new CatalogApi(client).GetCustomTagsAsync(owner));
        Assert.Empty(wire.Paths);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingSuggestionsAreNotDeliveredAfterRetirement(bool switchProfile)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wire = new Wire { DelayTags = release.Task }; var client = Client(wire); client.SetProfile("first");
        var api = new CatalogApi(client);
        var first = api.GetCustomTagsAsync();
        var second = api.GetCustomTagsAsync();
        Assert.Single(wire.Paths);
        if (switchProfile) client.SetProfile("second"); else client.InvalidateAccessContext();
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Equal(["gore", "war"], await api.GetCustomTagsAsync());
        Assert.Equal(2, wire.Paths.Count);
    }

    [Fact]
    public async Task CancellingOneSuggestionWaitLeavesTheSharedReadAlive()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wire = new Wire { DelayTags = release.Task };
        using var cancel = new CancellationTokenSource();
        var api = new CatalogApi(Client(wire));
        var first = api.GetCustomTagsAsync(cancel.Token);
        var second = api.GetCustomTagsAsync();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        release.SetResult();
        Assert.Equal(["gore", "war"], await second);
        Assert.Single(wire.Paths);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task AServerWithoutTheListSuggestsNothing(HttpStatusCode status)
    {
        using var wire = new Wire { TagStatus = status };
        Assert.Empty(await new CatalogApi(Client(wire)).GetCustomTagsAsync());
    }

    private static SiloApiClient Client(Wire wire)
    {
        var client = new SiloApiClient(new HttpClient(wire));
        client.SetBaseUrl("https://custom-tags.invalid");
        return client;
    }

    private sealed class Wire : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public JsonElement Body { get; private set; }
        public HttpStatusCode TagStatus { get; init; } = HttpStatusCode.OK;
        public Task? DelayTags { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(request.Method + " " + path);
            if (request.Content != null) Body = JsonSerializer.Deserialize<JsonElement>(await request.Content.ReadAsStringAsync(ct));
            var tags = path == "/api/v2/catalog/custom-tags";
            if (tags && DelayTags != null) await DelayTags.WaitAsync(ct);
            return new(tags ? TagStatus : HttpStatusCode.OK)
            {
                Content = new StringContent(tags ? "{\"items\":[{\"tag\":\"gore\",\"title_count\":4},{\"tag\":\"war\",\"title_count\":1}]}" : "{\"id\":\"child\",\"name\":\"Child\"}"),
            };
        }
    }
}
