using System.Net;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>The exact requests on the channels of a source and their guides (official contracts/api/v2/openapi.json).</summary>
public sealed class AdminTvSourceChannelsContractTests : IDisposable
{
    private readonly AdminMonitorKit _kit = AdminMonitorKit.Create();
    private readonly AdminMonitorAuthority _authority;
    private readonly AdminTvSourceChannelsApi _api;
    private readonly MonitorAuthorityLease _lease;
    private string _answer = "{}";
    private HttpStatusCode _status = HttpStatusCode.OK;
    private string? _ifMatch;

    public AdminTvSourceChannelsContractTests()
    {
        _authority = new(_kit.Client, _kit.Auth);
        _api = new(_kit.Client);
        _lease = _authority.Capture();
        _kit.Http.Respond = (request, _) =>
        {
            _ifMatch = request.Headers.TryGetValues("If-Match", out var values) ? values.Single() : null;
            return Task.FromResult(AdminMonitorKit.Json(_answer, _status));
        };
    }

    public void Dispose()
    {
        _lease.Dispose();
        _authority.Dispose();
        _kit.Dispose();
    }

    private void Sent(string request, string body = "", string? ifMatch = null)
    {
        Assert.Equal(request, _kit.Http.Requests.Last());
        var sent = _kit.Http.Bodies.Last();
        if (body.Length == 0) Assert.Equal("", sent);
        else Assert.True(JsonNode.DeepEquals(JsonNode.Parse(body), JsonNode.Parse(sent)), sent);
        Assert.Equal(ifMatch, _ifMatch);
    }

    [Fact]
    public async Task AnOmittedOrNullGuideIsUnmapped()
    {
        _answer = """{"items":[{"channel_id":"a"},{"channel_id":"b","guide":null}],"matching":2}""";
        var page = await _api.PageAsync(_lease, "s", new(), 50);
        Assert.Equal(2, page.Items.Count);
        Assert.All(page.Items, row => Assert.True(row is { HasGuide: false, Guide.Match: "none" }));
    }

    [Fact]
    public async Task APageCarriesItsFilterAndOnlyTheFirstItsCount()
    {
        _answer = """
            {"items":[{"channel_id":"c","etag":"\"1\"","name":"One","enabled":true,"present":false,"removal_in_seconds":90000,"name_overridden":false,"number_overridden":false,"number":"5.1",
              "source_number":"5","source_name":"ONE","source_group":"News","guide_id":"one.tv","logo_url":"/l","program_kind":"news","unsupported_reason":"unsupported_source",
              "unsupported_since":"2026-12-20T12:00:00.000Z","video_codec":"mpeg2video","audio_codec":"ac3",
              "guide":{"match":"override","guide_source_id":"g","channel_key":"k","placeholder_seconds":3600}},
             {"channel_id":"d","etag":"\"2\"","name":"Two","enabled":false,"present":true,"name_overridden":false,"number_overridden":false,"guide":{"match":"none","placeholder_seconds":0}}],
             "matching":60,"page":{"has_more":true,"next_cursor":"n"}}
            """;
        var page = await _api.PageAsync(_lease, "s/1", new(AdminTvSourceChannelState.NoGuide, "a b", "News & more"), 50);
        Sent("GET /api/v2/admin/tv/sources/s%2F1/channels?limit=50&group=News%20%26%20more&matched=false&q=a%20b");
        Assert.Equal(("n", 60L, 2), (page.NextCursor, page.Matching, page.Items.Count));
        Assert.True(page.Items[0] is
        {
            Present: false, RemovalInSeconds: 90000, SourceNumber: "5", GuideId: "one.tv", ProgramKind: "news", UnsupportedSince: not null, VideoCodec: "mpeg2video", HasGuide: true,
            Guide: { GuideSourceId: "g", ChannelKey: "k", PlaceholderSeconds: 3600, IsPicked: true },
        });
        Assert.True(page.Items[1] is { Present: true, RemovalInSeconds: null, Number: null, HasGuide: false, Guide.PlaceholderSeconds: 0 });

        _answer = """{"items":[],"page":{"has_more":false}}""";
        Assert.Null((await _api.PageAsync(_lease, "s", new(), 50, "n/1")).Matching);
        Sent("GET /api/v2/admin/tv/sources/s/channels?limit=50&cursor=n%2F1");
        await _api.PageAsync(_lease, "s", new(AdminTvSourceChannelState.On), 1, channelId: "c");
        Sent("GET /api/v2/admin/tv/sources/s/channels?limit=1&channel_id=c&enabled=true");
    }

