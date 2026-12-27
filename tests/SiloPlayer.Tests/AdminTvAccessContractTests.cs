using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>The reads of the Live access pickers and checker, their words, and how the access parts are registered (official 8050e7785).</summary>
public sealed class AdminTvAccessContractTests
{
    private static string Read(string path) => File.ReadAllText(Path.Combine(TestRepository.Root, path.Replace('/', Path.DirectorySeparatorChar)));

    [Fact]
    public async Task ThePickersReadTheOfficialRoutesAndPages()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        kit.Http.Respond = (request, _) => Task.FromResult(AdminMonitorKit.Json(request.RequestUri!.PathAndQuery switch
        {
            "/api/v2/admin/tv/sources" => """{"items":[{"id":"10","name":"Antenna"}]}""",
            "/api/v2/admin/tv/collections?summary=true" => """{"items":[{"id":"3","name":"Kids"}],"page":{"has_more":true,"next_cursor":"c 2"}}""",
            "/api/v2/admin/tv/collections?summary=true&cursor=c%202" => """{"items":[{"id":"4","name":"News"}],"page":{"has_more":false}}""",
            "/api/v2/admin/tv/sources/10/groups?limit=50&q=sp%20&cursor=n" => """{"items":[{"name":""},{"name":"Sport"}],"page":{"has_more":true,"next_cursor":"m"}}""",
            "/api/v2/admin/tv/channels?sort=number&limit=20&q=4" => """{"items":[{"id":"41","name":"Four","number":"4.1"},{"id":"42","name":"Unnumbered"}],"page":{"has_more":false}}""",
            var other => throw new InvalidOperationException(other),
        }));
        var api = new AdminTvAccessApi(kit.Client);
        using var lease = authority.Capture();

