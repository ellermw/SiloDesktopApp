using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services.Admin;
using Draft = SiloPlayer.Core.Services.Admin.AdminTvScheduleDraft;
using Server = SiloPlayer.Tests.AdminTvScheduleServer;

namespace SiloPlayer.Tests;

/// <summary>What a virtual channel plays and how, as its page edits it (WebUI <c>ChannelPlaysPanel</c>, <c>ChannelSourcesField</c>, <c>ChannelOrderField</c>).</summary>
public sealed class AdminTvScheduleControllerTests
{
    /// <summary>A rule that plays one manual collection, with turns of its own.</summary>
    private const string Stored = """
        {"sources":{"library_collection_ids":["lc_1"],"series_ids":[],"match":"any"},"filter":{"media_scope":"video","library_ids":[],"match":"all","groups":[]},
         "selector":{},"ordering":"shuffle_shows","rotation":{"balance":"equal","episodes_per_turn":1,"start":"first"},"seed":41,"anchor_at":"2026-12-01T00:00:00.000Z"}
        """;

    private static string With(string overrides)
    {
        var rule = JsonNode.Parse(Stored)!.AsObject();
        foreach (var (key, value) in JsonNode.Parse(overrides)!.AsObject()) if (value == null) rule.Remove(key); else rule[key] = value.DeepClone();
        return rule.ToJsonString();
    }

    private static string Shows(params string[] ids) => $$"""{"library_collection_ids":[],"series_ids":[{{string.Join(',', ids.Select(id => $"\"{id}\""))}}],"match":"any"}""";

    private static void Run(Func<AdminTvScheduleBench, Task> test, Server? server = null) => AdminTvScheduleBench.Run(test, server);
    private static Task Until(Func<bool> condition, string what) => AdminTvPage.UntilAsync(condition, what);

    private static AdminTvSourceHit Hit(AdminTvScheduleController section, string name) => section.Hits.Single(hit => hit.Name == name);

    private static async Task SearchAsync(AdminTvScheduleBench bench, string words)
    {
        bench.Section.SetSearch(words);
        bench.Time.Advance(TimeSpan.FromMilliseconds(250));
        await Until(() => !bench.Section.IsSearching, "the search");
    }

    // --- What the page saves ---------------------------------------------------------------------------------------------

    [Fact]
    public void AStoredRuleIsPreviewedAtOnceForItsChannel() => Run(async bench =>
    {
        var section = await bench.OpenAsync(Stored);
        Assert.Equal((false, false, false, false), (section.Dirty, section.SelectsNothing, section.OrderUnavailable, section.NeedsResave));
        var asked = Assert.Single(bench.Server.BodiesOf(Server.Preview));
        Assert.Equal(("7", 41L), (asked["channel_id"]!.GetValue<string>(), asked["seed"]!.GetValue<long>()));
        // The page's own field: short programs merge as the channel's guide merges them.
        section.SetGuideMin(300);
        await bench.PreviewAsync();
        Assert.Equal(300, bench.Server.BodiesOf(Server.Preview).Last()["guide_min_duration_seconds"]!.GetValue<int>());
        Assert.False(section.Dirty);
    });

    [Fact]
    public void ANewChannelStartsWithWhatItsPresetNeedsAndNothingToSave() => Run(async bench =>
    {
        var section = await bench.OpenAsync(preset: "genre");
        Assert.Equal((false, true, AdminTvPresetFocus.Rule), (section.Touched, section.SelectsNothing, section.StartsAt));
        Assert.Null(section.WriteBody());
        Assert.Equal(AdminTvPreviewState.Empty, section.Preview.State);
        Assert.Equal("1 incomplete rule is ignored until filled in.", section.UnfinishedNote);
        Assert.Equal("Add a rule to play every title that matches it.", section.RulesHelp);
        // The editor changes its own copy and hands it back.
        var filter = section.CopyFilter();
        filter.Groups[0].Rules[0].Value = "Comedy";
        Assert.False(section.Touched);
        section.SetFilter(filter);
        Assert.Equal((true, false, 0), (section.Touched, section.SelectsNothing, section.FilterRevision));
        Assert.Null(section.UnfinishedNote);
        Assert.Equal("Every title in your libraries that matches plays.", section.RulesHelp);
        await bench.PreviewAsync();
        // The order previewed is the order the first save stores.
        Assert.Equal(AdminTvScheduleBench.FirstSeed, bench.Server.BodiesOf(Server.Preview).Single()["seed"]!.GetValue<long>());
        Assert.Equal(AdminTvScheduleBench.FirstSeed, section.WriteBody()!["seed"]!.GetValue<long>());
        // Back to what it started with, which the editor has to load again.
        section.Discard();
        Assert.Equal((false, 1), (section.Touched, section.FilterRevision));
    });

