using System.Collections.ObjectModel;
using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;

namespace SiloPlayer.Tests;

/// <summary>Server-defined poster badges (official Silo Server #6447, web/src/lib/overlays/custom.ts).</summary>
public sealed class CustomCardOverlayTests
{
    private const string Key = "ui.custom_card_overlays";
    private static readonly string ImageA = new string('a', 64) + ".webp", ImageB = new string('b', 64) + ".webp", ImageC = new string('c', 64) + ".webp";
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    // ---- The stored setting ----

    [Fact]
    public void ReadsValidSparseChangesCapsThemAndPrunesStaleIds()
    {
        // The official custom.test.ts case.
        var items = new Dictionary<string, object>
        {
            ["custom:imdb-top-250"] = new { enabled = false, position = "bottom-right", accentColor = "#10b981", image = ImageA, valueImages = new { Top = ImageB, Bad = "nope.png" } },
            ["custom:bad_slug"] = new { enabled = true },
            ["custom:empty"] = new { accentColor = "not-hex", position = "top-right" },
        };
        for (var i = 0; i < 70; i++) items["custom:extra-" + i] = new { enabled = true };
        var parsed = CustomOverlayPreferences.Parse(JsonSerializer.SerializeToElement(new { version = 1, order = new[] { "custom:imdb-top-250", "not-custom" }, items }));

        Assert.Equal(["custom:imdb-top-250"], parsed.Order);
        Assert.Equal(64, parsed.Items.Count);
        Assert.DoesNotContain("custom:bad_slug", parsed.Items.Keys);
        Assert.DoesNotContain("custom:empty", parsed.Items.Keys);
        var change = parsed.Items["custom:imdb-top-250"];
        Assert.False(change.Enabled);
        Assert.Equal("bottom-right", change.Position);
        Assert.Equal("#10b981", change.AccentColor?.Value);
        Assert.Equal(ImageA, change.Image?.Value);
        Assert.Equal(new Dictionary<string, string> { ["Top"] = ImageB }, change.ValueImages);

        var pruned = parsed.Prune(new HashSet<string> { "custom:imdb-top-250" });
        Assert.Equal(["custom:imdb-top-250"], pruned.Items.Keys);
        Assert.Equal(["custom:imdb-top-250"], pruned.Order);
    }

