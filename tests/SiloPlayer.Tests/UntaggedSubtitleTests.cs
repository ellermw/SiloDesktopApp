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

    private sealed class Wire : HttpMessageHandler
    {
        public JsonElement Body;
        public HttpStatusCode Status = HttpStatusCode.NoContent;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content != null)
                Body = JsonSerializer.Deserialize<JsonElement>(await request.Content.ReadAsStringAsync(ct));
            return new(Status) { Content = new StringContent("{}") };
        }
    }
}
