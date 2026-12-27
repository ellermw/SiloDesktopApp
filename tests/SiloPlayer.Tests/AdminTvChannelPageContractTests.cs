using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>The exact requests of the page of a channel (official contracts/api/v2/openapi.json).</summary>
public sealed class AdminTvChannelPageContractTests : IDisposable
{
    private const string Channel = """{"id":"a/1","etag":"\"body\"","name":"One","enabled":true}""";
    private static readonly AdminTvHeldChannel Held = new(new() { Id = "a/1", Name = "One" }, "\"7\"");

    private readonly AdminMonitorKit _kit = AdminMonitorKit.Create();
    private readonly AdminMonitorAuthority _authority;
    private readonly AdminTvChannelPageApi _api;
    private readonly MonitorAuthorityLease _lease;
    private string _answer = "{}";
    private string? _etag = "\"8\"";
    private HttpStatusCode _status = HttpStatusCode.OK;
    private string? _ifMatch, _contentType;

    public AdminTvChannelPageContractTests()
    {
        _authority = new(_kit.Client, _kit.Auth);
        _api = new(_kit.Client);
        _lease = _authority.Capture();
        _kit.Http.Respond = (request, _) =>
        {
            _ifMatch = request.Headers.TryGetValues("If-Match", out var values) ? values.Single() : null;
            _contentType = request.Content?.Headers.ContentType?.MediaType;
            var response = _status == HttpStatusCode.NoContent ? new HttpResponseMessage(_status) : AdminMonitorKit.Json(_answer, _status);
            if (_etag != null) response.Headers.TryAddWithoutValidation("ETag", _etag);
            return Task.FromResult(response);
        };
    }

    public void Dispose()
    {
        _lease.Dispose();
        _authority.Dispose();
        _kit.Dispose();
    }

    private void Sent(string request, string? ifMatch, string body = "")
    {
        Assert.Equal(request, _kit.Http.Requests.Last());
        Assert.Equal(ifMatch, _ifMatch);
        var sent = _kit.Http.Bodies.Last();
        if (body.Length == 0) Assert.Equal("", sent);
        else Assert.True(JsonNode.DeepEquals(JsonNode.Parse(body), JsonNode.Parse(sent)), sent);
    }