    [Fact]
    public async Task ASwitchNamesChannelsOrAFilterWithItsCountAndNeverAnEmptyFilter()
    {
        _answer = """{"matched":3,"changed":2}""";
        const string path = "POST /api/v2/admin/tv/sources/s/channels/switch";
        Assert.Equal(2, (await _api.SwitchAsync(_lease, "s", true, ["a", "b"])).Changed);
        Sent(path, """{"enabled":true,"channel_ids":["a","b"]}""");
        await _api.SwitchWholeAsync(_lease, "s", false, new(), 631);
        Sent(path, """{"enabled":false,"all":true,"expected_matched":631}""");
        await _api.SwitchWholeAsync(_lease, "s", true, new(AdminTvSourceChannelState.Off, "x", "News"), 4);
        Sent(path, """{"enabled":true,"filter":{"group":"News","enabled":false,"q":"x"},"expected_matched":4}""");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _api.SwitchAsync(_lease, "s", true, []));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _api.SwitchAsync(_lease, "s", true, new string[AdminTvSourceChannelsApi.SwitchLimit + 1]));
        // A write is sent once, also when the access token has expired.
        var sent = _kit.Http.Requests.Count;
        (_answer, _status) = ("{}", HttpStatusCode.Unauthorized);
        await Assert.ThrowsAnyAsync<Exception>(() => _api.SwitchAsync(_lease, "s", true, ["a"]));
        Assert.Equal(sent + 1, _kit.Http.Requests.Count);
    }

    [Fact]
    public async Task AGuideIsWrittenUnderTheChannelsValidatorAndTheSlotsOnlyWhenTheyAreGiven()
    {
        _answer = """{"channel_id":"c","etag":"\"2\"","name":"One","enabled":true,"present":true,"guide":{"match":"off","placeholder_seconds":1800}}""";
        const string path = "PUT /api/v2/admin/tv/channels/c/guide";
        var written = await _api.SetGuideAsync(_lease, "c", "\"1\"", AdminTvGuideChoice.Pick("g", "k"));
        Sent(path, """{"match":"override","guide_source_id":"g","channel_key":"k"}""", "\"1\"");
        Assert.True(written is { Etag: "\"2\"", LogoUrl: null, Guide: { IsOff: true, PlaceholderSeconds: 1800 } });
        await _api.SetGuideAsync(_lease, "c", "\"1\"", AdminTvGuideChoice.Off);
        Sent(path, """{"match":"off"}""", "\"1\"");
        await _api.SetGuideAsync(_lease, "c", "\"1\"", AdminTvGuideChoice.Auto, 0);
        Sent(path, """{"match":"auto","placeholder_seconds":0}""", "\"1\"");
        // A write without a validator could undo another administrator's.
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.SetGuideAsync(_lease, "c", "", AdminTvGuideChoice.Off));
    }

    [Fact]
    public async Task AnEditCarriesOnlyWhatChangedAndClearsWithNull()
    {
        _answer = """{"items":[{"id":"c","etag":"\"2\"","warnings":[]}]}""";
        Assert.Equal("\"2\"", await _api.EditAsync(_lease, "c", "\"1\"", new() { ["name"] = "Two", ["number"] = null }));
        Sent("PATCH /api/v2/admin/tv/channels/bulk", """{"items":[{"id":"c","etag":"\"1\"","name":"Two","number":null}]}""");
        _answer = """{"items":[]}""";
        Assert.Null(await _api.EditAsync(_lease, "c", "\"1\"", new() { ["program_kind"] = "kids" }));
        Sent("PATCH /api/v2/admin/tv/channels/bulk", """{"items":[{"id":"c","etag":"\"1\"","program_kind":"kids"}]}""");
    }

    [Fact]
    public async Task GuidesAreSearchedSuggestedAndRefreshedByTheirOwnRoutes()
    {
        _answer = """{"items":[{"guide_source_id":"g","channel_key":"k","display_names":[],"reason":"similar"},{"guide_source_id":"g","channel_key":"l","display_names":["L","Ell"],"reason":"guide_id"}],"partial":true}""";
        var suggested = await _api.SuggestionsAsync(_lease, "c");
        Sent("GET /api/v2/admin/tv/channels/c/guide-suggestions?limit=8");
        Assert.True(suggested.Partial);
        Assert.Equal(["k", "L"], suggested.Items.Select(item => item.Label));

        _answer = """{"items":[{"key":"k","display_names":["One"]}],"page":{"has_more":true,"next_cursor":"2"}}""";
        var (items, next) = await _api.GuideChannelsAsync(_lease, "g", "uno", null);
        Sent("GET /api/v2/admin/tv/guide-sources/g/channels?limit=100&q=uno");
        Assert.Equal(("One", "2"), (items.Single().Label, next));
        await _api.GuideChannelsAsync(_lease, "g", "", "2");
        Sent("GET /api/v2/admin/tv/guide-sources/g/channels?limit=100&cursor=2");

        _answer = """{"id":"j","kind":"guide_refresh","target_id":"g","state":"succeeded","terminal":true,"forced":false,"held":{"code":"shrank","from":200,"to":3,"from_programs":9000,"to_programs":12,"since":"2026-12-20T12:00:00.000Z"}}""";
        var job = await _api.RefreshGuideAsync(_lease, "g");
        Sent("POST /api/v2/admin/tv/guide-sources/g/refresh");
        Assert.True(job is { Succeeded: true, IsRunning: false, Held: { From: 200, To: 3, ToPrograms: 12 } });
        Assert.NotNull(await _api.JobAsync(_lease, "j"));
        Sent("GET /api/v2/admin/tv/jobs/j");
        // A job the server does not know has not failed.
        _status = HttpStatusCode.NotFound;
        Assert.Null(await _api.JobAsync(_lease, "j"));
    }

    [Fact]
    public async Task AGroupIsLookedUpByItsExactNameAndMadeACollectionInOneOfTwoWays()
    {
        _answer = """{"groups":[{"name":"News","channel_count":1,"present_count":1,"enabled_count":0}]}""";
        Assert.True(await _api.HasGroupAsync(_lease, "s", "News"));
        Sent("POST /api/v2/admin/tv/sources/s/groups/lookup", """{"groups":["News"]}""");
        _answer = """{"groups":[]}""";
        Assert.False(await _api.HasGroupAsync(_lease, "s", "News"));

        _answer = """{"id":"3","etag":"\"1\"","name":"Mine","channel_ids":[]}""";
        await _api.CreateCollectionAsync(_lease, "Mine", "s", "News", follows: true);
        Sent("POST /api/v2/admin/tv/collections", """{"name":"Mine","channel_order":"manual","follows":{"source_id":"s","group":"News"}}""");
        await _api.CreateCollectionAsync(_lease, "Mine", "s", "News", follows: false);
        Sent("POST /api/v2/admin/tv/collections", """{"name":"Mine","channel_order":"number","from_group":{"source_id":"s","group":"News"}}""");
    }
}
