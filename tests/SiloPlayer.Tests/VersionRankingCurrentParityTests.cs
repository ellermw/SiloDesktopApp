using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class VersionRankingCurrentParityTests
{
    [Fact]
    public void ChannelsRankOnlySingleFilesOfTheScheduledRuntimeAndEdition()
    {
        var scheduled = Version(1, "2160p", "theatrical");
        scheduled.Duration = 100;
        var shorter = Version(2, "1080p", "theatrical");
        shorter.Duration = 95;
        var longCut = Version(3, "720p", "theatrical");
        longCut.Duration = 105.1;
        var multipart = Version(4, "480p", "theatrical");
        multipart.Duration = 100;
        multipart.PresentationPartTotal = 2;
        var otherEdition = Version(5, "720p", "extended");
        otherEdition.Duration = 100;

        Assert.Same(shorter, DetailVersionRanking.SelectChannelVersion(1, [longCut, multipart, otherEdition, scheduled, shorter], null, "1080p"));
        Assert.Same(scheduled, DetailVersionRanking.SelectChannelVersion(1, [longCut, multipart, otherEdition, scheduled], null, "1080p"));
    }

    [Fact]
    public void AChannelsMultipartVariantCannotReplaceOrBeReplacedByASingleFile()
    {
        var single = Version(1, "2160p", "standard");
        var first = Version(2, "1080p", "standard");
        var second = Version(3, "1080p", "standard");
        single.Duration = first.Duration = second.Duration = 100;
        var parts = Variant("standard", 2, first);
        parts.PartCount = 2;
        parts.Parts.Add(new() { PartIndex = 1, Versions = [second] });
        var detail = new WatchDetailResponse
        {
            Versions = [single, first, second], PlaybackVariants = [Variant("standard", 1, single), parts],
        };

        Assert.Same(single, DetailVersionRanking.SelectChannelVersion(1, detail.Versions, detail.PlaybackVariants, "1080p"));
        Assert.Same(first, DetailVersionRanking.SelectChannelVersion(2, detail.Versions, detail.PlaybackVariants, "2160p"));
        Assert.Same(second, DetailVersionRanking.SelectChannelVersion(3, detail.Versions, detail.PlaybackVariants, "2160p"));
        Assert.Null(DetailVersionRanking.ResolveChannelVersion(single, detail, new() { MediaFileId = 2 }));
        Assert.Null(DetailVersionRanking.ResolveChannelVersion(first, detail, new() { MediaFileId = 1 }));
    }

    [Fact]
    public void AChannelChecksTheEffectivePlanAgainstTheOriginalSlotNotTheClientPick()
    {
        var scheduled = Version(1, "2160p", "standard");
        var picked = Version(2, "1080p", "standard");
        var longer = Version(3, "720p", "standard");
        var other = Version(4, "720p", "extended");
        scheduled.Duration = other.Duration = 100;
        picked.Duration = 105;
        longer.Duration = 110;
        var detail = new WatchDetailResponse { Versions = [scheduled, picked, longer, other] };
        FileVersion? Resolve(int id, double duration) => DetailVersionRanking.ResolveChannelVersion(scheduled, detail,
            new() { MediaFileId = id, DurationSeconds = duration });

        Assert.Same(picked, DetailVersionRanking.SelectChannelVersion(1, detail.Versions, null, "1080p"));
        Assert.Same(picked, Resolve(2, 105));
        Assert.Null(Resolve(2, 110));
        Assert.Null(Resolve(3, 110));
        Assert.Null(Resolve(4, 100));
        Assert.Null(Resolve(99, 100));
    }

    [Fact]
    public void DirectPlaybackOpensTheFirstServerVariant()
    {
        var standard = Variant("standard", 1, Version(1, "1080p", "standard"));
        var theatrical = Variant("theatrical", 2, Version(2, "2160p", "theatrical"));
        var directors = Variant("directors_cut", 3, Version(3, "2160p", "directors_cut"));
        var versions = new[] { standard.Parts[0].Versions[0], theatrical.Parts[0].Versions[0], directors.Parts[0].Versions[0] };

        var selected = VersionRanking.SelectDefaultPlaybackVariantVersion(
            versions,
            [directors, theatrical, standard],
            userData: null,
            qualityPreference: null);

        Assert.Equal(3, selected?.FileId);
    }

    [Fact]
    public void EffectiveEditionKeyWinsAndUsesThatVariantsDefaultFile()
    {
        var standard = Variant("standard", 1, Version(1, "2160p", "standard"));
        var imax = Variant("imax", 7, Version(7, "1080p", "imax"));
        var versions = new[] { standard.Parts[0].Versions[0], imax.Parts[0].Versions[0] };

        var selected = VersionRanking.SelectDefaultPlaybackVariantVersion(
            versions,
            [standard, imax],
            userData: null,
            qualityPreference: null,
            preferredEditionKey: "imax");

        Assert.Equal(7, selected?.FileId);
    }

    [Fact]
    public void LastFileRecallsEditionButAutoUsesTheCap()
    {
        var standard = Variant("standard", 1, Version(1, "1080p", "standard"));
        var imax = Variant("imax", 7, Version(7, "2160p", "imax"), Version(8, "1080p", "imax"));
        var versions = standard.Parts[0].Versions.Concat(imax.Parts[0].Versions).ToList();

        var selected = VersionRanking.SelectDefaultPlaybackVariantVersion(
            versions,
            [standard, imax],
            new WatchUserData { LastFileId = 8, LastEditionKey = "imax" },
            qualityPreference: null);

        Assert.Equal(7, selected?.FileId);
        Assert.Equal(8, VersionRanking.SelectDefaultPlaybackVariantVersion(versions,
            [standard, imax], new() { LastFileId = 8 }, "1080p")?.FileId);
    }

    [Fact]
    public void MissingEffectiveEditionFallsBackToRememberedUnnamedEdition()
    {
        var standard = Version(1, "2160p", "standard");
        var unnamed = Version(2, "1080p", "");
        var variants = new[] { Variant("standard", 1, standard), Variant("", 2, unnamed) };
        Assert.Same(unnamed, VersionRanking.SelectDefaultPlaybackVariantVersion([standard, unnamed], variants,
            new() { LastEditionKey = "", LastFileId = 1 }, "auto", "missing"));
    }

    [Fact]
    public void ScopedPartDefaultBeatsTheCapAndTheRememberedEdition()
    {
        var standard = Version(1, "1080p", "standard");
        var scoped = Version(2, "2160p", "theatrical");
        var fitting = Version(3, "1080p", "theatrical");
        var variants = new[] { Variant("theatrical", 2, fitting, scoped), Variant("standard", 1, standard) };
        Assert.Same(scoped, VersionRanking.SelectDefaultPlaybackVariantVersion([standard, fitting, scoped], variants,
            new() { LastEditionKey = "standard" }, "1080p"));
    }

    [Fact]
    public void SelectedFileSummaryUsesItsHighestRankedAudioTrack()
    {
        var selected = new FileVersion
        {
            CodecAudio = "aac",
            AudioTracks =
            [
                new AudioTrackInfo { Codec = "aac" },
                new AudioTrackInfo { Codec = "truehd" },
            ],
        };

        var attributes = VersionRanking.PickBestAttributes([selected], qualityPreference: null);

        Assert.Equal("TrueHD", attributes?.AudioLabel);
    }

    private static PlaybackVariant Variant(string editionKey, int defaultFileId, params FileVersion[] versions) => new()
    {
        VariantId = editionKey,
        EditionKey = editionKey,
        PartCount = 1,
        DefaultFileId = defaultFileId,
        Parts =
        [
            new PlaybackVariantPart
            {
                PartIndex = 0,
                DefaultFileId = defaultFileId,
                Versions = versions.ToList(),
            },
        ],
    };

    private static FileVersion Version(int id, string resolution, string editionKey) => new()
    {
        FileId = id,
        Resolution = resolution,
        EditionKey = editionKey,
        CodecVideo = "hevc",
        CodecAudio = "truehd",
        Hdr = resolution == "2160p",
    };
}
