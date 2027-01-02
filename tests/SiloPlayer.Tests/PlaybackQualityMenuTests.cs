using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Services.PlaybackMenus;

namespace SiloPlayer.Tests;

public sealed class PlaybackQualityMenuTests
{
    private static readonly FileVersion[] Versions =
    [new() { FileId = 41, Resolution = "1080p", CodecVideo = "hevc" },
     new() { FileId = 71, Resolution = "2160p", CodecVideo = "av1", Hdr = true }];

    private static PlaybackStartResponse Session(string active = "720p") => new()
    {
        ProtocolVersion = 3, MediaFileId = 41, ActiveQuality = active,
        AvailableQualities = [new() { Label = "original", PreservesSource = true },
            new() { Label = "720p", DisplayName = "720p • balanced", BitrateKbps = 2500 },
            new() { Label = "server-custom", DisplayName = "Server option", BitrateKbps = 900 }],
    };

    [Fact]
    public void AutoCheckmarkRepresentsIntentAndDeliveryRemainsExplicit()
    {
        var rows = PlaybackQualityMenuModel.Build(Versions, Session(), "auto", 71, false, false, "2 Mbps after buffering");
        var auto = Assert.Single(rows.Where(r => r.Id == "quality:auto"));
        Assert.True(auto.IsCurrent);
        Assert.Contains("limited after buffering", auto.Title);
        Assert.Contains("720p", auto.Metadata);
        Assert.False(Assert.Single(rows.Where(r => r.Id == "quality:720p")).IsCurrent);
        Assert.DoesNotContain(rows, r => r.Id == "quality:original");
        Assert.Contains(rows, r => r.Id == "quality:server-custom");
        Assert.False(Assert.Single(rows.Where(r => r.Id == "quality:server-custom")).IsEnabled);
    }

    [Fact]
    public void AcceptedAndRequestedVersionsAreDifferentStates()
    {
        var rows = PlaybackQualityMenuModel.Build(Versions, Session(), "720p", 71, false, true, "");
        var playing = Assert.Single(rows.Where(r => r.Id == "file:41"));
        var requested = Assert.Single(rows.Where(r => r.Id == "file:71"));
        Assert.True(playing.IsCurrent); Assert.False(playing.IsPending);
        Assert.False(requested.IsCurrent); Assert.True(requested.IsPending);
        Assert.Contains("Playing", playing.Badges); Assert.Contains("Requested", requested.Badges);
        Assert.All(rows.Where(r => r.Kind != PlaybackQualityMenuOptionKind.Information), r => Assert.False(r.IsEnabled));
    }

