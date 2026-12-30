using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using Draft = SiloPlayer.Core.Services.Admin.AdminTvScheduleDraft;

namespace SiloPlayer.Tests;

/// <summary>A rule read into the page and written back (WebUI <c>channelRule.test.ts</c>, and the rule's cases of <c>builderRest.test.tsx</c>).</summary>
public sealed class AdminTvScheduleDraftTests
{
    /// <summary>A stored rule as the server answers it: sources and filter, whatever shape it was stored in.</summary>
    private static JsonObject Stored(string overrides = "{}")
    {
        var rule = JsonNode.Parse("""
            {"sources":{"library_collection_ids":["lc_1"],"series_ids":[],"match":"any"},
             "filter":{"media_scope":"video","library_ids":["3"],"match":"all","groups":[{"match":"all","rules":[
               {"field":"genre","op":"is","value":"Comedy"},{"field":"content_rating","op":"is_not","value":"R"}]}]},
             "selector":{},"ordering":"shuffle_shows","seed":41,"anchor_at":"2026-12-01T00:00:00.000Z"}
            """)!.AsObject();
        foreach (var (key, value) in JsonNode.Parse(overrides)!.AsObject()) rule[key] = value?.DeepClone();
        return rule;
    }

    private static AdminTvStoredRule Rule(string overrides = "{}") => AdminTvStoredRule.From(Stored(overrides))!;