        Assert.Equal([new AdminTvAccessOption("10", "Antenna")], await api.SourcesAsync(lease));
        Assert.Equal(["Kids", "News"], (await api.CollectionsAsync(lease)).Select(option => option.Label));
        var groups = await api.SourceGroupsAsync(lease, "10", "sp ", "n");
        Assert.Equal(["Sport"], groups.Items.Select(option => option.Id));
        Assert.Equal("m", groups.Next);
        var channels = await api.ChannelsAsync(lease, "4", null);
        Assert.Equal([new AdminTvAccessOption("41", "Four", "4.1"), new AdminTvAccessOption("42", "Unnumbered")], channels.Items);
        Assert.Null(channels.Next);
    }

    [Fact]
    public async Task TheCheckAsksForOneProfileAndAChannelOrNone()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        kit.Http.Respond = (request, _) => Task.FromResult(AdminMonitorKit.Json(!request.RequestUri!.Query.Contains("channel_id=")
            ? """{"mode":"restricted","user":{"id":"7"},"profile":{"id":"p 1"},"allowed":true,"channels":1,"allowances":[]}"""
            : """
            {"mode":"restricted","user":{"id":"7","name":"m","administrator":false},"profile":{"id":"p","name":"A","child":true},"allowed":false,"channels":0,"allowances":[],
             "channel":{"id":"41","name":"Four","number":"4.1","source_id":"10","visible":false,"rules":[{"rule":"child","result":"deny","reason":"not_granted","via":[{"subject":{"kind":"group"},"target":{"kind":"source","source_id":"10"}}]}]}}
            """));
        var api = new AdminTvAccessApi(kit.Client);
        using var lease = authority.Capture();

        var lineup = await api.ExplainAsync(lease, "7", "p 1", null);
        Assert.True(lineup.Allowed);
        Assert.Null(lineup.Channel);
        var answer = await api.ExplainAsync(lease, "7", "p", "41");

        Assert.Equal(["GET /api/v2/admin/tv/access/explain?user_id=7&profile_id=p%201", "GET /api/v2/admin/tv/access/explain?user_id=7&profile_id=p&channel_id=41"], kit.Http.Requests);
        var rule = Assert.Single(answer.Channel!.Rules!);
        Assert.Equal("Not in a granted collection", AdminTvAccessText.Reason(rule.Reason!));
        Assert.Equal("Denied", AdminTvAccessText.Result(rule.Result));
        Assert.Equal("Child profile", AdminTvAccessText.Rule(rule.Rule));
        Assert.Equal("group", Assert.Single(rule.Via!).Subject.Kind);
        Assert.Equal("a_new_code", AdminTvAccessText.Reason("a_new_code"));
    }

    [Theory]
    [InlineData(null, "{}")]
    [InlineData(null, """{"allowed":false}""")]
    [InlineData(null, """{"profile":{"id":"p"},"allowed":true,"channels":1}""")]
    [InlineData(null, """{"user":{"id":"7"},"allowed":true,"channels":1}""")]
    [InlineData(null, """{"user":{},"profile":{"id":"p"},"allowed":true,"channels":1}""")]
    [InlineData(null, """{"user":{"id":"7"},"profile":{"id":"other"},"allowed":true,"channels":1}""")]
    [InlineData(null, """{"user":{"id":"7"},"profile":{"id":"p"},"allowed":false,"channels":5}""")]
    [InlineData(null, """{"user":{"id":"7"},"profile":{"id":"p"},"allowed":true,"channels":0}""")]
    [InlineData(null, """{"user":{"id":"7"},"profile":{"id":"p"},"allowed":true,"channels":1,"allowances":[{"subject":null,"target":{"kind":"all"}}]}""")]
    [InlineData("41", """{"user":{"id":"7"},"profile":{"id":"p"},"allowed":true,"channels":1}""")]
    [InlineData("41", """{"user":{"id":"7"},"profile":{"id":"p"},"allowed":true,"channels":1,"channel":{"id":"42","name":"Other","visible":true,"rules":[{"rule":"child","result":"pass"}]}}""")]
    [InlineData("41", """{"user":{"id":"7"},"profile":{"id":"p"},"allowed":true,"channels":1,"channel":{"id":"41","name":"Four","rules":[{"rule":"child","result":"deny"}]}}""")]
    [InlineData("41", """{"user":{"id":"7"},"profile":{"id":"p"},"allowed":true,"channels":1,"channel":{"id":"41","name":"Four","visible":false}}""")]
    [InlineData("41", """{"user":{"id":"7"},"profile":{"id":"p"},"allowed":true,"channels":1,"channel":{"id":"41","name":"Four","visible":false,"rules":[]}}""")]
    [InlineData("41", """{"user":{"id":"7"},"profile":{"id":"p"},"allowed":true,"channels":1,"channel":{"id":"41","name":"Four","visible":true,"rules":[null]}}""")]
    [InlineData("41", """{"user":{"id":"7"},"profile":{"id":"p"},"allowed":true,"channels":1,"channel":{"id":"41","name":"Four","visible":true,"rules":[{"rule":"channel_state","result":"deny","reason":"disabled"}]}}""")]
    [InlineData("41", """{"user":{"id":"7"},"profile":{"id":"p"},"allowed":true,"channels":1,"channel":{"id":"41","name":"Four","visible":true,"rules":[{"rule":"profile","result":"pass"},{"rule":"child","result":"deny","reason":"not_granted"},{"rule":"rating","result":"skipped"}]}}""")]
    [InlineData("41", """{"user":{"id":"7"},"profile":{"id":"p"},"allowed":true,"channels":1,"channel":{"id":"41","name":"Four","visible":false,"rules":[{"rule":"profile","result":"pass"},{"rule":"child","result":"skipped"}]}}""")]
    [InlineData("41", """{"user":{"id":"7"},"profile":{"id":"p"},"allowed":false,"channels":0,"channel":{"id":"41","name":"Four","visible":true,"rules":[{"rule":"child","result":"pass"}]}}""")]
    public async Task IncompleteOrMismatchedExplanationsAreNotVerdicts(string? channel, string body)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json(body));
        await Assert.ThrowsAsync<InvalidDataException>(() => new AdminTvAccessApi(kit.Client).ExplainAsync(lease, "7", "p", channel));
    }

    [Theory]
    [InlineData(true, "skipped")]
    [InlineData(false, "skipped")]
    [InlineData(true, "unrecognized")]
    [InlineData(false, "unrecognized")]
    public async Task AChannelVerdictRequiresADecisiveRule(bool visible, string result)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var body = JsonSerializer.Serialize(new
        {
            user = new { id = "7" }, profile = new { id = "p" }, allowed = true, channels = 1,
            channel = new { id = "41", name = "Four", visible, rules = new[] { new { rule = "child", result } } },
        });
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json(body));
        await Assert.ThrowsAsync<InvalidDataException>(() => new AdminTvAccessApi(kit.Client).ExplainAsync(lease, "7", "p", "41"));
    }

    [Theory]
    [InlineData(true, "pass")]
    [InlineData(false, "deny")]
    public async Task AnAllowedLineupCanIncludeOrExcludeTheSelectedChannel(bool visible, string result)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var body = JsonSerializer.Serialize(new
        {
            user = new { id = "7" }, profile = new { id = "p" }, allowed = true, channels = 1,
            channel = new { id = "41", name = "Four", visible, rules = new[] {
                new { rule = "channel_state", result, reason = "a_new_code" },
                new { rule = "child", result = "skipped", reason = "not_child" },
            } },
        });
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json(body));
        var answer = await new AdminTvAccessApi(kit.Client).ExplainAsync(lease, "7", "p", "41");
        Assert.Equal(visible, answer.Channel!.Visible);
        Assert.Equal("a_new_code", answer.Channel.Rules![0].Reason);
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("""[{"target":null,"channels":1}]""")]
    [InlineData("""[{"target":{"kind":"source"},"channels":1}]""")]
    [InlineData("""[{"target":{"kind":"source_group","source_id":"10"},"channels":1}]""")]
    [InlineData("""[{"target":{"kind":"all"},"channels":1},{"target":{"kind":"all"},"channels":2}]""")]
    public async Task InvalidAllowancesNeverReachTheEditor(string entries)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json(
            """{"subject":{"kind":"group","name":"Test"},"mode":"restricted","allowances":ENTRIES}""".Replace("ENTRIES", entries)));
        using var card = new AdminTvAllowances(new AdminTvAccessApi(kit.Client), authority, AdminTvAccessSubjectRef.Group("2"));
        await card.LoadAsync();
        Assert.False(card.Loaded);
        Assert.NotNull(card.LoadError);
        Assert.Empty(card.Items);
    }

    [Fact]
    public async Task AWriteIsNeverSentWithoutAStrongValidator()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminTvAccessApi(kit.Client);
        using var lease = authority.Capture();

        await Assert.ThrowsAsync<InvalidOperationException>(() => api.ReplaceAsync(lease, AdminTvAccessSubjectRef.User("7"), "W/\"1\"", []));

        Assert.Empty(kit.Http.Requests);
    }

    [Fact]
    public void TargetsAndGroupFactsReadAsTheWebDoes()
    {
        Assert.Equal("All channels", AdminTvAccessText.Target(new() { Kind = "all" }));
        Assert.Equal("All channels in Antenna", AdminTvAccessText.Target(new() { Kind = "source", SourceId = "10" }, "Antenna"));
        Assert.Equal("Sport in 10", AdminTvAccessText.Target(new() { Kind = "source_group", SourceId = "10", Group = "Sport" }));
        Assert.Equal("Collection: Kids", AdminTvAccessText.Target(new() { Kind = "collection", CollectionId = "3" }, null, "Kids"));
        Assert.Equal("Live: all channels", AdminTvAccessText.GroupFact(null));
        Assert.Equal("No Live", AdminTvAccessText.GroupFact(0));
        Assert.Equal("Live: 1 permission", AdminTvAccessText.GroupFact(1));
        Assert.Equal("Live: 3 permissions", AdminTvAccessText.GroupFact(3));
        Assert.Equal("Limit of 200 permissions reached.", AdminTvAccessText.Counted("access.card.full", 200));
    }

    [Fact]
    public void TargetsSendOnlyTheMembersTheirKindHas()
    {
        Assert.Equal("""{"kind":"all"}""", JsonSerializer.Serialize(new AdminTvAccessTarget { Kind = "all" }.ToBody()));
        Assert.Equal("""{"kind":"source_group","source_id":"10","group":"Sport"}""",
            JsonSerializer.Serialize(new AdminTvAccessTarget { Kind = "source_group", SourceId = "10", Group = "Sport" }.ToBody()));
    }

    [Fact]
    public void TheProductionAppRegistersTheAccessPartsAndThePagesOnlyAskForThem()
    {
        Assert.Contains("services.AddAdminTvAccess();", Read("src/SiloPlayer/App.xaml.cs"));
        var registration = Read("src/SiloPlayer/Views/Admin/Tv/AdminTvAccessRegistration.cs");
        Assert.Contains("TryAddSingleton<AdminTvAvailability>()", registration);
        foreach (var page in new[] { "src/SiloPlayer/Views/Admin/AdminAccessGroupsPage.LiveAccess.cs", "src/SiloPlayer/Views/Admin/Users/AdminUsersPage.LiveAccess.cs" })
        {
            Assert.Contains("GetService<AdminTvAccessGate>()", Read(page));
            Assert.Contains("GetService<AdminTvAccessApi>()", Read(page));
        }
        using var policy = JsonDocument.Parse(Read("docs/parity/admin-monitor-surfaces.json"));
        var approved = policy.RootElement.GetProperty("sourceFiles").EnumerateArray().Select(file => file.GetString()).ToHashSet();
        Assert.All(Directory.EnumerateFiles(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Views", "Admin", "Tv"), "AdminTvAccess*"),
            file => Assert.Contains(Path.GetRelativePath(TestRepository.Root, file).Replace('\\', '/'), approved));
    }
}
