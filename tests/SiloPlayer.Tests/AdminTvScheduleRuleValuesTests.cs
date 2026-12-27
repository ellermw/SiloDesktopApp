using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Tests;

/// <summary>What the rule lines of a channel pick their values from: the rule's own libraries and kind of titles, and what an older server can say.</summary>
public sealed class AdminTvScheduleRuleValuesTests
{
    private const string Capabilities = "/api/v2/catalog/search/capabilities", Ratings = "/api/v2/capabilities/ratings", Values = "/api/v2/catalog/filters/search", Lists = "/api/v2/catalog/filters",
        People = "/api/v2/catalog/people";

    private static AdminTvScheduleServer Server(string capabilities)
    {
        var server = new AdminTvScheduleServer();
        void Answer(string path, string json) => server.Answers[path] = _ => AdminTvServer.Json(JsonNode.Parse(json)!.AsObject());
        Answer(Capabilities, capabilities);
        Answer(Ratings, """{"state":"available","sources":[{"source":"imdb"},{"source":"tmdb"}]}""");
        Answer(Values, """{"matches":["Drama"],"has_more":false,"values":[{"value":"Drama","count":12},{"value":"Docudrama","count":3}],"values_has_more":false}""");
        Answer(Lists, """{"original_languages":["en","ja"],"technical":{"audio_languages":["en"],"subtitle_languages":["en","sv"]}}""");
        Answer(People, """{"items":[{"id":"p1","name":"Ada Berg"},{"id":"p2","name":""}]}""");
        return server;
    }

    private const string Newest = """{"extended_query_rules":true,"show_title_rules":true,"keyword_rules":true,"facet_value_search":true,"people_media_scope":true}""";
    private static string LastOf(AdminTvScheduleServer server, string path) => server.Calls.Last(call => call.Op == path).Path;

    [Fact]
    public void ValuesComeFromTheRulesOwnLibrariesAndKind() => AdminTvScheduleBench.Run(async bench =>
    {
        Assert.Equal(["Drama", "Docudrama"], await bench.Api.FacetValuesAsync(bench.Owner, "genre", " dr ", [7, 2], "movie"));
        Assert.Equal("GET " + Values + "?source=query&facet=genre&q=dr&limit=50&type=movie&library_ids=2&library_ids=7", LastOf(bench.Server, Values));
        Assert.Equal(["en", "ja"], await bench.Api.LanguagesAsync(bench.Owner, "original_language", [2], "video"));
        Assert.Equal("GET " + Lists + "?source=query&type=video&library_ids=2&skip_technical=true", LastOf(bench.Server, Lists));
        Assert.Equal(["en", "sv"], await bench.Api.LanguagesAsync(bench.Owner, "subtitle_language", [], "video"));
        Assert.Equal("GET " + Lists + "?source=query&type=video", LastOf(bench.Server, Lists));
        Assert.Equal([("p1", "Ada Berg")], await bench.Api.PeopleAsync(bench.Owner, "ada"));
    }, Server(Newest));

    [Fact]
    public void TheSameQuestionIsAskedOnce() => AdminTvScheduleBench.Run(async bench =>
    {
        await bench.Api.FacetValuesAsync(bench.Owner, "genre", "", [2, 7], "video");
        await bench.Api.FacetValuesAsync(bench.Owner, "genre", "", [7, 2], "video");
        Assert.Equal(1, bench.Server.CountOf(Values));
        Assert.Equal(1, bench.Server.CountOf(Capabilities));
        bench.Time.Advance(TimeSpan.FromSeconds(61));
        await bench.Api.FacetValuesAsync(bench.Owner, "genre", "", [2, 7], "video");
        Assert.Equal(2, bench.Server.CountOf(Values));
    }, Server(Newest));

    [Fact]
    public void AnOlderServerIsNotAskedForWhatItRefuses() => AdminTvScheduleBench.Run(async bench =>
    {
        // Without words it has no answer, and it refuses a list of libraries.
        Assert.Empty(await bench.Api.FacetValuesAsync(bench.Owner, "genre", "", [2], "video"));
        Assert.Equal(0, bench.Server.CountOf(Values));
        Assert.Equal(["Drama"], await bench.Api.FacetValuesAsync(bench.Owner, "genre", "dr", [2], "video"));
        Assert.DoesNotContain("library_ids", LastOf(bench.Server, Values));
        await bench.Api.LanguagesAsync(bench.Owner, "audio_language", [2], "video");
        Assert.DoesNotContain("library_ids", LastOf(bench.Server, Lists));
        Assert.Empty(await bench.Api.PeopleAsync(bench.Owner, "ada"));
        Assert.Equal(0, bench.Server.CountOf(People));
    }, Server("{}"));

    [Fact]
    public void TheEditorOffersWhatTheServerTakes() => AdminTvScheduleBench.Run(async bench =>
    {
        var all = await bench.Api.RuleCapabilitiesAsync(bench.Owner);
        Assert.True(all is { ExtendedRules: true, ShowTitleRules: true, KeywordRules: true });
        Assert.Equal(["imdb", "tmdb"], all.ShownRatingSources.Order());
    }, Server(Newest));

    [Fact]
    public void WithoutAnAnswerNothingNewerIsOfferedAndLanguagesAreAskedForAgain()
    {
        var server = Server(Newest);
        server.Answers[Capabilities] = _ => AdminTvServer.Problem(500, "internal_error", "No.");
        server.Answers[Ratings] = _ => AdminTvServer.Problem(404, "not_found", "No.");
        AdminTvScheduleBench.Run(async bench =>
        {
            var none = await bench.Api.RuleCapabilitiesAsync(bench.Owner);
            Assert.True(none is { ExtendedRules: false, ShowTitleRules: false, KeywordRules: false, ShownRatingSources.Count: 0 });
            // The picker says that it failed, and asks once more when it opens.
            await Assert.ThrowsAsync<ApiException>(() => bench.Api.LanguagesAsync(bench.Owner, "audio_language", [], "video"));
            Assert.Equal(0, bench.Server.CountOf(Lists));
        }, server);
    }
}
