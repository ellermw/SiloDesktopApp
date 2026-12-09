using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

/// <summary>
/// Pure link/order rules and personal/admin collection editor behavior for MDBList Custom Order
/// (official silo-server #5933: <c>synced.ts</c>, <c>scope.ts</c>, <c>CollectionImports.goldens.test.tsx</c>).
/// </summary>
public sealed class CollectionMDBListOrderTests
{
    [Theory]
    [InlineData(null, MDBListFeedOrder.Rank)]
    [InlineData("", MDBListFeedOrder.Rank)]
    [InlineData("not a url", MDBListFeedOrder.Rank)]
    [InlineData("https://mdblist.com/lists/user/sitcoms", MDBListFeedOrder.Rank)]
    [InlineData("https://mdblist.com/lists/user/sitcoms/json", MDBListFeedOrder.Rank)]
    [InlineData("https://mdblist.com/lists/user/sitcoms?sort=rank", MDBListFeedOrder.Rank)]
    [InlineData("https://mdblist.com/lists/user/sitcoms?sort=usort", MDBListFeedOrder.Custom)]
    [InlineData("https://mdblist.com/lists/user/sitcoms/json?sort=usort&sortorder=desc", MDBListFeedOrder.Custom)]
    [InlineData("https://mdblist.com/lists/user/sitcoms/json?sortorder=desc&sort=usort", MDBListFeedOrder.Custom)]
    [InlineData("https://mdblist.com/lists/user/sitcoms?sort=usort/json", MDBListFeedOrder.Custom)]
    [InlineData("https://mdblist.com/lists/user/sitcoms?sort=usort/json/json", MDBListFeedOrder.Custom)]
    public void OrderOfReadsStoredAndPastedLinks(string? link, MDBListFeedOrder expected)
        => Assert.Equal(expected, MDBListOrder.Of(link));

    [Theory]
    [InlineData("https://mdblist.com/lists/user/top-watched", MDBListFeedOrder.Custom, "https://mdblist.com/lists/user/top-watched?sort=usort")]
    [InlineData("https://mdblist.com/lists/user/top-watched", MDBListFeedOrder.Rank, "https://mdblist.com/lists/user/top-watched")]
    [InlineData("https://mdblist.com/lists/user/sitcoms/json?sortorder=desc", MDBListFeedOrder.Custom, "https://mdblist.com/lists/user/sitcoms/json?sortorder=desc&sort=usort")]
    [InlineData("https://mdblist.com/lists/user/sitcoms/json?sort=rank&sortorder=desc", MDBListFeedOrder.Custom, "https://mdblist.com/lists/user/sitcoms/json?sort=usort&sortorder=desc")]
    [InlineData("https://mdblist.com/lists/user/sitcoms/json?sort=usort&sortorder=desc", MDBListFeedOrder.Custom, "https://mdblist.com/lists/user/sitcoms/json?sort=usort&sortorder=desc")]
    [InlineData("https://mdblist.com/lists/user/sitcoms/json?sort=usort&sortorder=desc", MDBListFeedOrder.Rank, "https://mdblist.com/lists/user/sitcoms/json?sortorder=desc")]
    [InlineData("https://mdblist.com/lists/user/sitcoms/json?sort=usort", MDBListFeedOrder.Rank, "https://mdblist.com/lists/user/sitcoms/json")]
    [InlineData("https://mdblist.com/lists/user/sitcoms?sort=usort/json", MDBListFeedOrder.Rank, "https://mdblist.com/lists/user/sitcoms")]
    [InlineData("not a url", MDBListFeedOrder.Custom, "not a url")]
    public void WithOrderAppliesOrRemovesSortParameterWhileKeepingOtherQueryParams(string link, MDBListFeedOrder order, string expected)
        => Assert.Equal(expected, MDBListOrder.WithOrder(link, order));

