using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

public sealed class TvApiTests
{
    private static readonly DateTimeOffset T0 = TvTestClock.Start;

    private static (IssueHarness Http, TvApi Api) Create(string json = "{}")
    {
        var http = new IssueHarness("profile-1");
        http.Wire.Respond = _ => IssueWire.Json(json);
        return (http, new TvApi(http.Client));
    }

    private static string Sent(IssueHarness http) => http.Wire.Calls[^1].PathAndQuery;

    [Fact]
    public async Task EachReadAsksItsRouteWithTheParametersItDocuments()
    {
        var (http, api) = Create();
        using var _ = http;
        var narrowed = new TvListFilter { FavoritesOnly = true, Group = "News & Talk", Kind = "news", Search = "caf\u00e9 one" };

        await api.GetCollectionsAsync();
        Assert.Equal("/api/v2/tv/collections", Sent(http));
        await api.GetCollectionsAsync(includeHidden: true);
        Assert.Equal("/api/v2/tv/collections?include_hidden=true", Sent(http));
        await api.GetGroupsAsync();
        Assert.Equal("/api/v2/tv/groups?limit=1000", Sent(http));
        await api.GetGroupsAsync("a+b");
        Assert.Equal("/api/v2/tv/groups?limit=1000&cursor=a%2Bb", Sent(http));
        await api.GetChannelsAsync(TvListFilter.Everything, 1);
        Assert.Equal("/api/v2/tv/channels?limit=1", Sent(http));
        await api.GetChannelsAsync(narrowed, 1, TvPageAt.Around("ch/7"));
        Assert.Equal("/api/v2/tv/channels?limit=1&around=ch%2F7&favorites_only=true&group=News%20%26%20Talk&program_kind=news&q=caf%C3%A9%20one", Sent(http));
        await api.GetChannelAsync("ch/7");
        Assert.Equal("/api/v2/tv/channels/ch%2F7", Sent(http));
        await api.GetOnNowAsync(new() { CollectionId = "col-1" }, 50, TvPageAt.Offset(100), new(640, 160, 300));
        Assert.Equal("/api/v2/tv/on-now?limit=50&offset=100&collection_id=col-1&backdrop_width=640&poster_width=160&logo_width=300", Sent(http));
        await api.GetOnNowAsync(new() { Uncollected = true }, 8);
        Assert.Equal("/api/v2/tv/on-now?limit=8&uncollected=true", Sent(http));
        await api.GetChannelOnNowAsync("ch-1");
        Assert.Equal("/api/v2/tv/on-now?limit=1&channel_id=ch-1&upcoming=5", Sent(http));
        await api.GetGuideAsync(T0, T0.AddHours(6), TvListFilter.Everything, 50, TvPageAt.Cursor("next"));
        Assert.Equal("/api/v2/tv/guide?start=2026-01-02T18%3A00%3A00.000Z&end=2026-01-03T00%3A00%3A00.000Z&include=summary&limit=50&cursor=next", Sent(http));
        await api.GetProgramAsync("prog 1");
        Assert.Equal("/api/v2/tv/programs/prog%201", Sent(http));
        Assert.All(http.Wire.Calls, call => Assert.Equal(("profile-1", HttpMethod.Get, false), (call.ProfileId, call.Method, call.HadContent)));
    }

    [Fact]
    public async Task APageOpensInOneWayOnlyAndASearchOfNoWordsIsNone()
    {
        var (http, api) = Create();
        using var _ = http;
        await api.GetOnNowAsync(new() { Search = "   " }, 50, TvPageAt.Offset(0));
        Assert.Equal("/api/v2/tv/on-now?limit=50", Sent(http));
        await api.GetOnNowAsync(new() { Search = new string('x', 300) }, 50);
        Assert.EndsWith("&q=" + new string('x', 200), Sent(http));
        // Only On Now lists the channels in no collection: the server refuses the parameter anywhere else.
        await Assert.ThrowsAsync<ArgumentException>(() => api.GetChannelsAsync(new() { Uncollected = true }, 1));
    }

    [Fact]
    public async Task AFavoriteAndAHiddenCollectionAreWrittenWithoutABody()
    {
        var (http, api) = Create();
        using var _ = http;
        http.Wire.Respond = _ => new HttpResponseMessage(HttpStatusCode.NoContent);
        var owner = api.CaptureIdentityContext();
        await api.SetFavoriteAsync(owner, "ch/1", true);
        await api.SetFavoriteAsync(owner, "ch/1", false);
        await api.SetCollectionHiddenAsync(owner, "col-1", true);
        await api.SetCollectionHiddenAsync(owner, "col-1", false);
        Assert.Equal(["PUT /api/v2/tv/favorites/ch%2F1", "DELETE /api/v2/tv/favorites/ch%2F1",
            "PUT /api/v2/tv/hidden-collections/col-1", "DELETE /api/v2/tv/hidden-collections/col-1"],
            http.Wire.Calls.Select(call => $"{call.Method} {call.PathAndQuery}"));
        Assert.All(http.Wire.Calls, call => Assert.False(call.HadContent));

        http.Client.SetProfile("profile-2");
        await Assert.ThrowsAsync<OperationCanceledException>(() => api.SetFavoriteAsync(owner, "ch-1", true));
        Assert.Equal(4, http.Wire.Calls.Count);
    }

