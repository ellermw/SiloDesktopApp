using System.Net;
using System.Reflection;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

/// <summary>
/// Manual collection members saved in one request (official silo-server #6505): PATCH .../items where the capabilities say
/// items_batch, one title at a time on an older server.
/// </summary>
public sealed class CollectionMembersBatchTests
{
    [Fact]
    public async Task ANewCollectionSendsItsStagedTitlesInBatchesOfTheAdvertisedSize()
    {
        using var server = new Server(batchLimit: 2);
        var vm = await NewCollectionAsync(server, "a", "b", "c");

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);
        Assert.Equal(new[] { "add a,b remove -", "add c remove -" }, server.Patches);
        Assert.Empty(server.SingleWrites);
        Assert.Equal(new[] { "a", "b", "c" }, server.Members);
    }

    [Fact]
    public async Task AHiddenTitleSendsTheRestOneByOneAndKeepsTheCountOfWhatWasLeftOut()
    {
        using var server = new Server(batchLimit: 500) { Hidden = "b" };
        var vm = await NewCollectionAsync(server, "a", "b", "c");

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal("1 item(s) could not be added to the collection. Retry to add the remaining items.", vm.ErrorMessage);
        Assert.Equal(new[] { "add a,b,c remove -" }, server.Patches);
        Assert.Equal(new[] { "PUT a 0", "PUT b 1", "PUT c 2" }, server.SingleWrites);
        Assert.Equal(new[] { "a", "c" }, server.Members);
    }

    [Fact]
    public async Task AFailedBatchIsNeverSentAgainOrSplitIntoSingleWrites()
    {
        using var server = new Server(batchLimit: 500) { PatchStatus = HttpStatusCode.ServiceUnavailable };
        var vm = await NewCollectionAsync(server, "a", "b");

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal("2 item(s) could not be added to the collection. Retry to add the remaining items.", vm.ErrorMessage);
        Assert.Single(server.Patches);
        Assert.Empty(server.SingleWrites);
        Assert.True(vm.IsEditing);
    }

    [Fact]
    public async Task SavedChangesGoTogetherWithRemovalsAndAdditionsInOneRequest()
    {
        using var server = new Server(batchLimit: 500, "a", "b");
        var vm = await ExistingCollectionAsync(server, original: ["a", "b"], current: ["b", "x", "y"]);

        await SaveMembersAsync(vm);

        Assert.Equal(new[] { "add x,y remove a" }, server.Patches);
        Assert.Empty(server.SingleWrites);
        Assert.Equal(0, server.MemberReads);
    }

    [Fact]
    public async Task AnOlderServerReadsTheMembersOnceForASaveWithSeveralAdditions()
    {
        using var server = new Server(batchLimit: 0, "a", "b");
        var vm = await ExistingCollectionAsync(server, original: ["a", "b"], current: ["b", "x", "y"]);

        await SaveMembersAsync(vm);

        Assert.Empty(server.Patches);
        Assert.Equal(new[] { "DELETE a", "PUT x 1", "PUT y 2" }, server.SingleWrites);
        Assert.Equal(1, server.MemberReads);
    }

    [Fact]
    public async Task ABatchKeepsTheRememberedOrderSoTheNextReorderIsNotAFalseConflict()
    {
        using var server = new Server(batchLimit: 500, "a", "b");
        var api = new CollectionsApi(server.Client());
        await api.GetCollectionItemsAsync("c1");

        await api.PatchCollectionItemsAsync("c1", ["x"], ["a"]);
        await api.ReorderCollectionItemsAsync("c1", ["x", "b"]);

        Assert.Equal(new[] { "x", "b" }, server.Members);
    }

    [Fact]
    public async Task AdminTitlesAreAddedByContentIdWithoutAValidatorAndTheAnswerNamesWhatWasLeftOut()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        string? body = null, verb = null; var guarded = true;
        kit.Http.Respond = async (request, ct) =>
        {
            verb = request.Method + " " + request.RequestUri!.AbsolutePath;
            guarded = request.Headers.IfMatch.Count > 0;
            body = await request.Content!.ReadAsStringAsync(ct);
            return AdminMonitorKit.Json("""{"item_count":1,"matched":1,"removed":0,"unmatched":1,"unmatched_sample":[{"index":1,"reason":"not_found"}]}""");
        };

        var change = await new AdminCollectionsApi(kit.Client).AddMembersAsync(owner, "c", ["m1", "m2"]);

        Assert.Equal("PATCH /api/v2/admin/collections/c/items", verb);
        Assert.Equal("""{"add":[{"content_id":"m1"},{"content_id":"m2"}]}""", body);
        Assert.False(guarded);
        Assert.Equal(1, change.Unmatched);
        Assert.Equal(1, Assert.Single(change.UnmatchedSample).Index);
    }

    private static async Task<CollectionEditorViewModel> NewCollectionAsync(Server server, params string[] titles)
    {
        var client = server.Client();
        var vm = new CollectionEditorViewModel(new CollectionsApi(client), new CatalogApi(client), new SettingsApi(client), new AuthService(client, new AuthApi(client)));
        await vm.LoadReferenceDataCommand.ExecuteAsync(null);
        vm.Name = "Batch fixture"; vm.CollectionType = "manual";
        foreach (var id in titles)
            await vm.AddManualItemCommand.ExecuteAsync(new MediaItem { ContentId = id, Title = id, Type = "movie" });
        return vm;
    }

    private static async Task<CollectionEditorViewModel> ExistingCollectionAsync(Server server, string[] original, string[] current)
    {
        var vm = await NewCollectionAsync(server);
        vm.CollectionId = "c1"; vm.IsEditing = true;
        var remembered = (HashSet<string>)typeof(CollectionEditorViewModel)
            .GetField("_originalManualItemIds", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
        foreach (var id in original) remembered.Add(id);
        foreach (var id in current) vm.ManualItems.Add(new CollectionItem { MediaItemId = id, ContentId = id });
        return vm;
    }

    private static Task SaveMembersAsync(CollectionEditorViewModel vm)
        => (Task)typeof(CollectionEditorViewModel).GetMethod("SaveManualItemsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, ["c1", (Func<CancellationToken>)(() => CancellationToken.None)])!;

    private sealed class Server(int batchLimit, params string[] initial) : HttpMessageHandler
    {
        public List<string> Members { get; } = [.. initial];
        public List<string> Patches { get; } = [];
        public List<string> SingleWrites { get; } = [];
        public int MemberReads;
        public string? Hidden;
        public HttpStatusCode PatchStatus = HttpStatusCode.NoContent;

        public SiloApiClient Client()
        {
            var client = new SiloApiClient(new HttpClient(this, disposeHandler: false));
            client.SetBaseUrl("https://members-batch.invalid");
            return client;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var method = request.Method.Method;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            if (path == "/api/v2/collections/capabilities")
                return Json(batchLimit > 0
                    ? new { item_reorder = true, items_batch = true, max_items_per_patch = batchLimit }
                    : (object)new { item_reorder = true });
            if (path == "/api/v2/collections" && method == "POST") return Json(new { id = "c1", name = "Batch fixture", collection_type = "manual" });
            if (path == "/api/v2/collections/c1/items" && method == "PATCH")
            {
                using var document = JsonDocument.Parse(body);
                string[] Ids(string name) => document.RootElement.TryGetProperty(name, out var list)
                    ? list.EnumerateArray().Select(id => id.GetString()!).ToArray() : [];
                var add = Ids("add"); var remove = Ids("remove");
                Patches.Add($"add {Joined(add)} remove {Joined(remove)}");
                if (Hidden != null && add.Contains(Hidden)) return new(HttpStatusCode.NotFound);
                if (PatchStatus != HttpStatusCode.NoContent) return new(PatchStatus);
                Members.RemoveAll(remove.Contains);
                Members.AddRange(add);
                return new(HttpStatusCode.NoContent);
            }
            if (path == "/api/v2/collections/c1/items" && method == "GET")
            {
                MemberReads++;
                return Json(new { items = Members.Select((id, position) => new { media_item_id = id, position }), page = new { has_more = false } });
            }
            if (path == "/api/v2/collections/c1/items/order")
            {
                if (method == "PUT")
                {
                    using var document = JsonDocument.Parse(body);
                    var order = document.RootElement.GetProperty("ordered_ids").EnumerateArray().Select(id => id.GetString()!).ToList();
                    Members.Clear(); Members.AddRange(order);
                }
                return Json(new { ordered_ids = Members, has_more = false });
            }
            if (path.StartsWith("/api/v2/collections/c1/items/", StringComparison.Ordinal))
            {
                var id = path[(path.LastIndexOf('/') + 1)..];
                if (method == "DELETE") { SingleWrites.Add("DELETE " + id); Members.Remove(id); return new(HttpStatusCode.NoContent); }
                using var document = JsonDocument.Parse(body);
                SingleWrites.Add($"PUT {id} {document.RootElement.GetProperty("position").GetInt32()}");
                if (id == Hidden) return new(HttpStatusCode.NotFound);
                Members.Add(id);
                return new(HttpStatusCode.NoContent);
            }
            return Json(new { items = Array.Empty<object>(), page = new { has_more = false } });
        }

        private static string Joined(string[] ids) => ids.Length == 0 ? "-" : string.Join(",", ids);

        private static HttpResponseMessage Json(object value)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json") };
            response.Headers.ETag = new("\"r1\"");
            return response;
        }
    }
}