    [Fact]
    public void ClearedMembersSurviveAReadAndAWrite()
    {
        const string stored = """{"version":1,"items":{"custom:a":{"accentColor":null,"image":null,"valueImages":{}}},"order":["custom:a"]}""";
        Assert.Equal(stored, CustomOverlayPreferences.Parse(Json(stored)).ToJson().ToJsonString());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"version":1}""")]
    [InlineData("""{"version":1,"items":{"custom:a":{"valueImages":{"x":"bad"}},"custom:b":7}}""")]
    public void AValueThatSaysNothingIsNoChange(string stored) => Assert.Empty(CustomOverlayPreferences.Parse(Json(stored)).Items);

    [Theory]
    [InlineData("custom:a", true)]
    [InlineData("custom:imdb-top-250", true)]
    [InlineData("custom:", false)]
    [InlineData("custom:-a", false)]
    [InlineData("custom:A", false)]
    [InlineData("custom:a_b", false)]
    [InlineData("resolution", false)]
    public void KnowsTheContractsIds(string id, bool valid) => Assert.Equal(valid, CustomCardOverlays.IsId(id));

    [Fact]
    public void AnIdHoldsAtMost48CharactersAfterItsPrefix()
    {
        Assert.True(CustomCardOverlays.IsId("custom:" + new string('a', 48)));
        Assert.False(CustomCardOverlays.IsId("custom:" + new string('a', 49)));
    }

    // ---- What a badge says ----

    private static CustomOverlayMatch? Match(CustomOverlayDefinition definition, CustomOverlayCardEntry entry) =>
        CustomCardOverlays.Match(definition, CustomCardOverlays.Resolve(definition, null), [new() { Id = "custom:other", Value = "no" }, entry]);

    [Theory]
    [InlineData("static", "Top 250", null, null, "Top 250", "Top 250")]
    [InlineData("static", "Top 250", "Best Picture", 4, "Best Picture", "Best Picture")]
    [InlineData("static", "Top 250", null, 4, "Top 250", "Top 250")]
    [InlineData("rank", "Top 250", null, 14, "Top 250 #14", "14")]
    [InlineData("rank", null, null, 14, "#14", "14")]
    [InlineData("rank", "Top 250", null, 0, "Top 250", "Top 250")]
    [InlineData("rank", "Top 250", null, null, "Top 250", "Top 250")]
    [InlineData("static", null, null, null, null, null)]
    [InlineData("static", "", "", null, null, null)]
    public void TextIsTheTitlesValueThenItsRankThenTheLabel(string mode, string? label, string? value, int? rank, string? text, string? key)
    {
        var match = Match(new() { Id = "custom:a", Name = "Name", LabelMode = mode, Label = label }, new() { Id = "custom:a", Value = value, Rank = rank });
        Assert.Equal(text, match?.Text);
        Assert.Equal(key, match?.Key);
        Assert.NotEqual(true, match?.ImageOnly);
    }

    [Fact]
    public void ATitleWithoutTheBadgeShowsNone()
    {
        var definition = new CustomOverlayDefinition { Id = "custom:a", Label = "A" };
        Assert.Null(Match(definition, new() { Id = "custom:b" }));
        Assert.Null(CustomCardOverlays.Match(definition, CustomCardOverlays.Resolve(definition, null), null));
    }

    [Fact]
    public void AStaticBadgeWithOnlyAPictureIsThePictureAndCarriesTheName()
    {
        var definition = new CustomOverlayDefinition { Id = "custom:a", Name = "Oscar winner", Image = ImageA };
        Assert.Equal(new CustomOverlayMatch("Oscar winner", "match", true), Match(definition, new() { Id = "custom:a" }));
        // A value of its own puts the picture beside the text instead.
        Assert.Equal(new CustomOverlayMatch("Best Picture", "Best Picture", false), Match(definition, new() { Id = "custom:a", Value = "Best Picture" }));
        definition.LabelMode = "rank";
        Assert.Equal(new CustomOverlayMatch("Oscar winner", "match", false), Match(definition, new() { Id = "custom:a" }));
        definition.LabelMode = "static";
        definition.ValueImages = new() { ["match"] = ImageB };
        Assert.Equal(new CustomOverlayMatch("Oscar winner", "match", false), Match(definition, new() { Id = "custom:a" }));
    }

    // ---- Order, inheritance and images ----

    [Fact]
    public void DrawsInTheProfilesOrderThenTheServers()
    {
        CustomOverlayDefinition Definition(string slug, int order, bool enabled = true) => new() { Id = "custom:" + slug, Label = slug, SortOrder = order, DefaultEnabled = enabled };
        var preferences = CustomOverlayPreferences.Parse(Json("""{"version":1,"order":["custom:d","custom:c"],"items":{"custom:off":{"enabled":true},"custom:b":{"enabled":false}}}"""));
        var shown = CustomCardOverlays.Shown([Definition("a", 30), Definition("b", 5), Definition("c", 20), Definition("d", 40), Definition("e", 10), Definition("off", 50, enabled: false)],
            preferences, new HashSet<string>());
        Assert.Equal(["d", "c", "e", "a", "off"], shown.Select(badge => badge.Definition.Label));
    }

    [Fact]
    public void AMissingMemberFollowsTheServerAndANullOneClears()
    {
        var definition = new CustomOverlayDefinition { Id = "custom:a", DefaultEnabled = true, DefaultPosition = "left-edge", DefaultAccent = "#f5c518", Image = ImageA, ValueImages = new() { ["1"] = ImageB } };
        Assert.Equal(new CustomOverlayConfig(true, "left-edge", "#f5c518", ImageA, definition.ValueImages), CustomCardOverlays.Resolve(definition, null));
        Assert.Equal(new CustomOverlayConfig(true, "left-edge", "#f5c518", ImageA, definition.ValueImages), CustomCardOverlays.Resolve(definition, new()));
        Assert.Equal(new CustomOverlayConfig(false, "bottom-left", null, null, null), CustomCardOverlays.Resolve(definition,
            new() { Enabled = false, Position = "bottom-left", AccentColor = new(null), Image = new(null), ValueImages = new Dictionary<string, string>() }));
    }

    [Fact]
    public void ADeletedImageIsLeftOutAndTheProfilesOwnGivesWayToTheServers()
    {
        var definition = new CustomOverlayDefinition { Id = "custom:a", Label = "A", DefaultEnabled = true, Image = ImageA, ValueImages = new() { ["1"] = ImageB, ["2"] = ImageC } };
        CustomOverlayConfig Shown(string items, params string[] listed) =>
            Assert.Single(CustomCardOverlays.Shown([definition], CustomOverlayPreferences.Parse(Json("{\"version\":1,\"items\":{\"custom:a\":" + items + "}}")), listed.ToHashSet())).Config;

        Assert.Equal(ImageA, Shown($$"""{"image":"{{ImageC}}"}""", ImageA, ImageB).Image);
        Assert.Equal(new Dictionary<string, string> { ["1"] = ImageB }, Shown("{}", ImageA, ImageB).ValueImages);
        Assert.Null(Shown("{}", ImageB).Image);
        Assert.Null(Shown("{}", ImageA).ValueImages);
        // The profile's own value images were all deleted: the server's stay replaced.
        Assert.Null(Shown("{\"valueImages\":{\"1\":\"" + ImageC + "\"}}", ImageA, ImageB).ValueImages);
    }

    // ---- Editing ----

    [Fact]
    public void AnEditStoresOnlyWhatChanged()
    {
        var definition = new CustomOverlayDefinition { Id = "custom:a", DefaultEnabled = true, DefaultPosition = "top-left", DefaultAccent = "#f5c518", Image = ImageA, ValueImages = new() { ["1"] = ImageB } };
        var preferences = CustomOverlayPreferences.Empty;
        void Edit(Func<OverlayItemConfig, OverlayItemConfig> change) =>
            preferences = CardOverlayService.EditCustomConfig(definition, preferences, change(CardOverlayService.EditableCustomConfig(definition, preferences)));
        string Stored() => preferences.ToJson()["items"]!.ToJsonString();

        Assert.Null(CardOverlayService.EditableCustomConfig(definition, preferences).AccentColor);
        Edit(config => config);
        Assert.Equal("{}", Stored());
        Edit(config => config with { Position = OverlayPosition.RightEdge });
        Assert.Equal("""{"custom:a":{"position":"right-edge"}}""", Stored());
        Edit(config => config with { Image = null });
        Assert.Equal("""{"custom:a":{"position":"right-edge","image":null}}""", Stored());
        Edit(config => config with { ValueImages = new Dictionary<string, string>() });
        Assert.Equal("""{"custom:a":{"position":"right-edge","image":null,"valueImages":{}}}""", Stored());
        Edit(config => config with { AccentColor = "#ffffff" });
        Edit(config => config with { AccentColor = null });
        Assert.DoesNotContain("accentColor", Stored());
        Edit(config => config with { Image = ImageC });
        Assert.Contains($"\"image\":\"{ImageC}\"", Stored());
    }

    [Fact]
    public void ValueImageKeysRoundTripWithoutTrimmingOrCountingSurrogatePairsTwice()
    {
        var emoji = string.Concat(Enumerable.Repeat("🎬", 64));
        var values = new Dictionary<string, string> { [emoji] = ImageA, ["  winner "] = ImageB, [emoji + "x"] = ImageC };
        var preferences = CustomOverlayPreferences.Empty.With("custom:a", new() { ValueImages = values });
        var parsed = CustomOverlayPreferences.Parse(Json(preferences.ToJson().ToJsonString()));
        var definition = new CustomOverlayDefinition { Id = "custom:a" };
        var config = CustomCardOverlays.Resolve(definition, parsed.Items[definition.Id]);
        Assert.Equal(2, config.ValueImages!.Count);
        foreach (var key in new[] { emoji, "  winner " })
        {
            var match = CustomCardOverlays.Match(definition, config, [new() { Id = definition.Id, Value = key }]);
            Assert.Equal(values[key], config.ValueImages[match!.Value.Key]);
        }
    }

    [Fact]
    public void TakingBackAnImageTheServerNeverSetLeavesNothingStored()
    {
        var definition = new CustomOverlayDefinition { Id = "custom:a", DefaultEnabled = true };
        var preferences = CustomOverlayPreferences.Empty;
        foreach (var image in new[] { ImageA, null })
            preferences = CardOverlayService.EditCustomConfig(definition, preferences, CardOverlayService.EditableCustomConfig(definition, preferences) with
            {
                Image = image, ValueImages = image is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["x"] = image },
            });
        Assert.Empty(preferences.Items);
    }

    // ---- Cards ----

    [Fact]
    public void CardsReadTheirEntriesAndARefreshNoticesOnlyAChange()
    {
        MediaItem Read(string entries) => JsonSerializer.Deserialize<MediaItem>("""{"content_id":"one","title":"One","custom_overlays":""" + entries + "}",
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;
        var first = Read("""[{"id":"custom:a","rank":3},{"id":"custom:b","value":"Best Picture"}]""");
        Assert.Equal([("custom:a", null, 3), ("custom:b", "Best Picture", null)], OverlayData.FromMediaItem(first).CustomOverlays!.Select(entry => (entry.Id, entry.Value, entry.Rank)));
        Assert.Null(OverlayData.FromMediaItem(Read("null")).CustomOverlays);

        var cards = new ObservableCollection<MediaItem> { first };
        MediaItemCollectionReconciler.Apply(cards, [Read("""[{"id":"custom:a","rank":3},{"id":"custom:b","value":"Best Picture"}]""")]);
        Assert.Same(first, cards[0]);
        MediaItemCollectionReconciler.Apply(cards, [Read("""[{"id":"custom:a","rank":2},{"id":"custom:b","value":"Best Picture"}]""")]);
        Assert.NotSame(first, cards[0]);
        Assert.Equal(2, cards[0].CustomOverlays![0].Rank);

        var malformed = Read("[null]");
        cards[0] = malformed;
        MediaItemCollectionReconciler.Apply(cards, [Read("[null]")]);
        Assert.Same(malformed, cards[0]);
        var valid = Read("""[{"id":"custom:a"}]""");
        MediaItemCollectionReconciler.Apply(cards, [valid]);
        Assert.Same(valid, cards[0]);
        MediaItemCollectionReconciler.Apply(cards, [malformed]);
        Assert.Same(malformed, cards[0]);
    }

    // ---- The service ----

    [Theory]
    [InlineData(37, 1, true, true)]
    [InlineData(38, 2, true, true)]
    [InlineData(38, 1, false, true)]
    [InlineData(38, 1, true, false)]
    public async Task AnOlderServerIsNeverAskedAndNeverWritten(int revision, int api, bool batched, bool custom)
    {
        using var wire = new Wire { Revision = revision, ApiVersion = api, Batched = batched, Custom = custom };
        var service = await wire.LoadAsync();
        Assert.False(service.SupportsCustomOverlays);
        Assert.Empty(service.CustomOverlays);
        Assert.Empty(service.CustomBadges);
        Assert.DoesNotContain(Key, wire.EffectiveQuery);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveCustomAsync(CustomOverlayPreferences.Empty.With("custom:a", new() { Enabled = false })));
        await service.RestoreServerDefaultsAsync();
        Assert.Empty(wire.Writes);
        Assert.DoesNotContain(wire.Deletes, path => path.EndsWith(Key));
    }

    [Fact]
    public async Task TheSettingComesWithTheOtherCardSettingsInOneRead()
    {
        using var wire = new Wire { Stored = """{"version":1,"items":{"custom:a":{"position":"bottom-right"},"custom:b":{"enabled":false}}}""" };
        var service = await wire.LoadAsync();
        Assert.Equal(1, wire.EffectiveReads);
        Assert.Contains("keys=" + Key, wire.EffectiveQuery);
        Assert.Contains("keys=ui.card_overlays_enabled", wire.EffectiveQuery);
        Assert.True(service.HasCustomOverride);
        var badge = Assert.Single(service.CustomBadges);
        Assert.Equal(("custom:a", OverlayPosition.BottomRight), (badge.Id, badge.Position));
        var shown = badge.Match([new() { Id = "custom:a", Rank = 7 }])!.Value;
        Assert.Equal(("Top #7", "7", "#f5c518"), (shown.Text, shown.Key, shown.Config.AccentColor));
        Assert.False(shown.Config.ShowIcon);
    }

    [Fact]
    public async Task AnUnlistedImageNeverReachesACard()
    {
        using var wire = new Wire { ListImage = false, Definitions = [new { id = "custom:p", name = "Picture", label_mode = "static", source = "items", default_enabled = true, default_position = "top-left", image = ImageA, sort_order = 1 }] };
        var service = await wire.LoadAsync();
        Assert.Null(Assert.Single(service.CustomBadges).Match([new() { Id = "custom:p" }]));
        wire.ListImage = true;
        await service.RefreshPreferencesAsync();
        var shown = Assert.Single(service.CustomBadges).Match([new() { Id = "custom:p" }])!.Value;
        // The picture is the whole badge, so it is drawn as a value image, at a place known before it is read.
        Assert.Equal(("Picture", null, ImageA), (shown.Text, shown.Config.Image, shown.Config.ValueImages![shown.Key]));
        Assert.Equal(3, service.ImageAspect(ImageA));
    }

    [Fact]
    public async Task SavingWritesTheSparseValueUnderItsOwnKeyOnly()
    {
        using var wire = new Wire { Stored = """{"version":1,"items":{"custom:gone":{"enabled":false}}}""" };
        var service = await wire.LoadAsync();
        var changed = 0;
        service.Changed += () => changed++;
        var next = service.CustomPreferences.With("custom:a", new() { Enabled = false });
        await service.SaveCustomAsync(next);
        var (path, body) = Assert.Single(wire.Writes);
        Assert.EndsWith("/settings/values/" + Key, path);
        // An override of a badge the server deleted goes with the next save.
        Assert.Equal("""{"value":{"version":1,"items":{"custom:a":{"enabled":false}}}}""", body);
        Assert.Equal(1, changed);
        Assert.Equal(["custom:b"], service.CustomBadges.Select(badge => badge.Id));
        // The same choices again are not written again.
        await service.SaveCustomAsync(next);
        Assert.Single(wire.Writes);
    }

    [Fact]
    public async Task RevertIsWrittenEvenIfThePreviousPutWasCancelledAfterCommit()
    {
        const string stored = """{"version":1,"items":{"custom:a":{"enabled":false}}}""";
        using var wire = new Wire { Stored = stored, HoldPut = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var service = await wire.LoadAsync();
        var original = service.CustomPreferences;
        using var cancellation = new CancellationTokenSource();
        var save = service.SaveCustomAsync(original.With("custom:a", new() { Enabled = true }), cancellation.Token);
        await wire.PutStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(stored, wire.Stored);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => save.WaitAsync(TimeSpan.FromSeconds(5)));
        wire.HoldPut = null;
        await service.SaveCustomAsync(original);
        Assert.Equal(2, wire.Writes.Count);
        Assert.Equal(stored, wire.Stored);
    }

    [Fact]
    public async Task ASaveOfBothSettingsKeepsBoth()
    {
        using var wire = new Wire();
        var service = await wire.LoadAsync();
        var builtIn = service.SaveAsync(service.GetDocument() with { Preset = "plate" });
        var custom = service.SaveCustomAsync(CustomOverlayPreferences.Empty.With("custom:a", new() { Position = "left-edge" }));
        await Task.WhenAll(builtIn, custom).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, wire.Writes.Count);
        Assert.Equal("plate", service.Preset);
        Assert.Equal(OverlayPosition.LeftEdge, service.CustomBadges.Single(badge => badge.Id == "custom:a").Position);
        Assert.DoesNotContain("custom:", wire.Writes.Single(write => write.Path.EndsWith("ui.card_overlays")).Body);
    }

    [Fact]
    public async Task ConfigurationReloadKeepsDefinitionsButAppliesFreshChoicesWhenConfigFails()
    {
        using var wire = new Wire { Stored = """{"version":1,"items":{"custom:b":{"enabled":false}}}""" };
        var service = await wire.LoadAsync();
        Assert.Equal("custom:a", Assert.Single(service.CustomBadges).Id);

        wire.FailConfig = true;
        wire.Stored = """{"version":1,"items":{"custom:a":{"enabled":false}}}""";
        await service.ReloadConfigurationAsync();
        Assert.Equal("custom:b", Assert.Single(service.CustomBadges).Id);
        Assert.False(service.CustomPreferences.Items["custom:a"].Enabled);
        Assert.False(service.CanEditCustomOverlays);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveCustomAsync(CustomOverlayPreferences.Empty));

        wire.Custom = false;
        await service.ReloadConfigurationAsync();
        Assert.Empty(service.CustomBadges);
        Assert.Empty(service.CustomOverlays);
        Assert.Empty(service.CustomPreferences.Items);
        Assert.False(service.HasCustomOverride);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfigurationReloadKeepsSavedChoicesButAppliesFreshDefinitionsWhenEffectiveSettingIsUnavailable(bool failEffective)
    {
        using var wire = new Wire();
        var service = await wire.LoadAsync();
        await service.SaveCustomAsync(service.CustomPreferences.With("custom:a", new() { Position = "bottom-right" }));

        wire.Definitions = [wire.Definitions![0]];
        wire.FailEffective = failEffective;
        wire.EffectiveItems = [];
        await service.ReloadConfigurationAsync();
        var badge = Assert.Single(service.CustomBadges);
        Assert.Equal(("custom:a", OverlayPosition.BottomRight), (badge.Id, badge.Position));
        Assert.Equal("bottom-right", service.CustomPreferences.Items["custom:a"].Position);
        Assert.True(service.CustomPreferencesAvailable);
        Assert.True(service.HasCustomOverride);
        Assert.False(service.CanEditCustomOverlays);

        wire.FailEffective = false;
        wire.EffectiveItems = null;
        await service.LoadForSettingsAsync();
        Assert.True(service.CanEditCustomOverlays);
    }

    [Fact]
    public async Task ChoicesThatCouldNotBeReadAreNotOverwritten()
    {
        using var wire = new Wire { FailEffective = true };
        var service = await wire.LoadAsync();
        Assert.True(service.SupportsCustomOverlays);
        Assert.False(service.CustomPreferencesAvailable);
        // The server's own badges still draw.
        Assert.Equal(2, service.CustomBadges.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveCustomAsync(CustomOverlayPreferences.Empty.With("custom:a", new() { Enabled = false })));
        Assert.Empty(wire.Writes);
    }

    [Fact]
    public async Task APartialEffectiveResponseDoesNotEnableReplacementWrites()
    {
        using var wire = new Wire { EffectiveItems = [new { key = "ui.card_overlays_enabled", value = true }] };
        var service = await wire.LoadAsync();
        Assert.True(service.GeneralPreferencesAvailable);
        Assert.False(service.CustomPreferencesAvailable);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveCustomAsync(service.CustomPreferences.With("custom:a", new() { Enabled = false })));
        Assert.Empty(wire.Writes);
    }

    [Theory]
    [InlineData("""[{"key":"ui.custom_card_overlays"}]""")]
    [InlineData("""[{"key":"ui.custom_card_overlays","value":[]}]""")]
    [InlineData("""[{"key":"ui.custom_card_overlays","value":{"version":2,"items":{}}}]""")]
    [InlineData("""[{"key":"ui.custom_card_overlays","value":{"version":"1"}}]""")]
    [InlineData("""[{"key":"ui.custom_card_overlays","value":null},{"key":"ui.custom_card_overlays","value":null}]""")]
    public async Task UnreadableOrAmbiguousPreferencesDoNotEnableReplacementWrites(string entries)
    {
        using var wire = new Wire { EffectiveItems = JsonSerializer.Deserialize<object[]>(entries) };
        var service = await wire.LoadAsync();
        Assert.False(service.CustomPreferencesAvailable);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveCustomAsync(service.CustomPreferences.With("custom:a", new() { Enabled = false })));
        Assert.Empty(wire.Writes);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"version":1,"items":{"custom:b":{"enabled":false}}}""")]
    [InlineData("""{"version":1,"items":{"custom:b":{}}}""")]
    [InlineData("""{"items":{}}""")]
    public async Task EmptyAndSupportedCustomPreferencesAreEditable(string value)
    {
        using var wire = new Wire { Stored = value };
        var service = await wire.LoadAsync();
        Assert.True(service.CustomPreferencesAvailable);
        await service.SaveCustomAsync(service.CustomPreferences.With("custom:a", new() { Enabled = false }));
        Assert.Single(wire.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingSaveCannotPruneAgainstUnavailableDefinitions(bool failConfig)
    {
        const string stored = """{"version":1,"items":{"custom:b":{"enabled":false}},"order":["custom:b"]}""";
        using var wire = new Wire { Stored = stored };
        var service = await wire.LoadAsync();
        var draft = service.CustomPreferences.With("custom:a", new() { Enabled = false });
        wire.FailConfig = failConfig;
        if (!failConfig) wire.Definitions = null;
        var reload = service.RefreshPreferencesAsync();
        var save = service.SaveCustomAsync(draft);
        await reload;
        Assert.True(service.CustomPreferencesAvailable);
        await Assert.ThrowsAsync<InvalidOperationException>(() => save);
        Assert.Empty(wire.Writes);
        Assert.Equal(stored, wire.Stored);
        wire.FailConfig = false;
        wire.Definitions = [];
        await service.LoadForSettingsAsync();
        Assert.True(service.CanEditCustomOverlays);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyASettingsVisitRetriesMissingCustomData(bool config)
    {
        using var wire = new Wire { FailConfig = config, FailEffective = !config, Stored = """{"version":1,"items":{"custom:b":{"enabled":false}}}""" };
        var service = await wire.LoadAsync();
        var reads = wire.EffectiveReads;
        wire.FailConfig = wire.FailEffective = false;
        await service.EnsureLoadedAsync();
        Assert.False(service.CanEditCustomOverlays);
        Assert.Equal(reads, wire.EffectiveReads);
        await service.LoadForSettingsAsync();
        Assert.True(service.CanEditCustomOverlays);
        Assert.Equal("custom:a", Assert.Single(service.CustomBadges).Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoringDefaultsSurvivesReconnectButStopsOnProfileChange(bool switchProfile)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wire = new Wire { HoldDelete = release };
        var service = await wire.LoadAsync();
        var restore = service.RestoreServerDefaultsAsync();
        await wire.DeleteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (switchProfile) wire.Client.SetProfile("second", "token");
        else Assert.True(wire.Client.TryInvalidateAccessContext(wire.Client.CaptureContext(), out _, transportCatchUp: true));
        release.SetResult();
        await restore.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(switchProfile ? 1 : 2, wire.Deletes.Count);
        Assert.EndsWith("/ui.card_overlays", wire.Deletes[0]);
        if (!switchProfile) Assert.EndsWith("/" + Key, wire.Deletes[1]);
        Assert.All(wire.DeleteQueries, query => Assert.Contains("profile_id=first", query));
        Assert.Equal(switchProfile ? 1 : 2, wire.EffectiveReads);
    }

    [Fact]
    public async Task ResetDrainsDispatchedWritesAndRetiresDraftsWaitingBehindIt()
    {
        var put = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wire = new Wire { HoldPut = put, HoldDelete = delete };
        var service = await wire.LoadAsync();
        var draft = service.CustomPreferences.With("custom:a", new() { Enabled = false });
        var save = service.SaveCustomAsync(draft);
        await wire.PutStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reset = service.RestoreServerDefaultsAsync();
        Assert.Empty(wire.Deletes);
        put.SetResult();
        await save.WaitAsync(TimeSpan.FromSeconds(5));
        await wire.DeleteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stale = service.SaveCustomAsync(draft);
        var builtIn = service.SaveAsync(service.GetDocument());
        delete.SetResult();
        await reset.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stale);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => builtIn);
        Assert.Single(wire.Writes);
        Assert.Equal(2, wire.Deletes.Count);
        Assert.Null(wire.Stored);
    }

    [Fact]
    public async Task RestoringDefaultsClearsBothSettingsEvenWhenOneWasNeverStored()
    {
        using var wire = new Wire { Stored = """{"version":1,"items":{"custom:a":{"enabled":false}}}""", MissingDelete = "ui.card_overlays" };
        var service = await wire.LoadAsync();
        wire.Stored = null;
        await service.RestoreServerDefaultsAsync();
        Assert.Equal(["ui.card_overlays", Key], wire.Deletes.Select(path => path[(path.LastIndexOf('/') + 1)..]));
        Assert.All(wire.DeleteQueries, query => Assert.Contains("profile_id=first", query));
        Assert.False(service.HasCustomOverride);
        Assert.Equal(["custom:a", "custom:b"], service.CustomBadges.Select(badge => badge.Id));
    }

    [Fact]
    public async Task AnotherProfileStartsWithoutTheBadgesAndAStaleSaveIsRefused()
    {
        using var wire = new Wire { Stored = """{"version":1,"items":{"custom:a":{"enabled":false}}}""" };
        var service = await wire.LoadAsync();
        service.Invalidate();
        Assert.False(service.SupportsCustomOverlays);
        Assert.Empty(service.CustomBadges);
        Assert.Empty(service.CustomPreferences.Items);
        await service.EnsureLoadedAsync();
        wire.Client.SetProfile("second", "token");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SaveCustomAsync(CustomOverlayPreferences.Empty));
        Assert.Empty(wire.Writes);
    }

    [Fact]
    public async Task ASaveThatRecoversTheManifestAlsoReadsTheServersBadges()
    {
        using var wire = new Wire { FailCapabilities = true };
        var service = await wire.LoadAsync();
        Assert.False(service.SupportsCustomOverlays);
        wire.FailCapabilities = false;
        await service.SaveAsync(service.GetDocument());
        Assert.True(service.SupportsCustomOverlays);
        Assert.Equal(2, service.CustomBadges.Count);
    }

    [Fact]
    public async Task AFailedWriteDoesNotLoseRecoveredCustomDiscovery()
    {
        using var wire = new Wire { FailCapabilities = true, FailPut = true };
        var service = await wire.LoadAsync();
        wire.FailCapabilities = false;
        await Assert.ThrowsAsync<ApiException>(() => service.SaveAsync(service.GetDocument()));
        Assert.True(service.CanEditCustomOverlays);
        Assert.Equal(2, service.CustomBadges.Count);
    }

    private sealed class Wire : HttpMessageHandler
    {
        public int Revision = 38, ApiVersion = 1, EffectiveReads;
        public bool Batched = true, Custom = true, ListImage = true, FailEffective, FailCapabilities, FailConfig, FailPut;
        public string? Stored, MissingDelete;
        public string EffectiveQuery = "", Document = "null";
        public readonly List<(string Path, string Body)> Writes = [];
        public readonly List<string> Deletes = [];
        public readonly List<string> DeleteQueries = [];
        public readonly TaskCompletionSource PutStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource DeleteStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? HoldPut, HoldDelete;
        public object[]? EffectiveItems;
        public object[]? Definitions =
        [
            new { id = "custom:a", slug = "a", name = "A", label = "Top", label_mode = "rank", source = "collection", default_enabled = true, default_position = "top-left", default_accent = "#f5c518", sort_order = 1 },
            new { id = "custom:b", slug = "b", name = "B", label = "Award", label_mode = "static", source = "items", default_enabled = true, default_position = "left-edge", sort_order = 2 },
        ];
        public SiloApiClient Client { get; private set; } = null!;

        public async Task<CardOverlayService> LoadAsync()
        {
            Client = new SiloApiClient(new HttpClient(this, disposeHandler: false));
            Client.SetBaseUrl("https://fixture.invalid");
            Client.SetProfile("first", "token");
            var service = new CardOverlayService(new SettingsApi(Client));
            await service.EnsureLoadedAsync();
            return service;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Yield();
            var path = request.RequestUri!.AbsolutePath;
            object body = new { };
            if (request.Method == HttpMethod.Put)
            {
                var text = await request.Content!.ReadAsStringAsync(ct);
                Writes.Add((path, text));
                if (FailPut) return new(HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
                if (path.EndsWith("/ui.card_overlays")) Document = Json(text).GetProperty("value").GetRawText();
                if (path.EndsWith("/" + Key)) Stored = Json(text).GetProperty("value").GetRawText();
                PutStarted.TrySetResult();
                if (HoldPut is { } put) await put.Task.WaitAsync(ct);
            }
            else if (request.Method == HttpMethod.Delete)
            {
                Deletes.Add(path);
                DeleteQueries.Add(request.RequestUri.Query);
                DeleteStarted.TrySetResult();
                if (HoldDelete is { } delete) await delete.Task.WaitAsync(ct);
                if (MissingDelete is { } missing && path.EndsWith("/" + missing)) return new(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
                if (path.EndsWith("/" + Key)) Stored = null;
                if (path.EndsWith("/ui.card_overlays")) Document = "null";
                return new(HttpStatusCode.NoContent);
            }
            else if (path.EndsWith("/contract/capabilities"))
            {
                if (FailCapabilities) return new(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") };
                body = new { api_version = ApiVersion, manifest_revision = Revision, supports_batched_effective = Batched, supports_overlay_images = true, supports_custom_overlays = Custom };
            }
            else if (path.EndsWith("/overlay-config"))
            {
                if (FailConfig) return new(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") };
                body = new { enabled = true, images = ListImage ? new[] { new { @ref = ImageA, name = "A", width = 300, height = 100 } } : [], custom_overlays = Definitions };
            }
            else if (path.EndsWith("/values/ui.card_overlays"))
                body = new { key = "ui.card_overlays", value = Json(Document) };
            else if (path.EndsWith("/values/effective"))
            {
                (EffectiveQuery, EffectiveReads) = (request.RequestUri.Query, EffectiveReads + 1);
                if (FailEffective) return new(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") };
                body = new { items = EffectiveItems ?? (EffectiveQuery.Contains(Key) ? new object[] { new { key = Key, value = Json(Stored ?? "null"), source = Stored is null ? "default" : "profile", scope = Stored is null ? null : "profile" } } : []) };
            }
            else throw new InvalidOperationException("Unexpected fixture route " + path);
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        }
    }
}