    [Fact]
    public async Task AChannelIsReadWithItsValidatorAndWhatAnOlderAnswerLeavesOut()
    {
        _answer = """
            {"id":"a/1","etag":"\"body\"","name":"One","mode":"live","enabled":true,"tags":[],"schedule":{},"guide_min_duration_seconds":300,"collection_ids":["3"],"program_kind":"news",
             "on_screen_logo":{"enabled":true,"corner":"top_left","anchor":"screen","style":"white","width_percent":12,"margin_x_percent":1,"margin_y_percent":2,"opacity_percent":80,
              "every_seconds":0,"show_seconds":30,"avoid_credits":false,"show_on_tune":false},"on_screen_logo_url":"/mark",
             "live":{"source":{"id":"s","name":"List","enabled":true,"number_mode":"list_order"},"present":true,"name_overridden":true,"number_overridden":false,"source_group":"News","source_logo_url":"/src"}}
            """;
        var held = await _api.ReadAsync(_lease, "a/1");
        Sent("GET /api/v2/admin/tv/channels/a%2F1", null);
        Assert.Equal(("\"8\"", 300L, "news", "/mark"), (held.Etag, held.Value.GuideMinDurationSeconds, held.Value.ProgramKind, held.Value.OnScreenLogoUrl));
        Assert.Equal(new AdminTvOnScreenLogo { Corner = "top_left", Anchor = "screen", Style = "white", WidthPercent = 12, MarginXPercent = 1, MarginYPercent = 2, OpacityPercent = 80,
            EverySeconds = 0, ShowSeconds = 30, AvoidCredits = false, ShowOnTune = false }, held.Value.OnScreenLogo);
        Assert.True(held.Value.Live is { NameOverridden: true, SourceGroup: "News", SourceLogoUrl: "/src", SourceName: null, Source: { NumberMode: "list_order", Id: "s" } });
        Assert.Null(held.Value.ScheduleRule);

        (_answer, _etag) = ("""{"id":"b","etag":"\"body\"","schedule_rule":{"ordering":"shuffle","seed":9007199254740991}}""", null);
        held = await _api.ReadAsync(_lease, "b");
        Assert.Equal(("\"body\"", """{"ordering":"shuffle","seed":9007199254740991}"""), (held.Etag, held.Value.ScheduleRule!.ToJsonString()));
        // A header weakened on the way leaves the body's. A record without a strong validator cannot be written, so it is not one to edit.
        _etag = "W/\"8\"";
        Assert.Equal("\"body\"", (await _api.ReadAsync(_lease, "b")).Etag);
        _answer = """{"id":"b"}""";
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.ReadAsync(_lease, "b"));
        await Assert.ThrowsAsync<ArgumentException>(() => _api.ReadAsync(_lease, " "));
    }

    [Fact]
    public async Task NoAnswerCanRetargetTheChannelBeingEdited()
    {
        _answer = """{"id":"different","etag":"\"other\""}""";
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.ReadAsync(_lease, Held.Value.Id));
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.UpdateAsync(_lease, Held, new() { ["name"] = "Two" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.PutCollectionsAsync(_lease, Held.Value.Id, []));
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.PutImageAsync(_lease, Held, AdminTvChannelImage.Logo, AdminTvChannelBench.Image()));
        _answer = "{\"channel\":" + _answer + "}";
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.PutRuleAsync(_lease, Held, []));
        var sent = _kit.Http.Requests.Count;
        foreach (var id in new[] { ".", ".." })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => _api.ReadAsync(_lease, id));
            await Assert.ThrowsAsync<ArgumentException>(() => _api.DeleteAsync(_lease, Held with { Value = Held.Value with { Id = id } }));
        }
        Assert.Equal(sent, _kit.Http.Requests.Count);
    }

    [Fact]
    public async Task UploadCanWaitForHeadersBeyondTheOrdinaryTransportTimeout()
    {
        var normal = new AdminMonitorHttp();
        var uploads = new AdminMonitorHttp { Respond = async (_, ct) => { await Task.Delay(60, ct); return AdminMonitorKit.Json(Channel); } };
        using var ordinary = new HttpClient(normal) { Timeout = TimeSpan.FromMilliseconds(10) };
        using var longer = new HttpClient(uploads) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new SiloApiClient(ordinary, longer);
        client.SetBaseUrl("https://silo.test");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new() { Id = "1", Username = "synthetic", Role = "admin" });
        auth.SelectProfile("p1", null, new() { Id = "p1", Name = "Primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth);
        using var lease = authority.Capture();
        var bytes = new byte[AdminTvChannelPageApi.ImageMaxBytes];
        var saved = await new AdminTvChannelPageApi(client).PutImageAsync(lease, Held, AdminTvChannelImage.Logo, new("logo.png", "image/png", bytes.Length, bytes));
        Assert.Equal(Held.Value.Id, saved.Value.Id);
        Assert.Empty(normal.Requests);
        Assert.Single(uploads.Requests);
    }

    [Fact]
    public async Task WritesCarryTheValidatorHeldAndAnswerTheNext()
    {
        _answer = Channel[..^1] + ""","warnings":["schedule_capped"],"number_in_use":true,"number_used_by":[{"id":"2","name":"Noir"}]}""";
        var written = await _api.UpdateAsync(_lease, Held, new() { ["number"] = null, ["enabled"] = false });
        Sent("PATCH /api/v2/admin/tv/channels/a%2F1", "\"7\"", """{"number":null,"enabled":false}""");
        Assert.Equal(("\"8\"", "schedule_capped"), (written.Channel.Etag, written.Warnings.Single()));

        // A creation has its validator in the body.
        _status = HttpStatusCode.Created;
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.CreateAsync(_lease, new() { ["name"] = "One" })); // a/1 cannot be routed
        _answer = Channel.Replace("a/1", "a-1");
        written = await _api.CreateAsync(_lease, new() { ["name"] = "One" });
        Sent("POST /api/v2/admin/tv/channels", null, """{"name":"One"}""");
        Assert.Equal("\"body\"", written.Channel.Etag);
        Assert.True(AdminRouteCatalog.IsValid(new AdminRouteRequest(AdminRoute.TvChannelEditor) { Segments = [written.Channel.Value.Id] }));

        _status = HttpStatusCode.OK;
        _answer = """{"channel":""" + Channel + ""","warnings":["selector_truncated"]}""";
        written = await _api.PutRuleAsync(_lease, Held, new() { ["ordering"] = "added" });
        Sent("PUT /api/v2/admin/tv/channels/a%2F1/schedule-rule", "\"7\"", """{"ordering":"added"}""");
        Assert.Equal(("\"8\"", "One", "selector_truncated"), (written.Channel.Etag, written.Channel.Value.Name, written.Warnings.Single()));

        _answer = Channel;
        await _api.PutCollectionsAsync(_lease, "a/1", ["4", "5"]);
        Sent("PUT /api/v2/admin/tv/channels/a%2F1/collections", null, """{"collection_ids":["4","5"]}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.UpdateAsync(_lease, Held with { Etag = "" }, []));
    }

    [Theory]
    [InlineData(AdminTvChannelImage.Logo, "logo")]
    [InlineData(AdminTvChannelImage.OnScreenLogo, "on-screen-logo")]
    public async Task AnImageIsOneMultipartPartAndItsRemovalHasNoBody(AdminTvChannelImage which, string path)
    {
        _answer = Channel;
        var held = await _api.PutImageAsync(_lease, Held, which, new("mark.webp", "image/webp", 3, "RIF"u8.ToArray()));
        Assert.Equal(($"PUT /api/v2/admin/tv/channels/a%2F1/{path}", "\"7\"", "multipart/form-data", "\"8\""), (_kit.Http.Requests.Last(), _ifMatch, _contentType, held.Etag));
        var sent = _kit.Http.Bodies.Last();
        Assert.Matches("Content-Type: image/webp\\r\\nContent-Disposition: form-data; name=\"?image\"?; filename=", sent);
        Assert.Contains("\r\n\r\nRIF\r\n", sent);
        Assert.DoesNotContain("mark.webp", sent);
        _status = HttpStatusCode.NoContent;
        await _api.DeleteImageAsync(_lease, Held, which);
        Sent($"DELETE /api/v2/admin/tv/channels/a%2F1/{path}", "\"7\"");
        await _api.DeleteAsync(_lease, Held);
        Sent("DELETE /api/v2/admin/tv/channels/a%2F1", "\"7\"");
    }

    [Fact]
    public async Task AWriteIsNeverSentAgainAfterAnExpiredSession()
    {
        _status = HttpStatusCode.Unauthorized;
        await Assert.ThrowsAnyAsync<Exception>(() => _api.UpdateAsync(_lease, Held, new() { ["name"] = "Two" }));
        Assert.Single(_kit.Http.Requests);
    }

    [Fact]
    public async Task WhatStandsBesideAChannelIsReadInItsOwnShape()
    {
        _answer = """{"next_number":"13","number":"5.1","used_by":[{"id":"8","name":"Noir"}]}""";
        var use = await _api.NumbersAsync(_lease, "5.1");
        Sent("GET /api/v2/admin/tv/channel-numbers?number=5.1", null);
        Assert.Equal(("13", "Noir"), (use.NextNumber, use.UsedBy!.Single().Name));
        await _api.NumbersAsync(_lease, "");
        Sent("GET /api/v2/admin/tv/channel-numbers", null);

        _answer = """{"items":[{"id":"3","name":"Kids","channel_count":2,"default_visible":true,"groups":[{"source_id":"s","group":"News","state":"following"}]}],"page":{"has_more":true,"next_cursor":"c/1"}}""";
        // A cursor that repeats would loop for ever.
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.CollectionsAsync(_lease));
        Sent("GET /api/v2/admin/tv/collections?limit=200&summary=true&cursor=c%2F1", null);
        _answer = _answer.Replace("true,\"next_cursor\":\"c/1\"", "false");
        var collection = Assert.Single(await _api.CollectionsAsync(_lease));
        Assert.True(collection is { ChannelCount: 2, DefaultVisible: true, Groups: [{ SourceId: "s", Group: "News" }] });

        _answer = """{"items":[{"channel_id":"b","guide":{"match":"name"}}],"page":{"has_more":true}}""";
        Assert.Null(await _api.StationAsync(_lease, "s/1", "a"));
        Sent("GET /api/v2/admin/tv/sources/s%2F1/channels?limit=1&channel_id=a", null);
        Assert.Equal("name", (await _api.StationAsync(_lease, "s/1", "b"))!.Guide!.Match);

        // The ratings of the library are good for a while.
        _answer = """{"content_ratings":["PG"],"genres":[]}""";
        Assert.Equal(["PG"], await _api.RatingsAsync(_lease));
        var asked = _kit.Http.Requests.Count;
        Assert.Equal(["PG"], await _api.RatingsAsync(_lease));
        Assert.Equal(asked, _kit.Http.Requests.Count);
    }

    /// <summary>A key without a message would be shown as it is written.</summary>
    [Fact]
    public void EveryMessageThePageAsksForIsThere()
    {
        var files = Directory.EnumerateFiles(Path.Combine(TestRepository.Root, "src"), "AdminTvChannel*.cs", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(file) is var name && (name.StartsWith("AdminTvChannelPage") || name == "AdminTvChannelDraft.cs")).ToArray();
        Assert.NotEmpty(files);
        var keys = files.SelectMany(file => Regex.Matches(File.ReadAllText(file), "(?<!ChannelsText\\.)\\b(?:T|Counted)\\(\"([a-z][A-Za-z.]+[A-Za-z])\"").Select(match => match.Groups[1].Value)).Distinct().ToArray();
        Assert.True(keys.Length > 60, keys.Length.ToString());
        Assert.All(keys, key => Assert.NotEqual(key, AdminTvChannelPageText.T(key)));
        Assert.All(AdminTvChannelDraft.Colors.Append("none"), color => Assert.Contains("channels.color." + color, AdminTvChannelPageText.Messages.Keys));
    }
}
