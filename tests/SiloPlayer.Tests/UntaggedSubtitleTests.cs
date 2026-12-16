using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class UntaggedSubtitleTests
{
    private static SubtitleTrackSignature Anonymous(string? label = null) =>
        new() { Source = "embedded", Codec = "srt", Language = "unknown", Label = label };

    [Theory]
    [InlineData(null, 9)]
    [InlineData(1, 9)]
    [InlineData(4, 4)]
    [InlineData(10, 10)]
    public void CompatibleGrantThenUntitledThenFirst(int? current, int expected)
    {
        SubtitleAutoSelect.SubtitleCandidate[] tracks = [
            new(1, "en", "embedded", false, "srt"),
            new(4, "", "embedded", false, "srt", "Signs"),
            new(9, " Unknown ", "embedded", false, "srt"),
            new(10, null, "embedded", false, "srt")];
        Assert.Equal(expected, SubtitleAutoSelect.Resolve(new("always", tracks, "", null, null, false, Anonymous(), current)));
        Assert.Equal(4, SubtitleAutoSelect.Resolve(new("always", tracks[..2], "", null, null, false, Anonymous())));
        Assert.Null(SubtitleAutoSelect.Resolve(new("always", tracks[..1], "", null, null, false, Anonymous())));
        Assert.Null(SubtitleAutoSelect.Resolve(new("off", tracks, "", null, null, false, Anonymous(), current)));
    }

    [Theory]
    [InlineData("ass", "ssa", "ssa", 1)]
    [InlineData("srt", "srt", "subrip", 0)]
    public void TitledTracksPreferSavedCodecBeforeAliases(string first, string second, string saved, int expected)
    {
        VersionSubtitleTrack[] tracks = [
            new() { Title = "English", Codec = first },
            new() { Title = "English", Codec = second }];
        var candidates = SubtitleAutoSelect.BuildCandidates(tracks, catalogPositions: true);
        var signature = new SubtitleTrackSignature { Source = "embedded", Label = "English", Codec = saved };
        Assert.Equal(expected, SubtitleAutoSelect.Resolve(new("always", candidates, "", null, null, false, signature)));
    }

    [Fact]
    public void SavedTitleAndCodecTakePrecedenceOverLegacyNumberedLabel()
    {
        VersionSubtitleTrack[] catalog = [
            new() { Codec = "ass", Default = true },
            new() { Title = "Subtitle 1", Codec = "ssa" }];
        var candidates = SubtitleAutoSelect.BuildCandidates(catalog, catalogPositions: true);
        var signature = new SubtitleTrackSignature { Source = "embedded", Label = "Subtitle 1", Codec = "ssa" };
        Assert.Equal(1, SubtitleAutoSelect.Resolve(new("always", candidates, "", null, null, false, signature)));
    }

    [Fact]
    public void PickerAndLegacyNumberingShareLanguageFlagAndTitleOrderWithoutLosingCatalogPositions()
    {
        VersionSubtitleTrack[] tracks = [
            new() { Language = "unknown", Title = "   ", FileName = "Zulu.srt" },
            new() { Language = "fr", Title = "Alpha" },
            new() { Language = "en", Title = "Zulu" },
            new() { Language = "en", Default = true },
            new() { Language = "en", Forced = true },
            new() { Language = "en", EmbeddedTitle = "Alpha" },
            new() { Language = " UNKNOWN ", Codec = "ass" }];
        Assert.Equal(new[] { 4, 3, 5, 2, 1, 6, 0 }, SubtitleAutoSelect.DisplayOrder(tracks).Select(row => row.Index));
    }

    [Fact]
    public void CatalogKeepsPositionsAcrossSourceSectionsAndReadsLegacyNumberedLabels()
    {
        VersionSubtitleTrack[] tracks = [
            new() { Index = 0, Codec = "srt", External = true },
            new() { Index = 0, Codec = "srt", Language = "unknown" },
            new() { Index = 9, Codec = "srt", Title = "   ", Default = true }];
        var candidates = SubtitleAutoSelect.BuildCandidates(tracks, catalogPositions: true);
        Assert.All(candidates, track => Assert.Equal("", track.Label));
        Assert.Equal(1, SubtitleAutoSelect.FindSignatureMatch(candidates, Anonymous()));
        Assert.Equal(2, SubtitleAutoSelect.FindSignatureMatch(candidates, Anonymous("Subtitle 1")));
        Assert.Equal(1, SubtitleAutoSelect.FindSignatureMatch(candidates, Anonymous("Subtitle 2")));
        Assert.Equal("Unknown", SubtitleAutoSelect.PlaybackLabel(new() { NativeTitle = "Unknown", Label = "Unknown" }));
        Assert.Equal(2, SubtitleAutoSelect.FindSignatureMatch(candidates, Anonymous(), 2));
        Assert.Equal(1, SubtitleAutoSelect.FindSignatureMatch(candidates, Anonymous(), 0));
        Assert.Equal("Dubs", SubtitleAutoSelect.CatalogLabel(new() { Title = " ", EmbeddedTitle = " Dubs ", FileName = "x.srt" }));

        SubtitleTrackInfo[] inventory = [
            new() { Index = 0, Source = "external", Codec = "srt" },
            new() { Index = 1, Source = "embedded", StreamIndex = 0, Codec = "srt" },
            new() { Index = 2, Source = "embedded", StreamIndex = 9, Codec = "srt" }];
        var playback = SubtitleAutoSelect.BuildCandidates(inventory);
        Assert.Equal(1, SubtitleAutoSelect.FindSignatureMatch(playback, Anonymous("Subtitle 1")));
        Assert.Equal(2, SubtitleAutoSelect.FindSignatureMatch(playback, Anonymous("Subtitle 2")));
        var initial = new SubtitleAutoSelect.Options("always", SubtitleAutoSelect.BuildCandidates(inventory, tracks),
            "", null, null, false, Anonymous("Subtitle 2"));
        Assert.Equal(1, SubtitleAutoSelect.Resolve(initial));
        Assert.Equal(2, SubtitleAutoSelect.Resolve(initial with { PreferredTrackSignature = Anonymous("Subtitle 1") }));
        var loaded = initial with { Tracks = SubtitleAutoSelect.BuildCandidates(inventory, tracks, t => t.Index != 2) };
        Assert.Equal(1, SubtitleAutoSelect.Resolve(loaded));
        Assert.Null(SubtitleAutoSelect.Resolve(loaded with { PreferredTrackSignature = Anonymous("Subtitle 1") }));
        inventory[1].Unplayable = true;
        Assert.Equal(2, SubtitleAutoSelect.FindSignatureMatch(SubtitleAutoSelect.BuildCandidates(inventory), Anonymous("Subtitle 2")));
    }

    [Fact]
    public void PartialInventoryDoesNotReuseAMappedLegacyNumber()
    {
        VersionSubtitleTrack[] catalog = [new() { Index = 16, Codec = "srt" }, new() { Index = 27, Codec = "srt", Default = true }];
        SubtitleTrackInfo[] inventory = [
            new() { Index = 0, Source = "embedded", StreamIndex = 7, Codec = "srt" },
            new() { Index = 1, Source = "embedded", StreamIndex = 27, Codec = "srt" }];
        var candidates = SubtitleAutoSelect.BuildCandidates(inventory, catalog);
        Assert.Null(candidates[0].LegacyLabel);
        Assert.Equal(1, SubtitleAutoSelect.FindSignatureMatch(candidates, Anonymous("Subtitle 1")));
        Assert.Null(SubtitleAutoSelect.FindSignatureMatch(candidates, Anonymous("Subtitle 2")));
        inventory[1].Unplayable = true;
        Assert.Null(SubtitleAutoSelect.FindSignatureMatch(SubtitleAutoSelect.BuildCandidates(inventory, catalog), Anonymous("Subtitle 1")));
    }

    [Theory]
    [InlineData("spa")]
    [InlineData("")]
    public async Task MissingNativeTitleStaysNullInternallyAndWritesAString(string language)
    {
        using var wire = new Wire();
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://subtitles.example.test");
        client.SetProfile("viewer");
        var signature = new SubtitleTrackSignature { Source = "external", Language = language, Codec = "srt", Label = null };
        await new PlaybackApi(client).SaveSubtitlePrefsAsync("series", new SubtitlePreferenceRequest
        {
            SubtitleLanguage = language, SubtitleMode = "always", SubtitleTrackIndex = 1, TrackSignature = signature,
        });
        Assert.Null(signature.Label);
        Assert.Equal("", wire.Body.GetProperty("track_signature").GetProperty("label").GetString());
    }

    [Fact]
    public void PlaybackSaveUsesCatalogIdentityInsteadOfCombinedIndex()
    {
        var version = new FileVersion { FileId = 42, SubtitleTracks = [new() { Index = 16 }, new() { Index = 27 }] };
        var detail = new WatchDetailResponse { Versions = [version] };
        var session = new PlaybackStartResponse { MediaFileId = 42, SubtitleUrls = [
            new() { Index = 0, Source = "external" }, new() { Index = 1, Source = "embedded", StreamIndex = 16 },
            new() { Index = 2, Source = "embedded", StreamIndex = 27 }] };
        var picked = session.SubtitleUrls[2];
        Assert.Equal(27, SubtitleAutoSelect.PlaybackPreferenceIndex(picked, session, detail));
        Assert.Equal(27, SubtitleAutoSelect.PlaybackPreferenceIndex(picked, session, null));
        picked.StreamIndex = null;
        Assert.Equal(27, SubtitleAutoSelect.PlaybackPreferenceIndex(picked, session, detail));
        version.SubtitleTracks[1].Index = null;
        Assert.Equal(1, SubtitleAutoSelect.PlaybackPreferenceIndex(picked, session, detail));
        session.SubtitleUrls.RemoveAt(1);
        Assert.Equal(-1, SubtitleAutoSelect.PlaybackPreferenceIndex(picked, session, detail));
    }

    [Theory]
    [InlineData(0, null, 1)]
    [InlineData(1, null, 1)]
    [InlineData(1, 0, null)]
    [InlineData(1, null, 0)]
    [InlineData(0, 1, null)]
    [InlineData(1, 1, 0)]
    [InlineData(1, null, null)]
    public void ReorderedAnonymousExternalsRoundTripByOrdinalNotInventoryOrder(int firstExternalPosition, int? firstIndex, int? secondIndex)
    {
        var version = new FileVersion { FileId = 42, SubtitleTracks = [
            new() { External = true, Index = firstIndex, Codec = "srt" }, new() { Index = 16, Codec = "srt" },
            new() { External = true, Index = secondIndex, Codec = "srt" }] };
        if (firstExternalPosition == 1) version.SubtitleTracks.Reverse(0, 2);
        var detail = new WatchDetailResponse { Versions = [version] };
        var session = new PlaybackStartResponse { MediaFileId = 42, SubtitleUrls = [
            new() { Index = 1, Source = "external", Codec = "srt" },
            new() { Index = 0, Source = "external", Codec = "srt" }] };
        var signature = new SubtitleTrackSignature { Source = "external", Codec = "srt" };
        var catalog = SubtitleAutoSelect.BuildCandidates(version.SubtitleTracks, catalogPositions: true);
        foreach (var picked in session.SubtitleUrls)
        {
            var saved = SubtitleAutoSelect.PlaybackPreferenceIndex(picked, session, detail);
            Assert.Equal(picked.Index, saved);
            var options = new SubtitleAutoSelect.Options("always", catalog, "", null, null, false, signature, SavedTrackIndex: saved);
            var position = SubtitleAutoSelect.Resolve(options);
            var firstPreferenceIndex = firstIndex ?? (secondIndex == 0 ? 1 : 0);
            var ordinal = picked.Index == firstPreferenceIndex ? 0 : 1;
            Assert.Equal(ordinal == 0 ? firstExternalPosition : 2, position);
            Assert.Equal(saved, catalog[position!.Value].PreferenceIndex);
            Assert.Same(picked, SubtitleAutoSelect.ResolveExplicit(version, session, position, signature));
            var playback = SubtitleAutoSelect.BuildCandidates(session.SubtitleUrls, version.SubtitleTracks);
            Assert.Equal($"Subtitle {ordinal + 1}", playback.Single(t => t.OriginalIndex == saved).LegacyLabel);
            Assert.Equal(picked.Index, SubtitleAutoSelect.Resolve(options with { Tracks = playback }));
            if (firstIndex.HasValue || secondIndex.HasValue)
            {
                var click = new SubtitleTrackSignature { Source = "external", Codec = "srt" };
                Assert.Equal(saved, SubtitleAutoSelect.BindExplicitStream(click, version.FileId, version.SubtitleTracks, position.Value));
                version.SubtitleTracks.Reverse();
                Assert.Equal(2 - position.Value, SubtitleAutoSelect.ResolveExplicitPosition(version, click));
                Assert.Same(picked, SubtitleAutoSelect.ResolveExplicit(version, session, position, click));
                version.SubtitleTracks.Reverse();
            }
        }
    }

    [Fact]
    public void IndexlessClickFollowsTheUniqueUntitledRowNotItsOldOrdinal()
    {
        var version = new FileVersion { FileId = 42, SubtitleTracks = [
            new() { External = true, Codec = "srt" }, new() { External = true, Codec = "srt", Title = "Signs" }] };
        var session = new PlaybackStartResponse { MediaFileId = 42, SubtitleUrls = [
            new() { Index = 0, Source = "external", Codec = "srt" },
            new() { Index = 1, Source = "external", Codec = "srt", NativeTitle = "Signs" }] };
        var click = new SubtitleTrackSignature { Source = "external", Codec = "srt" };
        Assert.Equal(0, SubtitleAutoSelect.BindExplicitStream(click, 42, version.SubtitleTracks, 0));
        SubtitleTrackInfo? Resolve() => SubtitleAutoSelect.ResolveExplicit(version, session, 0, click);
        Assert.Same(session.SubtitleUrls[0], Resolve());
        version.SubtitleTracks.Reverse();
        session.SubtitleUrls[0].NativeTitle = "Signs";
        session.SubtitleUrls[1].NativeTitle = null;
        Assert.Equal(1, SubtitleAutoSelect.ResolveExplicitPosition(version, click));
        Assert.Same(session.SubtitleUrls[1], Resolve());
        version.SubtitleTracks.RemoveAt(1);
        session.SubtitleUrls.RemoveAt(1);
        Assert.Null(SubtitleAutoSelect.ResolveExplicitPosition(version, click));
        Assert.Null(Resolve());
    }

    [Fact]
    public void IndistinguishableSidecarsCannotInheritARemovedClickOrClaimReservedIndexes()
    {
        var version = new FileVersion { FileId = 42, SubtitleTracks = [
            new() { External = true }, new() { External = true }, new() { External = true }] };
        var click = new SubtitleTrackSignature { Source = "external" };
        Assert.Equal(1, SubtitleAutoSelect.BindExplicitStream(click, 42, version.SubtitleTracks, 1));
        Assert.Equal(1, SubtitleAutoSelect.ResolveExplicitPosition(version, click));
        version.SubtitleTracks.RemoveAt(1);
        Assert.Null(SubtitleAutoSelect.ResolveExplicitPosition(version, click));
        version.SubtitleTracks.Add(new() { External = true, Index = 0 });
        var tracks = SubtitleAutoSelect.BuildCandidates(version.SubtitleTracks, catalogPositions: true);
        Assert.Equal(new int?[] { null, null, 0 }, tracks.Select(t => t.PreferenceIndex));
    }

    [Fact]
    public void ExternalClickSurvivesRefreshButNotMissingOrAmbiguousIdentities()
    {
        var version = new FileVersion { FileId = 42, SubtitleTracks = [
            new() { Index = 1, Codec = "srt" }, new() { External = true, Codec = "srt" },
            new() { External = true, Index = 1, Codec = "srt" }] };
        var session = new PlaybackStartResponse { MediaFileId = 42, SubtitleUrls = [
            new() { Index = 0, Source = "external", Codec = "srt" },
            new() { Index = 1, Source = "external", Codec = "srt" }] };
        var signature = new SubtitleTrackSignature { Source = "external", Codec = "srt", ExplicitStream = (42, 1) };
        var intent = DetailPlaybackIntent.Create(version, null, null, false, null, 2, signature);
        SubtitleTrackInfo? Resolve() => SubtitleAutoSelect.ResolveExplicit(version, session, intent.SubtitleIndex, intent.SubtitleSignature!);
        version.SubtitleTracks.Reverse(1, 2);
        Assert.Equal(1, SubtitleAutoSelect.ResolveExplicitPosition(version, signature));
        Assert.Same(session.SubtitleUrls[1], Resolve());
        Assert.Equal(0, SubtitleAutoSelect.CatalogPreferenceIndex(version.SubtitleTracks, 2));
        version.SubtitleTracks[2].Index = 1;
        Assert.Null(SubtitleAutoSelect.ResolveExplicitPosition(version, signature));
        Assert.Null(Resolve());
        version.SubtitleTracks[2].Index = 0;
        version.SubtitleTracks.RemoveAt(1);
        Assert.Null(SubtitleAutoSelect.ResolveExplicitPosition(version, signature));
        Assert.Null(Resolve());
    }

    [Fact]
    public void UnreliableExternalOrdinalsCannotSupplyAPreferenceIndex()
    {
        var version = new FileVersion { FileId = 42, SubtitleTracks = [
            new() { External = true, Index = 0 }, new() { External = true, Index = 1 }] };
        var detail = new WatchDetailResponse { Versions = [version] };
        var session = new PlaybackStartResponse { MediaFileId = 42, SubtitleUrls = [
            new() { Index = 1, Source = "external" }, new() { Index = 1, Source = "external", StreamIndex = 8 }] };
        var picked = session.SubtitleUrls[1];
        void Unmapped()
        {
            Assert.Equal(-1, SubtitleAutoSelect.PlaybackPreferenceIndex(picked, session, detail));
            var candidate = SubtitleAutoSelect.BuildCandidates(session.SubtitleUrls, version.SubtitleTracks)[1];
            Assert.Null(candidate.PreferenceIndex);
            Assert.Null(candidate.LegacyLabel);
        }
        Unmapped();
        picked.Index = 11;
        Unmapped();
        picked.Index = 0;
        version.SubtitleTracks[1].Index = 0;
        Unmapped();
        version.SubtitleTracks[1].Index = 1;
        picked.Language = "es";
        Unmapped();
        picked.Language = "";
        picked.NativeTitle = "Full";
        version.SubtitleTracks[0].Title = "Signs";
        Unmapped();
    }

    [Fact]
    public void AnonymousPreferenceUsesTheSavedStreamAcrossCatalogAndPlaybackNamespaces()
    {
        VersionSubtitleTrack[] tracks = [new() { Index = 16, Codec = "srt" }, new() { Index = 27, Codec = "srt" }];
        var options = new SubtitleAutoSelect.Options("always", SubtitleAutoSelect.BuildCandidates(tracks, catalogPositions: true),
            "", null, null, false, Anonymous(), SavedTrackIndex: 27);
        Assert.Equal(1, SubtitleAutoSelect.Resolve(options));
        SubtitleTrackInfo[] inventory = [
            new() { Index = 0, Source = "external", Codec = "srt" },
            new() { Index = 1, Source = "embedded", StreamIndex = 16, Codec = "srt" },
            new() { Index = 2, Source = "embedded", StreamIndex = 27, Codec = "srt" }];
        Assert.Equal(2, SubtitleAutoSelect.Resolve(options with { Tracks = SubtitleAutoSelect.BuildCandidates(inventory, tracks) }));
        inventory[2].Language = "en";
        Assert.Equal(1, SubtitleAutoSelect.Resolve(options with { Tracks = SubtitleAutoSelect.BuildCandidates(inventory, tracks) }));
    }

    [Fact]
    public void RefreshedEmbeddedMetadataMustAgreeWithTheGrantedStream()
    {
        var version = new FileVersion { FileId = 42, SubtitleTracks = [new() { Index = 27 }] };
        var click = new SubtitleTrackSignature { Source = "embedded", ExplicitStream = (42, 27) };
        var session = new PlaybackStartResponse { MediaFileId = 42, SubtitleUrls = [
            new() { Index = 0, StreamIndex = 27, Source = "embedded", Codec = "subrip", NativeTitle = "Full" }] };
        SubtitleTrackInfo? Resolve() => SubtitleAutoSelect.ResolveExplicit(version, session, 0, click);
        Assert.Same(session.SubtitleUrls[0], Resolve());
        version.SubtitleTracks[0].Title = "Signs";
        version.SubtitleTracks[0].Codec = "srt";
        Assert.Equal(0, SubtitleAutoSelect.ResolveExplicitPosition(version, click));
        Assert.Null(Resolve());
        session.SubtitleUrls[0].NativeTitle = "Signs";
        Assert.Same(session.SubtitleUrls[0], Resolve());
        session.SubtitleUrls[0].Codec = "ass";
        Assert.Null(Resolve());
        session.SubtitleUrls[0].Codec = null;
        Assert.Same(session.SubtitleUrls[0], Resolve());
    }

    [Fact]
    public void ExplicitStreamSurvivesAWatchRefreshWithoutFollowingAReplacementRow()
    {
        var version = new FileVersion { FileId = 42, SubtitleTracks = [new() { Index = 16 }, new() { Index = 27 }] };
        var signature = Anonymous();
        signature.ExplicitStream = (version.FileId, version.SubtitleTracks[1].Index!.Value);
        var intent = DetailPlaybackIntent.Create(version, null, null, false, null, 1, signature);
        var refreshed = new FileVersion { FileId = 42, SubtitleTracks = [new() { Index = 16 }] };
        var session = new PlaybackStartResponse { MediaFileId = 42, SubtitleUrls = [
            new() { Index = 0, Source = "embedded", StreamIndex = 16, Codec = "srt" }] };
        SubtitleTrackInfo? Resolve() => SubtitleAutoSelect.ResolveExplicit(refreshed, session, intent.SubtitleIndex, intent.SubtitleSignature!);
        Assert.Null(Resolve());
        refreshed.SubtitleTracks.Add(new() { Index = 35 });
        session.SubtitleUrls.Add(new() { Index = 1, Source = "embedded", StreamIndex = 35, Codec = "srt" });
        Assert.Null(Resolve());
        refreshed.SubtitleTracks.Insert(0, new() { Index = 27 });
        session.SubtitleUrls.Add(new() { Index = 2, Source = "embedded", StreamIndex = 27, Codec = "srt" });
        Assert.Equal(2, Resolve()?.Index);
        foreach (var row in session.SubtitleUrls) row.StreamIndex = null;
        Assert.Null(Resolve());
        refreshed.FileId = session.MediaFileId = 99;
        Assert.Equal(0, Resolve()?.Index);
    }

    [Fact]
    public void ExplicitPickUsesTheMatchingFilesStreamAndNeverReusesTheOtherFilesPosition()
    {
        var version = new FileVersion { FileId = 42, SubtitleTracks = [
            new() { External = true, Index = 0, Codec = "srt" },
            new() { Index = 12, Codec = "srt" }, new() { Index = 19, Codec = "srt" }] };
        var session = new PlaybackStartResponse { MediaFileId = 42, SubtitleUrls = [
            new() { Index = 12, Source = "external", Codec = "srt" },
            new() { Index = 8, Source = "embedded", StreamIndex = 19, Codec = "srt", TrackId = "second" },
            new() { Index = 13, Source = "embedded", StreamIndex = 12, Codec = "srt", TrackId = "first" }] };
        Assert.Equal(13, SubtitleAutoSelect.ResolveExplicit(version, session, 1, Anonymous())?.Index);
        session.SelectedSubtitleTrackId = "second";
        session.SelectedSubtitleTrackIndex = 13;
        Assert.Equal(8, SubtitleAutoSelect.GrantedIndex(session));
        session.SelectedSubtitleTrackId = "obsolete";
        Assert.Null(SubtitleAutoSelect.GrantedIndex(session));
        session.MediaFileId = 99;
        Assert.Equal(8, SubtitleAutoSelect.ResolveExplicit(version, session, 1, Anonymous())?.Index);
        session.MediaFileId = 42;
        session.SubtitleUrls[2].Unplayable = true;
        Assert.Null(SubtitleAutoSelect.ResolveExplicit(version, session, 1, Anonymous()));
        session.SubtitleUrls[2].Unplayable = false;
        session.SubtitleUrls[1].StreamIndex = 25;
        Assert.Null(SubtitleAutoSelect.ResolveExplicit(version, session, 2, Anonymous()));
        session.SubtitleUrls.RemoveAt(1);
        Assert.Null(SubtitleAutoSelect.ResolveExplicit(version, session, 2, Anonymous()));
        session.SubtitleUrls[1].StreamIndex = null;
        Assert.Equal(13, SubtitleAutoSelect.ResolveExplicit(version, session, 2, Anonymous())?.Index);
    }

    [Fact]
    public async Task TheWireNeverPersistsAnUnknownLanguageAndOnlyCommittedChangesRetirePrefetches()
    {
        using var wire = new Wire();
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://subtitles.example.test");
        client.SetProfile("viewer");
        var api = new PlaybackApi(client);
        var changed = new List<string>();
        api.SubtitlePreferenceChanged += changed.Add;
        await api.SaveSubtitlePrefsAsync("series", new() {
            SubtitleLanguage = "  UnKnown ", SubtitleTrackIndex = 6, SubtitleMode = "always", TrackSignature = Anonymous() });
        Assert.Equal("", wire.Body.GetProperty("subtitle_language").GetString());
        var signature = wire.Body.GetProperty("track_signature");
        Assert.Equal("", signature.GetProperty("language").GetString());
        Assert.Equal("", signature.GetProperty("label").GetString());
        Assert.Equal(6, wire.Body.GetProperty("subtitle_track_index").GetInt32());
        await api.DeleteSubtitlePrefsAsync("series");
        wire.Status = HttpStatusCode.BadRequest;
        await Assert.ThrowsAsync<ApiException>(() => api.DeleteSubtitlePrefsAsync("other"));
        Assert.Equal(new[] { "series", "series" }, changed);
    }

    [Theory]
    [InlineData("srt", "srt", "subrip")]
    [InlineData("subrip", "subrip", "srt")]
    [InlineData("subrip", "srt", "subrip")]
    public async Task FreshWatchRestoresTheSecondAnonymousStreamAcrossCodecAliases(
        string savedCodec, string effectiveCodec, string catalogCodec)
    {
        using var wire = new Wire { Watch = JsonSerializer.Serialize(new
        {
            content_id = "episode", series_id = "series", effective_subtitle_mode = "always", effective_subtitle_language = "",
            effective_subtitle_track_signature = new { source = "embedded", codec = effectiveCodec },
            versions = new[] { new { file_id = "42", subtitle_tracks = new[] {
                new { index = 16, codec = catalogCodec }, new { index = 27, codec = catalogCodec } } } },
        }) };
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://subtitles.example.test");
        client.SetProfile("viewer");
        var api = new PlaybackApi(client);
        await api.SaveSubtitlePrefsAsync("series", new() { SubtitleMode = "always", SubtitleTrackIndex = 27,
            TrackSignature = new() { Source = "embedded", Codec = savedCodec } });
        var fresh = await api.GetWatchDetailAsync("episode");
        Assert.Equal(27, fresh.SavedSubtitleTrackIndex);
        var catalog = SubtitleAutoSelect.BuildCandidates(fresh.Versions.Single().SubtitleTracks, catalogPositions: true);
        Assert.Equal(1, SubtitleAutoSelect.Resolve(new("always", catalog, "", null, null, false,
            fresh.EffectiveSubtitleTrackSignature, SavedTrackIndex: fresh.SavedSubtitleTrackIndex)));
        Assert.Null(SubtitleAutoSelect.FindSignatureMatch(catalog, new() { Source = "embedded" }));
    }

    private sealed class Wire : HttpMessageHandler
    {
        public JsonElement Body;
        public string? Watch;
        public HttpStatusCode Status = HttpStatusCode.NoContent;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get && Watch != null)
                return new(HttpStatusCode.OK) { Content = new StringContent(request.RequestUri!.AbsolutePath switch
                {
                    "/api/v2/watch/episode" => Watch,
                    "/api/v2/subtitle-prefs/series" => Body.GetRawText(),
                    _ => throw new InvalidOperationException(),
                }) };
            if (request.Content != null)
                Body = JsonSerializer.Deserialize<JsonElement>(await request.Content.ReadAsStringAsync(ct));
            return new(Status) { Content = new StringContent("{}") };
        }
    }
}
