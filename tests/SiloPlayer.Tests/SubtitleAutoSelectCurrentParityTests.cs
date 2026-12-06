using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public class SubtitleAutoSelectCurrentParityTests
{
    [Fact]
    public void AlwaysModePrefersExactPersistedTrackSignature()
    {
        var tracks = new[]
        {
            new SubtitleAutoSelect.SubtitleCandidate(1, "eng", "external", false, "srt", "English"),
            new SubtitleAutoSelect.SubtitleCandidate(2, "eng", "embedded", false, "ass", "Signs & Songs"),
        };
        var signature = new SubtitleTrackSignature
        {
            Source = "embedded",
            Language = "eng",
            Codec = "ass",
            Label = "Signs & Songs",
        };

        var selected = SubtitleAutoSelect.Resolve(new SubtitleAutoSelect.Options(
            "always", tracks, "en", "jpn", null, true, signature));

        Assert.Equal(2, selected);
    }

    [Fact]
    public void SameSourceTextTrackBeatsBitmapTrack()
    {
        var tracks = new[]
        {
            new SubtitleAutoSelect.SubtitleCandidate(4, "eng", "external", false, "pgs", "English PGS"),
            new SubtitleAutoSelect.SubtitleCandidate(7, "eng", "external", false, "srt", "English SRT"),
        };

        var selected = SubtitleAutoSelect.Resolve(new SubtitleAutoSelect.Options(
            "always", tracks, "eng", "jpn", null, true));

        Assert.Equal(7, selected);
    }

    [Theory]
    [InlineData("por_BR", 9)]
    [InlineData("pt-AO", 7)]
    public void ExactTagThenBareLanguageOutweighTrackPriority(string preference, int expected)
    {
        SubtitleAutoSelect.SubtitleCandidate[] tracks =
        [
            new(3, "pt-PT", "embedded", false, "srt"),
            new(7, "pt", "external", true, "srt"),
            new(9, "pt-BR", "downloaded", true, "srt", HearingImpaired: true),
        ];

        Assert.Equal(expected, SubtitleAutoSelect.Resolve(new("always", tracks, preference, "ja", null, true)));
    }

    [Theory]
    [InlineData("always", "nor", 7)]
    [InlineData("always", "nob", 7)]
    [InlineData("auto", "nor", 7)]
    [InlineData("auto", "nob", 7)]
    [InlineData("always", "nn", null)]
    public void NorwegianPreferenceMatchesNorwegianAndBokmalTracks(string mode, string language, int? expected)
    {
        SubtitleAutoSelect.SubtitleCandidate[] tracks = [new(7, language, "embedded", false, "srt")];

        Assert.Equal(expected, SubtitleAutoSelect.Resolve(new(mode, tracks, "no", "ja", null, false)));
    }

    [Theory]
    [InlineData("nor")]
    [InlineData("nob")]
    public void AutoSuppressesFullSubtitlesWhenAudioMatchesNorwegianPreference(string audioLanguage)
    {
        SubtitleAutoSelect.SubtitleCandidate[] tracks = [new(7, "no", "embedded", false, "srt")];

        Assert.Null(SubtitleAutoSelect.Resolve(new("auto", tracks, "no", audioLanguage, null, false)));
    }

    [Theory]
    [InlineData("nor")]
    [InlineData("nob")]
    public void ForcedNorwegianSubtitlesMatchAudioAliases(string audioLanguage)
    {
        SubtitleAutoSelect.SubtitleCandidate[] tracks = [new(7, "no", "embedded", true, "srt")];

        Assert.Equal(7, SubtitleAutoSelect.Resolve(new("off", tracks, "no", audioLanguage, null, true)));
    }

    [Fact]
    public void PublishedBurnInLosesToAClientRenderedTrack()
    {
        var tracks = SubtitleAutoSelect.BuildCandidates(
        [
            new SubtitleTrackInfo { Index = 3, Language = "en", Source = "embedded", Codec = "ass", Delivery = "burn_in_only" },
            new SubtitleTrackInfo { Index = 7, Language = "en", Source = "external", Codec = "srt", Forced = true },
        ]);

        Assert.Equal(7, SubtitleAutoSelect.Resolve(new("always", tracks, "en", "ja", null, false)));
    }

    [Fact]
    public void WatchPreviewKeepsNativeCodecsAndSkipsUnavailableExternalFormats()
    {
        var tracks = SubtitleAutoSelect.BuildCandidates(
        [
            new VersionSubtitleTrack { Language = "en", External = true, Codec = "arib_caption" },
            new VersionSubtitleTrack { Language = "en", Codec = "arib_caption" },
            new VersionSubtitleTrack { Language = "en", External = true, Codec = "srt" },
        ]);

        Assert.Equal(new[] { 1, 2 }, tracks.Select(track => track.OriginalIndex));
        Assert.Equal(1, SubtitleAutoSelect.Resolve(new("always", tracks, "en", "ja", null, false)));
    }

    [Fact]
    public void SessionSubtitlePayloadBuildsFullParityCandidates()
    {
        var candidates = SubtitleAutoSelect.BuildCandidates(
        [
            new SubtitleTrackInfo
            {
                Index = 9,
                Language = "eng",
                Source = "downloaded",
                Codec = "srt",
                Label = "English SDH",
                HearingImpaired = true,
            },
        ]);

        var candidate = Assert.Single(candidates);
        Assert.Equal(9, candidate.OriginalIndex);
        Assert.Equal("downloaded", candidate.Source);
        Assert.Equal("srt", candidate.Codec);
        Assert.Equal("English SDH", candidate.Label);
        Assert.True(candidate.HearingImpaired);
    }
}
