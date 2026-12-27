using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.HomeOnNow;

namespace SiloPlayer.Tests;

/// <summary>A synthetic server of the administrator's On Now rows: one list with a strong validator, the TV settings and the Live capability.</summary>
internal sealed class AdminHomeOnNowFake
{
    public const string Route = "/api/v2/admin/tv/home-rows";
    public JsonArray Items = [];
    public int Version = 1;
    public bool Enabled = true;
    public readonly List<(string Method, string Path, string? IfMatch, string Body)> Requests = [];
    /// <summary>A response to answer one request with instead, or null.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }
    public TaskCompletionSource? HoldWrites;
    public Func<JsonArray, HttpResponseMessage>? AfterCommit;
    private int _created;

    public string Tag => "\"rows-" + Version + "\"";
    public IEnumerable<(string Method, string Path, string? IfMatch, string Body)> Writes => Requests.Where(request => request.Method != "GET");

    public AdminHomeOnNowFake Add(string id, string title, string source = "favorites", string? after = null, bool enabled = true,
        string? collection = null, string? group = null, int limit = 20)
    {
        var row = new JsonObject { ["id"] = id, ["title"] = title, ["source"] = source, ["item_limit"] = limit, ["after"] = after, ["enabled"] = enabled };
        if (collection != null) row["collection_id"] = collection;
        if (group != null) row["group"] = group;
        Items.Add((JsonNode)row);
        return this;
    }

    public static HttpResponseMessage Problem(int status, string detail) => new((HttpStatusCode)status)
    {
        Content = new StringContent(new JsonObject
        {
            ["type"] = "https://silo.test/docs/api/v2/problems/problem", ["title"] = detail, ["status"] = status, ["detail"] = detail,
        }.ToJsonString(), Encoding.UTF8, "application/problem+json")
    };

    private static HttpResponseMessage Json(string body, string? tag = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (tag != null) response.Headers.ETag = EntityTagHeaderValue.Parse(tag);
        return response;
    }

    private HttpResponseMessage List() => Json(new JsonObject { ["items"] = Items.DeepClone() }.ToJsonString(), Tag);

    public async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
        var ifMatch = request.Headers.IfMatch.FirstOrDefault()?.ToString();
        Requests.Add((request.Method.Method, request.RequestUri.PathAndQuery, ifMatch, body));
        if (Intercept?.Invoke(request) is { } intercepted) return intercepted;
        if (path == "/api/v2/admin/tv/settings") return Json($$"""{"enabled":{{(Enabled ? "true" : "false")}},"live_enabled":true}""", "\"settings-1\"");
        if (path == "/api/v2/tv/capabilities") return Json("""{"state":"available","allowed":true,"home_rows":true}""");
        if (path != Route) return Problem(404, "Not found.");
        if (request.Method == HttpMethod.Get) return List();
        if (HoldWrites is { } hold) { HoldWrites = null; await hold.Task; }
        if (ifMatch != Tag) return Problem(412, "The rows changed.");
        var items = JsonNode.Parse(body)!["items"]!.AsArray();
        Items = [];
        foreach (var item in items)
        {
            var row = item!.DeepClone().AsObject();
            row["id"] ??= "made-" + ++_created;
            Items.Add((JsonNode)row);
        }
        Version++;
        return AfterCommit?.Invoke(Items.DeepClone().AsArray()) ?? List();
    }
}

public sealed class AdminHomeOnNowApiTests
{
    private static (AdminMonitorKit Kit, AdminMonitorAuthority Authority, MonitorAuthorityLease Lease, AdminHomeOnNowApi Api, AdminHomeOnNowFake Server) Open()
    {
        var kit = AdminMonitorKit.Create(); var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var server = new AdminHomeOnNowFake().Add("one", "Favorites now", after: "a");
        kit.Http.Respond = server.HandleAsync;
        return (kit, authority, authority.Capture(), new(kit.Client), server);
    }

    [Fact]
    public async Task ReadsTheRowsWithTheirValidator()
    {
        var (kit, authority, lease, api, server) = Open(); using var _k = kit; using var _a = authority; using var _l = lease;
        server.Add("two", "Sport", "group", group: "Sport & more", enabled: false, limit: 8);
        var read = (await api.ReadAsync(lease))!;
        Assert.Equal("\"rows-1\"", read.ETag);
        Assert.Equal(["on-now:one", "on-now:two"], read.Rows.Select(row => row.EditorId));
        Assert.Equal(new HomeOnNowSource("group", Group: "Sport & more"), read.Rows[1].Source);
        Assert.False(read.Rows[1].Shown); Assert.False(read.Rows[1].Own); Assert.Equal(8, read.Rows[1].ItemLimit);
        Assert.Equal(AdminHomeOnNowFake.Route, Assert.Single(server.Requests).Path);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(501)]
    public async Task AServerWithoutTheRouteHasNoRows(int status)
    {
        var (kit, authority, lease, api, server) = Open(); using var _k = kit; using var _a = authority; using var _l = lease;
        server.Intercept = _ => AdminHomeOnNowFake.Problem(status, "Not here.");
        Assert.Null(await api.ReadAsync(lease));
    }

