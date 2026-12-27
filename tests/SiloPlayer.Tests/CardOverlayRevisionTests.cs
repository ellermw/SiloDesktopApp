using System.Collections.ObjectModel;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;

namespace SiloPlayer.Tests;

public sealed class CardOverlayRevisionTests
{
    [Theory]
    [InlineData(33, 1, true, false)]
    [InlineData(34, 1, false, false)]
    [InlineData(34, 2, true, false)]
    [InlineData(34, 1, true, true)]
    [InlineData(35, 1, true, true)]
    public void EpisodeCountsAreGatedByTheManifest(int revision, int api, bool batched, bool expected)
    {
        Assert.Equal(expected, new SettingsContractCapabilities
        {
            Revision = revision, ApiVersion = api, SupportsBatchedEffective = batched,
        }.SupportsUnstartedEpisodeCounts);
    }

    [Fact]
    public async Task ConfigurationReloadKeepsImagesOnReadFailureUntilSupportIsWithdrawn()
    {
        var reference = new string('a', 64) + ".webp";
        using var wire = new OverlayWire(38, "{}") { Images = [new { @ref = reference, width = 120, height = 60 }] };
        var service = await wire.LoadAsync();
        Assert.Equal(reference, Assert.Single(service.Images).Ref);

        wire.FailConfig = true;
        wire.EffectiveSettings = [new { key = "ui.card_quick_actions_enabled", value = false }];
        await service.ReloadConfigurationAsync();
        Assert.Equal(reference, Assert.Single(service.Images).Ref);
        Assert.False(service.QuickActionsEnabled);

        wire.Revision = 24;
        await service.ReloadConfigurationAsync();
        Assert.False(service.SupportsImages);
        Assert.Empty(service.Images);
    }

    [Fact]
    public async Task ConfigurationReloadKeepsGeneralPreferencesOnEffectiveReadFailure()
    {
        using var wire = new OverlayWire(38, "{}");
        var service = await wire.LoadAsync();
        Assert.True(service.GeneralPreferencesAvailable);

        wire.BeforeEffectiveResponse = _ => throw new HttpRequestException("Effective settings unavailable");
        wire.OverlayEnabled = false;
        await service.ReloadConfigurationAsync();
        Assert.True(service.GeneralPreferencesAvailable);
        Assert.False(service.Enabled);
    }

    [Fact]
    public async Task FailedManifestRetriesWithoutProbingUnsupportedKeysOrLosingSameOwnerCounts()
    {
        const string key = "ui.card_unstarted_episode_counts";
        using var wire = new OverlayWire(34, "{}") { FailCapabilities = true, EffectiveSettings = [new { key, value = true }] };
        var service = await wire.LoadAsync();
        Assert.True(service.CountsReadFailed);
        Assert.False(service.SupportsUnstartedCounts);
        Assert.DoesNotContain(key, wire.EffectiveQuery);

        wire.FailCapabilities = false;
        await service.RefreshUnstartedCountsAsync();
        Assert.True(service.SupportsUnstartedCounts);
        Assert.True(service.UnstartedCounts);
        Assert.False(service.CountsReadFailed);

        wire.FailCapabilities = true;
        await service.RefreshPreferencesAsync();
        Assert.True(service.CountsReadFailed);
        Assert.True(service.UnstartedCounts);
        Assert.DoesNotContain(key, wire.EffectiveQuery);

        wire.FailCapabilities = false;
        wire.Revision = 33;
        await service.RefreshUnstartedCountsAsync();
        Assert.False(service.CountsReadFailed);
        Assert.False(service.SupportsUnstartedCounts);
        Assert.Null(service.UnstartedCounts);
        Assert.DoesNotContain(key, wire.EffectiveQuery);
    }