    [Fact]
    public void AfterLinkChangeFollowsOfficialPerListAndSameListRules()
    {
        // Pasting a Custom Order link selects Custom.
        Assert.Equal(MDBListFeedOrder.Custom, MDBListOrder.AfterLinkChange("", "https://mdblist.com/lists/user/sitcoms?sort=usort", MDBListFeedOrder.Rank));

        // Pasting another list starts on MDBList ranking, not the previous list's order.
        Assert.Equal(MDBListFeedOrder.Rank, MDBListOrder.AfterLinkChange("https://mdblist.com/lists/user/sitcoms?sort=usort", "https://mdblist.com/lists/user/top-watched", MDBListFeedOrder.Custom));

        // Picking the same list from Your lists / search keeps the Custom order chosen for the pasted link.
        Assert.Equal(MDBListFeedOrder.Custom, MDBListOrder.AfterLinkChange("https://mdblist.com/lists/alice/weekend-picks", "https://mdblist.com/lists/alice/weekend-picks/json", MDBListFeedOrder.Custom));

        // Picking MDBList ranking over a pasted Custom Order link stays Rank while the link is tidied.
        Assert.Equal(MDBListFeedOrder.Rank, MDBListOrder.AfterLinkChange("https://mdblist.com/lists/user/sitcoms?sort=usort#top", "https://mdblist.com/lists/user/sitcoms?sort=usort", MDBListFeedOrder.Rank));

        // Swapping http/www. for https names the same list and keeps Custom order.
        Assert.Equal(MDBListFeedOrder.Custom, MDBListOrder.AfterLinkChange("http://www.mdblist.com/lists/user/sitcoms", "https://mdblist.com/lists/user/sitcoms", MDBListFeedOrder.Custom));

        // Typing /json one character at a time stays on the same list and keeps Custom order.
        var previous = "https://mdblist.com/lists/user/top-watched";
        var order = MDBListFeedOrder.Custom;
        foreach (var ending in new[] { "/j", "/js", "/jso", "/json" })
        {
            var next = "https://mdblist.com/lists/user/top-watched" + ending;
            order = MDBListOrder.AfterLinkChange(previous, next, order);
            Assert.Equal(MDBListFeedOrder.Custom, order);
            previous = next;
        }

        // Saved list: a stray character temporarily drops to Rank, and removing it restores the saved list's Custom order.
        const string stored = "https://mdblist.com/lists/user/sitcoms/json?sort=usort";
        var afterStray = MDBListOrder.AfterLinkChange("https://mdblist.com/lists/user/sitcoms/json", "https://mdblist.com/lists/user/sitcomsx", MDBListFeedOrder.Custom, stored);
        Assert.Equal(MDBListFeedOrder.Rank, afterStray);
        var backToSaved = MDBListOrder.AfterLinkChange("https://mdblist.com/lists/user/sitcomsx", "https://mdblist.com/lists/user/sitcoms", afterStray, stored);
        Assert.Equal(MDBListFeedOrder.Custom, backToSaved);
    }

    [Fact]
    public void SentSavedLinkPreservesStoredLinkWhenUnchangedAndOtherParamsWhenOnlyOrderChanges()
    {
        const string storedCustom = "https://mdblist.com/lists/user/sitcoms/json?sort=usort&sortorder=desc";
        var initialCustom = MDBListOrder.WithOrder(storedCustom, MDBListFeedOrder.Rank);
        Assert.Equal("https://mdblist.com/lists/user/sitcoms/json?sortorder=desc", initialCustom);

        // Neither link nor order changed: send stored link unchanged.
        Assert.Equal(storedCustom, MDBListOrder.SentSavedLink(initialCustom, MDBListFeedOrder.Custom, initialCustom, MDBListFeedOrder.Custom, storedCustom));

        // Only order changed to Rank: keep sortorder=desc, remove sort=usort.
        Assert.Equal("https://mdblist.com/lists/user/sitcoms/json?sortorder=desc", MDBListOrder.SentSavedLink(initialCustom, MDBListFeedOrder.Rank, initialCustom, MDBListFeedOrder.Custom, storedCustom));

        // Only order changed to Custom on a stored Rank link with sortorder=desc: keep sortorder=desc, append sort=usort.
        const string storedRank = "https://mdblist.com/lists/user/sitcoms/json?sortorder=desc";
        Assert.Equal("https://mdblist.com/lists/user/sitcoms/json?sortorder=desc&sort=usort", MDBListOrder.SentSavedLink(storedRank, MDBListFeedOrder.Custom, storedRank, MDBListFeedOrder.Rank, storedRank));

        // Retyped link is cleaned before applying order.
        Assert.Equal("https://mdblist.com/lists/user/other/json?sort=usort", MDBListOrder.SentSavedLink(" https://mdblist.com/lists/user/other/json/?x=1#top ", MDBListFeedOrder.Custom, storedRank, MDBListFeedOrder.Rank, storedRank));
    }