    [Fact]
    public async Task ReplacesTheWholeListOverTheValidator()
    {
        var (kit, authority, lease, api, server) = Open(); using var _k = kit; using var _a = authority; using var _l = lease;
        var read = (await api.ReadAsync(lease))!;
        var rows = new[]
        {
            read.Rows[0] with { After = null, Shown = false },
            HomeOnNowEditRow.New(" News ", HomeOnNowSource.From("collection", "c1", "ignored"), 90, "b") with { Own = false },
            HomeOnNowEditRow.New("Kids", HomeOnNowSource.From("group", "ignored", "Kids"), 12, null) with { Own = false },
        };
        var written = await api.ReplaceAsync(lease, read.ETag, rows);
        var write = Assert.Single(server.Writes);
        Assert.Equal(("PUT", AdminHomeOnNowFake.Route, "\"rows-1\""), (write.Method, write.Path, write.IfMatch));
        // The body as it went out: every member of each row, nulls included, and nothing of another source.
        Assert.Equal(
            """{"items":[{"id":"one","title":"Favorites now","source":"favorites","item_limit":20,"after":null,"enabled":false},""" +
            """{"title":"News","source":"collection","collection_id":"c1","item_limit":50,"after":"b","enabled":true},""" +
            """{"title":"Kids","source":"group","group":"Kids","item_limit":12,"after":null,"enabled":true}]}""", write.Body);
        Assert.Equal("\"rows-2\"", written.ETag);
        Assert.Equal(["on-now:one", "on-now:made-1", "on-now:made-2"], written.Rows.Select(row => row.EditorId));
    }
}

public sealed class AdminHomeOnNowRowsTests
{
    private static async Task<(AdminMonitorKit Kit, AdminMonitorAuthority Authority, MonitorAuthorityLease Lease, AdminHomeOnNowRows Rows, AdminHomeOnNowFake Server)> Open(
        Action<AdminHomeOnNowFake>? seed = null)
    {
        var kit = AdminMonitorKit.Create(); var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var server = new AdminHomeOnNowFake().Add("one", "First", after: "a").Add("two", "Second", after: "b", enabled: false);
        seed?.Invoke(server);
        kit.Http.Respond = server.HandleAsync;
        var lease = authority.Capture();
        var rows = new AdminHomeOnNowRows(new(kit.Client));
        await rows.LoadAsync(lease);
        return (kit, authority, lease, rows, server);
    }

    private static AdminHomeSection Section(string id) => new() { Id = id, Scope = "home", SectionType = "favorites", Title = id, Enabled = true };

    [Fact]
    public async Task EachRowStandsAfterItsSectionAndAtTheTopWithoutOne()
    {
        var (kit, authority, lease, rows, _) = await Open(server => server.Add("top", "Top").Add("lost", "Lost", after: "gone").Add("blank", " ", after: "a"));
        using var _k = kit; using var _a = authority; using var _l = lease;
        var merged = AdminHomeOnNowRows.Merge([Section("a"), Section("b")], rows.Rows);
        Assert.Equal(["on-now:top", "on-now:lost", "a", "on-now:one", "on-now:blank", "b", "on-now:two"], merged.Select(row => row.Id));
        var one = merged.Single(row => row.Id == "on-now:one");
        Assert.Equal(("tv_on_now", "First", true, 20), (one.SectionType, one.Title, one.Enabled, one.ItemLimit));
        Assert.Equal("On Now", merged.Single(row => row.Id == "on-now:blank").Title);
        Assert.True(rows.Writable); Assert.True(rows.Offered); Assert.True(rows.LiveAvailable);
    }

    [Fact]
    public async Task AServerWithoutTheRowsLeavesThePageAsItWas()
    {
        var (kit, authority, lease, rows, server) = await Open(server => server.Intercept = _ => AdminHomeOnNowFake.Problem(404, "Not found."));
        using var _k = kit; using var _a = authority; using var _l = lease;
        Assert.True(rows.Settled); Assert.False(rows.Failed); Assert.False(rows.Writable); Assert.False(rows.Offered); Assert.Empty(rows.Rows);
        var sections = new[] { Section("a") };
        Assert.Same(sections, AdminHomeOnNowRows.Merge(sections, rows.Rows));
        Assert.Equal(AdminHomeOnNowFake.Route, Assert.Single(server.Requests).Path);
    }

