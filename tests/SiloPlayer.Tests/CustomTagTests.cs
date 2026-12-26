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
        var list = JsonSerializer.Deserialize<ProfilesResponse>("{\"profiles\":[{\"id\":\"a\"}]}", V2Json.Options)!;
        Assert.False(list.ExcludedTagsSupported);
        Assert.Null(list.Profiles[0].ExcludedTags);
        list = JsonSerializer.Deserialize<ProfilesResponse>("{\"excluded_tags_supported\":true,\"profiles\":[{\"id\":\"a\",\"excluded_tags\":[\"gore\"]}]}", V2Json.Options)!;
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
        state.Rebase(without);
        Assert.Equal(["gore"], (string[])state.Changes([])["custom_tags"]!);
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

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(request.Method + " " + path);
            if (request.Content != null) Body = JsonSerializer.Deserialize<JsonElement>(await request.Content.ReadAsStringAsync(ct));
            var tags = path == "/api/v2/catalog/custom-tags";
            return new(tags ? TagStatus : HttpStatusCode.OK)
            {
                Content = new StringContent(tags ? "{\"items\":[{\"tag\":\"gore\",\"title_count\":4},{\"tag\":\"war\",\"title_count\":1}]}" : "{\"id\":\"child\",\"name\":\"Child\"}"),
            };
        }
    }
}