    [Fact]
    public void ASaveMakesTheStoredRuleTheBaselineAndReadsThePreviewAgain() => Run(async bench =>
    {
        var section = await bench.OpenAsync(Stored);
        section.SetEpisodesPerTurn(3);
        Assert.True(section.Dirty);
        Assert.False(section.WriteBody()!.ContainsKey("seed"));
        await bench.PreviewAsync();
        var asked = bench.Server.CountOf(Server.Preview);
        var changes = bench.Changes;
        section.Adopt("7", JsonNode.Parse(With("""{"rotation":{"balance":"equal","episodes_per_turn":3,"start":"first"}}"""))!.AsObject(), airing: true);
        Assert.False(section.Dirty);
        Assert.Equal(changes + 1, bench.Changes);
        // The rule is the same, and what the channel goes on from is not.
        await Until(() => bench.Server.CountOf(Server.Preview) == asked + 1, "the preview after the save");
        // A channel created with its first rule keeps going under its id.
        var created = await bench.OpenAsync(preset: "series");
        created.Adopt("9", JsonNode.Parse(Stored)!.AsObject(), airing: false);
        await bench.PreviewAsync();
        Assert.Equal("9", bench.Server.BodiesOf(Server.Preview).Last()["channel_id"]!.GetValue<string>());
        Assert.False(created.Dirty);
        Assert.Equal(["lc_1"], created.Rule.CollectionIds);
    });

    [Fact]
    public void AReloadKeepsTheAdministratorsOwnEdits() => Run(async bench =>
    {
        var section = await bench.OpenAsync(Stored);
        section.SetSpecials(false);
        var latest = With("""{"filter":{"media_scope":"movie","library_ids":["1"],"match":"all","groups":[]},"ordering":"added","rotation":null}""");
        var carried = section.Rebase(JsonNode.Parse(latest)!.AsObject(), airing: false);
        Assert.Equal(["Rules", "Playback order"], carried.Updated);
        Assert.Equal(["Episodes"], carried.Kept);
        Assert.Empty(carried.Overwrites);
        Assert.Equal((true, Draft.RecentlyAdded, 1), (section.Rule.SkipsSpecials, section.Rule.Ordering, section.FilterRevision));
        // Movies alone have no episodes to leave out, so a save would change nothing.
        Assert.False(section.Dirty);
    });

    [Fact]
    public void AnEmptiedRuleOfAChannelSaysWhatIsMissingAndIsNotSent() => Run(async bench =>
    {
        var section = await bench.OpenAsync(Stored);
        section.Remove(section.Picked.Single());
        Assert.Equal((true, true, "Pick a show or library collection, or add a rule."), (section.Dirty, section.SelectsNothing, section.SourcesRefusal));
        Assert.Null(section.WriteBody());
        Assert.Equal(AdminTvPreviewState.Empty, section.Preview.State);
        // The server's own word on it comes first.
        section.ShowRefusals(new Dictionary<string, string> { ["sources.library_collection_ids"] = "That collection is gone." });
        Assert.Equal("That collection is gone.", section.SourcesRefusal);
        // A new channel may be created without a rule.
        Assert.Null((await bench.OpenAsync()).SourcesRefusal);
    });

    [Fact]
    public void ARefusalStandsAtItsPart() => Run(async bench =>
    {
        var section = await bench.OpenAsync(With("""{"filter":{"media_scope":"movie","library_ids":[],"match":"all","groups":[]}}"""));
        Assert.False(section.ShowsEpisodes);
        section.ShowRefusals(new Dictionary<string, string>
        {
            ["filter.groups[0].rules[1]"] = "Rule.", ["episodes.mentions[0]"] = "Words.", ["rotation.start"] = "Start.", ["versions"] = "Versions.",
        });
        Assert.Equal("Versions.", section.VersionsRefusal);
        Assert.Equal(("Rule.", "Words.", "Start.", null), (section.RulesRefusal, section.EpisodesRefusal, section.Order.Refusal, section.SourcesRefusal));
        // A refused part is shown also where it would not be asked for.
        Assert.True(section.ShowsEpisodes);
        section.ShowRefusals(new Dictionary<string, string> { ["ordering"] = "Order.", ["seed"] = "Seed." });
        Assert.Equal("Order.", section.Order.Refusal);
    });

    [Fact]
    public void WhileASaveRunsNothingIsEdited() => Run(async bench =>
    {
        var section = await bench.OpenAsync(Stored);
        section.SetBusy(true);
        section.SetEpisodesPerTurn(4);
        section.Pick(Hit(section, "New comedies"));
        section.Remove(section.Picked[0]);
        Assert.False(section.Dirty);
        section.SetBusy(false);
        section.SetEpisodesPerTurn(4);
        Assert.True(section.Dirty);
    });

