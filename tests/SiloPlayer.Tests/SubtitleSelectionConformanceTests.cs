using System.Text.Json;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class SubtitleSelectionConformanceTests
{
    private static readonly IReadOnlyDictionary<string, SelectionCase> Cases = ReadCases();

    public static IEnumerable<object[]> CaseNames => Cases.Keys.Select(name => new object[] { name });

    [Theory]
    [InlineData("auto", "", true, 3)]
    [InlineData("always", null, true, 3)]
    [InlineData("always", null, false, null)]
    public void WithoutAPreferenceOnlyForcedAudioCanPlay(string mode, string? preferred, bool forced, int? expected)
    {
        SubtitleAutoSelect.SubtitleCandidate[] tracks =
            [new(2, "es", "embedded", false), new(3, "eng", "embedded", true)];
        Assert.Equal(expected, SubtitleAutoSelect.Resolve(new(mode, tracks, preferred, "en", null, forced,
            FallbackLanguage: "es")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("und")]
    [InlineData("unknown")]
    [InlineData("original")]
    [InlineData("x-silo-original")]
    public void IgnoredFallbackDoesNotEnableForcedAudio(string? fallback)
    {
        SubtitleAutoSelect.SubtitleCandidate[] tracks = [new(3, "eng", "embedded", true)];
        Assert.Null(SubtitleAutoSelect.Resolve(new("always", tracks, null, "en", null, true, FallbackLanguage: fallback)));
        Assert.Null(SubtitleAutoSelect.Resolve(new("auto", tracks, "", "en", null, true, FallbackLanguage: fallback)));
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void PlaybackStartSelectsTheContractTrack(string name)
    {
        var test = Cases[name];
        var playbackTracks = test.Tracks.Select(track => new SubtitleTrackInfo
        {
            Index = track.Index,
            Language = track.Language ?? "",
            Source = track.Source,
            Codec = track.Codec,
            Label = track.Title ?? track.Language ?? $"Track {track.Index}",
            Forced = track.Forced,
            HearingImpaired = track.HearingImpaired,
            Unplayable = track.Unplayable,
            Delivery = track.BurnIn ? "burn_in_only" : null,
        });

        var actual = SubtitleAutoSelect.Resolve(new(test.Mode, SubtitleAutoSelect.BuildCandidates(playbackTracks),
            test.PreferredLanguage, test.AudioLanguage, null, test.ShowForced, test.TrackSignature,
            FallbackLanguage: test.FallbackLanguage));

        Assert.Equal(test.ExpectedIndex, actual);
    }

    private static IReadOnlyDictionary<string, SelectionCase> ReadCases()
    {
        // Copied verbatim from Silo-Server/silo-server d875cae7d631f32685bc21f40a49b5aa3313de6e,
        // contracts/playback/subtitle-selection-conformance.json.
        const string relativePath = "tests/SiloPlayer.Tests/Fixtures/PlaybackV2/subtitle-selection-conformance.json";
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, relativePath);
            if (!File.Exists(path)) continue;

            var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
            return fixture!.Cases.ToDictionary(test => test.Name, StringComparer.Ordinal);
        }

        throw new FileNotFoundException("Cannot locate subtitle selection conformance cases.", relativePath);
    }

    private sealed record Fixture(SelectionCase[] Cases);

    private sealed record SelectionCase(string Name, string Mode, string? PreferredLanguage, string? AudioLanguage,
        string? FallbackLanguage, bool ShowForced, SubtitleTrackSignature? TrackSignature, Track[] Tracks, int? ExpectedIndex);

    private sealed record Track(int Index, string? Language, string? Source, string? Codec, string? Title,
        bool Forced, bool HearingImpaired, bool BurnIn, bool Unplayable);
}
