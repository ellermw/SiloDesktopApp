using System.Net;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>The exact requests of the Channels page (official contracts/api/v2/openapi.json).</summary>
public sealed class AdminTvChannelsContractTests : IDisposable
{
    private readonly AdminMonitorKit _kit = AdminMonitorKit.Create();
    private readonly AdminMonitorAuthority _authority;
    private readonly AdminTvChannelsApi _api;
    private readonly MonitorAuthorityLease _lease;
    private string _answer = "{}";
    private HttpStatusCode _status = HttpStatusCode.OK;
    private string? _ifMatch;

    public AdminTvChannelsContractTests()
    {
        _authority = new(_kit.Client, _kit.Auth);
        _api = new(_kit.Client);
        _lease = _authority.Capture();
        _kit.Http.Respond = (request, _) =>
        {
            _ifMatch = request.Headers.TryGetValues("If-Match", out var values) ? values.Single() : null;
            return Task.FromResult(_status == HttpStatusCode.NoContent ? new HttpResponseMessage(_status) : AdminMonitorKit.Json(_answer, _status));
        };
    }

    public void Dispose()
    {
        _lease.Dispose();
        _authority.Dispose();
        _kit.Dispose();
    }

    private void Sent(string request, string body = "")
    {
        Assert.Equal(request, _kit.Http.Requests.Last());
        var sent = _kit.Http.Bodies.Last();
        if (body.Length == 0) Assert.Equal("", sent);
        else Assert.True(JsonNode.DeepEquals(JsonNode.Parse(body), JsonNode.Parse(sent)), sent);
    }

    private const string EmptyList = """{"items":[],"page":{"has_more":false},"counts":{"matching":0,"total":0,"enabled":0,"available":0}}""";