    [Fact]
    public void AnEarlierRuleThatNamesASmartCollectionIsOfferedForSavingAsItStands()
    {
        var release = new TaskCompletionSource();
        var server = new Server();
        server.Held[Server.Collections] = release.Task;
        Run(async bench =>
        {
            var section = await bench.OpenAsync(With("""
                {"sources":{"library_collection_ids":["lc_4"],"series_ids":[],"match":"any"},"selector":{"library_collection_id":"lc_4"},"ordering":"shuffle","rotation":null}
                """), settle: false);
            await Until(() => section.Preview.State == AdminTvPreviewState.Shown, "the first preview");
            // Not until the collections are known: it repeats one order, and is shown so.
            Assert.False(section.Dirty);
            Assert.False(server.BodiesOf(Server.Preview).Single().ContainsKey("rotation"));
            Assert.Equal("This channel repeats one order until your next schedule change.", section.Order.ReshuffleStatus);
            server.Held.Clear();
            release.SetResult();
            await Until(() => section.NeedsResave, "the collections");
            Assert.True(section.Dirty);
            await bench.PreviewAsync();
            Assert.True(server.BodiesOf(Server.Preview).Last().ContainsKey("rotation"));
            Assert.Equal("The order changes each time through.", section.Order.ReshuffleStatus);
        }, server);
    }

    // --- What it is made from --------------------------------------------------------------------------------------------------