    [Fact]
    public async Task AnItemReadsWithEverythingItCarriesAndWithNothingButWhatItMust()
    {
        var full = """
            {"items":[{"channel":{"id":"0017","number":"5.1","name":"Movies","mode":"live","tags":["x"],"favorite":true,"listed":true,"color":"indigo",
               "logo_url":"/api/v2/tv/channel-logos/0017/ab?exp=1&sig=2","logo_tone":"dark","unplayable":"unsupported","someday":{"a":1},
               "matched":{"by":"upcoming","program_title":"Late","program_id":"9","program_start_at":"2026-01-02T20:00:00Z","program_end_at":"2026-01-02T21:00:00Z"}},
              "now":{"program":{"id":"42","channel_id":"0017","start_at":"2026-01-02T17:30:00.000Z","end_at":"2026-01-02T19:22:00.000Z","title":"The Long Voyage",
                 "categories":["Drama"],"is_live":true,"is_new":false,"is_premiere":true,"season_number":2,"episode_number":6,"year":2021,"kind":"series","media_item_id":"77",
                 "credits":[{"role":"actor","name":"A. Person"}]},
                "summary":{"media_item_id":"77","type":"episode","title":"Landfall","series_title":"The Long Voyage","genres":["Drama","Sea"],"runtime":52,"backdrop_url":"/b"}}},
             {"channel":{"id":"2","name":"Bare","mode":"scheduled","tags":null,"favorite":false,"listed":true},"reason":"no_program"}],
             "lineup_revision":"r","server_time":"2026-01-02T18:00:00.000Z","timezone":"UTC","utc_offsets":[]}
            """;
        var (http, api) = Create(full);
        using var _ = http;
        var page = await api.GetOnNowAsync(TvListFilter.Everything, 50);

        var item = page.Items[0];
        Assert.Equal("0017 5.1 indigo dark unsupported",
            $"{item.Channel.Id} {item.Channel.Number} {item.Channel.Color} {item.Channel.LogoTone} {item.Channel.Unplayable}");
        Assert.Equal("upcoming Late", $"{item.Channel.Matched!.By} {item.Channel.Matched.ProgramTitle}");
        Assert.Equal(T0.AddHours(2), item.Channel.Matched.ProgramStartAt);
        var program = item.Now!.Program;
        Assert.Equal("42 77 2 6 2021 True True", $"{program.Id} {program.MediaItemId} {program.SeasonNumber} {program.EpisodeNumber} {program.Year} {program.IsLive} {program.IsPremiere}");
        Assert.Equal(T0.AddMinutes(-30), program.StartAt);
        Assert.Equal("A. Person", Assert.Single(program.Credits!).Name);
        Assert.Equal(["Drama", "Sea"], item.Now.Summary!.Genres);
        var bare = page.Items[1];
        Assert.Null(bare.Now);
        Assert.Empty(bare.Following);
        Assert.Null(page.Position);
        Assert.Null(page.Page);

        // The same news twice is equal, whatever objects carry it; one changed word is not.
        Assert.Equal(item, (await api.GetOnNowAsync(TvListFilter.Everything, 50)).Items[0]);
        http.Wire.Respond = _ => IssueWire.Json(full.Replace("\"Sea\"", "\"Ice\""));
        Assert.NotEqual(item, (await api.GetOnNowAsync(TvListFilter.Everything, 50)).Items[0]);
    }

    [Fact]
    public async Task AGuidePageReadsProgramsBlocksAndTimeWithNothing()
    {
        var (http, api) = Create("""
            {"items":[{"channel":CHANNEL,"cells":[
               {"start_at":"2026-01-02T18:00:00Z","end_at":"2026-01-02T19:00:00Z","status":"block","block":{"start_at":"2026-01-02T17:00:00Z","end_at":"2026-01-02T19:00:00Z","program_count":18}},
               {"start_at":"2026-01-02T19:00:00Z","end_at":"2026-01-02T20:00:00Z","status":"unavailable","reason":"no_program"}]}],
             "summaries":{"77":{"media_item_id":"77","type":"movie","title":"T","genres":[]}},"position":{"offset":0,"total":1},
             "lineup_revision":"r","start":"2026-01-02T18:00:00Z","end":"2026-01-02T20:00:00Z","server_time":"2026-01-02T18:00:00Z","timezone":"UTC","utc_offsets":[]}
            """.Replace("CHANNEL", TvJson.Channel("ch-1")));
        using var _ = http;
        var page = await api.GetGuideAsync(T0, T0.AddHours(2), TvListFilter.Everything, 50);
        var cells = page.Items[0].Cells;
        Assert.Equal(("block", 18, T0.AddHours(-1)), (cells[0].Status, cells[0].Block!.ProgramCount, cells[0].Block!.StartAt));
        Assert.Equal("unavailable no_program", $"{cells[1].Status} {cells[1].Reason}");
        Assert.Equal("T", page.Summaries["77"].Title);
        Assert.Equal(T0.AddHours(2), page.End);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(501)]
    public async Task AServerWithoutLiveTvIsUnsupportedAndNotAnError(int status)
    {
        var (http, api) = Create();
        using var _ = http;
        http.Wire.Respond = _ => IssueWire.Problem((HttpStatusCode)status, "not_found");
        var read = await api.GetCapabilitiesAsync(http.Client.CaptureContext());
        Assert.Equal((false, TvCapabilities.Unsupported, false), (read.NotModified, read.Value!.State, read.Value.IsAvailable));
    }