    [Fact]
    public async Task ListsArePagedOrderedAndFilteredByTheServer()
    {
        _answer = EmptyList;
        await _api.ChannelsAsync(_lease, new() { Available = true }, AdminTvChannelSort.Newest, 50, "next/1");
        Sent("GET /api/v2/admin/tv/channels?limit=50&sort=-created_at&available=true&cursor=next%2F1");
        await _api.ChannelsAsync(_lease, new() { SharesNumber = true }, null, 1, ids: ["a", "b"]);
        Sent("GET /api/v2/admin/tv/channels?limit=1&shares_number=true&ids=a&ids=b");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _api.ChannelsAsync(_lease, new(), null, 1, ids: []));
        // Counts are the promise of every action on all of a list: an answer without them is not one.
        _answer = """{"items":[]}""";
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.ChannelsAsync(_lease, new(), null, 50));

        _answer = """{"ids":["a"],"matching":1}""";
        Assert.Equal(["a"], (await _api.IdsAsync(_lease, new() { Q = "a b" })).Ids);
        Sent("GET /api/v2/admin/tv/channel-ids?q=a%20b&limit=10000");
    }

    [Fact]
    public async Task AChannelIsReadWithWhatAnOlderAnswerLeavesOut()
    {
        _answer = """
            {"items":[{"id":"a","etag":"\"1\"","name":"One","mode":"live","enabled":true,"tags":[],"schedule":{},"collection_ids":["3"],"number":"5.1","shares_number":true,
              "live":{"source":{"id":"s","name":"List","enabled":true,"number_mode":"source"},"present":true,"name_overridden":false,"number_overridden":true,"source_group":"News"}},
             {"id":"b","etag":"\"2\"","name":"Two","enabled":false,"schedule_rule":{"ordering":"shuffle"},"schedule":{"built_at":"2026-12-20T12:00:00.000Z","candidate_count":40,"horizon_at":"2027-01-03T12:00:00.000Z"}}],
             "page":{"has_more":true,"next_cursor":"n"},"counts":{"matching":60,"total":130,"enabled":70,"available":69}}
            """;
        var page = await _api.ChannelsAsync(_lease, new(), AdminTvChannelSort.Number, 50);
        Assert.Equal(("n", 60L, 69L), (page.NextCursor, page.Counts.Matching, page.Counts.Available));
        var (live, built) = (page.Items[0], page.Items[1]);
        Assert.True(live is { HasRule: false, SharesNumber: true, Live: { NumberOverridden: true, SourceGroup: "News", Source.Name: "List" } });
        Assert.Equal(["3"], live.Collections);
        Assert.True(built is { HasRule: true, Live: null, Number: null, Schedule: { CandidateCount: 40, BuiltAt: not null, HorizonAt: not null } });
        Assert.Empty(built.Collections);
    }

    [Fact]
    public async Task ASwitchOfEverythingCarriesTheFilterAndTheCountAndNeverAnId()
    {
        _answer = """{"matched":60,"changed":33,"failed":27,"failures":[{"kind":"live","source_id":"s","count":25,"reason":"source_gone"}],"warnings":["schedule_capped"]}""";
        var switched = await _api.SwitchAsync(_lease, true, new() { Enabled = false, SourceId = "s", SourceGroup = "News" }, 60);
        Sent("POST /api/v2/admin/tv/channels/switch", """{"enabled":true,"filter":{"enabled":false,"source_id":"s","source_group":"News"},"expected_matched":60}""");
        Assert.Equal((33L, 27L, 25L, "s"), (switched.Changed, switched.Failed, switched.Failures!.Single().Count, switched.Failures!.Single().SourceId));
        await _api.SwitchAsync(_lease, false, new(), 130);
        Sent("POST /api/v2/admin/tv/channels/switch", """{"enabled":false,"all":true,"expected_matched":130}""");
        await _api.DeleteWholeAsync(_lease, new() { Kind = "scheduled" }, 10);
        Sent("POST /api/v2/admin/tv/channels/delete", """{"filter":{"kind":"scheduled"},"expected_matched":10}""");
    }

    [Fact]
    public async Task ChannelsPickedByHandCarryTheirOwnValidators()
    {
        var channel = new AdminTvListChannel { Id = "a/1", Etag = "\"7\"" };
        _answer = """{"items":[{"id":"a/1","name":"One","warnings":["schedule_not_built"]}]}""";
        Assert.Equal(["schedule_not_built"], (await _api.SetEnabledAsync(_lease, [channel], false)).Single().Warnings!);
        Sent("PATCH /api/v2/admin/tv/channels/bulk", """{"items":[{"id":"a/1","etag":"\"7\"","enabled":false}]}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.SetEnabledAsync(_lease, [channel with { Etag = "" }], false));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _api.SetEnabledAsync(_lease, [], false));

        _status = HttpStatusCode.Created;
        _answer = """{"id":"b","name":"One (copy)"}""";
        Assert.Equal("One (copy)", (await _api.DuplicateAsync(_lease, "a/1")).Name);
        Sent("POST /api/v2/admin/tv/channels/a%2F1/duplicate", "{}");

        _status = HttpStatusCode.NoContent;
        await _api.DeleteAsync(_lease, channel);
        Sent("DELETE /api/v2/admin/tv/channels/a%2F1");
        Assert.Equal("\"7\"", _ifMatch);
    }

    [Fact]
    public async Task BulkEnableWaitsBeyondTheOrdinaryReadDeadlineForScheduleWarnings()
    {
        _kit.Http.Respond = async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(31), ct);
            return AdminMonitorKit.Json("""{"items":[{"id":"a","warnings":["schedule_not_built"]}]}""");
        };
        var written = await _api.SetEnabledAsync(_lease, [new() { Id = "a", Etag = "\"7\"" }], true);
        Assert.Equal(["schedule_not_built"], Assert.Single(written).Warnings!);
    }

    [Fact]
    public async Task GenreChannelIsCreatedWithAnAutomaticNumberAndASchedule()
    {
        _status = HttpStatusCode.Created;
        _answer = """{"id":"a","name":"Movie night","warnings":["selector_matches_nothing"]}""";
        var channel = await _api.CreateGenreChannelAsync(_lease, " Movie night ", " Comedy ");
        Assert.Equal(["selector_matches_nothing"], channel.Warnings!);
        Sent("POST /api/v2/admin/tv/channels", """
            {"name":"Movie night","enabled":true,"auto_number":true,"schedule_rule":{"ordering":"shuffle_shows",
             "rotation":{"balance":"equal","episodes_per_turn":1,"start":"first"},
             "filter":{"media_scope":"video","groups":[{"match":"all","rules":[{"field":"genre","op":"is","value":"Comedy"}]}]}}}
            """);
    }

    [Fact]
    public async Task LargeNumberingPlansAreNotSubjectToThePagedResponseLimit()
    {
        var name = new string('界', 150);
        var ids = Enumerable.Range(1, 10_000).Select(i => $"ch-{i}").ToArray();
        var changes = ids.Select((id, i) => $$"""{"channel_id":"{{id}}","name":"{{name}}","from":"{{i + 1}}","to":"{{i + 10001}}","placed":true,"followed_source":true,"follows_source":false}""");
        _answer = "{\"written\":false,\"plan\":\"p\",\"changes\":[" + string.Join(',', changes) + "]}";
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(_answer) > 4 * 1024 * 1024);
        var plan = await _api.NumberAsync(_lease, ids, new AdminTvNumberPlace.At(10001));
        Assert.Equal(10_000, plan.Changes.Count);
        Assert.Equal((ids[^1], name), (plan.Changes[^1].ChannelId, plan.Changes[^1].Name));
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.SettingsAsync(_lease));
    }

    [Fact]
    public async Task NumbersAreAskedForBeforeTheyAreWrittenAndPutBackAsTheyWere()
    {
        _answer = """{"written":false,"plan":"p1","changes":[{"channel_id":"a","name":"Alpha","from":"3","to":"9","placed":true,"followed_source":true,"follows_source":false}]}""";
        var plan = await _api.NumberAsync(_lease, ["a"], new AdminTvNumberPlace.At(9));
        Sent("POST /api/v2/admin/tv/channels/numbers", """{"channel_ids":["a"],"place":{"number":9}}""");
        await _api.NumberAsync(_lease, ["a"], new AdminTvNumberPlace.Beside(new("z", "Zulu", "8"), true), plan.Plan);
        Sent("POST /api/v2/admin/tv/channels/numbers", """{"channel_ids":["a"],"place":{"after":"z"},"plan":"p1"}""");
        await _api.NumberAsync(_lease, ["a"], new AdminTvNumberPlace.Beside(new("z", "Zulu", "8"), false));
        Sent("POST /api/v2/admin/tv/channels/numbers", """{"channel_ids":["a"],"place":{"before":"z"}}""");
        await _api.NumberAsync(_lease, ["a"], new AdminTvNumberPlace.AtSource());
        Sent("POST /api/v2/admin/tv/channels/numbers", """{"channel_ids":["a"],"place":{"source":true}}""");
        await _api.RestoreNumbersAsync(_lease, plan.Changes);
        Sent("POST /api/v2/admin/tv/channels/numbers", """{"restore":[{"channel_id":"a","number":"3","from":"9","follows_source":true}]}""");
    }

    [Fact]
    public async Task CollectionsAreReadInFullAndWrittenUnderTheirValidator()
    {
        var pages = new Queue<string>([
            """{"items":[{"id":"1","name":"One"}],"page":{"has_more":true,"next_cursor":"c"}}""",
            """{"items":[{"id":"2","name":"Two"}],"page":{"has_more":false}}""",
        ]);
        _kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json(pages.Dequeue()));
        Assert.Equal(["1", "2"], (await _api.CollectionsAsync(_lease)).Select(row => row.Id));
        Assert.Equal(["GET /api/v2/admin/tv/collections?limit=200&summary=true", "GET /api/v2/admin/tv/collections?limit=200&summary=true&cursor=c"], _kit.Http.Requests);
        // A cursor that repeats is no list.
        _kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("""{"items":[],"page":{"has_more":true,"next_cursor":"c"}}"""));
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.CollectionsAsync(_lease));

        string? validator = null;
        _kit.Http.Respond = (request, _) =>
        {
            validator = request.Headers.TryGetValues("If-Match", out var values) ? values.Single() : null;
            return Task.FromResult(AdminMonitorKit.Json("""{"id":"1","etag":"\"2\"","name":"One","channel_ids":["a","b"]}"""));
        };
        await _api.ReplaceCollectionChannelsAsync(_lease, new() { Id = "1", Etag = "\"1\"" }, ["a", "b"]);
        Sent("PUT /api/v2/admin/tv/collections/1/channels", """{"channel_ids":["a","b"]}""");
        Assert.Equal("\"1\"", validator);
        await _api.CreateCollectionAsync(_lease, "Kids", false);
        Sent("POST /api/v2/admin/tv/collections", """{"name":"Kids","default_visible":false}""");
    }

    [Fact]
    public async Task SmallReadsAskForWhatThePageNeeds()
    {
        _answer = """{"items":[{"name":""},{"name":"News"}],"page":{"has_more":true,"next_cursor":"g2"}}""";
        var (names, next) = await _api.GroupsAsync(_lease, "s 1", "ne", "g1");
        Sent("GET /api/v2/admin/tv/sources/s%201/groups?limit=50&q=ne&cursor=g1");
        Assert.Equal((1, "News", "g2"), (names.Count, names[0], next));
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.GroupsAsync(_lease, "s 1", "", "g2"));

        _answer = """{"server_time":"2026-12-25T12:00:00.000Z","items":[]}""";
        await _api.OnNowAsync(_lease, new(null, null, "5.1"));
        Sent("GET /api/v2/tv/on-now?limit=100&from_number=5.1");
        await _api.OnNowAsync(_lease, new(null, null, null));
        Sent("GET /api/v2/tv/on-now?limit=100");

        _answer = """{"items":[{"id":"9","action":"tv_channel.switched","timestamp":"2026-12-09T20:15:00Z","changes":[{"field":"enabled","after":"true"},{"field":"changed","after":"33"},{"field":"failed","after":"27"}]}]}""";
        Assert.Equal(new AdminTvLastSwitch(new(2026, 12, 9, 20, 15, 0, TimeSpan.Zero), true, 33, 27), await _api.LastSwitchAsync(_lease));
        Sent("GET /api/v2/admin/logs/audit?action=tv_channel.switched&limit=1");
        _answer = """{"items":[]}""";
        Assert.Null(await _api.LastSwitchAsync(_lease));
    }
}
