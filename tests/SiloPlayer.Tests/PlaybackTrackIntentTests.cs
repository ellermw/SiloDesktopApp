using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class PlaybackTrackIntentTests
{
    [Theory]
    [InlineData(55, "stored:41")]
    [InlineData(41, "stored:55")]
    public async Task ReusedPositionalTrackIdCannotReplaceADifferentStoredIdentity(long incomingId, string incomingSyncKey)
    {
        using var scope = new Fixture(); scope.Wire.DownloadedSubtitles = scope.Wire.IncludeStoredIds = true;
        await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var row = session.SubtitleUrls.Single(item => item.Index == 0);
        row.Id = 41; row.SyncKey = "stored:41"; row.TrackId = "file:42:subtitle:0";
        session.SelectedSubtitleTrackId = row.TrackId;
        scope.Manager.RecordLocalSubtitleSelection(0);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        Assert.False(scope.Manager.TryApplySubtitleTrack(session, new()
        {
            StoredSubtitleId = incomingId, SyncKey = incomingSyncKey, TrackId = row.TrackId,
            CombinedIndex = 0, Source = "downloaded", Delivery = "sidecar", Language = "deu", Url = "/other.srt",
        }));
        Assert.Equal(41, row.Id); Assert.Equal("stored:41", row.SyncKey);
        Assert.Equal("file:42:subtitle:0", session.SelectedSubtitleTrackId);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Theory]
    [InlineData(41L, null, null, "stored-55")]
    [InlineData(null, "stored-41", 55L, null)]
    public async Task ReusedTrackIdCannotBridgeUnprovenStoredIdentityFields(
        long? existingId, string? existingKey, long? incomingId, string? incomingKey)
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var row = session.SubtitleUrls.Single(item => item.Index == 0);
        row.Id = existingId; row.SyncKey = existingKey;
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        Assert.False(scope.Manager.TryApplySubtitleTrack(session, new()
        {
            StoredSubtitleId = incomingId, SyncKey = incomingKey, TrackId = row.TrackId!,
            CombinedIndex = row.Index, Source = "downloaded", Delivery = "sidecar", Url = "/other.srt",
        }));
        Assert.Equal(existingId, row.Id); Assert.Equal(existingKey, row.SyncKey);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task PartialSidecarAnnouncementPreservesCanonicalOptionalMetadata(string? omitted)
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var row = session.SubtitleUrls.Single(item => item.Index == 0);
        row.Id = 41; row.SyncKey = "stored-41"; row.Delivery = "sidecar";
        row.Url = "/captions.srt"; row.StreamIndex = 7; row.ContainerTrackId = "container-7";
        row.NativeSelectable = true; row.NativeTitle = row.Label = "English captions";
        row.Language = "eng"; row.Codec = "subrip";
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        for (var repeat = 0; repeat < 2; repeat++)
            Assert.True(scope.Manager.TryApplySubtitleTrack(session, new()
            {
                TrackId = row.TrackId!, CombinedIndex = row.Index, Source = "downloaded", Delivery = "sidecar",
                SyncKey = omitted, Url = omitted, Language = omitted, Codec = omitted, Label = omitted,
                ContainerTrackId = omitted,
            }));
        Assert.Same(row, session.SubtitleUrls.Single(item => item.Id == 41));
        Assert.Equal("stored-41", row.SyncKey); Assert.Equal("/captions.srt", row.Url);
        Assert.Equal("eng", row.Language); Assert.Equal("subrip", row.Codec);
        Assert.Equal("English captions", row.Label); Assert.Equal("English captions", row.NativeTitle);
        Assert.Equal(7, row.StreamIndex); Assert.Equal("container-7", row.ContainerTrackId);
        Assert.Equal(true, row.NativeSelectable);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Fact]
    public async Task NewSidecarWithoutAnExecutableUrlRequiresAnAuthoritativeRefresh()
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var count = session.SubtitleUrls.Count;
        Assert.False(scope.Manager.TryApplySubtitleTrack(session, new()
        {
            StoredSubtitleId = 77, TrackId = "downloaded:77", CombinedIndex = 9,
            Source = "downloaded", Delivery = "sidecar",
        }));
        Assert.Equal(count, session.SubtitleUrls.Count);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task PartialAnnouncementPreservesOmittedFlagsButAppliesExplicitValues(bool? announced, bool expected)
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var row = session.SubtitleUrls.Single(item => item.Index == 0);
        row.Unplayable = row.Forced = row.HearingImpaired = true;
        var announcement = new Dictionary<string, object>
        {
            ["track_id"] = row.TrackId!, ["combined_index"] = row.Index,
            ["source"] = "downloaded", ["delivery"] = "burn_in_only",
        };
        if (announced.HasValue)
            foreach (var flag in new[] { "unplayable", "forced", "hearing_impaired" })
                announcement[flag] = announced.Value;
        for (var repeat = 0; repeat < 2; repeat++)
        {
            var track = JsonSerializer.Deserialize<PlaybackSubtitleInventoryV3>(JsonSerializer.Serialize(announcement),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;
            Assert.True(scope.Manager.TryApplySubtitleTrack(session, track));
            Assert.Same(row, session.SubtitleUrls.Single(item => item.Index == 0));
            Assert.Equal(expected, row.Unplayable); Assert.Equal(expected, row.Forced); Assert.Equal(expected, row.HearingImpaired);
            Assert.Equal(expected, track.Unplayable); Assert.Equal(expected, track.Forced); Assert.Equal(expected, track.HearingImpaired);
        }
    }

    [Fact]
    public async Task AnnouncementForAStoredListPlaceholderDoesNotInheritItsWithheldOrPositionalRoute()
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        // The rows a stored-list refresh adds: no canonical TrackId or Delivery,
        // and a route its layout withheld or addressed by position alone.
        session.SubtitleUrls.Add(new() { Id = 77, SyncKey = "stored-77", Index = 9, Language = "ita", Source = "downloaded", Unplayable = true, Url = "" });
        session.SubtitleUrls.Add(new() { Id = 78, SyncKey = "stored-78", Index = 10, Language = "spa", Source = "downloaded", Url = "/stream/session/subtitles/10" });
        var withheld = session.SubtitleUrls.Single(row => row.Id == 77);
        var positional = session.SubtitleUrls.Single(row => row.Id == 78);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        // The omitted flag defaults as it does in a plan: the announced route is playable.
        Assert.True(scope.Manager.TryApplySubtitleTrack(session, new()
        {
            StoredSubtitleId = 77, TrackId = "downloaded:77", CombinedIndex = 9,
            Source = "downloaded", Delivery = "sidecar", Url = "/captions.srt",
        }));
        Assert.Same(withheld, session.SubtitleUrls.Single(row => row.Id == 77));
        Assert.False(withheld.Unplayable);
        Assert.Equal("downloaded:77", withheld.TrackId); Assert.Equal("sidecar", withheld.Delivery);
        Assert.Equal("/captions.srt", withheld.Url);
        // Now canonical, the row keeps an explicit restriction a later partial update omits.
        withheld.Unplayable = true;
        Assert.True(scope.Manager.TryApplySubtitleTrack(session, new()
        {
            StoredSubtitleId = 77, TrackId = "downloaded:77", CombinedIndex = 9, Source = "downloaded", Delivery = "sidecar",
        }));
        Assert.True(withheld.Unplayable); Assert.Equal("/captions.srt", withheld.Url);
        // A positional URL is not a canonical one: a sidecar without its own needs a replan.
        Assert.False(scope.Manager.TryApplySubtitleTrack(session, new()
        {
            StoredSubtitleId = 78, TrackId = "downloaded:78", CombinedIndex = 10, Source = "downloaded", Delivery = "sidecar",
        }));
        Assert.NotEqual("downloaded:78", positional.TrackId); Assert.Equal("/stream/session/subtitles/10", positional.Url);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Theory]
    [InlineData("quality", false)]
    [InlineData("quality", true)]
    [InlineData("seek", false)]
    [InlineData("seek", true)]
    [InlineData("recovery", false)]
    [InlineData("recovery", true)]
    [InlineData("audio", false)]
    [InlineData("audio", true)]
    public async Task GrantOnlySubtitleWithMissingOrAmbiguousOrdinalPreservesTheGrantAndAppliesTrackPicks(string operation, bool duplicate)
    {
        using var scope = new Fixture(); scope.Wire.GrantOnlyInSubtitle = scope.Wire.BurnInSubtitles = true;
        if (!duplicate) scope.Wire.MissingSubtitleIndex = 0;
        var session = await scope.Manager.StartSessionAsync(42);
        Assert.Null(session.SelectedSubtitleTrackIndex);
        Assert.Equal("sub:42:0", session.SelectedSubtitleTrackId);
        if (duplicate) session.SubtitleUrls.Add(new() { TrackId = session.SelectedSubtitleTrackId, Index = 9 });
        var replacement = operation switch
        {
            "quality" => await scope.Manager.ReplanQualityAsync("720p", 8),
            "seek" => await scope.Manager.ReplanSeekAsync(8),
            "audio" => await scope.Manager.ReplanAudioAsync(1, 8),
            _ => await scope.Manager.RecoverPlaybackFailureAsync(8, "network_error", "fixture"),
        };

        var body = Assert.Single(scope.Wire.Replans);
        Assert.Equal(operation switch { "quality" => "quality_change", "audio" => duplicate ? "track_change" : "quality_change", "seek" => "seek_reanchor", _ => "failure_recovery" },
            body.GetProperty("operation").GetString());
        if (duplicate)
        {
            var subtitle = body.GetProperty("selected_tracks").GetProperty("subtitle");
            Assert.Equal("sub:42:0", subtitle.GetProperty("id").GetString());
            Assert.Equal(0, subtitle.GetProperty("index").GetInt32());
        }
        else Assert.False(body.GetProperty("selected_tracks").TryGetProperty("subtitle", out _));
        if (operation == "audio")
        {
            Assert.Equal(1, body.GetProperty("selected_tracks").GetProperty("audio").GetProperty("index").GetInt32());
            Assert.Equal(1, replacement.AudioTrackIndex);
            Assert.Equal(1, scope.Manager.AudioSelectionForLoad);
        }
        Assert.Equal(operation == "quality" ? "720p" : "auto", body.GetProperty("quality_preference").GetString());
        Assert.Equal(operation == "quality" ? "720p" : "auto", scope.Manager.QualityPreference);
        Assert.Same(replacement, scope.Manager.CurrentSession);
        Assert.Equal("sub:42:0", replacement.SelectedSubtitleTrackId);
        Assert.Equal("burn_in", replacement.SubtitleMode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task AudioPickResolvesGrantOnlySubtitleFromCanonicalCombinedOrdinal(int offset)
    {
        using var scope = new Fixture(); scope.Wire.GrantOnlyInSubtitle = scope.Wire.BurnInSubtitles = true;
        scope.Wire.SubtitleIndexOffset = offset;
        var session = await scope.Manager.StartSessionAsync(42);
        Assert.Null(session.SelectedSubtitleTrackIndex);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();

        await scope.Manager.ReplanAudioAsync(1, 8);

        var body = Assert.Single(scope.Wire.Replans);
        Assert.Equal("track_change", body.GetProperty("operation").GetString());
        Assert.Equal(1, body.GetProperty("selected_tracks").GetProperty("audio").GetProperty("index").GetInt32());
        var subtitle = body.GetProperty("selected_tracks").GetProperty("subtitle");
        Assert.Equal("sub:42:0", subtitle.GetProperty("id").GetString());
        Assert.Equal(offset, subtitle.GetProperty("index").GetInt32());
        Assert.Equal("sub:42:0", scope.Manager.CurrentSession!.SelectedSubtitleTrackId);
        Assert.Equal("burn_in", scope.Manager.CurrentSession.SubtitleMode);
        Assert.Equal("auto", scope.Manager.QualityPreference);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Fact]
    public async Task AudioPickCannotInventAnOrdinalFromAnAmbiguousAcceptedGrant()
    {
        using var scope = new Fixture(); scope.Wire.GrantOnlyInSubtitle = true;
        var session = await scope.Manager.StartSessionAsync(42);
        session.SubtitleUrls.Add(new() { TrackId = session.SelectedSubtitleTrackId, Index = 9 });
        scope.Manager.ConnectionPlan!.Subtitle.Inventory.Add(new() { TrackId = session.SelectedSubtitleTrackId!, CombinedIndex = 9 });
        var intent = scope.Manager.CaptureLocalSubtitleIntent();

        var replacement = await scope.Manager.ReplanAudioAsync(1, 8);

        var body = Assert.Single(scope.Wire.Replans);
        Assert.Equal("quality_change", body.GetProperty("operation").GetString());
        Assert.Equal("auto", body.GetProperty("quality_preference").GetString());
        Assert.False(body.GetProperty("selected_tracks").TryGetProperty("subtitle", out _));
        Assert.Equal(1, body.GetProperty("selected_tracks").GetProperty("audio").GetProperty("index").GetInt32());
        Assert.Same(replacement, scope.Manager.CurrentSession);
        Assert.Equal("sub:42:0", replacement.SelectedSubtitleTrackId);
        Assert.Equal(1, replacement.AudioTrackIndex);
        Assert.Equal("auto", scope.Manager.QualityPreference);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
        Assert.Equal(1, scope.Manager.AudioSelectionForLoad);
    }

    [Theory]
    [InlineData(false, -1)]
    [InlineData(true, -1)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public async Task OrdinaryTrackChangeHonorsViewerChoiceOverAnUnresolvedGrant(bool duplicate, int choice)
    {
        using var scope = new Fixture(); scope.Wire.GrantOnlyInSubtitle = scope.Wire.BurnInSubtitles = true;
        if (!duplicate) scope.Wire.MissingSubtitleIndex = 0;
        var session = await scope.Manager.StartSessionAsync(42);
        if (duplicate) session.SubtitleUrls.Add(new() { TrackId = session.SelectedSubtitleTrackId, Index = 9 });

        var replacement = await scope.Manager.ReplanSubtitleAsync(choice < 0 ? null : choice, 8);

        var body = Assert.Single(scope.Wire.Replans);
        Assert.Equal("track_change", body.GetProperty("operation").GetString());
        if (choice < 0) Assert.False(body.GetProperty("selected_tracks").TryGetProperty("subtitle", out _));
        else Assert.Equal(choice, body.GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
        Assert.Equal(choice < 0 ? null : "sub:42:1", replacement.SelectedSubtitleTrackId);
        Assert.Equal(choice < 0 ? "off" : "burn_in", replacement.SubtitleMode);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, -1)]
    [InlineData(true, -1)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public async Task SubtitleReadyInventoryRefreshPreservesAnUnresolvedGrantUnlessTheViewerChangesIt(bool duplicate, int? choice)
    {
        using var scope = new Fixture(); scope.Wire.GrantOnlyInSubtitle = scope.Wire.BurnInSubtitles = true;
        if (!duplicate) scope.Wire.MissingSubtitleIndex = 0;
        var session = await scope.Manager.StartSessionAsync(42);
        Assert.Null(session.SelectedSubtitleTrackIndex);
        Assert.Equal("sub:42:0", session.SelectedSubtitleTrackId);
        if (duplicate) session.SubtitleUrls.Add(new() { TrackId = session.SelectedSubtitleTrackId, Index = 9 });
        if (choice.HasValue) scope.Manager.RecordLocalSubtitleSelection(choice < 0 ? null : choice);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();

        var replacement = await scope.Manager.RefreshSubtitleInventoryForOwnerAsync(8,
            candidate => ReferenceEquals(candidate, session), (_, _) => true);

        Assert.NotNull(replacement);
        var body = Assert.Single(scope.Wire.Replans);
        Assert.Equal(choice.HasValue || duplicate ? "track_change" : "quality_change", body.GetProperty("operation").GetString());
        var tracks = body.GetProperty("selected_tracks");
        if (choice == 1 || !choice.HasValue && duplicate)
        {
            Assert.Equal(choice ?? 0, tracks.GetProperty("subtitle").GetProperty("index").GetInt32());
            Assert.Equal($"sub:42:{choice ?? 0}", tracks.GetProperty("subtitle").GetProperty("id").GetString());
        }
        else Assert.False(tracks.TryGetProperty("subtitle", out _));
        Assert.Same(replacement, scope.Manager.CurrentSession);
        Assert.Equal(choice == -1 ? null : $"sub:42:{choice ?? 0}", replacement.SelectedSubtitleTrackId);
        Assert.Equal(choice == -1 ? "off" : "burn_in", replacement.SubtitleMode);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Fact]
    public async Task StoredIdWireAdoptionAndCanonicalAnnouncementRetainIdentityAndChoice()
    {
        using var scope = new Fixture(); scope.Wire.DownloadedSubtitles = true; scope.Wire.IncludeStoredIds = true;
        await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var original = session.SubtitleUrls.Single(row => row.Index == 1);
        Assert.Equal(101, original.Id);
        scope.Manager.RecordLocalSubtitleSelection(1);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        Assert.True(scope.Manager.TryApplySubtitleTrack(session, new()
        {
            StoredSubtitleId = 101, TrackId = original.TrackId!, CombinedIndex = 1,
            Source = "downloaded", Language = "spa", Delivery = "burn_in_only", Unplayable = true,
        }));
        Assert.Same(original, session.SubtitleUrls.Single(row => row.Id == 101));
        Assert.True(original.Unplayable); Assert.Equal("burn_in_only", original.Delivery); Assert.Empty(original.Url);
        Assert.Null(SubtitleSyncPolicy.Key(original));
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
        Assert.True(scope.Manager.TryApplySubtitleTrack(session, new()
        {
            StoredSubtitleId = 9001, TrackId = "stored:9001", CombinedIndex = 9,
            Source = "downloaded", Language = "deu", Delivery = "burn_in_only", Unplayable = true,
        }));
        Assert.Equal(9, session.SubtitleUrls.Single(row => row.Id == 9001).Index);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
        Assert.Equal(0, session.SelectedSubtitleTrackIndex);
        Assert.False(scope.Manager.TryApplySubtitleTrack(session, new() { TrackId = "different", CombinedIndex = 0, Delivery = "native" }));
        Assert.False(scope.Manager.TryApplySubtitleTrack(new(), new() { TrackId = "late", CombinedIndex = 10, Delivery = "native" }));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(-1, false)]
    [InlineData(1, false)]
    [InlineData(null, true)]
    [InlineData(-1, true)]
    [InlineData(1, true)]
    public async Task InventoryReplanUsesGrantOrLatestRetainedChoiceWithoutRecordingANewPick(int? choice, bool grantOnlyInSubtitle)
    {
        using var scope = new Fixture(); scope.Wire.GrantOnlyInSubtitle = grantOnlyInSubtitle;
        await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        if (choice.HasValue) scope.Manager.RecordLocalSubtitleSelection(choice < 0 ? null : choice);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        var replacement = await scope.Manager.RefreshSubtitleInventoryForOwnerAsync(8,
            candidate => ReferenceEquals(candidate, session), (_, _) => true);
        Assert.NotNull(replacement);
        var body = Assert.Single(scope.Wire.Replans);
        Assert.Equal("track_change", body.GetProperty("operation").GetString());
        var tracks = body.GetProperty("selected_tracks");
        if (choice == -1) Assert.False(tracks.TryGetProperty("subtitle", out _));
        else Assert.Equal(choice ?? 0, tracks.GetProperty("subtitle").GetProperty("index").GetInt32());
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Fact]
    public async Task CanonicalTrackIdentityUpdateKeepsTheSameGrantedRow()
    {
        using var scope = new Fixture(); scope.Wire.DownloadedSubtitles = scope.Wire.IncludeStoredIds = true;
        await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var row = session.SubtitleUrls.Single(item => item.Index == 0);
        Assert.True(scope.Manager.TryApplySubtitleTrack(session, new()
        {
            StoredSubtitleId = 100, TrackId = "canonical:100", CombinedIndex = 0, Source = "downloaded",
            Delivery = "sidecar", Url = "/api/v2/stream/session/subtitles/0", Language = "eng",
        }));
        Assert.Same(row, session.SubtitleUrls.Single(item => item.Id == 100));
        Assert.Equal(0, session.SelectedSubtitleTrackIndex);
        Assert.Equal("canonical:100", session.SelectedSubtitleTrackId);
        await scope.Manager.ReplanQualityAsync("720p", 8);
        Assert.Equal("canonical:100", Assert.Single(scope.Wire.Replans).GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("id").GetString());
    }

    [Fact]
    public async Task StoredRowIdIsAnIdentityAndNeverTheSelectionOrdinal()
    {
        using var scope = new Fixture(); scope.Wire.DownloadedSubtitles = scope.Wire.IncludeStoredIds = true;
        await scope.Manager.StartSessionAsync(42);
        Assert.Equal(101, scope.Manager.CurrentSession!.SubtitleUrls.Single(row => row.Index == 1).Id);
        await scope.Manager.ReplanSubtitleAsync(1, 8);
        var track = Assert.Single(scope.Wire.Replans).GetProperty("selected_tracks").GetProperty("subtitle");
        Assert.Equal(1, track.GetProperty("index").GetInt32());
        Assert.Equal("sub:42:1", track.GetProperty("id").GetString());
    }

    [Fact]
    public async Task SubtitleAnnouncementCannotMergeIntoAnInFlightInvalidationPlan()
    {
        using var scope = new Fixture();
        var session = await scope.Manager.StartSessionAsync(42);
        scope.Wire.BlockNext = true;
        var replan = scope.Manager.ReplanInvalidatedPlanAsync(session.PlanId!, "policy_changed", 8);
        await scope.Wire.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var announcement = new PlaybackSubtitleInventoryV3
        {
            StoredSubtitleId = 77, TrackId = "downloaded:77", CombinedIndex = 9,
            Source = "downloaded", Delivery = "burn_in_only", Unplayable = true,
        };
        try
        {
            Assert.False(scope.Manager.TryApplySubtitleTrack(session, announcement));
            Assert.DoesNotContain(session.SubtitleUrls, row => row.Id == 77);
        }
        finally { scope.Wire.Release.TrySetResult(); }
        var replacement = await replan;
        Assert.NotNull(replacement);
        Assert.DoesNotContain(replacement.SubtitleUrls, row => row.Id == 77);
        Assert.True(scope.Manager.TryApplySubtitleTrack(replacement, announcement));
        Assert.Contains(replacement.SubtitleUrls, row => row.Id == 77);
    }

    [Fact]
    public async Task InventoryRefreshDoesNotAcknowledgeAnOffChoiceMadeWhileItsRequestWasInFlight()
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        scope.Wire.BlockNext = true;
        var refresh = scope.Manager.RefreshSubtitleInventoryForOwnerAsync(8,
            candidate => ReferenceEquals(candidate, session), (_, _) => true);
        await scope.Wire.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        scope.Manager.RecordLocalSubtitleSelection(null);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        scope.Wire.Release.TrySetResult(); await refresh;
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        await scope.Manager.ReplanRecordedSubtitleSelectionAsync(9);
        Assert.False(scope.Wire.Replans.Last().GetProperty("selected_tracks").TryGetProperty("subtitle", out _));
    }

    [Fact]
    public async Task InventoryReplanRetiresLateOwnerAndKeepsANewerChoice()
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        scope.Wire.BlockNext = true;
        var current = true;
        var refresh = scope.Manager.RefreshSubtitleInventoryForOwnerAsync(8,
            candidate => current && ReferenceEquals(candidate, session), (_, _) => current);
        await scope.Wire.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        scope.Manager.RecordLocalSubtitleSelection(null);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        current = false; scope.Wire.Release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        Assert.Same(session, scope.Manager.CurrentSession);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
    }

    [Theory]
    [InlineData("busy-replaced", false)]
    [InlineData("profile-changed", false)]
    [InlineData("playback-canceled", false)]
    [InlineData("access-refreshed", true)]
    public async Task SubtitleReplanPublishesOnlyForItsCurrentPlaybackOwner(string change, bool acceptsGrant)
    {
        using var scope = new Fixture();
        var session = await scope.Manager.StartSessionAsync(42);
        var previousUrl = scope.Manager.StreamUrl;
        scope.Manager.RecordLocalSubtitleSelection(1);
        scope.Wire.BlockNext = true;
        using var playback = new CancellationTokenSource();
        var identity = scope.Api.CaptureIdentityContext();
        var busyCurrent = true;
        var adoptions = 0;
        bool Current() => busyCurrent && !playback.IsCancellationRequested && scope.Api.IsCurrentIdentityContext(identity);
        var pending = scope.Manager.ReplanCurrentSubtitleForOwnerAsync(8,
            candidate => Current() && ReferenceEquals(candidate, session),
            (previous, _) =>
            {
                Assert.Same(session, previous);
                adoptions++;
                return Current();
            }, playback.Token);
        await scope.Wire.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        switch (change)
        {
            case "busy-replaced": busyCurrent = false; break;
            case "profile-changed": scope.Api.SetProfile("replacement"); break;
            case "playback-canceled": playback.Cancel(); break;
            case "access-refreshed":
                Assert.True(scope.Api.TryInvalidateAccessContext(scope.Api.CaptureContext(), out _));
                break;
        }
        scope.Wire.Release.TrySetResult();
        if (acceptsGrant)
        {
            var granted = await pending;
            Assert.NotSame(session, granted);
            Assert.Same(granted, scope.Manager.CurrentSession);
            Assert.Equal(1, adoptions);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Same(session, scope.Manager.CurrentSession);
            Assert.Equal(previousUrl, scope.Manager.StreamUrl);
            Assert.Equal(0, adoptions);
        }
    }

    [Fact]
    public async Task MediaFileLifetimeRetiresAcrossDepartureAndReturnButNotSameFileReplans()
    {
        using var scope = new Fixture();
        Assert.Equal(0, scope.Manager.MediaFileLifetimeGeneration);
        await scope.Manager.StartSessionAsync(42);
        var first = scope.Manager.MediaFileLifetimeGeneration;
        Assert.True(first > 0);
        await scope.Manager.ReplanQualityAsync("720p", 12);
        Assert.Equal(first, scope.Manager.MediaFileLifetimeGeneration);
        await scope.Manager.StartReplacementSessionAsync(42, 13);
        Assert.Equal(first, scope.Manager.MediaFileLifetimeGeneration);
        await scope.Manager.StartReplacementSessionAsync(44, 14);
        var departed = scope.Manager.MediaFileLifetimeGeneration;
        Assert.True(departed > first);
        await scope.Manager.StartReplacementSessionAsync(42, 15);
        Assert.True(scope.Manager.MediaFileLifetimeGeneration > departed);
        var returned = scope.Manager.MediaFileLifetimeGeneration;
        await scope.Manager.StopSessionAsync();
        Assert.Null(scope.Manager.CurrentSession);
        Assert.True(scope.Manager.MediaFileLifetimeGeneration > returned);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public async Task FailedSubtitleSwitchRetriesTheViewerChoiceBeforeRecoveringTheOldPlan(int? subtitle)
    {
        using var scope = new Fixture();
        await scope.Manager.StartSessionAsync(42);
        scope.Wire.FailNextReplan = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.Manager.ReplanSubtitleAsync(subtitle, 19));

        var recovered = await scope.Manager.RecoverPlaybackFailureAsync(19, "playback_interrupted", "subtitle-switch-failed");
        var retry = scope.Wire.Replans[1];
        Assert.Equal("track_change", retry.GetProperty("operation").GetString());
        if (subtitle is int selected)
        {
            Assert.Equal(selected, retry.GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
            Assert.Equal($"sub:42:{selected}", recovered.SelectedSubtitleTrackId);
        }
        else
        {
            Assert.False(retry.GetProperty("selected_tracks").TryGetProperty("subtitle", out _));
            Assert.Null(recovered.SelectedSubtitleTrackId);
        }
        Assert.Equal(subtitle ?? -1, scope.Manager.SubtitleSelectionForLoad);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task GrantedOffDoesNotSelectADownloadedRowWithoutTrackIdentity(string? trackId)
    {
        using var scope = new Fixture(); scope.Wire.InitialSubtitleSelection = -1;
        var session = await scope.Manager.StartSessionAsync(42);
        session.SubtitleUrls.Add(new() { Index = 9, Id = 9, TrackId = trackId, SyncKey = "stored-9",
            Source = "downloaded", Language = "en", Codec = "webvtt", Url = "/captions.vtt" });
        Assert.Null(session.SelectedSubtitleTrackId);
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);

        await scope.Manager.StartReplacementSessionAsync(42, 14);
        Assert.False(scope.Wire.Starts[1].TryGetProperty("subtitle_track_index", out _));
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
    }

    [Theory]
    [InlineData(42, false, 1)]
    [InlineData(42, false, null)]
    [InlineData(42, true, 1)]
    [InlineData(42, true, null)]
    [InlineData(44, false, 1)]
    [InlineData(44, false, null)]
    [InlineData(44, true, 1)]
    [InlineData(44, true, null)]
    public async Task RejectedReplacementSubtitleKeepsAcceptedVersionOrProgressRestartPlan(
        int fileId, bool burnedIn, int? subtitle)
    {
        foreach (var failure in new[] { "error", "terminal", "timeout" })
        {
            using var scope = new Fixture();
            await scope.Manager.StartSessionAsync(42);
            scope.Manager.RecordLocalSubtitleSelection(subtitle);
            var intent = scope.Manager.CaptureLocalSubtitleIntent();
            scope.Wire.InitialSubtitleSelection = fileId == 44 ? 1 : 0;
            scope.Wire.BurnInSubtitles = burnedIn;
            scope.Wire.NextReplanFailure = failure;

            var accepted = await scope.Manager.StartReplacementSessionAsync(fileId, 19);

            Assert.Same(accepted, scope.Manager.CurrentSession);
            Assert.Equal(fileId, accepted.MediaFileId);
            Assert.Equal("plan-2-0", accepted.PlanId); // The start, not a failed replan.
            Assert.Equal("https://intent.invalid/api/v2/stream", scope.Manager.StreamUrl);
            Assert.True(accepted.SubtitleReconciliationFailed);
            Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
            // File-local IDs differ, but the unique Spanish row still rebinds.
            var desiredIndex = subtitle.HasValue ? (fileId == 42 ? 1 : 0) : -1;
            Assert.Equal(burnedIn ? scope.Wire.InitialSubtitleSelection : desiredIndex,
                scope.Manager.SubtitleSelectionForLoad);
            Assert.Equal("track_change", Assert.Single(scope.Wire.Replans).GetProperty("operation").GetString());
            Assert.DoesNotContain(scope.Wire.Paths, path => path.Contains("-prefs/", StringComparison.Ordinal));

            // A later progress-failure restart stays on the accepted version,
            // and a persistent rejection still cannot discard its playable start.
            scope.Wire.NextReplanFailure = failure;
            var restarted = await scope.Manager.StartReplacementSessionAsync(accepted.MediaFileId, 20);
            Assert.Same(restarted, scope.Manager.CurrentSession);
            Assert.Equal(fileId, restarted.MediaFileId);
            Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
            Assert.Equal(2, scope.Wire.Replans.Count);
            Assert.All(scope.Wire.Replans, request =>
            {
                Assert.Equal("track_change", request.GetProperty("operation").GetString());
                Assert.False(request.TryGetProperty("failure", out _));
            });
        }
    }

    [Fact]
    public async Task CallerCancellationDuringReplacementSubtitleReconcileStillPropagates()
    {
        using var scope = new Fixture();
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(null);
        scope.Wire.BlockNext = true;
        using var cts = new CancellationTokenSource();
        var replacement = scope.Manager.StartReplacementSessionAsync(44, 19, ct: cts.Token);
        await scope.Wire.Entered.Task;
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replacement);
        Assert.Equal(44, scope.Manager.CurrentSession!.MediaFileId);
        Assert.False(scope.Manager.CurrentSession.SubtitleReconciliationFailed);
    }

    [Fact]
    public async Task RejectedReplacementDoesNotAcknowledgeANewerViewerChoice()
    {
        using var scope = new Fixture();
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(null);
        scope.Wire.BurnInSubtitles = true;
        scope.Wire.NextReplanFailure = "error";
        scope.Wire.BlockNext = true;
        var replacement = scope.Manager.StartReplacementSessionAsync(42, 19);
        await scope.Wire.Entered.Task;
        scope.Manager.RecordLocalSubtitleSelection(1);
        scope.Wire.Release.SetResult();

        var accepted = await replacement;
        Assert.True(accepted.SubtitleReconciliationFailed);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        Assert.Equal(1, scope.Manager.CaptureLocalSubtitleIntent().Track!.Index);
    }

    [Fact]
    public async Task ManualVersionPrefersExactRegionalAudioBeforeSameLanguageTitleSimilarity()
    {
        using var scope = new Fixture();
        scope.Manager.WatchDetail!.Versions[0].AudioTracks![0].Language = "en-AU";
        scope.Manager.WatchDetail.Versions.Add(new() { FileId = 45, AudioTracks =
            [new() { Language = "en-GB", Title = "Main", Codec = "aac" }, new() { Language = "en-AU", Title = "English", Codec = "aac" }] });
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalAudioSelection(0);
        await scope.Manager.StartReplacementSessionAsync(45, 8);
        Assert.Equal(1, scope.Wire.Starts[1].GetProperty("audio_track_index").GetInt32());
    }

    [Fact]
    public async Task LocalAudioPickIsSentByLaterQualityChange()
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalAudioSelection(1);
        await scope.Manager.ReplanQualityAsync("720p", 12);
        Assert.Equal(1, scope.Wire.Replans.Single().GetProperty("selected_tracks").GetProperty("audio").GetProperty("index").GetInt32());
    }

    [Fact]
    public async Task SeekCannotAcknowledgeAndLoseUnsentLocalSubtitleIntent()
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(1);
        await scope.Manager.ReplanSeekAsync(12);
        Assert.Equal("sub:42:0", scope.Wire.Replans[0].GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("id").GetString());
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        await scope.Manager.ReplanQualityAsync("720p", 13);
        Assert.Equal("sub:42:1", scope.Wire.Replans[1].GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("id").GetString());
    }

    [Fact]
    public async Task LocallySelectedTextSubtitleReachesQualityReplanAndGrantedSelection()
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(1);
        var session = await scope.Manager.ReplanQualityAsync("480p-low", 47);
        Assert.Equal("sub:42:1", scope.Wire.Replans.Single().GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("id").GetString());
        Assert.Equal("sub:42:1", session.SelectedSubtitleTrackId);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LocalOffIsAnExplicitTrackChangeBeforeQualityAndStaysOff(bool grantOnlyInSubtitle, bool burnedIn)
    {
        using var scope = new Fixture(); scope.Wire.GrantOnlyInSubtitle = grantOnlyInSubtitle;
        scope.Wire.BurnInSubtitles = burnedIn;
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(null);
        await scope.Manager.ReplanQualityAsync("360p", 52);
        Assert.Equal(2, scope.Wire.Replans.Count);
        Assert.Equal("track_change", scope.Wire.Replans[0].GetProperty("operation").GetString());
        Assert.False(scope.Wire.Replans[0].GetProperty("selected_tracks").TryGetProperty("subtitle", out _));
        Assert.Equal("quality_change", scope.Wire.Replans[1].GetProperty("operation").GetString());
        Assert.Null(scope.Manager.CurrentSession!.SelectedSubtitleTrackId);
        Assert.Equal("off", scope.Manager.CurrentSession.SubtitleMode);
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
    }

    [Fact]
    public async Task PickDuringReplanWinsOverLateGrantedSelectionAndReachesNextRequest()
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        scope.Wire.BlockNext = true;
        scope.Manager.RecordLocalSubtitleSelection(1);
        var pending = scope.Manager.ReplanQualityAsync("720p", 30);
        await scope.Wire.Entered.Task;
        scope.Manager.RecordLocalSubtitleSelection(2);
        scope.Wire.Release.SetResult(); await pending;
        Assert.Equal(2, scope.Manager.SubtitleSelectionForLoad);
        await scope.Manager.ReplanQualityAsync("auto", 32);
        Assert.Equal("sub:42:2", scope.Wire.Replans[1].GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("id").GetString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SubtitleReplanRetryResolvesLatestIdentityAfterInventoryReplacement(bool automatic, bool missing)
    {
        using var scope = new Fixture();
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(1, isAutomatic: automatic);
        scope.Wire.BlockNext = true;
        var first = scope.Manager.ReplanCurrentSubtitleAsync(30);
        await scope.Wire.Entered.Task;
        scope.Manager.RecordLocalSubtitleSelection(2, isAutomatic: automatic);
        var latestIntent = scope.Manager.CaptureLocalSubtitleIntent();
        scope.Wire.SubtitleIndexOffset = 10;
        scope.Wire.Release.SetResult();
        var accepted = await first;
        Assert.Same(accepted, scope.Manager.CurrentSession);
        Assert.DoesNotContain(scope.Manager.CurrentSession!.SubtitleUrls, track => track.Index == 2);
        Assert.Equal(12, scope.Manager.SubtitleSelectionForLoad);
        if (missing) scope.Manager.CurrentSession.SubtitleUrls.RemoveAll(track => track.Index == 12);

        var retry = await scope.Manager.ReplanCurrentSubtitleAsync(31);

        Assert.Equal(latestIntent, scope.Manager.CaptureLocalSubtitleIntent());
        Assert.Equal(automatic, scope.Manager.IsSubtitleSelectionAutomatic);
        if (missing)
        {
            Assert.Null(retry);
            Assert.Same(accepted, scope.Manager.CurrentSession);
            Assert.Single(scope.Wire.Replans); // No implicit Off or failure recovery.
        }
        else
        {
            Assert.NotNull(retry);
            Assert.Equal(2, scope.Wire.Replans.Count);
            var request = scope.Wire.Replans[^1];
            Assert.Equal("track_change", request.GetProperty("operation").GetString());
            Assert.Equal("sub:42:2", request.GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("id").GetString());
            Assert.Equal(12, request.GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
            Assert.False(request.TryGetProperty("failure", out _));
            Assert.Equal(12, retry.SelectedSubtitleTrackIndex);
            Assert.Equal(12, scope.Manager.SubtitleSelectionForLoad);
        }
    }

    [Fact]
    public async Task MissingVersionSubtitleDoesNotEraseIntentWhenReturningToSource()
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(1);
        var replacement = await scope.Manager.StartReplacementSessionAsync(43, 22);
        Assert.False(scope.Wire.Starts[1].TryGetProperty("subtitle_track_index", out _));
        Assert.True(replacement.SubtitleReconciliationFailed);
        Assert.True(scope.Manager.IsRetainedSubtitleUnavailable);
        Assert.Equal(0, scope.Manager.SubtitleSelectionForLoad); // Keep the server's English grant, not implicit Off.
        Assert.Empty(scope.Wire.Replans);
        var audio = await scope.Manager.ReplanAudioAsync(0, 22);
        Assert.False(audio.SubtitleReconciliationFailed);
        Assert.Equal("sub:43:0", Assert.Single(scope.Wire.Replans).GetProperty("selected_tracks")
            .GetProperty("subtitle").GetProperty("id").GetString());
        var quality = await scope.Manager.ReplanQualityAsync("720p", 22);
        Assert.False(quality.SubtitleReconciliationFailed);
        var seek = await scope.Manager.ReplanSeekAsync(23);
        Assert.False(seek.SubtitleReconciliationFailed);
        var recovery = await scope.Manager.RecoverPlaybackFailureAsync(23, "network_error", "fixture");
        Assert.False(recovery.SubtitleReconciliationFailed);
        Assert.Equal("failure_recovery", scope.Wire.Replans[^1].GetProperty("operation").GetString());
        var restart = await scope.Manager.StartReplacementSessionAsync(43, 23);
        Assert.False(restart.SubtitleReconciliationFailed);
        Assert.True(scope.Manager.IsRetainedSubtitleUnavailable);
        Assert.Equal(0, scope.Manager.SubtitleSelectionForLoad);

        await scope.Manager.StartReplacementSessionAsync(42, 24);
        Assert.False(scope.Wire.Starts[^1].TryGetProperty("subtitle_track_index", out _));
        Assert.Equal(1, scope.Wire.Replans[^1].GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        var switchedAgain = await scope.Manager.StartReplacementSessionAsync(43, 25);
        Assert.True(switchedAgain.SubtitleReconciliationFailed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReorderedVersionUsesUniqueSubtitleMetadataAcrossFileLocalIds(bool legacy)
    {
        using var scope = new Fixture();
        scope.Wire.OmitTrackIds = legacy;
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(1);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        scope.Manager.RecordLocalAudioSelection(1);
        await scope.Manager.StartReplacementSessionAsync(44, 14);
        var body = scope.Wire.Starts[1];
        Assert.False(body.TryGetProperty("subtitle_track_index", out _));
        Assert.Equal(0, scope.Manager.SubtitleSelectionForLoad);
        Assert.Equal("spa", scope.Manager.CurrentSession!.SubtitleUrls.Single(t => t.Index == scope.Manager.SubtitleSelectionForLoad).Language);
        Assert.Equal(legacy ? "" : "sub:44:0", scope.Manager.CurrentSession.SelectedSubtitleTrackId);
        Assert.False(scope.Manager.CurrentSession.SubtitleReconciliationFailed);
        Assert.Empty(scope.Wire.Replans); // The Auto grant already matches the retained choice.
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
        Assert.Equal(0, body.GetProperty("audio_track_index").GetInt32());
    }

    [Theory]
    [InlineData("pgs", false, false)]
    [InlineData("ass", false, false)]
    [InlineData("srt", true, false)]
    [InlineData("pgs", false, true)]
    [InlineData("ass", false, true)]
    [InlineData("srt", true, true)]
    public async Task VersionSwitchRetainsManualLanguageAcrossCodecAndSourceChanges(
        string replacementCodec, bool originalExternal, bool grantAlreadyMatches)
    {
        using var scope = new Fixture();
        var original = scope.Manager.WatchDetail!.Versions.Single(v => v.FileId == 42).SubtitleTracks![0];
        original.External = originalExternal;
        scope.Manager.WatchDetail.Versions.Single(v => v.FileId == 44).SubtitleTracks =
        [
            new() { Language = "spa", Codec = "srt", Title = "Spanish" },
            new() { Language = "en", Codec = replacementCodec, Title = "English" },
        ];
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(0);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        scope.Wire.InitialSubtitleSelection = grantAlreadyMatches ? 1 : -1;

        var accepted = await scope.Manager.StartReplacementSessionAsync(44, 14);

        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        Assert.Equal("sub:44:1", accepted.SelectedSubtitleTrackId);
        Assert.False(accepted.SubtitleReconciliationFailed);
        Assert.False(scope.Manager.IsRetainedSubtitleUnavailable);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
        if (grantAlreadyMatches) Assert.Empty(scope.Wire.Replans);
        else
        {
            var selection = Assert.Single(scope.Wire.Replans).GetProperty("selected_tracks").GetProperty("subtitle");
            Assert.Equal("sub:44:1", selection.GetProperty("id").GetString());
            Assert.Equal(1, selection.GetProperty("index").GetInt32());
        }
        Assert.DoesNotContain(scope.Wire.Paths, path => path.Contains("-prefs/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("en-GB", "eng-gb", "en", false)]
    [InlineData("pt-BR", "por_br", "pt-PT", false)]
    [InlineData("zh-Hant", "zho-Hant", "zh-Hans", false)]
    [InlineData("en-GB", "eng-gb", "en", true)]
    [InlineData("pt-BR", "por_br", "pt-PT", true)]
    [InlineData("zh-Hant", "zho-Hant", "zh-Hans", true)]
    public async Task VersionSwitchKeepsRegionalSubtitleIdentity(string requested, string matching, string other, bool legacy)
    {
        using var scope = new Fixture();
        scope.Wire.OmitTrackIds = legacy;
        await scope.Manager.StartSessionAsync(42);
        var desired = scope.Manager.CurrentSession!.SubtitleUrls.Single(t => t.Index == 1);
        desired.Language = requested;
        desired.Label = "Same title";
        scope.Manager.RecordLocalSubtitleSelection(1);
        scope.Manager.WatchDetail!.Versions.Single(v => v.FileId == 44).SubtitleTracks =
        [
            new() { Index = 0, Language = other, Codec = "srt", Title = "Same title" },
            new() { Index = 1, Language = matching, Codec = "srt", Title = "Same title" },
        ];
        await scope.Manager.StartReplacementSessionAsync(44, 14);
        Assert.False(scope.Wire.Starts[1].TryGetProperty("subtitle_track_index", out _));
        var selected = Assert.Single(scope.Wire.Replans).GetProperty("selected_tracks").GetProperty("subtitle");
        Assert.Equal(1, selected.GetProperty("index").GetInt32());
        Assert.Equal(legacy ? "" : "sub:44:1", selected.GetProperty("id").GetString());
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        Assert.False(scope.Manager.CurrentSession!.SubtitleReconciliationFailed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VersionWithNoAutomaticSubtitleLeavesReplacementAutoGrantIntact(bool localAutomaticOff)
    {
        using var scope = new Fixture();
        scope.Wire.InitialSubtitleSelection = -1;
        await scope.Manager.StartSessionAsync(42);
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        if (localAutomaticOff) scope.Manager.RecordLocalSubtitleSelection(null, isAutomatic: true);

        scope.Wire.InitialSubtitleSelection = 1;
        var replacement = await scope.Manager.StartReplacementSessionAsync(44, 14);
        Assert.False(scope.Wire.Starts[1].TryGetProperty("subtitle_track_index", out _));
        Assert.Empty(scope.Wire.Replans);
        Assert.Equal("sub:44:1", replacement.SelectedSubtitleTrackId);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        Assert.DoesNotContain(scope.Wire.Paths, path => path.Contains("-prefs/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 1)]
    [InlineData(true, true, 1)]
    [InlineData(false, false, -1)]
    [InlineData(true, false, -1)]
    [InlineData(false, true, -1)]
    [InlineData(true, true, -1)]
    public async Task UnmatchedAutomaticSubtitleKeepsReplacementGrantAndRetainsSourceIdentity(
        bool localAutomaticSelection, bool ambiguousInventory, int replacementGrant)
    {
        using var scope = new Fixture();
        var source = scope.Manager.WatchDetail!.Versions.Single(v => v.FileId == 42).SubtitleTracks![0];
        source.Language = ambiguousInventory ? "eng" : "en-US";
        source.Title = "Original";
        scope.Manager.WatchDetail.Versions.Single(v => v.FileId == 44).SubtitleTracks =
        [
            new() { Language = "eng", Codec = "srt", Title = "Version B main" },
            new() { Language = "eng", Codec = "srt", Title = "Version B alternate" },
        ];
        await scope.Manager.StartSessionAsync(42);
        Assert.Equal(0, scope.Manager.SubtitleSelectionForLoad);
        if (localAutomaticSelection) scope.Manager.RecordLocalSubtitleSelection(0, isAutomatic: true);

        scope.Wire.InitialSubtitleSelection = replacementGrant;
        var replacement = await scope.Manager.StartReplacementSessionAsync(44, 14);
        Assert.False(scope.Wire.Starts[1].TryGetProperty("subtitle_track_index", out _));
        Assert.Empty(scope.Wire.Replans);
        Assert.Equal(replacementGrant < 0 ? null : "sub:44:1", replacement.SelectedSubtitleTrackId);
        Assert.Equal(replacementGrant, scope.Manager.SubtitleSelectionForLoad);

        // Subsequent transport changes must keep the accepted Auto grant too.
        await scope.Manager.ReplanQualityAsync("720p", 15);
        Assert.Equal("quality_change", Assert.Single(scope.Wire.Replans).GetProperty("operation").GetString());
        Assert.Equal(replacementGrant, scope.Manager.SubtitleSelectionForLoad);

        // Accepting B's grant must not replace A's retained automatic identity.
        scope.Wire.InitialSubtitleSelection = 1;
        await scope.Manager.StartReplacementSessionAsync(42, 16);
        Assert.Equal(0, scope.Manager.SubtitleSelectionForLoad);
        Assert.Equal("track_change", scope.Wire.Replans[^1].GetProperty("operation").GetString());
        Assert.Equal(0, scope.Wire.Replans[^1].GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
        Assert.DoesNotContain(scope.Wire.Paths, path => path.Contains("-prefs/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticSubtitleStillRebindsDuringSameFileReplacement(bool localAutomaticSelection)
    {
        using var scope = new Fixture();
        scope.Wire.InitialSubtitleSelection = 1;
        await scope.Manager.StartSessionAsync(42);
        if (localAutomaticSelection) scope.Manager.RecordLocalSubtitleSelection(1, isAutomatic: true);
        scope.Wire.InitialSubtitleSelection = 0;
        await scope.Manager.StartReplacementSessionAsync(42, 14);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        Assert.Equal("track_change", Assert.Single(scope.Wire.Replans).GetProperty("operation").GetString());
        Assert.Equal(1, scope.Wire.Replans[0].GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
    }

    [Theory]
    [InlineData("quality")]
    [InlineData("audio")]
    [InlineData("seek")]
    [InlineData("replacement")]
    public async Task UnmatchedSameFileAutomaticSubtitleAcceptsTheNewGrant(string operation)
    {
        using var scope = new Fixture();
        scope.Manager.WatchDetail!.Versions[0].SubtitleTracks![0].Language = "und";
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(0, isAutomatic: true);
        var originalIntent = scope.Manager.CaptureLocalSubtitleIntent();
        scope.Manager.WatchDetail.Versions[0].SubtitleTracks =
        [
            new() { Language = "und", Codec = "ass", Title = "New external row", External = true },
            new() { Language = "und", Codec = "webvtt", Title = "New automatic row" },
        ];
        scope.Wire.SubtitleIdSuffix = ":regenerated";
        scope.Wire.InitialSubtitleSelection = 1;
        scope.Wire.ReplanSubtitleSelection = 1;

        var accepted = operation switch
        {
            "quality" => await scope.Manager.ReplanQualityAsync("720p", 14),
            "audio" => await scope.Manager.ReplanAudioAsync(1, 14),
            "seek" => await scope.Manager.ReplanSeekAsync(14),
            _ => await scope.Manager.StartReplacementSessionAsync(42, 14),
        };
        Assert.Equal("sub:42:1:regenerated", accepted.SelectedSubtitleTrackId);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        Assert.Equal(originalIntent, scope.Manager.CaptureLocalSubtitleIntent());
        Assert.True(scope.Manager.IsSubtitleSelectionAutomatic);
        Assert.Equal(operation == "replacement" ? 0 : 1, scope.Wire.Replans.Count);

        // A seek may leave the local revision unsent. The next request must
        // preserve the accepted Auto row instead of sending an omitted/Off pick.
        scope.Wire.ReplanSubtitleSelection = null;
        await scope.Manager.ReplanQualityAsync("auto", 15);
        Assert.Equal("sub:42:1:regenerated", scope.Wire.Replans[^1]
            .GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("id").GetString());
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        Assert.DoesNotContain(scope.Wire.Paths, path => path.Contains("-prefs/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FailedPickRollbackPreservesAutoAcrossAnUnmatchedVersion(bool localAutomaticSelection, bool automaticOff)
    {
        using var scope = new Fixture();
        scope.Wire.InitialSubtitleSelection = automaticOff ? -1 : 0;
        scope.Manager.WatchDetail!.Versions[0].SubtitleTracks![0].Language = "en-US";
        await scope.Manager.StartSessionAsync(42);
        if (localAutomaticSelection)
            scope.Manager.RecordLocalSubtitleSelection(automaticOff ? null : 0, isAutomatic: true);
        var previous = scope.Manager.CaptureLocalSubtitleIntent();

        // The service tentatively records a manual sidecar pick, then refuses
        // it when the route fails. Rollback must include absence of intent too.
        scope.Manager.RecordLocalSubtitleSelection(1);
        Assert.False(scope.Manager.IsSubtitleSelectionAutomatic);
        scope.Manager.RestoreLocalSubtitleIntent(previous);
        Assert.Equal(previous, scope.Manager.CaptureLocalSubtitleIntent());
        Assert.True(scope.Manager.IsSubtitleSelectionAutomatic);

        scope.Wire.InitialSubtitleSelection = 1;
        var replacement = await scope.Manager.StartReplacementSessionAsync(44, 14);
        Assert.Empty(scope.Wire.Replans);
        Assert.Equal("sub:44:1", replacement.SelectedSubtitleTrackId);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        await scope.Manager.ReplanQualityAsync("720p", 15);
        Assert.Equal("quality_change", Assert.Single(scope.Wire.Replans).GetProperty("operation").GetString());
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
    }

    [Fact]
    public async Task FailedPickRollbackPreservesExplicitOffRatherThanAcceptingAuto()
    {
        using var scope = new Fixture();
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(null);
        var previous = scope.Manager.CaptureLocalSubtitleIntent();
        scope.Manager.RecordLocalSubtitleSelection(1);
        scope.Manager.RestoreLocalSubtitleIntent(previous);
        Assert.False(scope.Manager.IsSubtitleSelectionAutomatic);
        scope.Wire.InitialSubtitleSelection = 1;
        await scope.Manager.StartReplacementSessionAsync(44, 14);
        Assert.False(Assert.Single(scope.Wire.Replans).GetProperty("selected_tracks").TryGetProperty("subtitle", out _));
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
    }

    [Theory]
    [InlineData("")]
    [InlineData("und")]
    [InlineData("eng")]
    public async Task DuplicateLegacyMetadataNeverGuessesTheFirstRowInAnotherVersion(string language)
    {
        using var scope = new Fixture();
        scope.Wire.OmitTrackIds = true;
        foreach (var version in scope.Manager.WatchDetail!.Versions.Where(v => v.FileId is 42 or 44))
            version.SubtitleTracks =
            [
                new() { Index = 0, Language = language, Codec = "srt" },
                new() { Index = 1, Language = language, Codec = "srt" },
            ];
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(1);
        await scope.Manager.ReplanQualityAsync("720p", 12);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        await scope.Manager.ReplanAudioAsync(0, 13);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);

        var replanCount = scope.Wire.Replans.Count;
        var replacement = await scope.Manager.StartReplacementSessionAsync(44, 14);
        Assert.Equal(0, scope.Manager.SubtitleSelectionForLoad); // Keep the accepted grant, with feedback.
        Assert.True(replacement.SubtitleReconciliationFailed);
        Assert.True(scope.Manager.IsRetainedSubtitleUnavailable);
        Assert.Equal(replanCount, scope.Wire.Replans.Count); // Never send an implicit Off.
        // Refusal on the ambiguous version must not erase the selected source row.
        await scope.Manager.StartReplacementSessionAsync(42, 15);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        Assert.Equal(1, scope.Wire.Replans[^1].GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
    }

    [Theory]
    [InlineData(true, 1, 1)]
    [InlineData(true, 0, 1)]
    [InlineData(false, 1, 0)]
    public async Task ReplacementReconsidersOnlyAutomaticFallback(bool automatic, int grant, int expected)
    {
        using var scope = new Fixture();
        var watch = scope.Manager.WatchDetail!;
        watch.EffectiveSubtitleMode = "auto";
        watch.EffectiveSubtitleLanguage = "es";
        watch.EffectiveSubtitleFallbackLanguage = "en";
        scope.Wire.InitialAudioSelection = 1; // Japanese; only English captions on file 43.
        var initial = await scope.Manager.StartSessionAsync(43);
        var options = SubtitleAutoSelect.ForPlayback(watch, watch.Versions.Single(v => v.FileId == 43), initial, null, true);
        var fallback = SubtitleAutoSelect.Resolve(options);
        Assert.Equal(0, fallback);
        scope.Manager.RecordLocalSubtitleSelection(fallback, isAutomatic: automatic);

        scope.Wire.InitialSubtitleSelection = grant;
        await scope.Manager.StartReplacementSessionAsync(42, 14);
        Assert.Equal(expected, scope.Manager.SubtitleSelectionForLoad);
        Assert.Equal(automatic, scope.Manager.IsSubtitleSelectionAutomatic);
        Assert.Equal(grant == expected ? 0 : 1, scope.Wire.Replans.Count);
    }

    [Fact]
    public async Task VersionSwitchPreservesExplicitOffAndNeverSavesAutomaticFallback()
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(null);
        await scope.Manager.StartReplacementSessionAsync(44, 14);
        Assert.False(scope.Wire.Starts[1].TryGetProperty("subtitle_track_index", out _));
        var change = Assert.Single(scope.Wire.Replans);
        Assert.Equal("track_change", change.GetProperty("operation").GetString());
        Assert.False(change.GetProperty("selected_tracks").TryGetProperty("subtitle", out _));
        Assert.Equal("off", scope.Manager.CurrentSession!.SubtitleMode);
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        Assert.DoesNotContain(scope.Wire.Paths, path => path.Contains("-prefs/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task LegacyPlanUsesSelectedIndexAndKeepsOffAcrossQualityReload(int selected)
    {
        using var scope = new Fixture();
        scope.Wire.OmitTrackIds = true;
        scope.Wire.InitialSubtitleSelection = selected;
        var session = await scope.Manager.StartSessionAsync(42);
        Assert.Equal(selected < 0 ? (int?)null : selected, session.SelectedSubtitleTrackIndex);
        Assert.Equal(selected, scope.Manager.SubtitleSelectionForLoad);
        await scope.Manager.ReplanQualityAsync("720p", 12);
        Assert.Equal(selected, scope.Manager.SubtitleSelectionForLoad);
        Assert.Single(scope.Wire.Replans);
        var tracks = scope.Wire.Replans[0].GetProperty("selected_tracks");
        if (selected < 0) Assert.False(tracks.TryGetProperty("subtitle", out _));
        else Assert.Equal(selected, tracks.GetProperty("subtitle").GetProperty("index").GetInt32());
    }

    [Theory]
    [InlineData("")]
    [InlineData("und")]
    public async Task LegacyUnlabelledManualChoiceSurvivesQualityAudioAndVersionChanges(string language)
    {
        using var scope = new Fixture();
        scope.Wire.OmitTrackIds = true;
        scope.Wire.UnlabelledSubtitleLanguage = language;
        foreach (var version in scope.Manager.WatchDetail!.Versions)
        foreach (var track in version.SubtitleTracks!.Where(t => t.Language == "spa"))
        {
            track.Language = language;
            track.Title = null;
        }
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(1);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        await scope.Manager.ReplanQualityAsync("720p", 12);
        Assert.Equal(1, scope.Wire.Replans[0].GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        await scope.Manager.ReplanAudioAsync(1, 13);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        await scope.Manager.StartReplacementSessionAsync(44, 14);
        Assert.False(scope.Wire.Starts[1].TryGetProperty("subtitle_track_index", out _));
        Assert.Equal(0, scope.Manager.SubtitleSelectionForLoad);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacementResolvesCombinedIdentityOnlyAfterInventoryIsAccepted(bool omitTrackIds)
    {
        using var scope = new Fixture();
        scope.Wire.OmitTrackIds = omitTrackIds;
        foreach (var version in scope.Manager.WatchDetail!.Versions.Where(v => v.FileId is 42 or 44))
            version.SubtitleTracks =
            [
                new() { Index = 22, Language = "eng", Codec = "srt", Title = "English" },
                new() { Language = "spa", Codec = "srt", Title = "Spanish", External = true },
            ];
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(1); // external=0, embedded=1; stream=22
        foreach (var file in new[] { 42, 44 })
        {
            await scope.Manager.StartReplacementSessionAsync(file, 14);
            Assert.False(scope.Wire.Starts[^1].TryGetProperty("subtitle_track_index", out _));
            var subtitle = scope.Wire.Replans[^1].GetProperty("selected_tracks").GetProperty("subtitle");
            Assert.Equal(1, subtitle.GetProperty("index").GetInt32());
            Assert.Equal(omitTrackIds ? "" : $"sub:{file}:1", subtitle.GetProperty("id").GetString());
            Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
            Assert.False(scope.Manager.CurrentSession!.SubtitleReconciliationFailed);
            Assert.Equal("eng", scope.Manager.CurrentSession!.SubtitleUrls.Single(t => t.Index == 1).Language);
        }
    }

    [Fact]
    public async Task RecordedSubtitleVariantSurvivesRoundTripThroughAReorderedGrant()
    {
        using var scope = new Fixture(); scope.Wire.SubtitleVariants = true;
        var source = scope.Manager.WatchDetail!.Versions.Single(v => v.FileId == 42).SubtitleTracks!;
        source[0].Language = "spa"; source[0].Title = "Generic"; source[1].Title = "Specific variant";
        scope.Manager.WatchDetail.Versions.Single(v => v.FileId == 44).SubtitleTracks![0].Title = "Generic";
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(1);
        await scope.Manager.StartReplacementSessionAsync(44, 12);
        Assert.Equal(0, scope.Manager.SubtitleSelectionForLoad);
        await scope.Manager.ReplanRecordedSubtitleSelectionAsync(12);
        Assert.Equal("sub:44:0", scope.Wire.Replans.Single().GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("id").GetString());
        await scope.Manager.StartReplacementSessionAsync(42, 14);
        Assert.False(scope.Wire.Starts.Last().TryGetProperty("subtitle_track_index", out _));
        Assert.Equal(1, scope.Wire.Replans.Last().GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "und")]
    [InlineData(null, "und")]
    public async Task SameFileReloadPreservesIdentitylessUnknownLanguageChoiceWithIdentitylessInventory(string? trackId, string language)
    {
        using var scope = new Fixture();
        SetUnknownLanguageInventory(scope, language);
        await scope.Manager.StartSessionAsync(42);
        var track = scope.Manager.CurrentSession!.SubtitleUrls.Single(t => t.Index == 1);
        track.TrackId = trackId; track.Language = language;
        scope.Manager.RecordLocalSubtitleSelection(1);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);

        await scope.Manager.StartReplacementSessionAsync(42, 14);
        Assert.False(scope.Wire.Starts[1].TryGetProperty("subtitle_track_index", out _));
        Assert.Equal(1, scope.Wire.Replans.Last().GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
    }

    [Theory]
    [InlineData("")]
    [InlineData("und")]
    public async Task QualityReplanSendsIdentitylessUnknownLanguageChoiceWithIdentitylessInventoryInsteadOfOff(string language)
    {
        using var scope = new Fixture();
        SetUnknownLanguageInventory(scope, language);
        await scope.Manager.StartSessionAsync(42);
        var track = scope.Manager.CurrentSession!.SubtitleUrls.Single(t => t.Index == 1);
        track.TrackId = null; track.Language = language;
        scope.Manager.RecordLocalSubtitleSelection(1);
        await scope.Manager.ReplanQualityAsync("720p", 14);
        Assert.Equal(1, scope.Wire.Replans.Single().GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
    }

    [Fact]
    public async Task UnknownLanguageMetadataFallbackRejectsAmbiguousAndUnavailableRowsBeforeSameFileReload()
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var track = session.SubtitleUrls.Single(t => t.Index == 1);
        track.TrackId = null; track.Language = "und";
        scope.Manager.RecordLocalSubtitleSelection(1);
        SubtitleTrackInfo Copy(int index) => new()
        {
            Index = index, Language = "und", Source = track.Source, Codec = track.Codec, Label = track.Label,
            Forced = track.Forced, HearingImpaired = track.HearingImpaired,
        };
        session.SubtitleUrls = [Copy(1), Copy(7)];
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        session.SubtitleUrls = [Copy(7)];
        Assert.Equal(7, scope.Manager.SubtitleSelectionForLoad);
        session.SubtitleUrls.Add(Copy(8));
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        session.SubtitleUrls = [Copy(1)]; session.SubtitleUrls[0].Unplayable = true;
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        await scope.Manager.StartReplacementSessionAsync(42, 14);
        Assert.False(scope.Wire.Starts[1].TryGetProperty("subtitle_track_index", out _));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SameFileStableIdentityNeverFallsThroughToALookalike(bool automatic, bool unavailable)
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var original = session.SubtitleUrls.Single(t => t.Index == 1);
        scope.Manager.RecordLocalSubtitleSelection(1, automatic);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        SubtitleTrackInfo Copy(string? identity, int index) => new()
        {
            TrackId = identity, Index = index, Source = original.Source, Codec = original.Codec,
            Language = original.Language, Label = original.Label, NativeTitle = original.NativeTitle,
            Forced = original.Forced, HearingImpaired = original.HearingImpaired,
        };
        session.SubtitleUrls = [Copy("different-track", 1), Copy(null, 8)];
        if (unavailable)
        {
            var missing = Copy(original.TrackId, 7); missing.Unplayable = true;
            session.SubtitleUrls.Add(missing);
        }

        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
        Assert.Equal(automatic, scope.Manager.IsSubtitleSelectionAutomatic);
    }

    [Fact]
    public async Task DuplicateStableIdentityCannotBeMadeUniqueByFilteringItsUnavailableRow()
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var original = session.SubtitleUrls.Single(t => t.Index == 1);
        scope.Manager.RecordLocalSubtitleSelection(1);
        session.SubtitleUrls =
        [
            new() { TrackId = original.TrackId, Index = 7, Language = original.Language, Source = original.Source, Codec = original.Codec },
            new() { TrackId = original.TrackId, Index = 8, Language = original.Language, Source = original.Source, Codec = original.Codec, Unplayable = true },
        ];

        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SameFileDownloadedChoiceBridgesPlanIdentityUsingItsUniqueStoredKey(bool originalHasIdentity, bool syncKey)
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var original = session.SubtitleUrls.Single(t => t.Index == 1);
        original.Source = "downloaded"; original.Id = 77; original.SyncKey = syncKey ? "stored-77" : null;
        original.TrackId = originalHasIdentity ? "downloaded:77" : null;
        original.Codec = "srt";
        scope.Manager.RecordLocalSubtitleSelection(1);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        session.SubtitleUrls =
        [
            new() { TrackId = originalHasIdentity ? null : "downloaded:77", Id = syncKey ? null : 77,
                SyncKey = syncKey ? "stored-77" : null, Index = 8, Source = "downloaded", Codec = "subrip", Language = original.Language },
            new() { TrackId = "downloaded:88", Id = 88, SyncKey = "stored-88", Index = 1,
                Source = "downloaded", Codec = "srt", Language = original.Language },
        ];

        Assert.Equal(8, scope.Manager.SubtitleSelectionForLoad);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
        await scope.Manager.ReplanQualityAsync("720p", 12);
        var submitted = Assert.Single(scope.Wire.Replans).GetProperty("selected_tracks").GetProperty("subtitle");
        Assert.Equal(8, submitted.GetProperty("index").GetInt32());
        Assert.Equal(originalHasIdentity ? "" : "downloaded:77", submitted.GetProperty("id").GetString());
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullyIdentitylessDownloadedRowsKeepStrictLegacyRebinding(bool automatic)
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var original = session.SubtitleUrls.Single(t => t.Index == 1);
        original.TrackId = null; original.Id = null; original.SyncKey = null;
        original.Source = "downloaded";
        scope.Manager.RecordLocalSubtitleSelection(1, automatic);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        SubtitleTrackInfo Copy(int index) => new()
        {
            Index = index, Source = original.Source, Codec = original.Codec, Language = original.Language,
            Label = original.Label, Forced = original.Forced, HearingImpaired = original.HearingImpaired,
        };
        session.SubtitleUrls = [Copy(1), Copy(7)];
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        session.SubtitleUrls = [Copy(7)];
        Assert.Equal(7, scope.Manager.SubtitleSelectionForLoad);
        session.SubtitleUrls.Add(Copy(8));
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        // Legacy rebinding must not cross into a newly identified download,
        // even when the index and all display metadata still match.
        var refreshed = Copy(1);
        session.SubtitleUrls = [refreshed];
        refreshed.TrackId = "downloaded:77";
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        refreshed.TrackId = null; refreshed.Id = 77;
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        refreshed.Id = null; refreshed.SyncKey = "stored-77";
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        refreshed.SyncKey = null; refreshed.Unplayable = true;
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        refreshed.Unplayable = false;
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
        Assert.Equal(automatic, scope.Manager.IsSubtitleSelectionAutomatic);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SameFileDownloadedChoiceRequiresUniqueStoredIdentity(bool originalHasIdentity, bool duplicate)
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var original = session.SubtitleUrls.Single(t => t.Index == 1);
        original.Source = "downloaded"; original.Id = 77; original.SyncKey = "stored-77";
        original.TrackId = originalHasIdentity ? "downloaded:77" : null;
        scope.Manager.RecordLocalSubtitleSelection(1);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        session.SubtitleUrls =
        [
            new() { Index = 1, Id = duplicate ? 77 : 88, Source = "downloaded", Codec = original.Codec, Language = original.Language, Label = original.Label },
        ];
        if (duplicate)
            session.SubtitleUrls.Add(new() { Index = 8, SyncKey = "stored-77", Source = "downloaded", Codec = original.Codec,
                Language = original.Language, Label = original.Label, Unplayable = true });

        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Theory]
    [InlineData("embedded", "subrip", "und", 8)]
    [InlineData("embedded", "srt", "", 8)]
    [InlineData("external", "srt", "und", -1)]
    [InlineData("embedded", "ass", "und", -1)]
    [InlineData("external", "srt", "spa", -1)]
    [InlineData("embedded", "ass", "spa", -1)]
    public async Task LegacySubtitleRebindingRequiresSourceAndCanonicalCodec(string source, string codec, string language, int expected)
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var original = session.SubtitleUrls.Single(t => t.Index == 1);
        original.TrackId = null; original.Language = language == "spa" ? "spa" : "und"; original.Label = null; original.NativeTitle = null;
        original.Source = "embedded"; original.Codec = "srt";
        scope.Manager.RecordLocalSubtitleSelection(1);
        session.SubtitleUrls = [new() { Index = 8, TrackId = "acquired-identity", Source = source, Codec = codec, Language = language }];

        Assert.Equal(expected, scope.Manager.SubtitleSelectionForLoad);
    }

    private static void SetUnknownLanguageInventory(Fixture scope, string language)
    {
        scope.Wire.OmitTrackIds = true;
        scope.Wire.UnlabelledSubtitleLanguage = language;
        foreach (var version in scope.Manager.WatchDetail!.Versions)
        foreach (var track in version.SubtitleTracks!.Where(t => t.Language == "spa"))
        {
            track.Language = language;
            track.Title = null;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnavailableOrMissingIdentityNeverSendsAnotherSameLanguageRow(bool missing)
    {
        using var scope = new Fixture();
        var session = await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(0);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        var chosen = session.SubtitleUrls.Single(t => t.Index == 0);
        session.SubtitleUrls =
        [
            new() { Index = 0, TrackId = "other", Language = chosen.Language, Codec = "ass", Source = "external" },
        ];
        if (!missing)
            session.SubtitleUrls.Add(new() { Index = 7, TrackId = chosen.TrackId, Language = chosen.Language,
                Codec = chosen.Codec, Source = chosen.Source, Unplayable = true });

        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        Assert.Null(await scope.Manager.ReplanCurrentSubtitleAsync(12));
        Assert.Empty(scope.Wire.Replans);
        await scope.Manager.ReplanQualityAsync("720p", 13);
        Assert.Equal(chosen.TrackId, Assert.Single(scope.Wire.Replans).GetProperty("selected_tracks")
            .GetProperty("subtitle").GetProperty("id").GetString()); // Keep the accepted grant, never manufacture Off.
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameFileManualChoiceMissingFromAcceptedPlanKeepsGrantAndReportsRefusal(bool unplayable)
    {
        using var scope = new Fixture();
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(1);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        if (unplayable) scope.Wire.UnplayableSubtitleIndex = 1;
        else scope.Wire.MissingSubtitleIndex = 1;
        scope.Wire.ReplanSubtitleSelection = 0;

        var accepted = await scope.Manager.ReplanQualityAsync("720p", 12);

        Assert.Equal("sub:42:1", scope.Wire.Replans[0].GetProperty("selected_tracks")
            .GetProperty("subtitle").GetProperty("id").GetString());
        Assert.Equal(0, scope.Manager.SubtitleSelectionForLoad);
        Assert.True(accepted.SubtitleReconciliationFailed);
        Assert.True(scope.Manager.IsRetainedSubtitleUnavailable);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
        Assert.Null(await scope.Manager.ReplanCurrentSubtitleAsync(13));

        scope.Wire.ReplanSubtitleSelection = null;
        var audio = await scope.Manager.ReplanAudioAsync(1, 14);
        Assert.Equal(2, scope.Wire.Replans.Count);
        Assert.Equal("sub:42:0", scope.Wire.Replans[^1].GetProperty("selected_tracks")
            .GetProperty("subtitle").GetProperty("id").GetString());
        Assert.Equal(0, scope.Manager.SubtitleSelectionForLoad);
        Assert.False(audio.SubtitleReconciliationFailed); // One notice per unfulfilled choice/file.
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());

        scope.Wire.UnplayableSubtitleIndex = scope.Wire.MissingSubtitleIndex = null;
        var replacement = await scope.Manager.StartReplacementSessionAsync(42, 15);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        Assert.False(replacement.SubtitleReconciliationFailed);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Fact]
    public async Task CaptionGestureCannotRecordAgainstAReplacedSessionOrRow()
    {
        using var scope = new Fixture();
        var snapshot = await scope.Manager.StartSessionAsync(42);
        var track = snapshot.SubtitleUrls.Single(t => t.Index == 1);
        await scope.Manager.StartSessionAsync(44);
        var current = scope.Manager.CurrentSession!;
        var intent = scope.Manager.CaptureLocalSubtitleIntent();

        Assert.False(scope.Manager.TryRecordLocalSubtitleSelection(snapshot, track));
        Assert.False(scope.Manager.TryRecordLocalSubtitleSelection(snapshot, null));
        Assert.False(scope.Manager.TryRecordLocalSubtitleSelection(current, track));
        var currentTrack = current.SubtitleUrls.Single(t => t.Index == 1);
        currentTrack.Unplayable = true;
        Assert.False(scope.Manager.TryRecordLocalSubtitleSelection(current, currentTrack));
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
        currentTrack.Unplayable = false;
        Assert.True(scope.Manager.TryRecordLocalSubtitleSelection(current, currentTrack));
        Assert.Same(currentTrack, scope.Manager.CaptureLocalSubtitleIntent().Track);
        Assert.False(scope.Manager.IsSubtitleSelectionAutomatic);
        Assert.True(scope.Manager.TryRecordLocalSubtitleSelection(current, null));
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
    }

    [Theory]
    [InlineData("quality", false, false)]
    [InlineData("audio", false, false)]
    [InlineData("quality", true, false)]
    [InlineData("audio", true, false)]
    [InlineData("quality", false, true)]
    [InlineData("audio", false, true)]
    [InlineData("quality", true, true)]
    [InlineData("audio", true, true)]
    public async Task DownloadedSubtitleRefreshBoundaryNeverSendsOffOrGuessesIdentity(
        string operation, bool originalHasIdentity, bool sharedStoredKey)
    {
        using var scope = new Fixture();
        scope.Wire.DownloadedSubtitles = true;
        scope.Wire.IncludeStoredKeys = sharedStoredKey;
        scope.Wire.OmitTrackIds = !originalHasIdentity;
        await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var original = session.SubtitleUrls.Single(t => t.Index == 1);
        scope.Manager.RecordLocalSubtitleSelection(1);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        if (originalHasIdentity)
        {
            // subtitle_ready refresh replaces a server row with an ID-less row.
            session.SubtitleUrls[session.SubtitleUrls.IndexOf(original)] = new()
            {
                Index = 1, Id = sharedStoredKey ? 101 : null,
                Source = "downloaded", Codec = "srt", Language = original.Language, Label = original.Label,
            };
        }
        scope.Wire.OmitTrackIds = false;

        var accepted = operation == "quality"
            ? await scope.Manager.ReplanQualityAsync("720p", 12)
            : await scope.Manager.ReplanAudioAsync(1, 12);
        var selected = Assert.Single(scope.Wire.Replans).GetProperty("selected_tracks").GetProperty("subtitle");
        // Without a stored key, a replaced row cannot be identified by metadata
        // or a reused index. Keep the accepted grant in the request. The next
        // accepted inventory can safely restore a retained TrackId; a fully
        // identityless intent instead keeps the grant with explicit feedback.
        var expectedRequestIndex = !sharedStoredKey && originalHasIdentity ? 0 : 1;
        var unavailable = !sharedStoredKey && !originalHasIdentity;
        Assert.Equal(expectedRequestIndex, selected.GetProperty("index").GetInt32());
        Assert.Equal(!sharedStoredKey && originalHasIdentity ? "sub:42:0" : "",
            selected.GetProperty("id").GetString()); // Never fabricate an identity or send Off.
        Assert.Equal($"sub:42:{expectedRequestIndex}", accepted.SelectedSubtitleTrackId);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        Assert.Equal(unavailable, scope.Manager.IsRetainedSubtitleUnavailable);
        Assert.Equal(unavailable, accepted.SubtitleReconciliationFailed);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());

        var audio = await scope.Manager.ReplanAudioAsync(0, 13);
        Assert.Equal("sub:42:1", scope.Wire.Replans[^1].GetProperty("selected_tracks")
            .GetProperty("subtitle").GetProperty("id").GetString());
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        Assert.False(audio.SubtitleReconciliationFailed);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Fact]
    public async Task SubmittingRecordedChoicePreservesItsOriginalVariantAcrossAReorderedGrant()
    {
        using var scope = new Fixture(); scope.Wire.SubtitleVariants = true;
        var source = scope.Manager.WatchDetail!.Versions.Single(v => v.FileId == 42).SubtitleTracks!;
        source[0].Language = "spa"; source[0].Title = "Generic"; source[1].Title = "Specific variant";
        scope.Manager.WatchDetail.Versions.Single(v => v.FileId == 44).SubtitleTracks![0].Title = "Generic";
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(1);
        await scope.Manager.StartReplacementSessionAsync(44, 12);
        Assert.Equal(0, scope.Manager.SubtitleSelectionForLoad);
        await scope.Manager.ReplanRecordedSubtitleSelectionAsync(12);
        Assert.Equal("sub:44:0", scope.Wire.Replans.Single().GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("id").GetString());
        await scope.Manager.StartReplacementSessionAsync(42, 14);
        Assert.False(scope.Wire.Starts.Last().TryGetProperty("subtitle_track_index", out _));
        Assert.Equal(1, scope.Wire.Replans.Last().GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "und")]
    [InlineData(null, "und")]
    public async Task SameFileReloadPreservesIdentitylessUnknownLanguageChoice(string? trackId, string language)
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var track = scope.Manager.CurrentSession!.SubtitleUrls.Single(t => t.Index == 1);
        track.TrackId = trackId; track.Language = language;
        scope.Manager.WatchDetail!.Versions.Single(v => v.FileId == 42).SubtitleTracks![1].Language = language;
        scope.Manager.RecordLocalSubtitleSelection(1);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);

        await scope.Manager.StartReplacementSessionAsync(42, 14);
        Assert.False(scope.Wire.Starts[1].TryGetProperty("subtitle_track_index", out _));
        Assert.Equal(1, scope.Wire.Replans.Last().GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
    }

    [Theory]
    [InlineData("")]
    [InlineData("und")]
    public async Task QualityReplanSendsIdentitylessUnknownLanguageChoiceInsteadOfOff(string language)
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var track = scope.Manager.CurrentSession!.SubtitleUrls.Single(t => t.Index == 1);
        track.TrackId = null; track.Language = language;
        scope.Manager.RecordLocalSubtitleSelection(1);
        await scope.Manager.ReplanQualityAsync("720p", 14);
        Assert.Equal(1, scope.Wire.Replans.Single().GetProperty("selected_tracks").GetProperty("subtitle").GetProperty("index").GetInt32());
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
    }

    [Fact]
    public async Task UnknownLanguageMetadataFallbackRequiresUniqueOrRecordedSameFileRowAndRejectsUnavailable()
    {
        using var scope = new Fixture(); await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var track = session.SubtitleUrls.Single(t => t.Index == 1);
        track.TrackId = null; track.Language = "und";
        scope.Manager.RecordLocalSubtitleSelection(1);
        SubtitleTrackInfo Copy(int index) => new()
        {
            Index = index, Language = "und", Source = track.Source, Codec = track.Codec, Label = track.Label,
            Forced = track.Forced, HearingImpaired = track.HearingImpaired,
        };
        session.SubtitleUrls = [Copy(1), Copy(7)];
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        session.SubtitleUrls = [Copy(7)];
        Assert.Equal(7, scope.Manager.SubtitleSelectionForLoad);
        session.SubtitleUrls.Add(Copy(8));
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        session.SubtitleUrls = [Copy(1)]; session.SubtitleUrls[0].Unplayable = true;
        Assert.Equal(-1, scope.Manager.SubtitleSelectionForLoad);
        await scope.Manager.StartReplacementSessionAsync(42, 14);
        Assert.False(scope.Wire.Starts[1].TryGetProperty("subtitle_track_index", out _));
    }

    [Theory]
    [InlineData("quality")]
    [InlineData("audio")]
    public async Task RefreshAssignedStoredIdSurvivesSameFilePlanWithoutStoredKeys(string operation)
    {
        using var scope = new Fixture();
        scope.Wire.DownloadedSubtitles = true;
        await scope.Manager.StartSessionAsync(42);
        var picked = scope.Manager.CurrentSession!.SubtitleUrls.Single(track => track.Index == 1);
        Assert.Null(picked.Id);
        Assert.Null(picked.SyncKey);
        Assert.False(string.IsNullOrWhiteSpace(picked.TrackId));
        Assert.False(string.IsNullOrWhiteSpace(picked.Delivery));
        // RefreshSubtitlesAfterAiAsync assigns the preferred stored Id to a
        // canonical older-plan row before recording the viewer's selection.
        picked.Id = 101;
        scope.Manager.RecordLocalSubtitleSelection(1);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();

        var accepted = operation == "quality"
            ? await scope.Manager.ReplanQualityAsync("720p", 12)
            : await scope.Manager.ReplanAudioAsync(1, 12);
        var rebound = accepted.SubtitleUrls.Single(track => track.TrackId == picked.TrackId);
        Assert.NotSame(picked, rebound);
        Assert.Null(rebound.Id);
        Assert.Null(rebound.SyncKey);
        Assert.False(accepted.SubtitleReconciliationFailed);
        Assert.False(scope.Manager.IsRetainedSubtitleUnavailable);
        Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);

        Assert.NotNull(await scope.Manager.ReplanCurrentSubtitleAsync(13));
        var submitted = scope.Wire.Replans[^1].GetProperty("selected_tracks").GetProperty("subtitle");
        Assert.Equal(picked.TrackId, submitted.GetProperty("id").GetString());
        Assert.Equal(1, submitted.GetProperty("index").GetInt32());
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Theory]
    [InlineData("identityless", true)]
    [InlineData("different-id", false)]
    [InlineData("different-key", false)]
    [InlineData("unavailable", false)]
    [InlineData("duplicate", false)]
    [InlineData("different-source", false)]
    [InlineData("missing-track-id", false)]
    [InlineData("unavailable-stored-match", false)]
    [InlineData("duplicate-stored-match", false)]
    public void StoredIdentityTrackIdFallbackRequiresUniqueIdentitylessAvailableRoute(string shape, bool resolves)
    {
        var requested = new SubtitleTrackInfo { Id = 101, TrackId = "file:42:subtitle:1", Source = "downloaded" };
        var route = new SubtitleTrackInfo { TrackId = requested.TrackId, Source = "downloaded" };
        var inventory = new List<SubtitleTrackInfo> { route };
        if (shape == "different-id") route.Id = 102;
        if (shape == "different-key") route.SyncKey = "stored-102";
        if (shape == "unavailable") route.Unplayable = true;
        if (shape == "duplicate")
            inventory.Add(new() { TrackId = requested.TrackId, Source = "downloaded", Unplayable = true });
        if (shape == "different-source") route.Source = "external";
        if (shape == "missing-track-id") requested.TrackId = null;
        if (shape is "unavailable-stored-match" or "duplicate-stored-match")
            inventory.Add(new() { Id = 101, Source = "downloaded", Unplayable = true });
        if (shape == "duplicate-stored-match")
            inventory.Add(new() { Id = 101, Source = "downloaded" });

        Assert.Same(resolves ? route : null, SubtitleStoredIdentity.Resolve(requested, inventory));
    }

    [Theory]
    [InlineData("id", "downloaded")]
    [InlineData("key", "downloaded")]
    [InlineData("both", "downloaded")]
    [InlineData("id-to-key", "downloaded")]
    [InlineData("key-to-id", "downloaded")]
    [InlineData("both", "external")]
    [InlineData("both", "embedded")]
    public async Task StoredSubtitleIdentityWinsOverReusedPositionalTrackId(string identity, string source)
    {
        using var scope = new Fixture();
        await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var original = session.SubtitleUrls.Single(track => track.Index == 1);
        original.TrackId = "file:42:subtitle:1";
        original.Id = identity is "key" or "key-to-id" ? null : 101;
        original.SyncKey = identity is "id" or "id-to-key" ? null : "stored-101";
        original.Source = source;
        scope.Manager.RecordLocalSubtitleSelection(1);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        session.SubtitleUrls = [new() { Index = 0, TrackId = "file:42:subtitle:0",
            Id = identity == "id-to-key" ? null : identity == "key-to-id" ? 101 : original.Id,
            SyncKey = identity == "key-to-id" ? null : identity == "id-to-key" ? "stored-101" : original.SyncKey,
            Source = source }, new() { Index = 1, TrackId = original.TrackId,
            Id = 102, SyncKey = "stored-102", Source = source }];

        Assert.Equal(0, scope.Manager.SubtitleSelectionForLoad);
        Assert.False(scope.Manager.IsRetainedSubtitleUnavailable);
        Assert.NotNull(await scope.Manager.ReplanCurrentSubtitleAsync(12));
        var submitted = Assert.Single(scope.Wire.Replans).GetProperty("selected_tracks").GetProperty("subtitle");
        Assert.Equal("file:42:subtitle:0", submitted.GetProperty("id").GetString());
        Assert.Equal(0, submitted.GetProperty("index").GetInt32());
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("unavailable")]
    [InlineData("duplicate")]
    [InlineData("id-conflict")]
    [InlineData("key-conflict")]
    [InlineData("split-identity")]
    public async Task InvalidStoredIdentityNeverBorrowsReusedPositionalTrackOrOrdinal(string failure)
    {
        using var scope = new Fixture();
        await scope.Manager.StartSessionAsync(42);
        var session = scope.Manager.CurrentSession!;
        var original = session.SubtitleUrls.Single(track => track.Index == 1);
        original.TrackId = "file:42:subtitle:1";
        original.Id = 101; original.SyncKey = "stored-101"; original.Source = "downloaded";
        scope.Manager.RecordLocalSubtitleSelection(1);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        var moved = new SubtitleTrackInfo { Index = 0, TrackId = "file:42:subtitle:0", Id = 101,
            SyncKey = "stored-101", Source = "downloaded", Unplayable = failure == "unavailable" };
        session.SubtitleUrls = [new() { Index = 1, TrackId = original.TrackId, Id = 102,
            SyncKey = "stored-102", Source = "downloaded" }];
        if (failure != "deleted") session.SubtitleUrls.Add(moved);
        if (failure == "id-conflict") moved.Id = 999;
        if (failure == "key-conflict") moved.SyncKey = "stored-999";
        if (failure is "duplicate" or "split-identity")
            session.SubtitleUrls.Add(new() { Index = 2, TrackId = "file:42:subtitle:2", Id = 101,
                SyncKey = failure == "duplicate" ? "stored-101" : "stored-999", Source = "downloaded", Unplayable = true });

        Assert.True(scope.Manager.IsRetainedSubtitleUnavailable);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
        Assert.Null(await scope.Manager.ReplanCurrentSubtitleAsync(12));
        Assert.Empty(scope.Wire.Replans);
        var accepted = await scope.Manager.ReplanQualityAsync("720p", 13);
        var submitted = Assert.Single(scope.Wire.Replans).GetProperty("selected_tracks").GetProperty("subtitle");
        Assert.Equal("sub:42:0", submitted.GetProperty("id").GetString());
        Assert.Equal(0, submitted.GetProperty("index").GetInt32());
        Assert.True(accepted.SubtitleReconciliationFailed);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameFileRecoveryRetainsStoredIdentityAcrossPositionalShift(bool deleted)
    {
        using var scope = new Fixture();
        scope.Wire.PositionalSubtitleIds = scope.Wire.DownloadedSubtitles = scope.Wire.IncludeStoredIds = true;
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalSubtitleSelection(1);
        scope.Wire.SubtitleIndexOffset = -1;
        scope.Wire.InitialSubtitleSelection = 2;
        if (deleted) scope.Wire.MissingSubtitleIndex = 0;

        var replacement = await scope.Manager.StartReplacementSessionAsync(42, 22);

        Assert.False(scope.Wire.Starts[^1].TryGetProperty("subtitle_track_index", out _));
        Assert.Equal(deleted, replacement.SubtitleReconciliationFailed);
        Assert.Equal(deleted, scope.Manager.IsRetainedSubtitleUnavailable);
        if (deleted)
        {
            Assert.Empty(scope.Wire.Replans);
            Assert.Equal(1, scope.Manager.SubtitleSelectionForLoad);
        }
        else
        {
            var submitted = Assert.Single(scope.Wire.Replans).GetProperty("selected_tracks").GetProperty("subtitle");
            Assert.Equal("file:42:subtitle:0", submitted.GetProperty("id").GetString());
            Assert.Equal(0, submitted.GetProperty("index").GetInt32());
            Assert.Equal(0, scope.Manager.SubtitleSelectionForLoad);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoredPickQueuedBehindReplanResolvesAgainstAcceptedPositionalInventory(bool deleted)
    {
        using var scope = new Fixture();
        scope.Wire.PositionalSubtitleIds = scope.Wire.DownloadedSubtitles = scope.Wire.IncludeStoredIds = true;
        await scope.Manager.StartSessionAsync(42);
        scope.Wire.BlockNext = true;
        var pending = scope.Manager.ReplanQualityAsync("720p", 12);
        await scope.Wire.Entered.Task;
        scope.Manager.RecordLocalSubtitleSelection(1);
        var intent = scope.Manager.CaptureLocalSubtitleIntent();
        scope.Wire.SubtitleIndexOffset = -1;
        scope.Wire.ReplanSubtitleSelection = 2;
        if (deleted) scope.Wire.MissingSubtitleIndex = 0;
        scope.Wire.Release.SetResult();
        await pending;
        scope.Wire.ReplanSubtitleSelection = null;

        Assert.Equal(deleted, scope.Manager.IsRetainedSubtitleUnavailable);
        var retry = await scope.Manager.ReplanCurrentSubtitleAsync(13);
        Assert.Equal(intent, scope.Manager.CaptureLocalSubtitleIntent());
        if (deleted)
        {
            Assert.Null(retry);
            Assert.Single(scope.Wire.Replans);
        }
        else
        {
            Assert.NotNull(retry);
            var submitted = scope.Wire.Replans[^1].GetProperty("selected_tracks").GetProperty("subtitle");
            Assert.Equal("file:42:subtitle:0", submitted.GetProperty("id").GetString());
            Assert.Equal(0, submitted.GetProperty("index").GetInt32());
        }
    }

    [Fact]
    public async Task DirectSourceFollowsVerifiedAudioOnOmittedIdentityAndNewerPickDuringReload()
    {
        using var scope = new Fixture();
        var version = scope.Manager.WatchDetail!.Versions.Single(v => v.FileId == 42);
        version.AudioTracks =
        [
            new() { Codec = "opus", Channels = 2, Bitrate = 96 },
            new() { Codec = "truehd", Default = true, Channels = 8, Bitrate = 3600 },
        ];
        var aid = 9;
        var info = new Dictionary<string, object?>();
        void Load(int index, int expectedAid, string title, int channels, int bitrate)
        {
            var direct = NativeAudioSelection.Apply(PlaybackTransportKind.DirectProgressive,
                scope.Manager.AudioSelectionForLoad, [4, 9], id => aid = id, () => aid, version);
            Assert.NotNull(direct);
            Assert.Equal(expectedAid, aid);
            Assert.Equal(index, direct.Index);
            AudioTrackDisplayText.AddPlaybackSourceInfo(info, direct);
            Assert.Equal(title, info["audio_title"]);
            Assert.Equal(channels, info["audio_channels"]);
            Assert.Equal(bitrate, info["audio_bitrate"]);
        }

        scope.Wire.OmitAudio = true;
        var initial = await scope.Manager.StartSessionAsync(42);
        Assert.Null(initial.ProtocolPlan!.SelectedTracks.Audio);
        AudioTrackDisplayText.AddPlaybackSourceInfo(info, version, initial);
        Assert.Equal("Opus", info["audio_title"]);
        Load(0, 4, "Opus", 2, 96);

        scope.Wire.OmitAudio = false;
        scope.Wire.BlockNext = true;
        var pending = scope.Manager.ReplanQualityAsync("720p", 12);
        await scope.Wire.Entered.Task;
        scope.Manager.RecordLocalAudioSelection(1);
        scope.Wire.Release.SetResult();
        var reload = await pending;
        Assert.Equal(0, reload.ProtocolPlan!.SelectedTracks.Audio!.Index);
        Load(1, 9, "TrueHD", 8, 3600);
    }

    internal sealed class Fixture : IDisposable
    {
        public readonly Wire Wire = new();
        public readonly SiloApiClient Api;
        public readonly PlaybackManager Manager;
        private readonly AuthService _auth;
        public Fixture()
        {
            Api = new(new HttpClient(Wire)); Api.SetBaseUrl("https://intent.invalid");
            _auth = new(Api, new AuthApi(Api));
            Manager = new(new PlaybackApi(Api), new CatalogApi(Api), _auth, Api);
            Manager.UseWatchDetail(new()
            {
                ContentId = "episode", SeriesId = "series",
                Versions = [Version(42, false, false), Version(43, false, true), Version(44, true, false)],
            });
            Wire.Versions = Manager.WatchDetail!.Versions;
        }
        public void Dispose() { Manager.Dispose(); _auth.Dispose(); }
    }

    private static FileVersion Version(int id, bool reversed, bool missing)
    {
        var audio = new List<AudioTrackInfo> { new() { Language = "en", Title = "Main", Codec = "aac" }, new() { Language = "jpn", Title = "Main", Codec = "flac" } };
        var subs = new List<VersionSubtitleTrack> { new() { Index = 0, Language = "eng", Codec = "srt", Title = "English" }, new() { Index = 1, Language = "spa", Codec = "srt", Title = "Spanish" } };
        if (missing) subs.RemoveAt(1);
        if (reversed) { audio.Reverse(); subs.Reverse(); for (var i = 0; i < subs.Count; i++) subs[i].Index = i; }
        return new() { FileId = id, AudioTracks = audio, SubtitleTracks = subs };
    }

    internal sealed class Wire : HttpMessageHandler
    {
        public List<JsonElement> Starts = [], Replans = [];
        public List<string> Paths = [];
        public bool BlockNext;
        public bool FailNextReplan;
        public bool SubtitleVariants;
        public string? NextReplanFailure;
        public bool BurnInSubtitles;
        public bool OmitTrackIds;
        public bool OmitAudio;
        public bool PositionalSubtitleIds;
        public bool DownloadedSubtitles;
        public bool IncludeStoredIds;
        public bool GrantOnlyInSubtitle;
        public bool IncludeStoredKeys;
        public int InitialAudioSelection;
        public int InitialSubtitleSelection;
        public int SubtitleIndexOffset;
        public int? ReplanSubtitleSelection;
        public int? MissingSubtitleIndex, UnplayableSubtitleIndex;
        public string SubtitleIdSuffix = "";
        public string? UnlabelledSubtitleLanguage;
        public List<FileVersion>? Versions;
        public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously), Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _file = 42, _selected = 0, _audio = 0;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath; Paths.Add(path);
            if (path.EndsWith("/capabilities")) return Json("""{"allowed":true,"state":"available","protocol_versions":[3],"features":["fixed_media_file_v1"],"installation_id":"11111111-1111-4111-8111-111111111111"}""");
            if (path == "/api/v2/settings/values/effective") return new(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            if (!path.EndsWith("/start") && !path.EndsWith("/replan")) return Json("""{"outcome":"applied"}""");
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = document.RootElement.Clone();
            if (path.EndsWith("/start"))
            {
                Starts.Add(body); _file = int.Parse(body.GetProperty("file_id").GetString()!);
                _audio = body.TryGetProperty("audio_track_index", out var startAudio) ? startAudio.GetInt32() : InitialAudioSelection;
                _selected = body.TryGetProperty("subtitle_track_index", out var startSub) ? startSub.GetInt32() : InitialSubtitleSelection;
            }
            else
            {
                Replans.Add(body);
                if (FailNextReplan)
                {
                    FailNextReplan = false;
                    throw new InvalidOperationException("Synthetic subtitle replan failure before adoption.");
                }
                if (BlockNext) { BlockNext = false; Entered.SetResult(); await Release.Task.WaitAsync(ct); }
                if (NextReplanFailure is { } failure)
                {
                    NextReplanFailure = null;
                    if (failure == "terminal")
                        return Json("""{"protocol_version":3,"outcome":"not_playable","terminal":{"reason":"subtitle_unavailable","message":"Synthetic subtitle rejection.","retryable":true}}""");
                    if (failure == "timeout") throw new TaskCanceledException("Synthetic request timeout.");
                    throw new InvalidOperationException("Synthetic subtitle replan failure before adoption.");
                }
                if (body.GetProperty("selected_tracks").TryGetProperty("audio", out var audio))
                    _audio = audio.GetProperty("index").GetInt32();
                if (body.GetProperty("selected_tracks").TryGetProperty("subtitle", out var selected))
                {
                    _selected = selected.GetProperty("index").GetInt32();
                    if (_selected >= SubtitleIndexOffset) _selected -= SubtitleIndexOffset;
                }
                else if (body.GetProperty("operation").GetString() == "track_change") _selected = -1;
                if (ReplanSubtitleSelection is int granted) _selected = granted;
            }
            var version = Versions?.FirstOrDefault(v => v.FileId == _file) ?? Version(_file, _file == 44, _file == 43);
            if (SubtitleVariants && _file == 42)
            {
                version.SubtitleTracks![0].Language = "spa"; version.SubtitleTracks[0].Title = "Generic";
                version.SubtitleTracks[1].Title = "Specific variant";
            }
            if (SubtitleVariants && _file == 44) version.SubtitleTracks![0].Title = "Generic";
            if (UnlabelledSubtitleLanguage is { } language)
                foreach (var track in version.SubtitleTracks!.Where(t => t.Language == "spa"))
                {
                    track.Language = language;
                    track.Title = null;
                }
            if (SubtitleVariants && _file == 42)
            {
                version.SubtitleTracks![0].Language = "spa"; version.SubtitleTracks[0].Title = "Generic";
                version.SubtitleTracks[1].Title = "Specific variant";
            }
            if (SubtitleVariants && _file == 44) version.SubtitleTracks![0].Title = "Generic";
            var inventory = (version.SubtitleTracks ?? []).OrderByDescending(t => t.External == true)
                .Select((t, index) => new { stored_subtitle_id = IncludeStoredIds ? (long?)(100 + index) : null, track_id = SubtitleTrackId(index), sync_key = IncludeStoredKeys ? $"stored-{100 + index}" : null, combined_index = (int?)(index + SubtitleIndexOffset), language = t.Language, codec = t.Codec, label = t.Title, source = DownloadedSubtitles ? "downloaded" : t.External == true ? "external" : "embedded", delivery = "native", unplayable = index == UnplayableSubtitleIndex })
                .Concat(_file == 42 ? new[] { new { stored_subtitle_id = PositionalSubtitleIds && IncludeStoredIds ? (long?)102 : null, track_id = SubtitleTrackId(2), sync_key = (string?)null, combined_index = (int?)(2 + SubtitleIndexOffset), language = (string?)"fra", codec = (string?)"pgs", label = (string?)"French", source = PositionalSubtitleIds && DownloadedSubtitles ? "downloaded" : "embedded", delivery = "native", unplayable = 2 == UnplayableSubtitleIndex } } : [])
                .Where(track => !PositionalSubtitleIds || track.combined_index >= 0)
                .Where(track => track.combined_index != MissingSubtitleIndex).ToArray();
            var subtitleIdentity = _selected < 0 ? null : new { id = SubtitleTrackId(_selected), index = _selected + SubtitleIndexOffset };
            return Json(JsonSerializer.Serialize(new
            {
                protocol_version = 3, outcome = "playable", session_id = "session",
                playback_plan = new
                {
                    protocol_version = 3, plan_id = $"plan-{Starts.Count}-{Replans.Count}", plan_attempt_key = "key", session_id = "session", effective_media_file_id = _file,
                    delivery = "original_http", stream = new { url = "/stream" }, timeline = new { can_seek_anywhere = true },
                    selected_tracks = OmitAudio ? (object)new { subtitle = subtitleIdentity } :
                        new { audio = new { id = $"file:{_file}:audio:{_audio}", index = _audio }, subtitle = GrantOnlyInSubtitle ? null : subtitleIdentity },
                    subtitle = new { mode = _selected < 0 ? "off" : BurnInSubtitles ? "burn_in" : "native", track_id = OmitTrackIds ? "" : _selected < 0 ? null : SubtitleTrackId(_selected), inventory },
                },
            }));
        }
        private string SubtitleTrackId(int index) => OmitTrackIds ? "" : PositionalSubtitleIds
            ? $"file:{_file}:subtitle:{index + SubtitleIndexOffset}" : $"sub:{_file}:{index}{SubtitleIdSuffix}";
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }
}
