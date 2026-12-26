using System.Net;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>The exact requests of the Sources pages (official contracts/api/v2/openapi.json).</summary>
public sealed class AdminTvSourcesContractTests : IDisposable
{
    private readonly AdminMonitorKit _kit = AdminMonitorKit.Create();
    private readonly AdminMonitorAuthority _authority;
    private readonly AdminTvSourcesApi _api;
    private readonly MonitorAuthorityLease _lease;
    private string _answer = "{}";
    private HttpStatusCode _status = HttpStatusCode.OK;
    private string? _ifMatch;

    public AdminTvSourcesContractTests()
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

    [Fact]
    public async Task ASourceIsReadWithEverythingItsPageNeeds()
    {
        _answer = """{"items":[{"id":"s1","etag":"\"a\"","name":"Roof","kind":"tuner","enabled":true,"config_present":true,"address_origin":"http://192.0.2.10","stream_limit":4,"status":"held","status_code":"rekeyed","followed_groups":["News"],"new_channels":"groups","held":{"absent":5,"listed":6,"new":6,"since":"2026-12-01T10:00:00Z"},"failing_since":"2026-12-01T10:00:00Z","consecutive_failures":3,"updated_at":"2026-12-01T10:00:00Z","unknown_member":1}]}""";
        var source = Assert.Single(await _api.SourcesAsync(_lease));
        Sent("GET /api/v2/admin/tv/sources");
        Assert.True(source is { Id: "s1", Etag: "\"a\"", Name: "Roof", IsTuner: true, Enabled: true, StreamLimit: 4, IsHeld: true, StatusCode: "rekeyed", ConsecutiveFailures: 3 });
        Assert.Equal(new AdminTvSourceHeldRead { Absent = 5, Listed = 6, New = 6, Since = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero) }, source.Held);
        Assert.Equal(["News"], source.FollowedGroups!);
        // The section of its channels reads the record by itself.
        Assert.Equal("Roof", source.Raw["name"]!.GetValue<string>());
        // Nothing of a source is printed by accident.
        Assert.Equal("AdminTvSourceRecord s1", source.ToString());
    }

    [Fact]
    public async Task WritesCarryTheValidatorAndOnlyWhatIsSent()
    {
        var source = AdminTvSourcesServer.Record();
        _answer = AdminTvSourcesServer.Source().ToJsonString();
        await _api.UpdateSourceAsync(_lease, source, new() { ["enabled"] = false });
        Sent("PATCH /api/v2/admin/tv/sources/s1", """{"enabled":false}""");
        Assert.Equal("\"s1-1\"", _ifMatch);

        _answer = AdminTvSourcesServer.Guide().ToJsonString();
        await _api.UpdateGuideSourceAsync(_lease, AdminTvSourcesServer.GuideRecord(), new() { ["refresh_interval_seconds"] = 0 });
        Sent("PATCH /api/v2/admin/tv/guide-sources/g1", """{"refresh_interval_seconds":0}""");
        Assert.Equal("\"g1-1\"", _ifMatch);

        _status = HttpStatusCode.NoContent;
        await _api.DeleteSourceAsync(_lease, source);
        Sent("DELETE /api/v2/admin/tv/sources/s1");
        Assert.Equal("\"s1-1\"", _ifMatch);
        await _api.DeleteGuideSourceAsync(_lease, AdminTvSourcesServer.GuideRecord());
        Sent("DELETE /api/v2/admin/tv/guide-sources/g1");
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.DeleteSourceAsync(_lease, AdminTvSourcesServer.Record(("etag", "W/\"weak\""))));
    }

    [Fact]
    public async Task EveryOtherRequestIsAsTheContractHasIt()
    {
        _answer = AdminTvSourcesServer.Job("queued").ToJsonString();
        Assert.True((await _api.RefreshSourceAsync(_lease, "s 1", force: false)).IsRunning);
        Sent("POST /api/v2/admin/tv/sources/s%201/refresh");
        await _api.RefreshSourceAsync(_lease, "s1", force: true);
        Sent("POST /api/v2/admin/tv/sources/s1/refresh?force=true");
        await _api.RefreshGuideSourceAsync(_lease, "g1", force: true);
        Sent("POST /api/v2/admin/tv/guide-sources/g1/refresh?force=true");
        await _api.JobAsync(_lease, "j1");
        Sent("GET /api/v2/admin/tv/jobs/j1");

        _answer = """{"removal_due_count":4}""";
        Assert.Equal(4, await _api.RemovalDueAsync(_lease, "s1", 0));
        Sent("GET /api/v2/admin/tv/sources/s1/removal-due?remove_unlisted_after_days=0");

        _answer = """{"ok":true,"channel_count":631,"capacity":2,"model":"Example","rejected":[{"reason":"duplicate","count":2}]}""";
        var tested = await _api.TestSourceAsync(_lease, "s1");
        Sent("POST /api/v2/admin/tv/sources/s1/test");
        Assert.True(tested is { Ok: true, ChannelCount: 631, Capacity: 2, Model: "Example" });
        await _api.TestDraftAsync(_lease, new() { ["kind"] = "playlist", ["playlist"] = new JsonObject { ["url"] = "https://example.test/list" } });
        Sent("POST /api/v2/admin/tv/sources/test", """{"kind":"playlist","playlist":{"url":"https://example.test/list"}}""");

        _answer = """{"items":[{"device_id":"20EF34AB","tuner_count":2,"source_id":"s1"}]}""";
        Assert.Equal("s1", Assert.Single(await _api.DiscoverTunersAsync(_lease)).SourceId);
        Sent("POST /api/v2/admin/tv/sources/tuner/discover");

        _answer = """{"id":"s7"}""";
        Assert.Equal("s7", await _api.LookupAsync(_lease, guide: false, "https://example.test/a"));
        Sent("POST /api/v2/admin/tv/sources/lookup", """{"url":"https://example.test/a"}""");
        _answer = "{}";
        Assert.Null(await _api.LookupAsync(_lease, guide: true, "https://example.test/a"));
        Sent("POST /api/v2/admin/tv/guide-sources/lookup", """{"url":"https://example.test/a"}""");

        // No delay is said as null, not left out.
        await _api.SetDelayAsync(_lease, "ch1", null);
        Sent("PUT /api/v2/admin/tv/channels/ch1/delay", """{"fixed_delay_seconds":null}""");
        await _api.SetDelayAsync(_lease, "ch1", 15);
        Sent("PUT /api/v2/admin/tv/channels/ch1/delay", """{"fixed_delay_seconds":15}""");

        _status = HttpStatusCode.NoContent;
        await _api.StopStreamAsync(_lease, "in-1");
        Sent("POST /api/v2/admin/tv/streams/in-1/stop");
        // A job the server does not know is not a failure.
        _status = HttpStatusCode.NotFound;
        Assert.Null(await _api.JobAsync(_lease, "j9"));
    }

    [Fact]
    public async Task ListsArePagedAndSearchedByTheServer()
    {
        _answer = """{"items":[{"name":"","channel_count":2,"present_count":2,"enabled_count":0}],"page":{"has_more":true,"next_cursor":"n/1"}}""";
        var (groups, next) = await _api.GroupsAsync(_lease, "s1", "new s", null);
        Sent("GET /api/v2/admin/tv/sources/s1/groups?limit=50&q=new%20s");
        Assert.Equal("", Assert.Single(groups).Name);
        Assert.Equal("n/1", next);
        // A cursor that repeats would never end.
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.GroupsAsync(_lease, "s1", "", "n/1"));
        Sent("GET /api/v2/admin/tv/sources/s1/groups?limit=50&cursor=n%2F1");

        _answer = """{"groups":[{"name":"Sports","channel_count":3,"present_count":3,"enabled_count":0}]}""";
        Assert.Equal(3, Assert.Single(await _api.GroupCountsAsync(_lease, "s1", ["Sports", ""])).ChannelCount);
        Sent("POST /api/v2/admin/tv/sources/s1/groups/lookup", """{"groups":["Sports",""]}""");

        _answer = """{"items":[{"key":"news.example","display_names":["News"]}],"page":{"has_more":false}}""";
        Assert.Null((await _api.GuideChannelsAsync(_lease, "g1", "ne", "c")).NextCursor);
        Sent("GET /api/v2/admin/tv/guide-sources/g1/channels?limit=100&q=ne&cursor=c");

        _answer = """{"items":[],"counts":{"matching":2,"total":9,"enabled":9,"available":9}}""";
        Assert.Equal(2, await _api.SharedNumbersAsync(_lease, "s1"));
        Sent("GET /api/v2/admin/tv/channels?limit=1&source_id=s1&shares_number=true");

        _answer = """{"mode":"restricted","channels":3,"items":[{"subject":{"kind":"user","name":"ana","user_id":"7"},"whole":true,"via":[{"kind":"all"}]}],"page":{"has_more":true,"next_cursor":"r"}}""";
        Assert.True(Assert.Single((await _api.ReachAsync(_lease, "s1", "q")).Items).Whole);
        Sent("GET /api/v2/admin/tv/access/reach?source_id=s1&cursor=q&limit=50");
    }
}