    [Fact]
    public void FollowedAndShownLinkMatchOfficialHelpers()
    {
        Assert.Equal("https://mdblist.com/lists/user/picks/json", MDBListOrder.FollowedLink("https://mdblist.com/lists/user/picks/json", "https://mdblist.com/lists/user/old-picks/json"));
        Assert.Equal("https://mdblist.com/lists/user/old-picks/json", MDBListOrder.FollowedLink("", "https://mdblist.com/lists/user/old-picks/json"));
        Assert.Equal("mdblist.com/lists/user/sitcoms", MDBListOrder.ShownLink("https://mdblist.com/lists/user/sitcoms/json"));
        Assert.Equal("mdblist.com/lists/user/sitcoms", MDBListOrder.ShownLink("http://mdblist.com/lists/user/sitcoms"));
    }

    [Fact]
    public async Task PersonalImportSendsCustomOrderAsSortUsortAndRankWithoutSort()
    {
        using var wire = new PersonalWire();
        var client = wire.Client();
        var vm = new CollectionsViewModel(new CollectionsApi(client), new CatalogApi(client));
        var template = new CollectionTemplate { Source = "mdblist" };

        await vm.ImportTemplateAsync(new TemplateImportDraft
        {
            Template = template,
            Title = "Sitcoms",
            MDBListUrl = "https://mdblist.com/lists/user/sitcoms?x=1#top",
            MdbListOrder = MDBListFeedOrder.Custom,
        });
        Assert.Equal("https://mdblist.com/lists/user/sitcoms?sort=usort", wire.LastImport!.Value.GetProperty("url").GetString());

        await vm.ImportTemplateAsync(new TemplateImportDraft
        {
            Template = template,
            Title = "Sitcoms rank",
            MDBListUrl = "https://mdblist.com/lists/user/sitcoms?sort=usort#top",
            MdbListOrder = MDBListFeedOrder.Rank,
        });
        Assert.Equal("https://mdblist.com/lists/user/sitcoms", wire.LastImport!.Value.GetProperty("url").GetString());
    }

    [Fact]
    public async Task PersonalSavedEditorKeepsStoredLinkOnRenameAndBuildsOrderChangeOnSourceConfigUrlFirst()
    {
        // Older collections can hold different links in source_url and source_config.url; sync reads source_config.url first.
        using var wire = new PersonalWire
        {
            SourceUrl = "https://mdblist.com/lists/user/old-picks/json",
            SourceConfig = new() { ["url"] = "https://mdblist.com/lists/user/picks/json?sortorder=desc", ["limit"] = 50 },
        };
        var client = wire.Client();
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SelectProfile("mine");
        var vm = new CollectionEditorViewModel(new CollectionsApi(client), new CatalogApi(client), new SettingsApi(client), auth);
        await vm.LoadExistingCommand.ExecuteAsync("c1");

        Assert.Equal(MDBListFeedOrder.Rank, vm.MdbListOrder);
        Assert.Equal("https://mdblist.com/lists/user/picks/json?sortorder=desc", vm.SourceUrl);

        // Rename only: source_url is omitted so the server leaves stored links untouched.
        vm.Name = "Renamed";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
        Assert.False(wire.LastPatch!.Value.TryGetProperty("source_url", out _));

        // Picking Custom order builds on source_config.url and preserves sortorder=desc.
        vm.MdbListOrder = MDBListFeedOrder.Custom;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal("https://mdblist.com/lists/user/picks/json?sortorder=desc&sort=usort", wire.LastPatch!.Value.GetProperty("source_url").GetString());
    }