    [Fact]
    public async Task AnAnswerForAProfileThatLeftIsNotGiven()
    {
        var (http, api) = Create();
        using var _ = http;
        http.Wire.Respond = _ => { http.Client.SetProfile("profile-2"); return IssueWire.Json("{}"); };
        await Assert.ThrowsAsync<OperationCanceledException>(() => api.GetCollectionsAsync());
    }

    [Fact]
    public async Task AFailureSaysWhatToDoAboutIt()
    {
        var (http, api) = Create();
        using var _ = http;
        async Task<Exception> Fail(int status, string type)
        {
            http.Wire.Respond = _ => IssueWire.Problem((HttpStatusCode)status, type);
            return await Assert.ThrowsAsync<ApiException>(() => api.GetCollectionsAsync());
        }
        Assert.True(TvProblems.IsDisabled(await Fail(409, "capability_disabled")));
        Assert.True(TvProblems.IsInvalidCursor(await Fail(400, "invalid_cursor")));
        Assert.True(TvProblems.IsSearchRefused(await Fail(422, "validation_failed")));
        Assert.True(TvProblems.IsNotFound(await Fail(404, "not_found")));
        Assert.True(TvProblems.IsTransient(await Fail(503, "unavailable")));
        Assert.True(TvProblems.IsTransient(await Fail(429, "rate_limited")));
        Assert.False(TvProblems.IsTransient(await Fail(409, "capability_disabled")));
        Assert.True(TvProblems.IsTransient(new HttpRequestException()));
        Assert.False(TvProblems.IsTransient(new OperationCanceledException()));
        Assert.True(TvProblems.IsRestartExhausted(new TvLineupStaleException()));
    }

    [Fact]
    public async Task GroupsAreReadToTheirEndAndACycleIsRefused()
    {
        static TvGroupList Page(IEnumerable<string> names, string? next)
            => new() { Items = new(names.Select(name => new TvGroup { Name = name, ChannelCount = 1 })), LineupRevision = "rev", Page = new() { HasMore = next != null, NextCursor = next } };
        var all = await TvGroups.LoadAsync((cursor, _) =>
        {
            var from = int.Parse(cursor ?? "0");
            var names = Enumerable.Range(from, Math.Min(1000, 2001 - from)).Select(n => $"Group {n}");
            return Task.FromResult(Page(names, from + 1000 < 2001 ? (from + 1000).ToString() : null));
        }, default);
        Assert.Equal("2001 Group 2000 rev", $"{all.Items.Count} {all.Items[^1].Name} {all.LineupRevision}");

        var reads = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => TvGroups.LoadAsync((_, _) =>
        {
            reads++;
            return Task.FromResult(Page([$"Group {reads}"], reads % 2 == 1 ? "first" : "second"));
        }, default));
        Assert.Equal(3, reads);
    }

    [Fact]
    public void AGroupIsKnownByItsNameAsTheServerReadsItAndFoundByAnyWords()
    {
        Assert.False(TvGroups.Same("Harbor", "HARBOR"));
        Assert.True(TvGroups.Same("North Harbor", "  North   Harbor "));
        Assert.False(TvGroups.Same("Harbor", null));
        Assert.Equal(TvGroups.Key("Caf\u00e9"), TvGroups.Key("Cafe\u0301"));
        string[] names = ["North Harbor", "South Harbor", "Meadow"];
        Assert.Equal(["North Harbor"], TvGroups.Matching(names, name => name, "harbor north"));
        Assert.Equal(2, TvGroups.Matching(names, name => name, "HARB").Count);
        Assert.Equal(3, TvGroups.Matching(names, name => name, "  ").Count);
        Assert.Empty(TvGroups.Matching(names, name => name, "quay"));

        // Two ways to write one list are one key, and case tells groups apart but not searches.
        Assert.Equal(new TvListFilter { Search = " Big  News" }.Key, new TvListFilter { Search = "big news" }.Key);
        Assert.NotEqual(new TvListFilter { Group = "News" }.Key, new TvListFilter { Group = "news" }.Key);
        Assert.NotEqual(new TvListFilter { Uncollected = true }.Key, TvListFilter.Everything.Key);
    }
}
