using System.Text.Json;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class SubtitleSelectionConformanceTests
{
    private static readonly IReadOnlyDictionary<string, SelectionCase> Cases = ReadCases();

    public static IEnumerable<object[]> CaseNames => Cases.Keys.Select(name => new object[] { name });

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
            test.PreferredLanguage, test.AudioLanguage, null, test.ShowForced, test.TrackSignature));

        Assert.Equal(test.ExpectedIndex, actual);
    }

    private static IReadOnlyDictionary<string, SelectionCase> ReadCases()
    {
        // Copied verbatim from Silo-Server/silo-server b21744ba97aabd33569629c2f18dacc4ea77b134,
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
        bool ShowForced, SubtitleTrackSignature? TrackSignature, Track[] Tracks, int? ExpectedIndex);

    private sealed record Track(int Index, string? Language, string? Source, string? Codec, string? Title,
        bool Forced, bool HearingImpaired, bool BurnIn, bool Unplayable);
}