    [Fact]
    public async Task PersonalSavedEditorReadsLegacyJsonAfterQueryAndTracksSameListEdits()
    {
        using var wire = new PersonalWire
        {
            SourceUrl = "https://mdblist.com/lists/user/sitcoms?sort=usort/json",
            SourceConfig = new() { ["url"] = "https://mdblist.com/lists/user/sitcoms?sort=usort/json" },
        };
        var client = wire.Client();
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SelectProfile("mine");
        var vm = new CollectionEditorViewModel(new CollectionsApi(client), new CatalogApi(client), new SettingsApi(client), auth);
        await vm.LoadExistingCommand.ExecuteAsync("c1");

        Assert.Equal(MDBListFeedOrder.Custom, vm.MdbListOrder);
        Assert.Equal("https://mdblist.com/lists/user/sitcoms", vm.SourceUrl);

        // Stray character drops to Rank, removing it restores stored Custom order.
        vm.SourceUrl = "https://mdblist.com/lists/user/sitcomsx";
        Assert.Equal(MDBListFeedOrder.Rank, vm.MdbListOrder);
        vm.SourceUrl = "https://mdblist.com/lists/user/sitcoms";
        Assert.Equal(MDBListFeedOrder.Custom, vm.MdbListOrder);

        // Turning off Custom order sends the link without sort=usort.
        vm.MdbListOrder = MDBListFeedOrder.Rank;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal("https://mdblist.com/lists/user/sitcoms", wire.LastPatch!.Value.GetProperty("source_url").GetString());
    }