    [Fact]
    public void RoomExplainsLockedVersionButRetainsViewerQuality()
    {
        var rows = PlaybackQualityMenuModel.Build(Versions, Session(), "720p", 41, true, false, "");
        Assert.DoesNotContain(rows, r => r.Kind == PlaybackQualityMenuOptionKind.Version);
        Assert.Contains(rows, r => r.Kind == PlaybackQualityMenuOptionKind.Information && r.Metadata.Contains("room", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(rows, r => r.Id == "quality:720p" && r.IsEnabled && r.IsCurrent);
    }

    [Fact]
    public void ProtocolThreeEmptyLadderDoesNotInventLegacyQualityOptions()
    {
        var session = Session(); session.AvailableQualities.Clear();
        var rows = PlaybackQualityMenuModel.Build(Versions, session, "", 41, false, false, "");
        Assert.DoesNotContain(rows, r => r.Kind == PlaybackQualityMenuOptionKind.Quality);
    }

    [Fact]
    public void DeliveredUnadvertisedRungDoesNotLightRequestedFixedChoice()
    {
        var rows = PlaybackQualityMenuModel.Build(Versions, Session("original"), "", 41, false, false, "");
        Assert.DoesNotContain(rows, r => r.Kind == PlaybackQualityMenuOptionKind.Quality && r.IsCurrent);
    }

    [Fact]
    public void VersionLabelsNeverExposeSourcePathsAndRetainServerFileIds()
    {
        var versions = Versions.Select(v => new FileVersion { FileId = v.FileId, Resolution = v.Resolution,
            CodecVideo = v.CodecVideo, FileName = "private-file", FilePath = "private-path", Hdr = v.Hdr }).ToArray();
        var rows = PlaybackQualityMenuModel.Build(versions, Session(), "auto", 41, false, false, "");
        Assert.Equal([41, 71], rows.Where(r => r.Kind == PlaybackQualityMenuOptionKind.Version).Select(r => r.FileId));
        Assert.All(rows, r => { Assert.DoesNotContain("private", r.Title); Assert.DoesNotContain("private", r.Metadata); });
        Assert.Contains(rows, r => r.Title.Contains("AV1") && r.Title.Contains("HDR"));
    }

    private static FileVersion Source(int id, string? key = null, string? raw = null, int? part = null) => new()
    {
        FileId = id, Resolution = "1080p", CodecVideo = "hevc", EditionKey = key, EditionRaw = raw,
        PresentationPartIndex = part, PresentationPartTotal = part == null ? null : 2,
    };

    private static string[] SourceTitles(params FileVersion[] files) => PlaybackQualityMenuModel
        .Build(files, Session(), "auto", null, false, false, "")
        .Where(row => row.Kind == PlaybackQualityMenuOptionKind.Version).Select(row => row.Title).ToArray();

    [Fact]
    public void SourceRowsNameEditionsAndPartsAsTheWebMenuDoes()
    {
        // QualityMenu.test.tsx: cuts and parts at identical quality.
        Assert.Equal(
            ["Standard · 1080p HEVC", "Extended Cut · 1080p HEVC · Part 1", "Extended Cut · 1080p HEVC · Part 2",
                "Director’s Cut · 1080p HEVC"],
            SourceTitles(Source(7), Source(8, "extended_cut", part: 1), Source(9, "extended_cut", part: 2),
                Source(10, "directors_cut", "  Director’s Cut ")));
    }

    [Fact]
    public void SourceRowsWithoutEditionsNameNoneAndLeaveNoEmptySeparators()
    {
        var bare = new FileVersion { FileId = 12, EditionRaw = "  " };
        var single = Source(13);
        single.PresentationPartIndex = single.PresentationPartTotal = 1;
        Assert.Equal(["1080p HEVC · Part 2", "Version 12", "1080p HEVC"], SourceTitles(Source(11, part: 2), bare, single));

        var named = new FileVersion { FileId = 14, EditionKey = "imax_enhanced" };
        Assert.Equal(["IMAX Enhanced", "Standard"], SourceTitles(named, new FileVersion { FileId = 15 }));
    }

    [Theory]
    [InlineData(null, null, "Version 12")]
    [InlineData(null, 2, "Version 12 · Part 2")]
    [InlineData("Extended Cut", null, "Extended Cut")]
    [InlineData("Extended Cut", 2, "Extended Cut · Part 2")]
    public void BlankQualityComponentsLeaveNoEmptySeparators(string? edition, int? part, string expected)
    {
        var file = Source(12, raw: edition, part: part);
        file.Resolution = "   ";
        file.CodecVideo = "\t ";
        Assert.Equal(expected, SourceTitles(file, Source(13))[0]);
    }

    [Fact]
    public void SourceQualityTrimsEachComponent()
    {
        var file = new FileVersion { FileId = 12, Resolution = " 1080p ", CodecVideo = " hevc " };
        Assert.Equal("1080p HEVC", SourceTitles(file, Source(13))[0]);
    }

    [Fact]
    public void RightToLeftEditionNameCannotTakeTheResolutionDigitsToItsSide()
    {
        var title = SourceTitles(Source(16, raw: "גרסה מורחבת"), Source(17))[0];
        Assert.Equal("\u200E\u202Bגרסה מורחבת\u202C\u200E · 1080p HEVC", title);
        // A right-to-left interface keeps its own direction around any name.
        Assert.Equal("\u200F\u202AExtended Cut\u202C\u200F", EditionNames.Isolated("Extended Cut", rightToLeftLine: true));
        Assert.Equal("Director’s Cut", EditionNames.Isolated("Director’s Cut", rightToLeftLine: false));
    }

    [Theory]
    [InlineData(null, "extended_cut", "Extended Cut")]
    [InlineData(" Final Cut ", "ignored_key", "Final Cut")]
    [InlineData("  ", "imax-open-matte", "IMAX Open Matte")]
    [InlineData(null, null, "")]
    public void EditionNamePrefersTheSuppliedCutName(string? raw, string? key, string expected) =>
        Assert.Equal(expected, EditionNames.Name(raw, key));
}