    [Fact]
    public async Task TheNewKindIsOfferedOnlyWhileTvChannelsAreOn()
    {
        var (kit, authority, lease, rows, _) = await Open(server => server.Enabled = false);
        using var _k = kit; using var _a = authority; using var _l = lease;
        Assert.Equal(2, rows.Rows.Count); Assert.True(rows.Writable); Assert.False(rows.Offered);
    }

    [Fact]
    public async Task AFailedReadSaysSoAndRetryReadsAgain()
    {
        var (kit, authority, lease, rows, server) = await Open(server => server.Intercept = _ => AdminHomeOnNowFake.Problem(500, "Broken."));
        using var _k = kit; using var _a = authority; using var _l = lease;
        Assert.True(rows.Settled); Assert.True(rows.Failed); Assert.False(rows.Writable);
        await Assert.ThrowsAsync<AdminHomeOnNowChangedException>(() => rows.SetShownAsync("on-now:one", false));
        Assert.Empty(server.Writes);
        server.Intercept = null;
        await rows.ReloadAsync();
        Assert.False(rows.Failed); Assert.True(rows.Writable); Assert.Equal(2, rows.Rows.Count);
    }

    [Fact]
    public async Task SettingsFailureCanBeRetriedWithoutBlockingOrReplacingTheRows()
    {
        var (kit, authority, lease, rows, server) = await Open(server => server.Intercept = request =>
            request.RequestUri!.AbsolutePath == "/api/v2/admin/tv/settings" ? AdminHomeOnNowFake.Problem(503, "Unavailable") : null);
        using var _k = kit; using var _a = authority; using var _l = lease;
        Assert.True(rows.SettingsFailed); Assert.False(rows.Offered); Assert.True(rows.Writable);
        var saved = rows.Rows;
        server.Intercept = null;
        await rows.RetrySettingsAsync();
        Assert.False(rows.SettingsFailed); Assert.True(rows.Offered); Assert.Same(saved, rows.Rows);
        Assert.Single(server.Requests, request => request.Path == AdminHomeOnNowFake.Route);
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("item_limit")]
    [InlineData("bad_limit")]
    [InlineData("future")]
    [InlineData("group")]
    [InlineData("collection")]
    [InlineData("extra_group")]
    public async Task UnrepresentableRowsCannotBeRewrittenByAnUnrelatedSwitch(string problem)
    {
        var (kit, authority, lease, rows, server) = await Open(server =>
        {
            var row = server.Items[1]!.AsObject();
            if (problem == "extra_group") row["group"] = "Kids";
            else if (problem == "bad_limit") row["item_limit"] = 51;
            else if (!row.Remove(problem)) row["source"] = problem;
        });
        using var _k = kit; using var _a = authority; using var _l = lease;
        Assert.True(rows.Failed); Assert.False(rows.Writable);
        await Assert.ThrowsAsync<AdminHomeOnNowChangedException>(() => rows.SetShownAsync("on-now:one", false));
        Assert.Empty(server.Writes);
    }