    [Fact]
    public void TheSearchListsShowsThenCollectionsAndTheUnusableLast() => Run(async bench =>
    {
        var section = await bench.OpenAsync(Stored);
        // Without words the collections alone, the picked one left out.
        Assert.Equal(["Best of the decade", "New comedies", "Popular films", "Unwatched films"], section.Hits.Select(hit => hit.Name));
        Assert.Equal(["Synced list \u00b7 MDBList", "Smart", "Synced list \u00b7 TMDB list", "Differs by viewer or holds single episodes"], section.Hits.Select(hit => hit.Note));
        Assert.Equal([true, true, true, false], section.Hits.Select(hit => hit.CanPick));
        section.SetSearch("  harbor");
        Assert.Equal((true, "Loading"), (section.IsSearching, section.SearchStatus));
        section.SetSearch(" harbor ");
        bench.Time.Advance(TimeSpan.FromMilliseconds(250));
        await Until(() => !section.IsSearching, "the shows");
        var asked = Assert.Single(bench.Server.BodiesOf(Server.Shows));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"source":"query","type":"series","q":"harbor","limit":8,"skip_total":true}"""), asked), asked.ToJsonString());
        Assert.Equal([("Quiet Harbor", "Show \u00b7 2019"), ("Harbor Lights", "Show")], section.Hits.Select(hit => (hit.Name, hit.Note)));
        Assert.Equal("", section.SearchStatus);
    });

    [Fact]
    public void APickEmptiesTheSearchAndIsListed() => Run(async bench =>
    {
        var section = await bench.OpenAsync();
        await SearchAsync(bench, "harbor");
        section.Pick(Hit(section, "Quiet Harbor"));
        Assert.Equal("", section.Typed);
        Assert.Equal(["series:a"], section.Rule.SeriesIds);
        Assert.Equal(new AdminTvPickedSource("series:a", true, "Quiet Harbor", "Show", "All seasons"), Assert.Single(section.Picked));
        // The name was in the answer: it is not asked for.
        Assert.Equal(0, bench.Server.CountOf(Server.Title));
        await SearchAsync(bench, "harbor");
        var again = Hit(section, "Quiet Harbor");
        Assert.Equal((true, false, "Added \u00b7 2019"), (again.IsPicked, again.CanPick, again.Note));
        Assert.Equal(1, bench.Server.CountOf(Server.Shows));
        section.Pick(again);
        Assert.Single(section.Rule.SeriesIds);
        section.SetSearch("staff");
        section.Pick(Hit(section, "Staff picks"));
        Assert.Equal(["Quiet Harbor", "Staff picks"], section.Picked.Select(source => source.Name));
        Assert.Equal("Optional: add a rule to play only some of what you picked.", section.RulesHelp);
    });

    [Fact]
    public void AnEmptyListSaysWhy()
    {
        var server = new Server();
        server.Answers[Server.Shows] = _ => AdminTvServer.Json(new() { ["items"] = new JsonArray() });
        Run(async bench =>
        {
            var section = await bench.OpenAsync();
            await SearchAsync(bench, "xyz");
            Assert.Equal("Keep typing the full name.", section.SearchStatus);
            await SearchAsync(bench, "xyzz");
            Assert.Equal("Nothing found; try the full name.", section.SearchStatus);
            server.Answers[Server.Shows] = _ => AdminTvServer.Problem(500, "internal", "Oops.");
            await SearchAsync(bench, "other");
            Assert.Equal("Search failed. Try again.", section.SearchStatus);
        }, server);
    }

    [Fact]
    public void OneRuleHoldsFiftyShows() => Run(async bench =>
    {
        var section = await bench.OpenAsync(With($$"""{"sources":{{Shows([.. Enumerable.Range(0, 50).Select(at => "s" + at)])}}}"""));
        await Until(() => section.Picked.All(source => source.Name.StartsWith("Show ", StringComparison.Ordinal)), "the names");
        // Each name is read once.
        Assert.Equal(50, bench.Server.CountOf(Server.Title));
        section.SetSearch("harbor");
        bench.Time.Advance(TimeSpan.FromSeconds(1));
        await AdminTvPage.RestAsync();
        Assert.Equal((0, "Maximum 50 series per channel"), (bench.Server.CountOf(Server.Shows), section.SearchStatus));
        // Another page's visit finds them there.
        var again = await bench.OpenAsync(With($$"""{"sources":{{Shows("s1")}}}"""));
        Assert.Equal("Show s1", again.Picked.Single().Name);
        Assert.Equal(50, bench.Server.CountOf(Server.Title));
    });

    [Fact]
    public void WhatCannotBeReadIsNamedByItsNumber()
    {
        var server = new Server();
        server.Answers[Server.Title] = _ => AdminTvServer.Problem(404, "not_found", "Gone.");
        server.Answers[Server.Collections] = _ => AdminTvServer.Problem(500, "internal", "Oops.");
        Run(async bench =>
        {
            var section = await bench.OpenAsync(With("""{"sources":{"library_collection_ids":["lc_9"],"series_ids":["s1"],"match":"all"},"ordering":"collection_order","rotation":null}"""), settle: false);
            await Until(() => section.CollectionsFailed && server.CountOf(Server.Title) == 1, "the failures");
            Assert.Equal([("Series s1", "Show"), ("Collection lc_9", "Library collection")], section.Picked.Select(source => (source.Name, source.Note)));
            // A show rules out collection order even when the collection type is unknown.
            Assert.Equal((true, "Collection order needs one manual or synced collection as the only pick."), (section.OrderUnavailable, section.Order.Refusal));
            section.Remove(section.Picked.Single(source => source.IsShow));
            Assert.Equal((false, null), (section.OrderUnavailable, section.Order.Refusal));
            section.Remove(section.Picked.Single());
            Assert.True(section.OrderUnavailable);
            section.Discard();
            section.Remove(section.Picked.Single(source => source.IsShow));
            server.Answers.Clear();
            await section.RetryCollectionsAsync();
            Assert.Equal((false, true), (section.CollectionsFailed, section.OrderUnavailable));
        }, server);
    }

    [Fact]
    public void AnyOrAllIsAskedWhereItSaysSomething() => Run(async bench =>
    {
        Assert.False((await bench.OpenAsync(Stored)).AsksMatch);
        // No title is in two shows.
        Assert.False((await bench.OpenAsync(With($$"""{"sources":{{Shows("a", "b")}}}"""))).AsksMatch);
        var section = await bench.OpenAsync(With("""{"sources":{"library_collection_ids":["lc_1"],"series_ids":["a","b"],"match":"all"}}"""));
        Assert.True(section.AsksMatch);
        // Shows alone that are still set to all play nothing: the choice stays, to be changed.
        section.Remove(section.Picked.Single(source => !source.IsShow));
        Assert.True(section.AsksMatch);
        section.SetMatchesAll(false);
        Assert.False(section.AsksMatch);
    });

    [Fact]
    public void TheSeasonsOfAShowAreReadWhenTheirMenuOpens() => Run(async bench =>
    {
        var section = await bench.OpenAsync(With($$$"""{"sources":{{{Shows("a")}}},"episodes":{"seasons":[{"series_id":"a","seasons":[7]}]}}"""));
        Assert.Equal(0, bench.Server.CountOf(Server.Seasons));
        Assert.Equal("Season 7", section.Picked.Single().Seasons);
        var reading = section.ReadSeasonsAsync("a");
        Assert.True(section.SeasonsOf("a").IsLoading);
        await reading;
        // One chosen and gone from the library since is still there to be unticked.
        Assert.Equal(["Specials", "Season 1", "Season 2", "Season 3", "Season 7"], section.SeasonsOf("a").Rows.Select(row => row.Name));
        foreach (var season in new[] { 2, 1, 3 }) section.SetSeason("a", season, true);
        Assert.Equal("Seasons 1\u20133, 7", section.Picked.Single().Seasons);
        section.SetAllSeasons("a");
        Assert.Equal(("All seasons", true), (section.SeasonsOf("a").Summary, section.SeasonsOf("a").IsAll));
        Assert.Null(section.WriteBody()!["episodes"]);
        section.SetSeason("a", 0, true);
        Assert.Equal("Specials", section.Picked.Single().Seasons);
        // With the show its seasons go.
        section.Remove(section.Picked.Single());
        Assert.Empty(section.Rule.Seasons);
    });

    [Fact]
    public void SeasonsThatCannotBeReadAreAskedForAgain()
    {
        var server = new Server();
        server.Answers[Server.Seasons] = _ => AdminTvServer.Problem(500, "internal", "Oops.");
        Run(async bench =>
        {
            var section = await bench.OpenAsync(With($$"""{"sources":{{Shows("a")}}}"""));
            Assert.Equal((false, false), (section.SeasonsOf("a").IsLoading, section.SeasonsOf("a").HasFailed));
            await section.ReadSeasonsAsync("a");
            Assert.True(section.SeasonsOf("a").HasFailed);
            server.Answers.Clear();
            await section.ReadSeasonsAsync("a");
            Assert.Equal((false, 4), (section.SeasonsOf("a").HasFailed, section.SeasonsOf("a").Rows.Count));
        }, server);
    }

    [Fact]
    public void TheLibraryPresetCanRetryWithoutLosingSelectedIds() => Run(async bench =>
    {
        bench.Server.Answers[Server.Libraries] = _ => AdminTvServer.Problem(500, "internal", "Oops.");
        var section = await bench.OpenAsync(preset: "library", settle: false);
        await Until(() => section.LibrariesFailed, "the failed library read");
        Assert.False(section.LibrariesLoading);
        Assert.False(section.Touched);
        var filter = section.CopyFilter();
        filter.LibraryIds.AddRange([1, 99]);
        section.SetFilter(filter);
        Assert.Empty(section.Libraries);
        Assert.Empty(section.GoneLibraries);
        Assert.Equal([1, 99], section.Rule.Filter.LibraryIds);

        bench.Server.Answers.Clear();
        var retry = section.RetryLibrariesAsync();
        Assert.True(section.LibrariesLoading);
        await retry;
        Assert.False(section.LibrariesFailed || section.LibrariesLoading);
        Assert.Equal(2, bench.Server.CountOf(Server.Libraries));
        Assert.Equal(["Films", "Shows"], section.Libraries.Select(library => library.Name));
        Assert.Equal([99], section.GoneLibraries);
        filter.LibraryIds.Remove(99);
        section.SetFilter(filter);
        Assert.True(section.PlaysMoviesOnly);
        Assert.Equal([1, 2], section.Libraries.Select(library => library.Id));
    });

    [Fact]
    public void ConfirmingLibrariesForAStoredRuleBypassesTheCacheAndFiltersPreviewAndSave() => Run(async bench =>
    {
        await bench.OpenAsync(Stored);
        bench.Server.LibraryList.RemoveAt(1);
        var section = await bench.OpenAsync(With("""{"filter":{"media_scope":"video","library_ids":["1","2"]}}"""));
        Assert.Equal(2, bench.Server.CountOf(Server.Libraries));
        Assert.Equal([2], section.GoneLibraries);
        Assert.Equal([1, 2], section.Rule.Filter.LibraryIds);
        Assert.False(section.Dirty);
        var sent = section.WriteBody()!["filter"]!["library_ids"];
        Assert.Equal("""["1"]""", sent!.ToJsonString());
        Assert.True(JsonNode.DeepEquals(sent, bench.Server.BodiesOf(Server.Preview).Last()["filter"]!["library_ids"]));
        Assert.True(JsonNode.DeepEquals(sent, bench.Server.BodiesOf(Server.Count).Last()["filter"]!["library_ids"]));
    });

    [Fact]
    public void AllGoneStaysEmptyUntilTheAdministratorPicksALibrary() => Run(async bench =>
    {
        var section = await bench.OpenAsync(With("""{"filter":{"media_scope":"video","library_ids":["87","99"]}}"""));
        Assert.True(section.AllLibrariesGone);
        Assert.Null(section.WriteBody());
        Assert.Empty(bench.Server.BodiesOf(Server.Preview));
        Assert.Empty(bench.Server.BodiesOf(Server.Count));
        section.SetMentions("Summer");
        Assert.True(section.Dirty);
        Assert.Null(section.WriteBody());
        var filter = section.CopyFilter();
        filter.LibraryIds.Add(1);
        section.SetFilter(filter);
        Assert.Equal([1], section.Rule.Filter.LibraryIds);
        Assert.Empty(section.GoneLibraries);
        Assert.Equal("""["1"]""", section.WriteBody()!["filter"]!["library_ids"]!.ToJsonString());
    });

    [Theory]
    [InlineData(Draft.Shuffle)]
    [InlineData(Draft.ShuffleShows)]
    public void FilteringDeletedLibrariesDoesNotEndAFixedShuffleUntilAnEdit(string ordering) => Run(async bench =>
    {
        var section = await bench.OpenAsync(With($$"""{"filter":{"library_ids":["1","99"]},"ordering":"{{ordering}}","rotation":null}"""));
        var first = Assert.Single(bench.Server.BodiesOf(Server.Preview));
        Assert.False(section.Dirty);
        Assert.Equal("""["1"]""", first["filter"]!["library_ids"]!.ToJsonString());
        Assert.False(first.ContainsKey("rotation"));

        section.SetVersions(Draft.Has4K);
        await bench.PreviewAsync();
        var edited = bench.Server.BodiesOf(Server.Preview).Last();
        Assert.True(edited.ContainsKey("rotation"));
        Assert.Equal("""["1"]""", edited["filter"]!["library_ids"]!.ToJsonString());
    });

    [Fact]
    public void DiscardAfterRebaseCannotUseAReadStartedBeforeTheRestoredSelection() => Run(async bench =>
    {
        var held = new TaskCompletionSource();
        bench.Server.Held[Server.Libraries] = held.Task;
        bench.Server.Answers[Server.Libraries] = _ => bench.Server.CountOf(Server.Libraries) == 1
            ? AdminMonitorKit.Json("""{"items":[{"id":"1"}]}""") : null;
        var section = await bench.OpenAsync(With("""{"filter":{"library_ids":["1"]}}"""), settle: false);
        await Until(() => bench.Server.CountOf(Server.Libraries) == 1, "the original library read");
        section.SetFilter(new QueryDefinition { MediaScope = "video" });
        section.Rebase(JsonNode.Parse(With("""{"filter":{"library_ids":["2"]}}"""))!.AsObject(), airing: false);
        Assert.Empty(section.Rule.Filter.LibraryIds);
        section.Discard();
        Assert.Equal([2], section.Rule.Filter.LibraryIds);
        Assert.Null(section.WriteBody());
        held.SetResult();
        await Until(() => !section.LibrariesLoading, "the restored rule's library read");
        Assert.Equal(2, bench.Server.CountOf(Server.Libraries));
        Assert.Empty(section.GoneLibraries);
        Assert.Equal("""["2"]""", section.WriteBody()!["filter"]!["library_ids"]!.ToJsonString());
    });

    [Theory]
    [InlineData("""{"items":[],"page":{"has_more":true}}""")]
    [InlineData("""{"items":[{"id":"1"}],"page":{"next_cursor":"next"}}""")]
    [InlineData("""{"items":[{"id":"1"}],"page":{"has_more":false,"next_cursor":"next"}}""")]
    public void IncompleteLibraryReadCannotClassifyIdsAndReloadChecksAgain(string response) => Run(async bench =>
    {
        const string chosen = """{"filter":{"media_scope":"video","library_ids":["1","99"]}}""";
        bench.Server.Answers[Server.Libraries] = _ => AdminMonitorKit.Json(response);
        var section = await bench.OpenAsync(With(chosen), settle: false);
        await Until(() => section.LibrariesFailed, "the incomplete library read");
        Assert.Empty(section.GoneLibraries);
        Assert.Equal("""["1","99"]""", section.WriteBody()!["filter"]!["library_ids"]!.ToJsonString());

        bench.Server.Answers.Clear();
        section.Rebase(JsonNode.Parse(With(chosen))!.AsObject(), airing: true);
        await Until(() => !section.LibrariesLoading, "the current library list");
        Assert.Equal([99], section.GoneLibraries);
        Assert.Equal("""["1"]""", section.WriteBody()!["filter"]!["library_ids"]!.ToJsonString());
    });

    [Fact]
    public void LibrariesThatHoldNoVideoAreOfferedOnlyWhereTheRuleNamesThem() => Run(async bench =>
    {
        var section = await bench.OpenAsync(Stored);
        Assert.Equal(["Films", "Shows"], section.Libraries.Select(library => library.Name));
        var filter = section.CopyFilter();
        filter.LibraryIds.AddRange([1, 3]);
        section.SetFilter(filter);
        Assert.Equal(["Films", "Shows", "Audiobooks"], section.Libraries.Select(library => library.Name));
        Assert.Contains(section.Sentence, part => part.Text == "libraries");
        // A library that holds nothing but movies makes a channel of movies.
        Assert.False(section.PlaysMoviesOnly);
        filter.LibraryIds.Remove(3);
        section.SetFilter(filter);
        Assert.Equal((true, false), (section.PlaysMoviesOnly, section.ShowsEpisodes));
    });

    [Fact]
    public void TheClosedPartSaysWhichEpisodesPlay() => Run(async bench =>
    {
        var section = await bench.OpenAsync(Stored);
        Assert.Equal("All episodes", section.EpisodesSummary);
        section.SetSpecials(false);
        section.SetMentions("Christmas, holiday");
        Assert.Equal("No specials \u00b7 Only mentioning Christmas, holiday", section.EpisodesSummary);
    });

    // --- How it plays ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void EachWayHasItsOwnSettings() => Run(async bench =>
    {
        var section = await bench.OpenAsync(With("""{"sources":{"library_collection_ids":["lc_1"],"series_ids":["a"],"match":"any"}}"""));
        var order = section.Order;
        Assert.Equal((AdminTvOrderChoice.ShuffleShows, true, true, false, "Reshuffle"), (order.Chosen, order.AsksTurns, order.AsksStart, order.AsksDirection, order.Reshuffle));
        Assert.Equal([AdminTvOrderChoice.ShuffleShows, AdminTvOrderChoice.Shuffle, AdminTvOrderChoice.Date, AdminTvOrderChoice.Added], order.Offered);
        Assert.Equal(("Movies share one turn, and longer episodes still get more airtime.", "Shows take turns, with movies mixed in."), (order.BalanceHelp, order.Help[AdminTvOrderChoice.ShuffleShows]));
        section.SetByLength(true);
        Assert.StartsWith("A show with 200 episodes", section.Order.BalanceHelp);
        section.Choose(AdminTvOrderChoice.Date);
        Assert.Equal((AdminTvOrderChoice.Date, true, null, Draft.OldestFirst), (section.Order.Chosen, section.Order.AsksDirection, section.Order.Reshuffle, section.Rule.Ordering));
        section.SetNewestFirst(true);
        section.Choose(AdminTvOrderChoice.Added);
        Assert.False(section.Order.HasSettings);
        // Coming back to the dates runs them the way they ran before.
        section.Choose(AdminTvOrderChoice.Date);
        Assert.Equal(Draft.NewestFirst, section.Rule.Ordering);
        section.Choose(AdminTvOrderChoice.Shuffle);
        Assert.Equal(("Reshuffle", "The order changes each time through."), (section.Order.Reshuffle, section.Order.ReshuffleStatus));
        section.Reshuffle();
        Assert.Equal("The preview shows the new order; save to use it.", section.Order.ReshuffleStatus);
        Assert.Equal(section.Rule.Seed, section.WriteBody()!["seed"]!.GetValue<long>());
        await bench.PreviewAsync();
        Assert.Equal(section.Rule.Seed, bench.Server.BodiesOf(Server.Preview).Last()["seed"]!.GetValue<long>());
    });

    [Fact]
    public void OneShowHasOnlyItsStartToSetAndNothingOnceItAired() => Run(async bench =>
    {
        var rule = With($$"""{"sources":{{Shows("a")}}}""");
        var section = await bench.OpenAsync(rule);
        Assert.Equal((false, true, null), (section.Order.AsksTurns, section.Order.AsksStart, section.Order.Reshuffle));
        Assert.Equal("After the last episode, the show starts over.", section.Order.Help[AdminTvOrderChoice.ShuffleShows]);
        section.SetStartsRandom(true);
        Assert.Equal(("Pick another starting episode", ""), (section.Order.Reshuffle, section.Order.ReshuffleStatus));
        section.Reshuffle();
        Assert.Equal("The preview shows the new order; save to use it.", section.Order.ReshuffleStatus);
        // Under the other shuffle the button is the usual one.
        section.Choose(AdminTvOrderChoice.Shuffle);
        Assert.Equal("Reshuffle", section.Order.Reshuffle);
        section = await bench.OpenAsync(rule, airing: true);
        Assert.False(section.Order.HasSettings);
        // Another show in its place has not aired here.
        section.Remove(section.Picked.Single());
        await SearchAsync(bench, "harbor");
        section.Pick(Hit(section, "Harbor Lights"));
        Assert.True(section.Order.AsksStart);
    });

    [Fact]
    public void WithMoviesAloneNoShowsTakeTurns() => Run(async bench =>
    {
        var section = await bench.OpenAsync(With("""{"filter":{"media_scope":"movie","library_ids":[],"match":"all","groups":[]}}"""));
        // A shuffle of shows is one of everything here, and the stored choice stays as it is.
        Assert.Equal((AdminTvOrderChoice.Shuffle, "Any movie can come next.", false), (section.Order.Chosen, section.Order.Help[AdminTvOrderChoice.Shuffle], section.Dirty));
        Assert.DoesNotContain(AdminTvOrderChoice.ShuffleShows, section.Order.Offered);
        // One manual collection alone: its own order is there.
        Assert.Contains(AdminTvOrderChoice.Collection, section.Order.Offered);
        section = await bench.OpenAsync(With("""{"filter":{"media_scope":"series","library_ids":[],"match":"all","groups":[]}}"""));
        Assert.Equal(("Any episode can come next.", "Shows take turns.", "Longer episodes still get more airtime."),
            (section.Order.Help[AdminTvOrderChoice.Shuffle], section.Order.Help[AdminTvOrderChoice.ShuffleShows], section.Order.BalanceHelp));
    });

    [Fact]
    public void TheCollectionsOrderStaysAndSaysWhyOnceItIsNoLongerPossible() => Run(async bench =>
    {
        var section = await bench.OpenAsync(Stored);
        section.Choose(AdminTvOrderChoice.Collection);
        Assert.Equal((false, null), (section.OrderUnavailable, section.Order.Refusal));
        section.Pick(Hit(section, "New comedies"));
        Assert.Equal((true, "Collection order needs one manual or synced collection as the only pick."), (section.OrderUnavailable, section.Order.Refusal));
        Assert.Contains(AdminTvOrderChoice.Collection, section.Order.Offered);
        section.Choose(AdminTvOrderChoice.Added);
        Assert.DoesNotContain(AdminTvOrderChoice.Collection, section.Order.Offered);
    });

    [Fact]
    public void AnEarlierRuleKeepsItsOneOrderUntilSomethingIsChanged() => Run(async bench =>
    {
        var section = await bench.OpenAsync(With("""{"rotation":null}"""));
        Assert.Equal((false, "This channel repeats one order until your next schedule change.", "Two-part episodes play together after your next schedule change."),
            (section.Dirty, section.Order.ReshuffleStatus, section.Order.PerTurnHelp));
        section.SetEpisodesPerTurn(2);
        Assert.Equal(("The order changes each time through.", "Two-part episodes always play together."), (section.Order.ReshuffleStatus, section.Order.PerTurnHelp));
    });

    // --- The end, the clock and the words -----------------------------------------------------------------------------------------------

    [Fact]
    public void AfterTheSessionEndsNothingIsSaidOrAsked() => Run(async bench =>
    {
        var section = await bench.OpenAsync(Stored);
        section.SetSearch("harbor");
        section.SetEpisodesPerTurn(2);
        var (asked, changes) = (bench.Server.Calls.Count, bench.Changes);
        section.Dispose();
        bench.Time.Advance(TimeSpan.FromSeconds(5));
        section.SetSearch("other");
        section.SetEpisodesPerTurn(3);
        section.Adopt("7", null, false);
        await section.ReadSeasonsAsync("a");
        await section.RetryCollectionsAsync();
        await AdminTvPage.RestAsync();
        Assert.Equal((asked, changes), (bench.Server.Calls.Count, bench.Changes));
    });

    [Fact]
    public void ListsAreReadOnceForTwoVisitsSoonAfterEachOther() => Run(async bench =>
    {
        await bench.OpenAsync(Stored);
        // Everything is there before the page draws for the first time.
        var again = await bench.OpenAsync(Stored, settle: false);
        Assert.Equal((5, 2), (again.Collections!.Count, again.Libraries.Count));
        Assert.Equal((1, 1), (bench.Server.CountOf(Server.Collections), bench.Server.CountOf(Server.Libraries)));
        bench.Time.Advance(TimeSpan.FromSeconds(31));
        await bench.OpenAsync(Stored);
        Assert.Equal((2, 2), (bench.Server.CountOf(Server.Collections), bench.Server.CountOf(Server.Libraries)));
        Assert.Contains(bench.Server.Calls, call => call.Path == "GET /api/v2/admin/collections");
        Assert.Contains(bench.Server.Calls, call => call.Path == "GET /api/v2/libraries");
    });

    [Fact]
    public void TheEditorsOwnTypesReachTheServerAsTheRulesJson() => Run(async bench =>
    {
        var section = await bench.OpenAsync();
        section.SetFilter(new QueryDefinition
        {
            MediaScope = "movie", Match = "any", LibraryIds = [1],
            Groups = [new() { Match = "any", Rules = [new() { Field = "year", Op = "between", Value = new[] { 1990d, 1999d } }, new() { Field = "hdr", Op = "is", Value = true }] }],
        });
        await bench.PreviewAsync();
        var asked = bench.Server.BodiesOf(Server.Preview).Single()["filter"];
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"media_scope":"movie","library_ids":["1"],"match":"any","groups":[{"match":"any","rules":[{"field":"year","op":"between","value":[1990,1999]},{"field":"hdr","op":"is","value":true}]}]}
            """), JsonNode.Parse(asked!.ToJsonString())), asked.ToJsonString());
    });

    /// <summary>A key without a message would be shown as it is written.</summary>
    [Fact]
    public void EveryMessageTheSectionAsksForIsThere()
    {
        var files = Directory.EnumerateFiles(Path.Combine(TestRepository.Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(file) is var name && (name.StartsWith("AdminTvSchedule", StringComparison.Ordinal) || name.StartsWith("AdminTvPreviewLane", StringComparison.Ordinal))
                && name != "AdminTvScheduleText.cs").ToArray();
        Assert.NotEmpty(files);
        var keys = files.SelectMany(file => Regex.Matches(File.ReadAllText(file), "\"((?:builder|rule|warning|collections|common)\\.[A-Za-z.]+[A-Za-z])\"").Select(match => match.Groups[1].Value)).Distinct().ToArray();
        Assert.True(keys.Length > 60, keys.Length.ToString());
        Assert.All(keys, key => Assert.NotEqual(key, AdminTvScheduleText.T(key)));
    }

    [Fact]
    public void EveryFileOfTheSectionIsAnApprovedAdminSurface()
    {
        var approved = JsonNode.Parse(File.ReadAllText(Path.Combine(TestRepository.Root, "docs", "parity", "admin-monitor-surfaces.json")))!["sourceFiles"]!.AsArray().Select(file => file!.GetValue<string>()).ToHashSet();
        var files = Directory.EnumerateFiles(Path.Combine(TestRepository.Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(file) is var name && (name.StartsWith("AdminTvSchedule", StringComparison.Ordinal) || name.StartsWith("AdminTvPreviewLane", StringComparison.Ordinal))).ToArray();
        Assert.True(files.Length >= 9);
        Assert.All(files, file => Assert.Contains(Path.GetRelativePath(TestRepository.Root, file).Replace('\\', '/'), approved));
    }
}