    [Fact]
    public async Task AdminSavedEditorKeepsBothStoredLinksOnRenameAndPreservesOtherParamsOnOrderChange()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var saved = """
            {
              "id": "c1",
              "title": "Sitcoms",
              "description": "",
              "collection_type": "mdblist",
              "library_ids": ["1"],
              "visibility": "visible",
              "sort_config": {},
              "source_url": "https://mdblist.com/lists/user/picks/json",
              "source_config": { "mode": "mdblist_json", "url": "https://mdblist.com/lists/user/old-picks/json?sort=usort&sortorder=desc" },
              "sync_schedule": ""
            }
            """;
        kit.Http.Respond = (request, body) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(saved) };
            response.Headers.ETag = new("\"v1\"");
            return Task.FromResult(response);
        };

        using var controller = new AdminCollectionsController(new(kit.Client), new(kit.Client), authority);
        controller.Open();
        await controller.EditAsync("c1");

        Assert.Equal(MDBListFeedOrder.Custom, controller.MdbListOrder);
        Assert.Equal("https://mdblist.com/lists/user/old-picks/json?sortorder=desc", controller.MdbListTypedLink);
        Assert.False(controller.Dirty);

        // Rename only: both differing stored links stay untouched.
        controller.Draft!["title"] = "Sitcoms renamed";
        await controller.SaveAsync();
        var renamePatch = JsonNode.Parse(kit.Http.Bodies.Last(b => b.Length > 0))!;
        Assert.Equal("https://mdblist.com/lists/user/picks/json", renamePatch["source_url"]?.ToString());
        Assert.Equal("https://mdblist.com/lists/user/old-picks/json?sort=usort&sortorder=desc", renamePatch["source_config"]?["url"]?.ToString());

        // Switching to Rank removes sort=usort and keeps sortorder=desc.
        controller.SetMdbListOrder(MDBListFeedOrder.Rank);
        Assert.True(controller.Dirty);
        Assert.Equal("https://mdblist.com/lists/user/old-picks/json?sortorder=desc", controller.Draft!["source_url"]?.ToString());
        Assert.Equal("https://mdblist.com/lists/user/old-picks/json?sortorder=desc", controller.Draft!["source_config"]?["url"]?.ToString());

        // Switching back to Custom restores both differing stored links and clears Dirty.
        controller.SetMdbListOrder(MDBListFeedOrder.Custom);
        Assert.False(controller.Dirty);
        Assert.Equal("https://mdblist.com/lists/user/picks/json", controller.Draft!["source_url"]?.ToString());
        Assert.Equal("https://mdblist.com/lists/user/old-picks/json?sort=usort&sortorder=desc", controller.Draft!["source_config"]?["url"]?.ToString());

        // Typing a new link with sort=usort selects Custom and cleans the link before adding sort=usort.
        controller.SetMdbListLink("  https://mdblist.com/lists/user/other/?sort=usort#top  ");
        Assert.Equal(MDBListFeedOrder.Custom, controller.MdbListOrder);
        Assert.Equal("https://mdblist.com/lists/user/other?sort=usort", controller.Draft!["source_url"]?.ToString());
        Assert.Equal("https://mdblist.com/lists/user/other?sort=usort", controller.Draft!["source_config"]?["url"]?.ToString());

        // Discard restores the initial typed link and Custom order.
        controller.Discard();
        Assert.False(controller.Dirty);
        Assert.Equal(MDBListFeedOrder.Custom, controller.MdbListOrder);
        Assert.Equal("https://mdblist.com/lists/user/old-picks/json?sortorder=desc", controller.MdbListTypedLink);
    }

    [Fact]
    public async Task AdminNewImportAppliesCustomOrderAndResetsOnDifferentList()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        kit.Http.Respond = (request, _) =>
        {
            var body = request.Method == HttpMethod.Post
                ? """{"collection":{"id":"imp1","title":"Top Watched","collection_type":"mdblist","library_ids":["1"],"visibility":"visible","source_url":"https://mdblist.com/lists/user/top-watched?sort=usort","source_config":{"mode":"mdblist_json","url":"https://mdblist.com/lists/user/top-watched?sort=usort"}}}"""
                : """{"id":"imp1","title":"Top Watched","collection_type":"mdblist","library_ids":["1"],"visibility":"visible","source_url":"https://mdblist.com/lists/user/top-watched?sort=usort","source_config":{"mode":"mdblist_json","url":"https://mdblist.com/lists/user/top-watched?sort=usort"}}""";
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            response.Headers.ETag = new("\"v1\"");
            return Task.FromResult(response);
        };

        using var controller = new AdminCollectionsController(new(kit.Client), new(kit.Client), authority);
        controller.Open();
        await controller.EditAsync(null, "synced", "1");
        controller.Draft!["title"] = "Top Watched";

        // Pasting a Custom Order link selects Custom, then pasting another list resets to Rank.
        controller.SetMdbListLink("https://mdblist.com/lists/user/sitcoms?sort=usort");
        Assert.Equal(MDBListFeedOrder.Custom, controller.MdbListOrder);
        controller.SetMdbListLink("https://mdblist.com/lists/user/top-watched");
        Assert.Equal(MDBListFeedOrder.Rank, controller.MdbListOrder);

        // Picking Custom order sends sort=usort on POST /import/mdblist.
        controller.SetMdbListOrder(MDBListFeedOrder.Custom);
        await controller.SaveAsync();
        var importBody = JsonNode.Parse(kit.Http.Bodies.First(b => b.Length > 0))!;
        Assert.Equal("https://mdblist.com/lists/user/top-watched?sort=usort", importBody["url"]?.ToString());
    }

    private sealed class PersonalWire : HttpMessageHandler
    {
        public string SourceUrl = "https://mdblist.com/lists/user/sitcoms/json";
        public Dictionary<string, object>? SourceConfig;
        public JsonElement? LastImport;
        public JsonElement? LastPatch;

        public SiloApiClient Client()
        {
            var client = new SiloApiClient(new HttpClient(this));
            client.SetBaseUrl("https://collection-mdblist-order.invalid");
            return client;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/api/v2/collections/import/mdblist")
            {
                LastImport = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.Clone();
                return Reply(new
                {
                    collection = new
                    {
                        id = "imp1",
                        name = LastImport.Value.GetProperty("title").GetString(),
                        collection_type = "mdblist",
                        creator_profile_id = "mine",
                        source_url = LastImport.Value.GetProperty("url").GetString(),
                    }
                });
            }
            if (request.Method == HttpMethod.Patch && path == "/api/v2/collections/c1")
            {
                LastPatch = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.Clone();
                return Reply(SavedCollection());
            }
            if (path == "/api/v2/collections/c1")
                return Reply(SavedCollection());
            if (path == "/api/v2/collections/capabilities")
                return Reply(new { imports = true, import_sources = new[] { "mdblist", "tmdb", "tmdb_list" }, collection_default_sort = true });
            return Reply(new { items = Array.Empty<object>(), profiles = Array.Empty<object>() });
        }

        private object SavedCollection() => new
        {
            id = "c1",
            creator_profile_id = "mine",
            name = "Sitcoms",
            collection_type = "mdblist",
            source_url = SourceUrl,
            source_config = SourceConfig,
            sync_cadence = "daily",
        };

        private static HttpResponseMessage Reply(object body)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
            response.Headers.ETag = new("\"v1\"");
            return response;
        }
    }
}
