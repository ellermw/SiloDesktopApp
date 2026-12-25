using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class PlaybackPartSequenceTests
{
    [Theory]
    [InlineData(1, 2, 4200, 3, 600)]
    [InlineData(3, 1, 600, 1, 4200)]
    [InlineData(3, 2, 600, 2, 0)]
    [InlineData(1, 2, 3600, 3, 0)]
    [InlineData(1, 2, double.NaN, 2, 0)]
    [InlineData(1, 2, double.PositiveInfinity, 2, 0)]
    public void VersionSwitchUsesThePointInTheItemAcrossEditions(int from, int to, double position,
        int expectedFile, double expectedPosition)
    {
        var detail = SplitAndSingle();
        var result = PlaybackPartSequence.ResolveVersionSwitch(detail, from,
            detail.Versions.Single(file => file.FileId == to), position);
        Assert.Equal(expectedFile, result.File.FileId);
        Assert.Equal(expectedPosition, result.Position);
    }

    [Fact]
    public void VersionSwitchKeepsTheLegacyRequestWhenThePartDurationIsUnknown()
    {
        var detail = SplitAndSingle();
        detail.PlaybackVariants[0].Parts[1].TotalDuration = null;
        var result = PlaybackPartSequence.ResolveVersionSwitch(detail, 1, detail.Versions[1], 4200);
        Assert.Equal((detail.Versions[1], 4200d), result);
    }

    [Theory]
    [InlineData(5500, 1, 5399)]
    [InlineData(3599, 5, 2599)]
    public void VersionSwitchMapsEditionsWithDifferentPartCounts(int sourcePosition, int expectedFile, int expectedPosition)
    {
        var detail = SplitAndSingle();
        var shortFirst = new FileVersion { FileId = 4, Duration = 1000 };
        var second = new FileVersion { FileId = 5, Duration = 2900 };
        var third = new FileVersion { FileId = 6, Duration = 2100 };
        detail.PlaybackVariants.Add(new()
        {
            PartCount = 3, Parts =
            [
                new() { PartIndex = 1, TotalDuration = 1000, Versions = [shortFirst] },
                new() { PartIndex = 2, TotalDuration = 2900, Versions = [second] },
                new() { PartIndex = 3, TotalDuration = 2100, Versions = [third] },
            ],
        });
        // The nested copy supplies the runtime when the top-level entry has none.
        detail.Versions.Add(new() { FileId = 5, Duration = 0 });
        var result = sourcePosition > 5400
            ? PlaybackPartSequence.ResolveVersionSwitch(detail, 6, detail.Versions[0], sourcePosition - 3900)
            : PlaybackPartSequence.ResolveVersionSwitch(detail, 2, shortFirst, sourcePosition);
        Assert.Equal(expectedFile, result.File.FileId);
        Assert.Equal(expectedPosition, result.Position);
    }

    [Theory]
    [InlineData(3500, 3550, 3499)]
    [InlineData(3500, 3500, 3499)]
    [InlineData(3500, 3499.5, 3499.5)]
    [InlineData(0, 3550, 3550)]
    [InlineData(double.NaN, 3550, 3550)]
    public void SamePartCopySwitchStaysInsideKnownDuration(double duration, double position, double expected)
    {
        var detail = SplitAndSingle();
        var shorter = new FileVersion { FileId = 4, Duration = duration };
        detail.PlaybackVariants[0].Parts[1].Versions.Add(shorter);
        Assert.Equal((shorter, expected), PlaybackPartSequence.ResolveVersionSwitch(detail, 2, shorter, position));
    }

    [Fact]
    public void ScopedInventoryDoesNotMistakeItsOnlyVisiblePartForTheLastPart()
    {
        var detail = SplitAndSingle();
        detail.PlaybackVariants[0].Parts.RemoveAt(0);
        Assert.False(PlaybackPartSequence.IsLastPart(detail, 2));
        Assert.Equal((0, 2), PlaybackPartSequence.PartOf(detail, 2));
        Assert.True(PlaybackPartSequence.HasLaterPart(detail, 2));
        Assert.Null(PlaybackPartSequence.NextFileId(detail, 2));
        Assert.False(PlaybackPartSequence.IsLastPart(detail, 999));
        detail.Versions[2].PresentationPartIndex = detail.Versions[2].PresentationPartTotal = 2;
        Assert.True(PlaybackPartSequence.IsLastPart(detail, 3));
        Assert.Equal((1, 2), PlaybackPartSequence.PartOf(detail, 3));
    }

    [Fact]
    public void MissingMiddlePartBlocksBothNextUpAndSkippingToTheThirdPart()
    {
        var detail = SplitAndSingle();
        var variant = detail.PlaybackVariants[0];
        variant.PartCount = 3;
        variant.Parts[0].PartIndex = 3;
        var part = PlaybackPartSequence.PartOf(detail, 2)!.Value;
        Assert.Equal((0, 3), part);
        Assert.False(NextUpPromptTiming.IsDue(30, 3600, 3590, part.Index, part.Count));
        Assert.True(PlaybackPartSequence.HasLaterPart(detail, 2));
        Assert.Null(PlaybackPartSequence.NextFileId(detail, 2));
        Assert.True(PlaybackPartSequence.IsLastPart(detail, 3));
    }

    private static WatchDetailResponse SplitAndSingle()
    {
        var single = new FileVersion { FileId = 1, Duration = 5400 };
        var first = new FileVersion { FileId = 2, Duration = 3600 };
        var second = new FileVersion { FileId = 3, Duration = 1800 };
        return new()
        {
            Versions = [single, first, second],
            PlaybackVariants =
            [
                new() { PartCount = 2, Parts =
                    [new() { PartIndex = 2, TotalDuration = 1800, Versions = [second] },
                     new() { PartIndex = 1, TotalDuration = 3600, Versions = [first] }] },
                new() { PartCount = 1, Parts = [new() { TotalDuration = 5400, Versions = [single] }] },
            ],
        };
    }

    [Fact]
    public void PartsFollowDeclaredOrderInsideTheMatchingEditionAndPreferItsDefaultVersion()
    {
        var detail = new WatchDetailResponse { PlaybackVariants =
        [
            new() { Parts = [new() { PartIndex = 0, Versions = [new() { FileId = 99 }] }, new() { PartIndex = 1, DefaultFileId = 100 }] },
            new() { Parts = [new() { PartIndex = 2, DefaultFileId = 42, Versions = [new() { FileId = 41 }, new() { FileId = 42 }] }, new() { PartIndex = 1, Versions = [new() { FileId = 10 }, new() { FileId = 11 }] }] }
        ] };
        Assert.Equal(42, PlaybackPartSequence.NextFileId(detail, 11));
        Assert.Null(PlaybackPartSequence.NextFileId(detail, 42));
        Assert.Null(PlaybackPartSequence.NextFileId(detail, 500));
    }

    [Fact]
    public void MissingDefaultUsesFirstNextPartVersionAndAnEmptyNextPartStopsSequence()
    {
        var detail = new WatchDetailResponse { PlaybackVariants = [new() { Parts =
            [new() { PartIndex = 0, Versions = [new() { FileId = 10 }] }, new() { PartIndex = 1, Versions = [new() { FileId = 20 }] }, new() { PartIndex = 2 }, new() { PartIndex = 3, DefaultFileId = 40 }] }] };
        Assert.Equal(20, PlaybackPartSequence.NextFileId(detail, 10));
        Assert.Null(PlaybackPartSequence.NextFileId(detail, 20));
        Assert.Null(PlaybackPartSequence.NextFileId(detail, null));
    }
}
