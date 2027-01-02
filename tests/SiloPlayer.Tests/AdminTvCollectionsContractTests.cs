using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>What each request of the channel collections sends (official docs/tv-api.md "Collections", "Grants").</summary>
public sealed class AdminTvCollectionsContractTests : IDisposable
{
    private readonly AdminMonitorKit _kit = AdminMonitorKit.Create();
    private readonly AdminMonitorAuthority _authority;
    private readonly MonitorAuthorityLease _lease;
    private readonly AdminTvCollectionsApi _api;
    private string _answer = "{}";
    private HttpStatusCode _status = HttpStatusCode.OK;
    private string? _ifMatch;
    private const string Kids = """{"id":"a/1","etag":"\"7\"","name":"Kids","channel_order":"number","default_visible":true,"channel_ids":["1"],"channel_count":3,"groups":[{"source_id":"s","group":"News","state":"source_missing","channel_count":0,"left_out_count":1}],"left_out_channel_ids":["9"],"granted_profile_count":2}""";
    private static readonly AdminTvCollectionRecord Record = new() { Id = "a/1", Etag = "\"7\"", Name = "Kids", ChannelOrder = "number", DefaultVisible = true };

    public AdminTvCollectionsContractTests()
    {
        _authority = new(_kit.Client, _kit.Auth);
        _lease = _authority.Capture();
        _api = new(_kit.Client);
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

    private void Sent(string request, string body = "", string? ifMatch = null)
    {
        Assert.Equal(request, _kit.Http.Requests.Last());
        if (body.Length == 0) Assert.Equal("", _kit.Http.Bodies.Last());
        else Assert.True(JsonNode.DeepEquals(JsonNode.Parse(body), JsonNode.Parse(_kit.Http.Bodies.Last())), _kit.Http.Bodies.Last());
        Assert.Equal(ifMatch, _ifMatch);
    }

    [Fact]
    public async Task ACollectionIsReadWithEverythingItHolds()
    {
        _answer = Kids;
        var read = await _api.GetAsync(_lease, "a/1");
        Sent("GET /api/v2/admin/tv/collections/a%2F1");
        Assert.Equal(("\"7\"", "number", true, 3L, 2L), (read.Etag, read.ChannelOrder, read.DefaultVisible, read.ChannelCount, read.GrantedProfileCount));
        Assert.Equal(["1"], read.ChannelIds);
        Assert.Equal(["9"], read.LeftOutChannelIds);
        var group = Assert.Single(read.Groups);
        Assert.Equal((new AdminTvCollectionGroupKey("s", "News"), true, true, 1L), (group.Key, group.IsMissing, group.IsSourceMissing, group.LeftOutCount));
    }

    [Fact]
    public async Task TheListReadsSummariesToItsEndAndRefusesACursorThatRepeats()
    {
        var pages = new Queue<string>(["""{"items":[{"id":"1"}],"page":{"has_more":true,"next_cursor":"n1"}}""", """{"items":[{"id":"2"}],"page":{"has_more":false}}"""]);
        _kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json(pages.Dequeue()));
        Assert.Equal(["1", "2"], (await _api.ListAsync(_lease)).Select(row => row.Id));
        Assert.Equal(["GET /api/v2/admin/tv/collections?limit=200&summary=true", "GET /api/v2/admin/tv/collections?limit=200&summary=true&cursor=n1"], _kit.Http.Requests);
        _kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("""{"items":[],"page":{"has_more":true,"next_cursor":"n1"}}"""));
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.ListAsync(_lease));
    }

    [Theory]
    [InlineData("a,b", true, 1)]
    [InlineData("b,a", true, 0)]
    [InlineData("a,c", false, 0)]
    [InlineData("a,b,c", false, 0)]
    public async Task GuideOrderIsRelativeToTheVisibleList(string stored, bool saved, int writes)
    {
        _kit.Http.Respond = (request, _) =>
        {
            if (request.Method == HttpMethod.Put) _ifMatch = request.Headers.IfMatch.Single().Tag;
            var reply = AdminMonitorKit.Json(System.Text.Json.JsonSerializer.Serialize(new { collection_ids = stored.Split(',') }));
            reply.Headers.ETag = new("\"v2\"");
            return Task.FromResult(reply);
        };
        Assert.Equal(saved, await _api.ReorderAsync(_lease, ["a", "b"], ["b", "a"]));
        Assert.Equal("GET /api/v2/admin/tv/collection-order", _kit.Http.Requests.First());
        Assert.Equal(1 + writes, _kit.Http.Requests.Count());
        if (writes != 0) Sent("PUT /api/v2/admin/tv/collection-order", """{"collection_ids":["b","a"]}""", "\"v2\"");
    }

    [Fact]
    public async Task GuideOrderRejectsDuplicatesAndAValidatorThatCannotProtectTheWrite()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _api.ReorderAsync(_lease, ["a", "b"], ["a", "a"]));
        Assert.Empty(_kit.Http.Requests);
        _answer = """{"collection_ids":["a","b"]}""";
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.ReorderAsync(_lease, ["a", "b"], ["b", "a"]));
        Assert.Single(_kit.Http.Requests);
    }

    [Fact]
    public async Task ANewCollectionIsAskedForByHandOrFromAGroup()
    {
        (_answer, _status) = (Kids, HttpStatusCode.Created);
        await _api.CreateAsync(_lease, "Kids", false);
        Sent("POST /api/v2/admin/tv/collections", """{"name":"Kids","default_visible":false}""");
        await _api.CreateFromGroupAsync(_lease, "News", new("src-1", "News"), sync: true);
        Sent("POST /api/v2/admin/tv/collections", """{"name":"News","channel_order":"manual","follows":{"source_id":"src-1","group":"News"}}""");
        await _api.CreateFromGroupAsync(_lease, "News copy", new("src-1", "News"), sync: false);
        Sent("POST /api/v2/admin/tv/collections", """{"name":"News copy","channel_order":"number","from_group":{"source_id":"src-1","group":"News"}}""");
    }

    [Fact]
    public async Task WritesCarryTheVersionTheyWereMadeFrom()
    {
        _answer = Kids;
        await _api.UpdateAsync(_lease, Record, new("Desk", true, "name"));
        Sent("PATCH /api/v2/admin/tv/collections/a%2F1", """{"name":"Desk","channel_order":"name"}""", "\"7\"");
        await _api.ReplaceContentsAsync(_lease, Record, new(["2", "1"], [new() { SourceId = "s", Group = "News", ChannelCount = 5 }], ["9"]));
        Sent("PUT /api/v2/admin/tv/collections/a%2F1/contents", """{"channel_ids":["2","1"],"groups":[{"source_id":"s","group":"News"}],"left_out_channel_ids":["9"]}""", "\"7\"");
        _status = HttpStatusCode.NoContent;
        await _api.DeleteAsync(_lease, Record);
        Sent("DELETE /api/v2/admin/tv/collections/a%2F1", ifMatch: "\"7\"");
        Assert.Throws<InvalidDataException>(() => { _ = _api.DeleteAsync(_lease, Record with { Etag = "W/\"7\"" }); });
    }

    [Fact]
    public async Task GrantsAreReplacedWholeWithoutAVersion()
    {
        _answer = """{"collection_id":"a/1","profiles":[{"user_id":"5","profile_id":"p","user_name":"sam","profile_name":"Kid","is_child":true}]}""";
        var profile = Assert.Single(await _api.ProfilesAsync(_lease, "a/1"));
        Sent("GET /api/v2/admin/tv/collections/a%2F1/profiles");
        Assert.Equal(("5", "p", "sam", "Kid", true), (profile.UserId, profile.ProfileId, profile.UserName, profile.ProfileName, profile.IsChild));
        await _api.ReplaceProfilesAsync(_lease, "a/1", [profile]);
        Sent("PUT /api/v2/admin/tv/collections/a%2F1/profiles", """{"profiles":[{"user_id":"5","profile_id":"p"}]}""");
        await _api.ReplaceProfilesAsync(_lease, "a/1", []);
        Sent("PUT /api/v2/admin/tv/collections/a%2F1/profiles", """{"profiles":[]}""");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _api.ReplaceProfilesAsync(_lease, "a/1", [.. Enumerable.Repeat(profile, 501)]));
    }

    [Fact]
    public async Task ChannelsAreNarrowedByWhatOnlyACollectionAsks()
    {
        _answer = """{"items":[],"counts":{"matching":0},"page":{"has_more":false}}""";
        await _api.ChannelsAsync(_lease, new(new() { SourceId = "s", SourceGroup = "A & B", Available = true }, Listed: true, Mostly: "news"), "name", 50, "c1");
        Sent("GET /api/v2/admin/tv/channels?limit=50&sort=name&source_id=s&source_group=A%20%26%20B&available=true&listed=true&mostly=news&cursor=c1");
        await _api.ChannelsByIdAsync(_lease, ["1", "2"]);
        Sent("GET /api/v2/admin/tv/channels?limit=200&ids=1&ids=2");
        await _api.ChannelsByIdAsync(_lease, ["1"], shownOnly: true, sort: "number");
        Sent("GET /api/v2/admin/tv/channels?limit=200&sort=number&available=true&listed=true&ids=1");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _api.ChannelsByIdAsync(_lease, []));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _api.ChannelsByIdAsync(_lease, [.. Enumerable.Range(0, 201).Select(id => $"{id}")]));
        _answer = """{"ids":["1"],"matching":12000}""";
        Assert.Equal(12000, (await _api.IdsAsync(_lease, new(new() { Enabled = true }, Listed: true))).Matching);
        Sent("GET /api/v2/admin/tv/channel-ids?enabled=true&listed=true&limit=10000");
    }

    [Fact]
    public async Task AGroupsChannelsAndTheGroupsOfASourceAreReadAPageAtATime()
    {
        _answer = """{"items":[{"name":"","enabled_count":4},{"name":"News","enabled_count":2}],"page":{"has_more":true,"next_cursor":"c2"}}""";
        var groups = await _api.GroupsAsync(_lease, "s/1", "ne", "c1");
        Sent("GET /api/v2/admin/tv/sources/s%2F1/groups?limit=50&q=ne&cursor=c1");
        // The channels in no group are not a group.
        Assert.Equal((2L, "c2"), (Assert.Single(groups.Items).EnabledCount, groups.NextCursor));
        await Assert.ThrowsAsync<InvalidDataException>(() => _api.GroupsAsync(_lease, "s/1", "ne", "c2"));
        _answer = """{"items":[{"channel_id":"1","name":"Alpha","number":"5.1"}],"page":{"has_more":false}}""";
        var channels = await _api.GroupChannelsAsync(_lease, new("s", "News"), null);
        Sent("GET /api/v2/admin/tv/sources/s/channels?limit=50&group=News&enabled=true&present=true");
        Assert.Equal(("1", "Alpha", "5.1"), channels.Items.Select(channel => (channel.ChannelId, channel.Name, channel.Number)).Single());
    }

    [Fact]
    public async Task WhoCanWatchIsReadForTheCollection()
    {
        _answer = """{"mode":"restricted","channels":2,"target":{"kind":"collection"},"items":[{"subject":{"kind":"profile","name":"Kid","user_name":"sam","child":true},"via":[{"kind":"source_group","source_id":"s","group":"News"}],"whole":false}],"page":{"has_more":true,"next_cursor":"r2"}}""";
        var reach = await _api.ReachAsync(_lease, "3", null);
        Sent("GET /api/v2/admin/tv/access/reach?collection_id=3&limit=50");
        Assert.Equal("r2", reach.NextCursor);
        Assert.Equal(("profile", true, "source_group"), (reach.Items[0].Subject.Kind, reach.Items[0].Subject.Child, reach.Items[0].Via[0].Kind));
        await _api.ReachAsync(_lease, "3", "r2");
        Sent("GET /api/v2/admin/tv/access/reach?collection_id=3&limit=50&cursor=r2");
    }

    [Fact]
    public void AddToCollectionDialogMessagesResolveThroughSourceChannels()
    {
        var path = Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Views", "Admin", "Tv", "AdminTvSourceAddToCollection.cs");
        var keys = Regex.Matches(File.ReadAllText(path), "\"([A-Za-z]+(?:\\.[A-Za-z]+)+)\"")
            .Select(match => match.Groups[1].Value).Distinct().ToArray();
        Assert.Contains("collections.filter.title", keys);
        Assert.All(keys, key => Assert.NotEqual(key, AdminTvSourceChannelsText.T(key)));
    }

    [Fact]
    public void EveryMessageThesePagesAskForIsThere()
    {
        Assert.All(AdminTvCollectionsText.Keys, key => Assert.NotEqual("", AdminTvCollectionsText.T(key)));
        var keys = Directory.EnumerateFiles(Path.Combine(TestRepository.Root, "src"), "AdminTvCollection*.cs", SearchOption.AllDirectories)
            .Where(path => !path.EndsWith("AdminTvCollectionsText.cs", StringComparison.Ordinal))
            .SelectMany(path => Regex.Matches(File.ReadAllText(path), "\"((?:access|builder|channels|collections|common|conflict|live|nav|setup|web\\.admin|web\\.ui)\\.[A-Za-z.]*[A-Za-z])\"").Select(match => match.Groups[1].Value))
            .Distinct().ToArray();
        Assert.True(keys.Length > 60, $"{keys.Length} keys were found.");
        // A message of the shared catalog that is given no page is not written: the pagers give both.
        Assert.All(keys, key => Assert.NotEqual(key, AdminTvCollectionsText.T(key, ("page", 1), ("pages", 2))));
    }
}