    [Fact]
    public async Task SettingsEventsDuringManifestRecoveryGetOneTrailingCountRead()
    {
        const string key = "ui.card_unstarted_episode_counts";
        using var wire = new OverlayWire(34, "{}") { FailCapabilities = true };
        var service = await wire.LoadAsync();
        wire.FailCapabilities = false;
        wire.EffectiveSettings = [new { key, value = false }];
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        wire.BeforeEffectiveResponse = async ct =>
        {
            reads++;
            entered.TrySetResult(true);
            await release.Task.WaitAsync(ct);
        };

        var recovery = service.RefreshUnstartedCountsAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        wire.EffectiveSettings = [new { key, value = true }];
        var queued = service.RefreshUnstartedCountsAsync();
        var latest = service.RefreshUnstartedCountsAsync();
        release.TrySetResult(true);
        await Task.WhenAll(recovery, queued, latest).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, reads);
        Assert.Equal("?keys=" + key, wire.EffectiveQuery);
        Assert.True(service.UnstartedCounts);
        Assert.False(service.CountsReadFailed);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "plate")]
    [InlineData(HttpStatusCode.NotFound, "band")]
    public async Task CountRecoveryPreservesDisabledBadgesAndOnlyDropsAMissingOverride(HttpStatusCode error, string expected)
    {
        using var wire = new OverlayWire(34, """{"version":2,"preset":"plate","items":{}}""")
        {
            FailCapabilities = true, OverlayEnabled = false,
            Defaults = """{"version":2,"preset":"band","items":{}}""",
        };
        var service = await wire.LoadAsync();
        Assert.False(service.Enabled);
        Assert.Equal("plate", service.Preset);

        wire.FailCapabilities = false;
        wire.FailConfig = true;
        wire.DocumentError = error;
        wire.EffectiveSettings = [new { key = "ui.card_unstarted_episode_counts", value = true }];
        await service.RefreshUnstartedCountsAsync();

        Assert.True(service.UnstartedCounts);
        Assert.False(service.Enabled);
        Assert.Null(service.GetPrefs());
        Assert.Equal(expected, service.Preset);
    }

    [Fact]
    public async Task CountRecoveryInheritsDefaultsWhenStoredProfileDocumentBecomesNull()
    {
        using var wire = new OverlayWire(34, """{"version":2,"preset":"plate","items":{}}""")
        {
            FailCapabilities = true,
            Defaults = """{"version":2,"preset":"band","items":{}}""",
        };
        var service = await wire.LoadAsync();
        Assert.Equal("plate", service.Preset);

        wire.FailCapabilities = false;
        wire.Document = "null";
        wire.EffectiveSettings = [new { key = "ui.card_unstarted_episode_counts", value = true }];
        await service.RefreshUnstartedCountsAsync();

        Assert.True(service.UnstartedCounts);
        Assert.Equal("band", service.Preset);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CountRecoveryUsesEffectiveProfileWhenStoredReadFails(bool hasCachedProfile)
    {
        using var wire = new OverlayWire(34, """{"version":2,"preset":"plate","items":{"resolution":{"enabled":true}}}""")
        {
            FailCapabilities = true, FailConfig = true,
            DocumentError = hasCachedProfile ? null : HttpStatusCode.InternalServerError,
        };
        var service = await wire.LoadAsync();
        Assert.Equal(hasCachedProfile ? "plate" : "classic", service.Preset);

        wire.FailCapabilities = wire.FailConfig = false;
        wire.Defaults = """{"version":2,"preset":"band","items":{"resolution":{"enabled":true}}}""";
        wire.DocumentError = HttpStatusCode.InternalServerError;
        wire.EffectiveSettings = [
            new { key = "ui.card_overlays", scope = "profile", source = "profile",
                value = new { version = 2, preset = "classic", items = new { resolution = new { enabled = false } } } },
            new { key = "ui.card_unstarted_episode_counts", value = true },
        ];
        await service.RefreshUnstartedCountsAsync();

        Assert.True(service.UnstartedCounts);
        Assert.True(service.HasProfileOverride);
        Assert.Equal("classic", service.Preset);
        Assert.False(service.GetDocument().Items["resolution"].Enabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CountRecoveryUsesRecoveredDefaultsWhenProfileReadFailsAndBatchConfirmsInheritance(bool initiallyMissing)
    {
        using var wire = new OverlayWire(34, """{"version":2,"preset":"plate","items":{}}""")
        {
            FailCapabilities = true, FailConfig = true,
            DocumentError = initiallyMissing ? HttpStatusCode.NotFound : null,
        };
        var service = await wire.LoadAsync();
        Assert.Equal(initiallyMissing ? "classic" : "plate", service.Preset);

        wire.FailCapabilities = wire.FailConfig = false;
        wire.Defaults = """{"version":2,"preset":"band","items":{"resolution":{"enabled":false}}}""";
        wire.DocumentError = HttpStatusCode.InternalServerError;
        wire.EffectiveSettings = [
            new { key = "ui.card_overlays", source = "default", value = (object?)null },
            new { key = "ui.card_unstarted_episode_counts", value = true },
        ];
        await service.RefreshUnstartedCountsAsync();

        Assert.True(service.UnstartedCounts);
        Assert.False(service.HasProfileOverride);
        Assert.Equal("band", service.Preset);
        Assert.False(service.GetDocument().Items["resolution"].Enabled);
    }

    [Fact]
    public async Task RejectedBadgeWriteStillNotifiesListenersOfRecoveredCounts()
    {
        using var wire = new OverlayWire(34, "{}") { FailCapabilities = true };
        var service = await wire.LoadAsync();
        var observed = new List<bool?>();
        service.Changed += () => observed.Add(service.UnstartedCounts);
        wire.FailCapabilities = false;
        wire.EffectiveSettings = [new { key = "ui.card_unstarted_episode_counts", value = true }];
        wire.RejectSave = true;
        var draft = service.GetDocument() with { Preset = "plate" };
        var error = await Assert.ThrowsAsync<ApiException>(() => service.SaveAsync(draft));

        Assert.Equal(400, error.StatusCode);
        Assert.True(Assert.Single(observed));
        Assert.False(service.CountsReadFailed);
        Assert.NotEqual(draft.Preset, service.Preset);
        Assert.Null(wire.Saved);
    }

    [Fact]
    public async Task OverlaySaveRecoversCountSupportAfterFailedDiscovery()
    {
        const string key = "ui.card_unstarted_episode_counts";
        using var wire = new OverlayWire(34, "{}") { FailCapabilities = true, EffectiveSettings = [new { key, value = true }] };
        var service = await wire.LoadAsync();
        wire.FailCapabilities = false;
        await service.SaveAsync(service.GetDocument());
        Assert.True(service.SupportsUnstartedCounts);
        Assert.True(service.UnstartedCounts);
        Assert.False(service.CountsReadFailed);
        Assert.Equal("?keys=" + key, wire.EffectiveQuery);
    }

    [Fact]
    public async Task UnstartedCountsRequireExplicitZeroAndSurviveOnlySameProfileReadFailures()
    {
        const string key = "ui.card_unstarted_episode_counts";
        var wire = new OverlayWire(33, "{}") { EffectiveSettings = [new { key, value = true }] };
        var service = await wire.LoadAsync();
        Assert.DoesNotContain(key, wire.EffectiveQuery);
        Assert.False(service.SupportsUnstartedCounts);
        Assert.Null(service.UnstartedCounts);
        wire.Revision = 34;
        wire.EffectiveSettings = [];
        await service.RefreshPreferencesAsync();
        Assert.True(service.SupportsUnstartedCounts && service.CountsReadFailed);
        Assert.Contains(key, wire.EffectiveQuery);
        Assert.Contains("ui.card_overlays_enabled", wire.EffectiveQuery);
        Assert.Null(service.UnstartedCounts);
        wire.EffectiveSettings = [new { key, value = true }];
        await service.RefreshUnstartedCountsAsync();
        Assert.Equal("?keys=" + key, wire.EffectiveQuery);
        Assert.True(service.UnstartedCounts);
        Assert.False(service.CountsReadFailed);
        var item = new MediaItem { Type = "series", UserState = new() { UnplayedCount = 8 } };
        Assert.False(service.ShowUnstartedCountsFor(item));
        Assert.Null(CardWatchStatus.AccessibleName(item.UserState, true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => MediaItemActionExecutor.ToggleWatchedAsync(item,
            _ => throw new InvalidOperationException()));
        Assert.Null(item.UserState.WatchedCount);
        item.UserState.WatchedCount = 0;
        Assert.Equal("8 episodes left", CardWatchStatus.AccessibleName(item.UserState, service.ShowUnstartedCountsFor(item)));
        item.Type = "season";
        Assert.True(service.ShowUnstartedCountsFor(item));
        item.Type = "movie";
        Assert.False(service.ShowUnstartedCountsFor(item));
        item.UserState.Played = true;
        Assert.Equal("Watched", CardWatchStatus.AccessibleName(item.UserState, true));
        wire.EffectiveSettings = [new { key, value = "false" }];
        await service.RefreshUnstartedCountsAsync();
        Assert.True(service.CountsReadFailed);
        Assert.True(service.UnstartedCounts);
        wire.Client.SetProfile("another-profile");
        Assert.Null(service.UnstartedCounts);
        await service.RefreshPreferencesAsync();
        Assert.True(service.CountsReadFailed);
        Assert.Null(service.UnstartedCounts);
        wire.EffectiveSettings = [new { key, value = false }];
        await service.RefreshUnstartedCountsAsync();
        Assert.False(service.UnstartedCounts);
        Assert.False(service.CountsReadFailed);
    }

    [Theory]
    [InlineData("plate")]
    [InlineData("band")]
    [InlineData("future-preset")]
    public async Task EditingKnownBadgePreservesNewPresetAndOpaqueServerFields(string preset)
    {
        var original = $$$$"""
        {"version":2,"preset":"{{{{preset}}}}","style":{"size":1.5,"background":"#12345680","future":7},
         "future_root":{"keep":true},"order":["future_badge","year"],"items":{
         "year":{"enabled":false,"position":"left-edge","image":"badge.webp","valueImages":{"2026":"value.webp"},"future":9},
         "future_badge":{"enabled":true,"position":"right-edge","image":"unknown.webp","future":11}}}
        """;
        using var wire = new OverlayWire(26, original);
        var service = await wire.LoadAsync();
        var prefs = service.GetDocument();
        Assert.Equal(preset, prefs.Preset);
        Assert.Equal("left-edge", CardOverlayService.FormatPosition(prefs.Items["year"].Position));
        prefs.Items["year"] = prefs.Items["year"] with { Enabled = true };
        await service.SaveAsync(prefs);
        using var saved = JsonDocument.Parse(wire.Saved!);
        using var source = JsonDocument.Parse(original);
        var root = saved.RootElement;
        Assert.Equal(preset, root.GetProperty("preset").GetString());
        Assert.Equal(source.RootElement.GetProperty("style").GetRawText(), root.GetProperty("style").GetRawText());
        Assert.True(root.GetProperty("future_root").GetProperty("keep").GetBoolean());
        var year = root.GetProperty("items").GetProperty("year");
        Assert.True(year.GetProperty("enabled").GetBoolean());
        Assert.Equal("left-edge", year.GetProperty("position").GetString());
        Assert.Equal("badge.webp", year.GetProperty("image").GetString());
        Assert.Equal("value.webp", year.GetProperty("valueImages").GetProperty("2026").GetString());
        Assert.Equal(9, year.GetProperty("future").GetInt32());
        Assert.Equal(source.RootElement.GetProperty("items").GetProperty("future_badge").GetRawText(),
            root.GetProperty("items").GetProperty("future_badge").GetRawText());
        Assert.Equal("future_badge", root.GetProperty("order")[0].GetString());
    }

    [Theory]
    [InlineData(24, "top-right", "top-right")]
    [InlineData(25, "top-right", "right-edge")]
    [InlineData(25, "left-edge", "left-edge")]
    [InlineData(25, "right-edge", "right-edge")]
    [InlineData(24, "left-edge", "top-left")]
    [InlineData(24, "right-edge", "top-right")]
    public async Task PositionSemanticsFollowTheAdvertisedManifest(int revision, string stored, string expected)
    {
        using var wire = new OverlayWire(revision, $$$$"""
            {"version":2,"preset":"classic","order":[],"items":{"year":{"enabled":true,"position":"{{{{stored}}}}"}}}
            """);
        var service = await wire.LoadAsync();
        Assert.Equal(expected, CardOverlayService.FormatPosition(service.GetDocument().Items["year"].Position));
        await service.SaveAsync(service.GetDocument());
        using var saved = JsonDocument.Parse(wire.Saved!);
        Assert.Equal(expected, saved.RootElement.GetProperty("items").GetProperty("year").GetProperty("position").GetString());
        Assert.Equal(revision >= 25 ? "left-edge" : "top-left",
            CardOverlayService.FormatPosition(service.GetDocument().Items["rating_imdb"].Position));
    }

    [Theory]
    [InlineData(12, false, false, false)]
    [InlineData(14, true, false, false)]
    [InlineData(25, true, true, false)]
    [InlineData(26, true, true, true)]
    public async Task SaveDoesNotInventBadgeIdsUnsupportedByServer(int revision, bool age, bool request, bool combined)
    {
        using var wire = new OverlayWire(revision, "{\"version\":2,\"preset\":\"classic\",\"items\":{}}");
        var service = await wire.LoadAsync();
        await service.SaveAsync(service.GetDocument());
        using var saved = JsonDocument.Parse(wire.Saved!);
        var items = saved.RootElement.GetProperty("items");
        Assert.Equal(age, items.TryGetProperty("advisory_age", out _));
        Assert.Equal(request, items.TryGetProperty("request_status", out _));
        Assert.Equal(combined, items.TryGetProperty("resolution_hdr_audio", out _));
        Assert.Equal(combined, service.GetOrderedDefinitions().Any(d => d.Id == "resolution_hdr_audio"));
    }

    [Fact]
    public async Task OlderManifestSavePreservesAlreadyStoredNewBadge()
    {
        using var wire = new OverlayWire(25, """
            {"version":2,"preset":"classic","items":{"resolution_hdr_audio":{"enabled":true,"position":"left-edge","image":"keep.webp"}}}
            """);
        var service = await wire.LoadAsync();
        await service.SaveAsync(service.GetDocument());
        using var saved = JsonDocument.Parse(wire.Saved!);
        var badge = saved.RootElement.GetProperty("items").GetProperty("resolution_hdr_audio");
        Assert.True(badge.GetProperty("enabled").GetBoolean());
        Assert.Equal("keep.webp", badge.GetProperty("image").GetString());
        Assert.Equal("left-edge", badge.GetProperty("position").GetString());
    }

    [Fact]
    public async Task OlderManifestDoesNotIntroduceNewPresetOrUnsupportedOrderEntry()
    {
        using var wire = new OverlayWire(24, "{\"version\":2,\"preset\":\"classic\",\"items\":{}}");
        var service = await wire.LoadAsync();
        var draft = service.GetDocument() with { Preset = "plate", Order = ["resolution_hdr_audio", "year"] };
        // A preset the manifest cannot store is reported, not replaced behind a successful save.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(draft));
        Assert.Contains("server manifest does not support", error.Message);
        Assert.Contains("plate", error.Message);
        Assert.Null(wire.Saved);
        Assert.Equal("classic", service.GetDocument().Preset);

        await service.SaveAsync(draft with { Preset = "classic" });
        using var saved = JsonDocument.Parse(wire.Saved!);
        Assert.Equal("classic", saved.RootElement.GetProperty("preset").GetString());
        Assert.Equal(new[] { "year" }, saved.RootElement.GetProperty("order").EnumerateArray().Select(id => id.GetString()));
        Assert.DoesNotContain("resolution_hdr_audio", saved.RootElement.GetProperty("items").EnumerateObject().Select(item => item.Name));
    }

    [Fact]
    public void UnsupportedStoredCombinedBadgeDoesNotHideStandaloneBadges()
    {
        var prefs = OverlayRegistry.DefaultPrefs;
        prefs["resolution_hdr_audio"] = new(true, OverlayPosition.TopLeft);
        Assert.False(OverlayRegistry.SuppressesStandaloneOverlays("audio", prefs, 25));
        Assert.False(OverlayRegistry.SuppressesStandaloneOverlays("resolution", prefs, 25));
    }

    [Theory]
    [InlineData("2160p", "DV HDR10", "Atmos", "4K DV Atmos")]
    [InlineData("4K", "Dolby Vision", "Atmos", "4K DV Atmos")]
    [InlineData(null, "dolby vision", null, "DV")]
    [InlineData("1080p", "HDR10+", "TrueHD", "1080p HDR10+ TrueHD")]
    [InlineData(null, null, "Atmos", "Atmos")]
    [InlineData(null, "HLG", null, "HDR")]
    [InlineData(null, null, null, null)]
    public void CombinedTechBadgeFormatsEveryAvailablePart(string? resolution, string? hdr, string? audio, string? expected)
    {
        var definition = Assert.Single(OverlayRegistry.All, d => d.Id == "resolution_hdr_audio");
        Assert.Equal(expected, definition.GetValue(new OverlayData { Resolution = resolution, Hdr = hdr, Audio = audio }));
    }

    [Theory]
    [InlineData("Dolby Vision")]
    [InlineData("dolby vision")]
    [InlineData("DV HDR10")]
    public void CombinedResolutionHdrBadgeRecognizesDolbyVision(string hdr)
    {
        var definition = Assert.Single(OverlayRegistry.All, d => d.Id == "resolution_hdr");
        Assert.Equal("4K DV", definition.GetValue(new OverlayData { Resolution = "4K", Hdr = hdr }));
    }

    [Theory]
    [InlineData("resolution", true)]
    [InlineData("hdr", true)]
    [InlineData("audio", true)]
    [InlineData("resolution_hdr", true)]
    [InlineData("year", false)]
    public void CombinedTechBadgeSuppressesRepeatedPartsWithoutChangingPreferences(string id, bool suppressed)
    {
        var prefs = OverlayRegistry.DefaultPrefs;
        prefs["resolution_hdr_audio"] = new(true, OverlayPosition.TopLeft);
        Assert.Equal(suppressed, OverlayRegistry.SuppressesStandaloneOverlays(id, prefs));
        prefs["resolution_hdr_audio"] = new(false, OverlayPosition.TopLeft);
        prefs["resolution_hdr"] = new(true, OverlayPosition.TopLeft);
        Assert.Equal(id is "resolution" or "hdr", OverlayRegistry.SuppressesStandaloneOverlays(id, prefs));
        Assert.True(prefs["resolution"].Enabled);
        Assert.True(prefs["audio"].Enabled);
    }

    [Theory]
    [InlineData(true, 0, 0, "Watched")]
    [InlineData(true, 2, 3, "Watched")]
    [InlineData(false, 1, 3, "3 episodes left")]
    [InlineData(false, 1, 1, "1 episode left")]
    [InlineData(false, 0, 5, null)]
    [InlineData(false, 1, 0, null)]
    [InlineData(false, -1, 2, null)]
    public void PosterWatchStatusUsesCatalogCountsAndPlayedTakesPrecedence(bool played, int watched, int left, string? expected)
    {
        var state = JsonSerializer.Deserialize<UserState>($$$$"""{"played":{{{{played.ToString().ToLowerInvariant()}}}},"watched_count":{{{{watched}}}},"unplayed_count":{{{{left}}}}}""",
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        Assert.Equal(expected, CardWatchStatus.AccessibleName(state));
        Assert.Null(CardWatchStatus.AccessibleName(null));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    public void CatalogCountChangesReplaceMountedCards(int watched, int remaining)
    {
        MediaItem Item(int count, int left) => JsonSerializer.Deserialize<MediaItem>($$$$"""
            {"content_id":"series","type":"series","user_state":{"played":false,"watched_count":{{{{count}}}},"unplayed_count":{{{{left}}}}}}
            """, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;
        var current = new ObservableCollection<MediaItem>([Item(1, 3)]);
        Assert.True(MediaItemCollectionReconciler.Apply(current, [Item(watched, remaining)]));
        Assert.False(MediaItemCollectionReconciler.Apply(current, [Item(watched, remaining)]));
    }

    [Fact]
    public void PinnedCatalogFixtureMapsUserDataCountsIntoCardState()
    {
        var json = File.ReadAllText(Path.Combine(TestRepository.Root,
            "tests", "SiloPlayer.Tests", "Fixtures", "BrowseV2", "get_catalog_item_ok.json"));
        var item = JsonSerializer.Deserialize<MediaItem>(json,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;
        Assert.Equal(1, item.UserState!.WatchedCount);
        Assert.Equal(0, item.UserState.UnplayedCount);
        Assert.True(item.UserState.IsFavorite);
        Assert.Equal("Watched", CardWatchStatus.AccessibleName(item.UserState));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserDataCountsDriveStatusReconciliationAndWatchedRollbackRegardlessOfPropertyOrder(bool userDataFirst)
    {
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(TestRepository.Root,
            "tests", "SiloPlayer.Tests", "Fixtures", "BrowseV2", "get_catalog_item_ok.json")))!.AsObject();
        root["type"] = "series";
        root["user_state"]!["played"] = false;
        root["user_data"]!["played"] = false;
        root["user_data"]!["unplayed_count"] = 3;
        var last = userDataFirst ? "user_state" : "user_data";
        var value = root[last];
        root.Remove(last);
        root[last] = value;
        MediaItem Read() => JsonSerializer.Deserialize<MediaItem>(root.ToJsonString(),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;
        var item = Read();
        Assert.Equal("3 episodes left", CardWatchStatus.AccessibleName(item.UserState));
        var current = new ObservableCollection<MediaItem>([item]);
        Assert.False(MediaItemCollectionReconciler.Apply(current, [Read()]));
        root["user_data"]!["unplayed_count"] = 2;
        Assert.True(MediaItemCollectionReconciler.Apply(current, [Read()]));

        await Assert.ThrowsAsync<InvalidOperationException>(() => MediaItemActionExecutor.ToggleWatchedAsync(item, _ =>
        {
            Assert.Equal(0, item.UserState!.WatchedCount);
            Assert.Equal(0, item.UserState.UnplayedCount);
            throw new InvalidOperationException("Rejected");
        }));
        Assert.Equal("3 episodes left", CardWatchStatus.AccessibleName(item.UserState));
    }

    [Theory]
    [InlineData(25)]
    [InlineData(26)]
    public async Task ProvisionalBadgeEnablementIsPersistedOrReportsUnsupportedManifest(int revision)
    {
        using var wire = new OverlayWire(revision, "{\"version\":2,\"preset\":\"classic\",\"items\":{}}")
            { FailCapabilities = true };
        var service = await wire.LoadAsync();
        Assert.True(service.OffersOverlay("resolution_hdr_audio"));
        var draft = service.GetDocument();
        draft.Items["resolution_hdr_audio"] = draft.Items["resolution_hdr_audio"] with { Enabled = true };
        wire.FailCapabilities = false;
        if (revision < 26)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(draft));
            Assert.Contains("server manifest does not support", error.Message);
            Assert.Contains("Resolution + HDR + Audio", error.Message);
            Assert.Null(wire.Saved);
            Assert.False(service.GetDocument().Items["resolution_hdr_audio"].Enabled);
            Assert.True(draft.Items["resolution_hdr_audio"].Enabled);
        }
        else
        {
            await service.SaveAsync(draft);
            using var saved = JsonDocument.Parse(wire.Saved!);
            Assert.True(saved.RootElement.GetProperty("items").GetProperty("resolution_hdr_audio").GetProperty("enabled").GetBoolean());
            Assert.True(service.GetDocument().Items["resolution_hdr_audio"].Enabled);
        }
    }

    [Theory]
    [InlineData("position")]
    [InlineData("accent")]
    [InlineData("icon")]
    [InlineData("image")]
    [InlineData("value-image")]
    public async Task ProvisionalBadgeEditsOtherThanEnablementAlsoReportUnsupportedManifest(string edit)
    {
        using var wire = new OverlayWire(25, "{\"version\":2,\"preset\":\"classic\",\"items\":{}}")
            { FailCapabilities = true };
        var service = await wire.LoadAsync();
        Assert.True(service.OffersOverlay("resolution_hdr_audio"));
        var draft = service.GetDocument();
        var stored = draft.Items["resolution_hdr_audio"];
        draft.Items["resolution_hdr_audio"] = edit switch
        {
            "position" => stored with { Position = OverlayPosition.BottomLeft },
            "accent" => stored with { AccentColor = "#123456" },
            "icon" => stored with { ShowIcon = true },
            "image" => stored with { Image = "badge.webp" },
            _ => stored with { ValueImages = new Dictionary<string, string> { ["2160p DV Atmos"] = "value.webp" } },
        };
        wire.FailCapabilities = false;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(draft));
        Assert.Contains("server manifest does not support", error.Message);
        Assert.Contains("Resolution + HDR + Audio", error.Message);
        Assert.Null(wire.Saved);
        Assert.Equal(stored, service.GetDocument().Items["resolution_hdr_audio"]);

        // The untouched badge still saves alongside an edit the manifest supports.
        var supported = service.GetDocument();
        supported.Items["year"] = supported.Items["year"] with { Enabled = true };
        await service.SaveAsync(supported);
        using var saved = JsonDocument.Parse(wire.Saved!);
        Assert.True(saved.RootElement.GetProperty("items").GetProperty("year").GetProperty("enabled").GetBoolean());
        Assert.False(saved.RootElement.GetProperty("items").TryGetProperty("resolution_hdr_audio", out _));
    }

    [Fact]
    public async Task FailedCapabilitiesDoNotDowngradeStoredPositionsOrHideBadges()
    {
        using var wire = new OverlayWire(26, """
        {"version":2,"preset":"classic","items":{"year":{"enabled":true,"position":"left-edge"},"request_status":{"enabled":true,"position":"right-edge"}}}
        """);
        wire.FailCapabilities = true;
        var service = await wire.LoadAsync();
        Assert.Equal(OverlayPosition.LeftEdge, service.GetDocument().Items["year"].Position);
        Assert.Contains(service.GetOrderedDefinitions(), d => d.Id == "request_status");
        await Assert.ThrowsAnyAsync<Exception>(() => service.SaveAsync(service.GetDocument()));
        Assert.Null(wire.Saved);
        wire.FailCapabilities = false;
        await service.SaveAsync(service.GetDocument());
        Assert.Contains("left-edge", wire.Saved);
    }

    [Theory]
    [InlineData("plate")]
    [InlineData("band")]
    public async Task SaveDuringPreferenceReloadWaitsForManifestAndGeneralPreferences(string preset)
    {
        using var wire = new OverlayWire(26, """
            {"version":2,"preset":"classic","items":{
              "year":{"enabled":true,"position":"left-edge"},
              "request_status":{"enabled":true,"position":"right-edge"},
              "resolution_hdr_audio":{"enabled":false,"position":"left-edge"}}}
            """);
        var service = await wire.LoadAsync();
        var draft = service.GetDocument() with { Preset = preset, Order = ["resolution_hdr_audio", "year"] };
        draft.Items["resolution_hdr_audio"] = draft.Items["resolution_hdr_audio"] with { Enabled = true };
        wire.EffectiveSettings = [
            new { key = "ui.card_overlays_enabled", value = false },
            new { key = "ui.card_quick_actions", value = "watched" },
        ];
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.BeforeCapabilities = async ct =>
        {
            entered.TrySetResult(true);
            await release.Task.WaitAsync(ct);
        };
        var reload = service.RefreshPreferencesAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var save = service.SaveAsync(draft);
        try
        {
            Assert.Null(wire.Saved);
            Assert.False(save.IsCompleted);
        }
        finally { release.TrySetResult(true); }
        await Task.WhenAll(reload, save).WaitAsync(TimeSpan.FromSeconds(5));

        using var saved = JsonDocument.Parse(wire.Saved!);
        Assert.Equal(preset, saved.RootElement.GetProperty("preset").GetString());
        Assert.Equal(new[] { "resolution_hdr_audio", "year" },
            saved.RootElement.GetProperty("order").EnumerateArray().Select(id => id.GetString()));
        var items = saved.RootElement.GetProperty("items");
        Assert.Equal("left-edge", items.GetProperty("year").GetProperty("position").GetString());
        Assert.Equal("right-edge", items.GetProperty("request_status").GetProperty("position").GetString());
        Assert.True(items.GetProperty("resolution_hdr_audio").GetProperty("enabled").GetBoolean());
        Assert.Equal(26, service.ManifestRevision);
        Assert.False(service.ProfileBadgesEnabled);
        Assert.Equal("watched", service.QuickActionMode);
        Assert.True(service.GeneralPreferencesAvailable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleLoadCannotPublishItsManifestAfterInvalidationOrContextChange(bool changeContext)
    {
        using var wire = new OverlayWire(26, """
            {"version":2,"preset":"classic","items":{"year":{"enabled":true,"position":"right-edge"}}}
            """);
        var service = await wire.LoadAsync();
        var draft = service.GetDocument();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.Revision = 24;
        wire.BeforeCapabilities = async ct =>
        {
            entered.TrySetResult(true);
            await release.Task.WaitAsync(ct);
        };
        service.Invalidate();
        var staleLoad = service.EnsureLoadedAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        service.Invalidate();
        if (changeContext) wire.Client.SetBaseUrl("https://other.fixture.invalid");
        wire.Revision = 26;
        wire.BeforeCapabilities = null;
        release.TrySetResult(true);
        await staleLoad.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(0, service.ManifestRevision);
        Assert.False(service.IsLoaded);
        Assert.False(service.OffersOverlay("resolution_hdr_audio"));

        await service.SaveAsync(draft);
        using var saved = JsonDocument.Parse(wire.Saved!);
        Assert.Equal(26, service.ManifestRevision);
        Assert.Equal("right-edge", saved.RootElement.GetProperty("items").GetProperty("year").GetProperty("position").GetString());
    }

    [Theory]
    [InlineData(25, false, false)]
    [InlineData(26, false, true)]
    [InlineData(26, true, true)]
    public async Task CombinedSuppressionFollowsAvailabilityWhenCapabilitiesFail(int revision, bool failCapabilities, bool offered)
    {
        using var wire = new OverlayWire(revision, """
            {"version":2,"preset":"classic","items":{"resolution_hdr_audio":{"enabled":true,"position":"top-left"}}}
            """) { FailCapabilities = failCapabilities };
        var service = await wire.LoadAsync();
        var prefs = service.GetDocument().Items;
        Assert.Equal(offered, service.OffersOverlay("resolution_hdr_audio"));
        foreach (var id in new[] { "resolution", "hdr", "audio", "resolution_hdr" })
            Assert.Equal(offered, service.SuppressesStandalone(id, prefs));
        Assert.False(service.SuppressesStandalone("video_codec", prefs));
        Assert.True(prefs["resolution"].Enabled);
        Assert.True(prefs["hdr"].Enabled);
        Assert.True(prefs["audio"].Enabled);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"future-shape\"")]
    [InlineData("42")]
    [InlineData("true")]
    [InlineData("null")]
    public async Task SaveReplacesNonObjectItemsWithTheEditedBadgeMap(string items)
    {
        using var wire = new OverlayWire(26, $$$$"""
            {"version":2,"preset":"classic","future_root":7,"items":{{{{items}}}},
             "year":{"enabled":false,"position":"top-left"}}
            """);
        var service = await wire.LoadAsync();
        var draft = service.GetDocument();
        Assert.False(draft.Items["year"].Enabled);
        draft.Items["year"] = new(true, OverlayPosition.LeftEdge, "#123456", false);
        await service.SaveAsync(draft);
        using var saved = JsonDocument.Parse(wire.Saved!);
        var year = saved.RootElement.GetProperty("items").GetProperty("year");
        Assert.True(year.GetProperty("enabled").GetBoolean());
        Assert.Equal("left-edge", year.GetProperty("position").GetString());
        Assert.Equal("#123456", year.GetProperty("accentColor").GetString());
        Assert.False(year.GetProperty("showIcon").GetBoolean());
        Assert.Equal(7, saved.RootElement.GetProperty("future_root").GetInt32());
        Assert.True(service.GetDocument().Items["year"].Enabled);
    }

    [Fact]
    public void UnwatchClearsSeriesCountsEvenWhenAlreadyUnwatched()
    {
        var item = new MediaItem { UserState = new() { Played = false, WatchedCount = 2, UnplayedCount = 5 } };
        Assert.True(MediaItemStateUpdater.SetWatched(item, false));
        Assert.Equal(0, item.UserState.WatchedCount);
        Assert.Equal(0, item.UserState.UnplayedCount);
    }

    [Fact]
    public async Task WatchedToggleClearsCountsAndRestoresThemOnRejectedWrite()
    {
        var item = new MediaItem { UserState = new() { Played = false, WatchedCount = 2, UnplayedCount = 5 } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => MediaItemActionExecutor.ToggleWatchedAsync(item, _ =>
        {
            Assert.Equal(0, item.UserState.WatchedCount);
            Assert.Equal(0, item.UserState.UnplayedCount);
            throw new InvalidOperationException("Rejected");
        }));
        Assert.False(item.UserState.Played);
        Assert.Equal(2, item.UserState.WatchedCount);
        Assert.Equal(5, item.UserState.UnplayedCount);
    }

    private sealed class OverlayWire(int revision, string document) : HttpMessageHandler
    {
        public string? Saved;
        public bool FailCapabilities;
        public bool OverlayEnabled = true, FailConfig, RejectSave;
        public string? Defaults;
        public string Document = document;
        public HttpStatusCode? DocumentError;
        public int Revision = revision;
        public Func<CancellationToken, Task>? BeforeCapabilities;
        public Func<CancellationToken, Task>? BeforeEffectiveResponse;
        public object[]? Images;
        public object[] EffectiveSettings = [];
        public string EffectiveQuery = "";
        public SiloApiClient Client { get; private set; } = null!;
        public async Task<CardOverlayService> LoadAsync()
        {
            Client = new SiloApiClient(new HttpClient(this, disposeHandler: false));
            Client.SetBaseUrl("https://fixture.invalid");
            var service = new CardOverlayService(new SettingsApi(Client));
            await service.EnsureLoadedAsync();
            return service;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            object body;
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Put)
            {
                if (RejectSave) return new(HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Saved = payload.RootElement.GetProperty("value").GetRawText();
                body = new { };
            }
            else if (path.EndsWith("/contract/capabilities"))
            {
                var capturedRevision = Revision;
                if (BeforeCapabilities is { } pause) await pause(ct);
                if (FailCapabilities)
                    return new(HttpStatusCode.InternalServerError) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                body = new { api_version = 1, manifest_revision = capturedRevision, supports_batched_effective = true, supports_overlay_images = Images != null };
            }
            else if (path.EndsWith("/overlay-config"))
            {
                if (FailConfig) return new(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") };
                body = new { enabled = OverlayEnabled, defaults = Defaults, images = Images };
            }
            else if (path.EndsWith("/values/ui.card_overlays"))
            {
                if (DocumentError is { } error) return new(error) { Content = new StringContent("{}") };
                body = new { key = "ui.card_overlays", value = JsonSerializer.Deserialize<JsonElement>(Document) };
            }
            else if (path.EndsWith("/values/effective"))
            {
                EffectiveQuery = request.RequestUri.Query;
                body = new { items = EffectiveSettings };
                if (BeforeEffectiveResponse is { } pause) await pause(ct);
            }
            else throw new InvalidOperationException("Unexpected fixture route " + path);
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        }
    }
}