    [Theory]
    [InlineData("lost")]
    [InlineData("missing_row")]
    [InlineData("missing_tag")]
    [InlineData("missing_enabled")]
    [InlineData("missing_limit")]
    [InlineData("408")]
    [InlineData("500")]
    public async Task AnUnconfirmedCreateCannotBeRepeatedAfterAutomaticReadback(string answer)
    {
        var (kit, authority, lease, rows, server) = await Open();
        using var _k = kit; using var _a = authority; using var _l = lease;
        server.AfterCommit = items =>
        {
            if (answer == "lost") throw new HttpRequestException("Answer lost after commit");
            if (int.TryParse(answer, out var status)) return AdminHomeOnNowFake.Problem(status, "Lost");
            if (answer == "missing_tag") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new JsonObject { ["items"] = items }.ToJsonString(), Encoding.UTF8, "application/json") };
            if (answer == "missing_row") items.RemoveAt(items.Count - 1);
            else items[^1]!.AsObject().Remove(answer == "missing_enabled" ? "enabled" : "item_limit");
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new JsonObject { ["items"] = items }.ToJsonString(), Encoding.UTF8, "application/json") };
            response.Headers.ETag = EntityTagHeaderValue.Parse(server.Tag);
            return response;
        };
        Task Create() => rows.CreateAsync("First", new("favorites"), 20, "a");
        var error = await Assert.ThrowsAnyAsync<Exception>(Create);
        Assert.Equal(new AdminHomeSectionsUnknownException().Message, AdminHomeOnNowRows.FailureText(error));
        Assert.Equal(AdminHomeSectionsFailure.Unknown, rows.Review);
        Assert.False(rows.Writable); Assert.Equal(3, rows.Rows.Count);
        await rows.ReloadAsync(review: false);
        await Assert.ThrowsAsync<AdminHomeOnNowChangedException>(Create);
        Assert.Single(server.Writes); Assert.Equal(3, server.Items.Count);
        await rows.ReloadAsync();
        Assert.True(rows.Writable);
    }

    [Fact]
    public async Task ACommittedWriteStillInvalidatesHomeWhenThePageRetiresBeforeTheAnswer()
    {
        var (kit, authority, lease, _, server) = await Open();
        using var _k = kit; using var _a = authority; using var _l = lease;
        using var viewer = new HomeOnNowStore(new HomeOnNowApi(kit.Client));
        var rows = new AdminHomeOnNowRows(new(kit.Client), viewer);
        await rows.LoadAsync(lease);
        var revision = viewer.RowsRevision;
        server.AfterCommit = _ => { rows.Clear(); throw new HttpRequestException("Answer lost"); };
        await Assert.ThrowsAnyAsync<Exception>(() => rows.CreateAsync("News", new("favorites"), 12, null));
        Assert.True(viewer.RowsRevision > revision); Assert.Single(server.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReviewedEditOrDeleteCannotFollowANewerValidator(bool deleting)
    {
        var (kit, authority, lease, rows, server) = await Open();
        using var _k = kit; using var _a = authority; using var _l = lease;
        var reviewed = rows.ETag;
        server.Items[0]!["source"] = "group"; server.Items[0]!["group"] = "News"; server.Version++;
        Task Send() => deleting ? rows.DeleteAsync(["on-now:one"], reviewed) : rows.EditAsync("on-now:one", "Renamed", new("favorites"), 20, reviewed);
        Assert.Equal(412, (await Assert.ThrowsAsync<ApiException>(Send)).StatusCode);
        Assert.Equal(AdminHomeSectionsFailure.Conflict, rows.Review);
        await Assert.ThrowsAsync<AdminHomeOnNowChangedException>(Send);
        await rows.ReloadAsync();
        await Assert.ThrowsAsync<AdminHomeOnNowChangedException>(Send);
        Assert.Single(server.Writes); Assert.Equal("News", rows.Rows[0].Source.Group);
    }

    [Fact]
    public async Task AMoveSavesWhereTheRowsStandAndAnUnchangedMoveIsNoWrite()
    {
        var (kit, authority, lease, rows, server) = await Open();
        using var _k = kit; using var _a = authority; using var _l = lease;
        // Sections may trade places around rows that keep their section.
        Assert.False(await rows.PlaceAsync(["b", "on-now:two", "a", "on-now:one"]));
        Assert.Empty(server.Writes);
        Assert.True(await rows.PlaceAsync(["on-now:two", "a", "b", "on-now:one"]));
        var items = JsonNode.Parse(Assert.Single(server.Writes).Body)!["items"]!.AsArray();
        Assert.Equal([("two", null), ("one", "b")], items.Select(item => (item!["id"]!.GetValue<string>(), item["after"]?.GetValue<string>())));
    }

    [Fact]
    public async Task CreateEditAndDeleteWriteTheWholeList()
    {
        var (kit, authority, lease, rows, server) = await Open();
        using var _k = kit; using var _a = authority; using var _l = lease;
        var added = await rows.CreateAsync("News", new("collection", CollectionId: "c1"), 30, "b");
        Assert.Equal("on-now:made-1", added);
        Assert.Equal(3, JsonNode.Parse(server.Writes.Last().Body)!["items"]!.AsArray().Count);
        await rows.EditAsync(added!, " Late news ", new("group", Group: "News"), 500);
        var edited = JsonNode.Parse(server.Writes.Last().Body)!["items"]![2]!.AsObject();
        Assert.Equal(("made-1", "Late news", "group", "News", 50, "b"),
            (edited["id"]!.GetValue<string>(), edited["title"]!.GetValue<string>(), edited["source"]!.GetValue<string>(), edited["group"]!.GetValue<string>(),
                edited["item_limit"]!.GetValue<int>(), edited["after"]!.GetValue<string>()));
        Assert.False(edited.ContainsKey("collection_id"));
        await rows.DeleteAsync(["on-now:one", added!]);
        Assert.Equal(["on-now:two"], rows.Rows.Select(row => row.EditorId));
        await Assert.ThrowsAsync<AdminHomeOnNowChangedException>(() => rows.EditAsync(added!, "Gone", new("favorites"), 1));
    }

    [Fact]
    public async Task ChangesMadeWhileAWriteIsOnItsWayBuildOnItAndFollowItsValidator()
    {
        var (kit, authority, lease, rows, server) = await Open();
        using var _k = kit; using var _a = authority; using var _l = lease;
        var hold = server.HoldWrites = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = rows.SetShownAsync("on-now:one", false);
        var second = rows.SetShownAsync("on-now:two", true);
        Assert.True(rows.Busy); Assert.Equal([false, true], rows.Rows.Select(row => row.Shown));
        hold.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(["\"rows-1\"", "\"rows-2\""], server.Writes.Select(write => write.IfMatch));
        Assert.False(rows.Busy); Assert.Equal([false, true], rows.Rows.Select(row => row.Shown));
    }

    [Fact]
    public async Task AFailedWriteKeepsTheLastAnswerAndTakesTheChangesBuiltOnItWithIt()
    {
        var (kit, authority, lease, rows, server) = await Open();
        using var _k = kit; using var _a = authority; using var _l = lease;
        var hold = server.HoldWrites = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = rows.SetShownAsync("on-now:one", false);
        var second = rows.DeleteAsync(["on-now:two"]);
        server.Version = 7; // Another device wrote meanwhile.
        hold.SetResult();
        Assert.Equal(412, (await Assert.ThrowsAsync<ApiException>(() => first)).StatusCode);
        await Assert.ThrowsAsync<ApiException>(() => second);
        Assert.Single(server.Writes);
        Assert.False(rows.Busy); Assert.False(rows.Writable);
        Assert.Equal([true, false], rows.Rows.Select(row => row.Shown));
        await Assert.ThrowsAsync<AdminHomeOnNowChangedException>(() => rows.SetShownAsync("on-now:one", false));
        Assert.Single(server.Writes);
        await rows.ReloadAsync();
        Assert.False(rows.Busy); Assert.True(rows.Writable);
        Assert.Equal([true, false], rows.Rows.Select(row => row.Shown));
        await rows.SetShownAsync("on-now:one", false);
        Assert.Equal("\"rows-7\"", server.Writes.Last().IfMatch);
    }

    [Fact]
    public async Task AFailedWriteAndAFailedRereadLeaveTheRowsReadBefore()
    {
        var (kit, authority, lease, rows, server) = await Open();
        using var _k = kit; using var _a = authority; using var _l = lease;
        server.Intercept = _ => AdminHomeOnNowFake.Problem(500, "Broken.");
        await Assert.ThrowsAsync<ApiException>(() => rows.SetShownAsync("on-now:one", false));
        Assert.Equal([true, false], rows.Rows.Select(row => row.Shown));
        Assert.True(rows.Failed); Assert.False(rows.Writable);
    }

    [Fact]
    public async Task TurningSeveralRowsIsOneWriteAndSaysWhatBecameOfEach()
    {
        var (kit, authority, lease, rows, server) = await Open();
        using var _k = kit; using var _a = authority; using var _l = lease;
        var results = await rows.SetShownManyAsync(["on-now:one", "on-now:two", "section"], shown: true);
        Assert.Equal([("on-now:one", AdminHomeSectionsRowOutcome.Skipped), ("on-now:two", AdminHomeSectionsRowOutcome.Applied)],
            results.Select(row => (row.Id, row.Outcome)));
        Assert.Single(server.Writes);
        server.Intercept = request => request.Method == HttpMethod.Put ? AdminHomeOnNowFake.Problem(422, "Not now.") : null;
        var refused = await rows.SetShownManyAsync(["on-now:one"], shown: false);
        var failure = Assert.Single(refused);
        Assert.Equal(AdminHomeSectionsRowOutcome.Failed, failure.Outcome);
        Assert.Contains("Not now.", failure.Message);
    }

    [Fact]
    public void TheNewKindHasItsNamesAndItsPlaceAmongWhatIsNew()
    {
        Assert.Equal("On Now", AdminHomeSectionsKinds.Label("tv_on_now"));
        Assert.Equal("Show what’s on now in Live from your favorites, a collection or a group.", AdminHomeSectionsKinds.Sentence("tv_on_now"));
        Assert.Equal("new", AdminHomeSectionsKinds.Group("tv_on_now"));
        Assert.Equal("1 channel", AdminHomeSectionsDescription.ChannelCount(1));
        Assert.Equal("12 channels", AdminHomeSectionsDescription.ChannelCount(12));
    }
}