    private static void Same(string expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual?.ToJsonString() ?? "null")), actual?.ToJsonString());

    private static QueryGroup Group(params QueryRule[] rules) => new() { Rules = [.. rules] };
    private static QueryRule Line(string field, string op, object? value) => new() { Field = field, Op = op, Value = value };
    private static Draft With(params QueryGroup[] groups) => new() { Filter = new() { MediaScope = "video", Groups = [.. groups] } };

    [Fact]
    public void AStoredRuleGoesBackAsItCameWithoutASeedUnlessReshuffled()
    {
        var stored = Rule();
        var draft = Draft.Of(stored);
        Assert.Equal([3], draft.Filter.LibraryIds);
        Same("""
            {"sources":{"library_collection_ids":["lc_1"]},
             "filter":{"media_scope":"video","library_ids":["3"],"match":"all","groups":[{"match":"all","rules":[
               {"field":"genre","op":"is","value":"Comedy"},{"field":"content_rating","op":"is_not","value":"R"}]}]},
             "ordering":"shuffle_shows","rotation":{"balance":"by_length","episodes_per_turn":1,"start":"first"}}
            """, draft.WriteBody(stored, 99));
        Assert.Equal(5, (draft with { Seed = 5 }).WriteBody(stored, 99)["seed"]!.GetValue<long>());
        Assert.False(draft.Changes(stored));
        Assert.True((draft with { Seed = 5 }).Changes(stored));
    }

    // Official #7156.
    [Fact]
    public void AvailableVersionsGoToTheServerOnlyWhenTheyLeaveSomethingOut()
    {
        var stored = Rule();
        var draft = Draft.Of(stored);
        Assert.Equal(Draft.AnyVersion, draft.Versions);
        Assert.Null(draft.WriteBody(stored, 99)["versions"]);
        var skipping = draft with { Versions = Draft.Skip4KOnly };
        Assert.True(skipping.Changes(stored));
        Assert.Equal("skip_4k_only", skipping.WriteBody(stored, 99)["versions"]!.GetValue<string>());
        Assert.Equal("skip_4k_only", skipping.PreviewBody(stored, 1, 0, false, null)["versions"]!.GetValue<string>());
        var only = Rule("""{"versions":"has_4k"}""");
        Assert.Equal(Draft.Has4K, Draft.Of(only).Versions);
        Assert.False(Draft.Of(only).Changes(only));
        Assert.Null((Draft.Of(only) with { Versions = Draft.AnyVersion }).WriteBody(only, 99)["versions"]);
        // It narrows what is chosen and chooses nothing itself.
        Assert.True((new Draft { Versions = Draft.Has4K }).SelectsNothing);
        // A value a newer server stores goes back as it came.
        Assert.Equal("eight_k", Draft.Of(Rule("""{"versions":"eight_k"}""")).WriteBody(null, 99)["versions"]!.GetValue<string>());
    }

    [Fact]
    public void ARuleInTheEarlierShapeBecomesSourcesAndFilterAndNeverASelector()
    {
        // An earlier selector can hold 50 genres, above the ordinary limit of 30 rules.
        var rules = string.Join(',', Enumerable.Range(0, 50).Select(at => $$"""{"field":"genre","op":"is","value":"Genre {{at}}"}"""));
        var groups = $$"""[{"match":"any","rules":[{{rules}}]}]""";
        var stored = Rule($$"""
            {"sources":{"library_collection_ids":["lc_9"],"series_ids":["series:x"],"match":"all"},
             "filter":{"media_scope":"video","library_ids":[],"match":"all","groups":{{groups}}},
             "selector":{"genres":["Genre 0"],"series_id":"series:x","library_collection_id":"lc_9"},"ordering":"oldest_first"}
            """);
        var body = Draft.Of(stored).WriteBody(stored, 99);
        Assert.False(body.ContainsKey("selector"));
        Same("""{"library_collection_ids":["lc_9"],"series_ids":["series:x"],"match":"all"}""", body["sources"]);
        Same(groups, body["filter"]!["groups"]);
        Assert.False(Draft.Of(stored).Changes(stored));
    }

    [Fact]
    public void HowSourcesCombineIsSaidOnlyWithSeveral()
    {
        var one = new Draft { SeriesIds = ["series:a"], MatchesAll = true };
        Same("""{"series_ids":["series:a"]}""", one.WriteBody(null, 1)["sources"]);
        Same("""{"series_ids":["series:a","series:b"],"match":"all"}""", (one with { SeriesIds = ["series:a", "series:b"] }).WriteBody(null, 1)["sources"]);
    }

    [Fact]
    public void ARuleKeepsTheKindsOfItsValuesAndWhatThisBuildDoesNotKnowOfIt()
    {
        var groups = """[{"match":"any","rules":[{"field":"year","op":"between","value":[1990,1999]},{"field":"hdr","op":"is","value":true},{"field":"rating_imdb","op":"gte","value":7.5,"later":"x"}]}]""";
        var stored = Rule($$$"""{"filter":{"media_scope":"movie","library_ids":[],"match":"any","groups":{{{groups}}}}}""");
        var draft = Draft.Of(stored);
        Same(groups, draft.WriteBody(stored, 1)["filter"]!["groups"]);
        // The editor writes numbers as its own type: the same number is no change.
        draft.Filter.Groups[0].Rules[2].Value = 7.5d;
        Assert.False(draft.Changes(stored));
        draft.Filter.Groups[0].Rules[2].Value = 8d;
        Assert.True(draft.Changes(stored));
    }

    [Fact]
    public void ACopyOfTheFilterIsTheEditorsOwn()
    {
        var stored = Rule();
        var draft = Draft.Of(stored);
        var copy = Draft.Copy(draft.Filter);
        copy.Groups[0].Rules[0].Value = "Drama";
        copy.LibraryIds.Add(4);
        copy.Groups.Add(Group(Line("genre", "is", "")));
        Assert.False(draft.Changes(stored));
        Assert.False(draft.SameFilter(draft with { Filter = copy }));
        Assert.False(Draft.Of(stored).Changes(stored));
    }

    [Fact]
    public void UnfinishedLinesAreLeftOutWithTheGroupThatLeavesEmpty()
    {
        var draft = With(Group(Line("genre", "is", "Comedy"), Line("genre", "is_not", "")), Group(Line("year", "between", new[] { "", "" })));
        Assert.Equal(2, draft.UnfinishedRules);
        Same("""[{"match":"all","rules":[{"field":"genre","op":"is","value":"Comedy"}]}]""", draft.WriteBody(null, 1)["filter"]!["groups"]);
    }

    [Fact]
    public void UnfinishedNumbersKeepTheirTextButNeverReachTheWire()
    {
        var invalid = QueryRuleValues.DraftNumber("1,2");
        var draft = With(Group(Line("year", "gte", QueryRuleValues.DraftNumber("")),
            Line("year", "between", new[] { QueryRuleValues.DraftNumber("1990"), invalid })));
        Assert.Equal("1,2", QueryRuleValues.Format(invalid));
        Assert.Equal(2, draft.UnfinishedRules);
        Assert.True(draft.SelectsNothing);
        Assert.Null(draft.CountBody()["filter"]!["groups"]);
        Assert.Null(draft.PreviewBody(null, 1, 0, false, null)["filter"]!["groups"]);
        Assert.Null(draft.WriteBody(null, 1)["filter"]!["groups"]);
    }

    [Fact]
    public void AnUnfinishedLineIsAnEditAndNothingToPlay()
    {
        var blank = With(Group(Line("genre", "is", "")));
        Assert.True(blank.SelectsNothing);
        Assert.True(blank.Changes(null));
        Assert.False(new Draft().Changes(null));
        // A library alone is something to play: the whole library.
        var library = Draft.Copy(blank.Filter);
        library.LibraryIds.Add(3);
        Assert.False((blank with { Filter = library }).SelectsNothing);
        Assert.False((blank with { SeriesIds = ["series:a"] }).SelectsNothing);
        Assert.Null(blank.WriteBody(null, 1)["filter"]!["groups"]);
    }

    [Fact]
    public void ThePreviewCarriesTheSeedItsSaveLeavesTheRuleWith()
    {
        var stored = Rule();
        var body = Draft.Of(stored).PreviewBody(stored, 99, 300, resaving: false, "7");
        Assert.Equal(41, body["seed"]!.GetValue<long>());
        Assert.Equal("2026-12-01T00:00:00.000Z", body["anchor_at"]!.GetValue<string>());
        Assert.Equal(300, body["guide_min_duration_seconds"]!.GetValue<int>());
        Assert.Equal("7", body["channel_id"]!.GetValue<string>());
        Assert.Equal(8, (Draft.Of(stored) with { Seed = 8 }).PreviewBody(stored, 99, 0, false, null)["seed"]!.GetValue<long>());
        // A first rule is previewed and saved with the seed the page drew.
        var first = new Draft { SeriesIds = ["series:a"] };
        var preview = first.PreviewBody(null, 99, 0, false, null);
        Assert.Equal(99, preview["seed"]!.GetValue<long>());
        Assert.False(preview.ContainsKey("anchor_at"));
        Assert.False(preview.ContainsKey("channel_id"));
        Assert.Equal(99, first.WriteBody(null, 99)["seed"]!.GetValue<long>());
    }

    [Fact]
    public void TheCountAsksForTheSameRuleWithoutASeed()
    {
        var body = Draft.Of(Rule()).CountBody();
        Assert.True(body["count_only"]!.GetValue<bool>());
        Assert.False(body.ContainsKey("seed"));
        Same("""{"library_collection_ids":["lc_1"]}""", body["sources"]);
    }

    [Fact]
    public void TheCollectionsOwnOrderNeedsOneManualOrSyncedCollectionAndNothingElse()
    {
        AdminTvSourceCollection[] known = [new("manual", "A", "manual"), new("list", "B", "mdblist"), new("smart", "C", "smart")];
        static Draft Playing(string[] collections, params string[] series) => new() { CollectionIds = collections, SeriesIds = series };
        Assert.True(Playing(["manual"]).AllowsCollectionOrder(known));
        Assert.True(Playing(["list"]).AllowsCollectionOrder(known));
        Assert.False(Playing(["smart"]).AllowsCollectionOrder(known));
        Assert.False(Playing(["manual", "list"]).AllowsCollectionOrder(known));
        Assert.False(Playing(["manual"], "series:a").AllowsCollectionOrder(known));
        // One that is gone cannot; while they are still read nobody knows.
        Assert.False(Playing(["gone"]).AllowsCollectionOrder(known));
        Assert.Null(Playing(["manual"]).AllowsCollectionOrder(null));
    }

    [Fact]
    public void OnlyFinishedGroupsCanChangeTheJoinOfAFixedShuffle()
    {
        var stored = Rule();
        var draft = Draft.Of(stored);
        draft.Filter.Match = "any";
        var second = Group(Line("genre", "is", ""));
        draft.Filter.Groups.Add(second);
        Assert.False(draft.Changes(stored));
        Assert.Null(draft.PreviewBody(stored, 1, 0, false, null)["rotation"]);
        second.Rules[0].Value = "Drama";
        Assert.True(draft.Changes(stored));
        draft.Filter.Groups.Remove(second);
        Assert.False(draft.Changes(stored));
        Assert.Null(draft.PreviewBody(stored, 1, 0, false, null)["rotation"]);
    }

    [Fact]
    public void ARuleThatRepeatsOneOrderStaysSoUntilSomethingIsChanged()
    {
        var stored = Rule();
        var draft = Draft.Of(stored);
        Assert.True(stored.RepeatsOneOrder);
        Assert.True(draft is { ByLength: true, EpisodesPerTurn: 1, StartsRandom: false });
        Assert.Null(draft.PreviewBody(stored, 1, 0, false, null)["rotation"]);
        var edited = draft with { EpisodesPerTurn = 2 };
        Assert.True(edited.Changes(stored));
        Same("""{"balance":"by_length","episodes_per_turn":2,"start":"first"}""", edited.PreviewBody(stored, 1, 0, false, null)["rotation"]);
        // Offered for saving as it stands, it is shown as that save makes it.
        Same(draft.WriteBody(stored, 1)["rotation"]!.ToJsonString(), draft.PreviewBody(stored, 1, 0, resaving: true, null)["rotation"]);
        // One with turns of its own is not such a rule, also where it leaves out what is the default.
        var turning = Rule("""{"rotation":{}}""");
        Assert.False(turning.RepeatsOneOrder);
        Assert.False(Draft.Of(turning).ByLength);
        Assert.NotNull(Draft.Of(turning).PreviewBody(turning, 1, 0, false, null)["rotation"]);
        Assert.False(Draft.Of(turning).Changes(turning));
    }

    [Fact]
    public void TurnsGoWithAShuffleOnlyAndAreKeptWhileAnotherOrderIsChosen()
    {
        var draft = Draft.Of(Rule()) with { EpisodesPerTurn = 3 };
        var dated = draft with { Ordering = Draft.OldestFirst };
        Assert.False(dated.WriteBody(null, 1).ContainsKey("rotation"));
        Same("{}", (draft with { Ordering = Draft.Shuffle }).WriteBody(null, 1)["rotation"]);
        Assert.True((dated with { Ordering = Draft.ShuffleShows }).SameAs(draft));
    }

    [Fact]
    public void TheSeasonsOfPickedShowsAloneAreSentAndNoneForMovies()
    {
        var draft = new Draft
        {
            SeriesIds = ["series:a"], SkipsSpecials = true, Mentions = "Christmas, , holiday,Christmas",
            Seasons = new Dictionary<string, IReadOnlyList<int>> { ["series:a"] = [2, 3], ["series:gone"] = [1] },
        };
        Same("""{"skip_specials":true,"mentions":["Christmas","holiday"],"seasons":[{"series_id":"series:a","seasons":[2,3]}]}""", draft.WriteBody(null, 1)["episodes"]);
        Assert.False((draft with { Filter = new() { MediaScope = "movie" } }).WriteBody(null, 1).ContainsKey("episodes"));
        Assert.False(new Draft { SeriesIds = ["series:a"] }.WriteBody(null, 1).ContainsKey("episodes"));
    }

    [Fact]
    public void AStoredPhraseWithACommaStaysWholeUntilTheWordsAreEdited()
    {
        var stored = Draft.Of(Rule("""{"episodes":{"mentions":["Ready, Set, Go","finale"]}}"""));
        Same("""["Ready, Set, Go","finale"]""", (stored with { EpisodesPerTurn = 3 }).WriteBody(null, 1)["episodes"]!["mentions"]);
        Same("""["Ready","finale"]""", (stored with { Mentions = "Ready, finale" }).WriteBody(null, 1)["episodes"]!["mentions"]);
    }

    [Fact]
    public void WordsAreSplitAtTheCommaOfEveryLanguage() =>
        Assert.Equal(["a b", "c", "d", "e"], Draft.WordList(" a b,c\u060C d\u3001e\uFF0C a b "));

    [Fact]
    public void TheOrderOfIdsAndSeasonsIsNoChange()
    {
        var stored = Rule("""
            {"sources":{"library_collection_ids":["b","a"],"series_ids":["2","1"],"match":"any"},"rotation":{"start":"first","balance":"equal","episodes_per_turn":1},
             "episodes":{"seasons":[{"series_id":"2","seasons":[3,1]},{"series_id":"1","seasons":[2]}]}}
            """);
        var draft = Draft.Of(stored);
        Assert.False((draft with { CollectionIds = ["a", "b"], SeriesIds = ["1", "2"] }).Changes(stored));
        var seasons = new Dictionary<string, IReadOnlyList<int>>(draft.Seasons.ToDictionary()) { ["2"] = [1, 3] };
        Assert.False((draft with { Seasons = seasons }).Changes(stored));
        seasons["2"] = [1];
        Assert.True((draft with { Seasons = seasons }).Changes(stored));
        Assert.True((draft with { MatchesAll = true }).Changes(stored));
    }

    [Theory]
    [InlineData(new[] { 5, 1, 2, 3, 7, 8 }, "1\u20133, 5, 7, 8")]
    [InlineData(new[] { 0 }, "0")]
    [InlineData(new int[0], "")]
    public void SeasonsAreSaidAsRanges(int[] seasons, string expected) => Assert.Equal(expected, Draft.SeasonRanges(seasons));

    [Fact]
    public void ASeedIsWithinWhatTheServerTakes()
    {
        var seeds = Enumerable.Range(0, 200).Select(_ => Draft.RandomSeed()).ToArray();
        Assert.All(seeds, seed => Assert.InRange(seed, 0, (1L << 53) - 1));
        Assert.True(seeds.Distinct().Count() > 190);
        Assert.Contains(seeds, seed => seed > 1L << 50);
    }

    [Theory]
    [InlineData("genre", "genre")]
    [InlineData("decade", "decade")]
    [InlineData("person", "actor")]
    [InlineData("studio", "studio")]
    public void AStartingPointHasTheLineItNeeds(string preset, string field)
    {
        var start = AdminTvSchedulePreset.Of(preset);
        Assert.Equal(AdminTvPresetFocus.Rule, start.Focus);
        var line = Assert.Single(Assert.Single(start.Rule.Filter.Groups).Rules);
        Assert.Equal((field, "is", ""), (line.Field, line.Op, line.Value));
        Assert.True(start.Rule.SelectsNothing);
        Assert.Equal(Draft.ShuffleShows, start.Rule.Ordering);
    }

    [Fact]
    public void AStartingPointSaysWhereToBegin()
    {
        Assert.Equal((AdminTvPresetFocus.Series, false), (AdminTvSchedulePreset.Of("series").Focus, AdminTvSchedulePreset.Of("series").ListsFirst));
        Assert.Equal((AdminTvPresetFocus.Collections, false), (AdminTvSchedulePreset.Of("collection").Focus, AdminTvSchedulePreset.Of("collection").ListsFirst));
        Assert.Equal((AdminTvPresetFocus.Collections, true), (AdminTvSchedulePreset.Of("list").Focus, AdminTvSchedulePreset.Of("list").ListsFirst));
        Assert.Equal(AdminTvPresetFocus.Libraries, AdminTvSchedulePreset.Of("library").Focus);
        Assert.Equal(AdminTvPresetFocus.Name, AdminTvSchedulePreset.Of("nonsense").Focus);
        foreach (var preset in new[] { "series", "collection", "list", "library", "nonsense", null }) Assert.True(AdminTvSchedulePreset.Of(preset).Rule.SameAs(new()));
    }

    [Fact]
    public void AReloadKeepsWhatWasChangedHereAndTakesTheRest()
    {
        var before = Rule();
        var after = Rule("""{"ordering":"added","seed":7,"filter":{"media_scope":"movie","library_ids":[],"match":"all","groups":[]},"episodes":{"skip_specials":true}}""");
        // Changed here: the picks alone. There: the rules, the order and the episodes.
        var carried = (Draft.Of(before) with { SeriesIds = ["series:a"] }).CarryOver(before, after);
        Assert.Equal(["Rules", "Playback order", "Shuffle order", "Episodes", "How often shows play"], carried.Updated);
        Assert.Equal(["Series"], carried.Kept);
        Assert.Empty(carried.Overwrites);
        Assert.Equal(["series:a"], carried.Draft.SeriesIds);
        Assert.Equal(("movie", Draft.RecentlyAdded, true), (carried.Draft.Scope, carried.Draft.Ordering, carried.Draft.SkipsSpecials));
        // Both changed the order: saving replaces the other's.
        var both = (Draft.Of(before) with { Ordering = Draft.NewestFirst }).CarryOver(before, after);
        Assert.Equal(["Playback order"], both.Kept);
        Assert.Equal(["Playback order"], both.Overwrites);
        Assert.Equal(Draft.NewestFirst, both.Draft.Ordering);
        // The same choice made on both sides is neither.
        var same = (Draft.Of(before) with { Ordering = Draft.RecentlyAdded }).CarryOver(before, after);
        Assert.DoesNotContain("Playback order", same.Updated.Concat(same.Kept));
        Assert.False(same.Draft.Changes(after));
    }

    [Fact]
    public void AReloadComparesEffectiveShuffleOrdersButWritesOnlyAnOverride()
    {
        var before = Rule();
        var after = Rule("""{"seed":90}""");
        var draft = Draft.Of(before);
        var remote = draft.CarryOver(before, after);
        Assert.Equal(["Shuffle order"], remote.Updated);
        Assert.Empty(remote.Overwrites);
        Assert.Null(remote.Draft.WriteBody(after, 1)["seed"]);
        Assert.Equal(90, remote.Draft.PreviewBody(after, 1, 0, false, null)["seed"]!.GetValue<long>());

        var both = (draft with { Seed = 80 }).CarryOver(before, after);
        Assert.Equal(["Shuffle order"], both.Kept);
        Assert.Equal(["Shuffle order"], both.Overwrites);
        Assert.Equal(80, both.Draft.WriteBody(after, 1)["seed"]!.GetValue<long>());

        var same = (draft with { Seed = 90 }).CarryOver(before, after);
        Assert.Empty(same.Updated.Concat(same.Kept).Concat(same.Overwrites));
        Assert.False(same.Draft.Changes(after));
        Assert.Null(same.Draft.WriteBody(after, 1)["seed"]);
    }

    [Fact]
    public void AReloadDistinguishesOneStoredPhraseFromTwoTypedWords()
    {
        var before = Rule("""{"episodes":{"mentions":["winter"]}}""");
        var after = Rule("""{"episodes":{"mentions":["Christmas, holiday"]}}""");
        var typed = Draft.Of(before) with { Mentions = "Christmas, holiday" };
        var carried = typed.CarryOver(before, after);
        Assert.Equal(["Episodes"], carried.Overwrites);
        Assert.True(carried.Draft.Changes(after));
        Same("""["Christmas","holiday"]""", carried.Draft.WriteBody(after, 1)["episodes"]!["mentions"]);
        var remote = Draft.Of(before).CarryOver(before, after);
        Assert.Equal(["Episodes"], remote.Updated);
        Assert.Equal(["Christmas, holiday"], remote.Draft.Words);
    }

    [Fact]
    public void ACollectionTheServerWouldRefuseIsNotUsable()
    {
        static bool Usable(string type, string? query) => AdminTvSourceCollection.IsUsable(type, query == null ? null : JsonDocument.Parse(query).RootElement);
        Assert.True(Usable("manual", null));
        Assert.True(Usable("mdblist", "null"));
        Assert.True(Usable("smart", null));
        Assert.True(Usable("smart", """{"media_scope":"movie","groups":[],"sort":{"field":"title"}}"""));
        Assert.True(Usable("smart", """{"media_scope":"video","groups":[]}"""));
        Assert.False(Usable("smart", """{"media_scope":"episode","groups":[]}"""));
        Assert.False(Usable("smart", """{"media_scope":"audiobook","groups":[]}"""));
        Assert.False(Usable("smart", """{"groups":[{"rules":[{"field":"genre"},{"field":"watched"}]}]}"""));
        Assert.False(Usable("smart", """{"groups":[],"sort":{"field":"date_viewed"}}"""));
    }

    [Fact]
    public void ARuleInTheEarlierShapeThatNamesASmartCollectionPlaysNothingUntilItIsSaved()
    {
        AdminTvSourceCollection[] known = [new("s", "Smart one", "smart"), new("m", "Manual one", "manual")];
        Assert.True(Rule("""{"selector":{"library_collection_id":"s"}}""").PlaysNothingUntilSaved(known));
        Assert.False(Rule("""{"selector":{"library_collection_id":"m"}}""").PlaysNothingUntilSaved(known));
        Assert.False(Rule("""{"selector":{"genres":["Drama"]}}""").PlaysNothingUntilSaved(known));
        Assert.False(Rule().PlaysNothingUntilSaved(known));
        // Not until the collections are known.
        Assert.False(Rule("""{"selector":{"library_collection_id":"s"}}""").PlaysNothingUntilSaved(null));
    }

    [Theory]
    [InlineData(" Movies ", true, true)]
    [InlineData("tvshows", true, false)]
    [InlineData("mixed", true, false)]
    [InlineData("audiobooks", false, false)]
    public void ALibraryIsOfferedForWhatItHolds(string type, bool video, bool movies)
    {
        var library = new AdminTvScheduleLibrary(1, "Library", type);
        Assert.Equal((video, movies), (library.IsVideo, library.IsMovies));
    }

    [Fact]
    public void TheSentenceHasAPlaceForEachControl()
    {
        static string Read(int libraries, bool named, bool rules) => string.Join(' ', AdminTvScheduleText.Sentence(libraries, named, rules)
            .Select(part => part.Place == AdminTvSentencePlace.Words ? part.Text : $"[{part.Place}]"));
        Assert.Equal("Play [Scope] from [Libraries]", Read(0, false, false));
        Assert.Equal("Play [Scope] from [Libraries] [LineBreak] that match [Match] of these:", Read(0, false, true));
        Assert.Equal("Play [Scope] from the [Libraries] library", Read(1, true, false));
        Assert.Equal("Play [Scope] from the [Libraries] libraries [LineBreak] that match [Match] of these:", Read(2, true, true));
        Assert.Equal("Play [Scope] from the [Libraries]", Read(2, false, false));
    }
}
