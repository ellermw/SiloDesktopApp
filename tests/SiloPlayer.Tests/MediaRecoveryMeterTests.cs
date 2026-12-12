using System.Diagnostics;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class MediaRecoveryMeterTests
{
    private const long Clean = MediaRecoveryMeter.MinimumCleanPlayedMs;

    [Fact]
    public void RequiresEightCompletedSegmentsAndTwoMinutesOfCleanPlayback()
    {
        var meter = new MediaRecoveryMeter();
        for (var i = 0; i < 7; i++) Segment(meter, 375_000, i * 200, i * 200 + 30);
        Segment(meter, 375_000, 1_400, 1_430, complete: false);
        Assert.Null(meter.HeadroomKbps(Clean));
        Segment(meter, 375_000, 1_600, 1_630);
        Assert.Null(meter.HeadroomKbps(Clean - 1));
        Assert.Equal(40_000, meter.HeadroomKbps(Clean));
    }

    [Fact]
    public void ExcludesSmallAndShortSegmentsAndNeedsOneHundredMillisecondsOfUnion()
    {
        var meter = new MediaRecoveryMeter();
        for (var i = 0; i < 20; i++)
        {
            Segment(meter, 262_143, i * 100, i * 100 + 20);
            Segment(meter, 1_000_000, i * 20, i * 20 + 9);
        }
        for (var i = 0; i < 8; i++) Segment(meter, 262_144, 100, 110);
        Assert.Null(meter.HeadroomKbps(Clean));
        for (var i = 0; i < 9; i++) Segment(meter, 262_144, 110 + i * 10, 120 + i * 10);
        Assert.Equal(142_606, meter.HeadroomKbps(Clean));
    }

    [Theory]
    [InlineData(262_144, 30_000, 100)]
    [InlineData(100_000_000, 15, 1_000_000)]
    public void ClampsDiscountedSegmentRate(int bytes, int duration, int expected)
    {
        var meter = new MediaRecoveryMeter();
        for (var i = 0; i < 8; i++) Segment(meter, bytes, i * duration, (i + 1) * duration);
        Assert.Equal(expected, meter.HeadroomKbps(Clean));
    }

    [Fact]
    public void UsesTheHigherSustainedRateWithOverlapCountedOnce()
    {
        var meter = new MediaRecoveryMeter();
        for (var i = 0; i < 8; i++) Segment(meter, 500_000, 3_000 + i * 200, 3_050 + i * 200);
        using var first = meter.BeginResponse(isSegment: false);
        using var second = meter.BeginResponse(isSegment: false);
        Receive(first, 15_000_000, 0, 2_000);
        Receive(second, 15_000_000, 1_000, 3_000);
        Assert.Equal(80_000, meter.HeadroomKbps(Clean));
    }

    [Fact]
    public void DoesNotMeasureBackpressuredReadsOrCombineShortRequestsIntoASustainedOne()
    {
        var meter = new MediaRecoveryMeter();
        using var blocked = meter.BeginResponse(isSegment: false);
        Receive(blocked, 40_000_000, 0, 2_000);
        blocked.MarkBackpressure();
        for (var i = 0; i < 12; i++)
        {
            using var range = meter.BeginResponse(isSegment: false);
            Receive(range, 1_000_000, i * 200, i * 200 + 200);
        }
        Assert.Null(meter.HeadroomKbps(Clean));
    }

    [Fact]
    public void ResetDiscardsOldBytesAndSegmentsThatCrossTheReset()
    {
        var meter = new MediaRecoveryMeter();
        for (var i = 0; i < 8; i++) Segment(meter, 500_000, i * 100, i * 100 + 20);
        using var range = meter.BeginResponse(isSegment: false);
        Receive(range, 20_000_000, 0, 2_000);
        using var crossing = meter.BeginResponse(isSegment: true);
        crossing.Read(500_000, Stamp(4_900));

        meter.ResetRecovery(Stamp(5_000));
        crossing.Read(200_000, Stamp(5_001));
        crossing.Read(200_000, Stamp(5_100));
        crossing.Complete();
        for (var i = 0; i < 7; i++) Segment(meter, 500_000, 5_200 + i * 100, 5_220 + i * 100);
        Assert.Null(meter.HeadroomKbps(Clean));
        meter.ResetRecovery(Stamp(6_000));
        range.Read(128_000, Stamp(6_000));
        range.Read(2_000_000, Stamp(8_000));
        Assert.Equal(8_000, meter.HeadroomKbps(Clean));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstReadAfterResetAnchorsSustainedEvidenceWithoutAddingItsBytes(bool firstReadReportedLate)
    {
        var meter = new MediaRecoveryMeter();
        using var range = meter.BeginResponse(isSegment: false);
        if (!firstReadReportedLate) range.Read(100_000, Stamp(4_900));
        meter.ResetRecovery(Stamp(5_000));
        if (firstReadReportedLate) range.Read(100_000, Stamp(4_900));
        range.Read(128_000, Stamp(5_050));
        range.Read(500_000, Stamp(5_500));
        Assert.Null(meter.HeadroomKbps(Clean));
        range.Read(500_000, Stamp(6_050));
        Assert.Equal(8_000, meter.HeadroomKbps(Clean));
    }

    [Fact]
    public void ResetDoesNotRestoreEvidenceFromABackpressuredResponse()
    {
        var meter = new MediaRecoveryMeter();
        using var blocked = meter.BeginResponse(isSegment: false);
        blocked.Read(100_000, Stamp(4_900));
        blocked.MarkBackpressure();
        meter.ResetRecovery(Stamp(5_000));
        blocked.Read(128_000, Stamp(5_050));
        blocked.Read(1_000_000, Stamp(6_050));
        Assert.Null(meter.HeadroomKbps(Clean));

        using var fresh = meter.BeginResponse(isSegment: false);
        Receive(fresh, 2_000_000, 7_000, 8_000);
        Assert.Equal(16_000, meter.HeadroomKbps(Clean));
    }

    private static void Segment(MediaRecoveryMeter meter, int bytes, long first, long last, bool complete = true)
    {
        using var segment = meter.BeginResponse(isSegment: true);
        Receive(segment, bytes, first, last);
        if (complete) segment.Complete();
    }

    private static void Receive(MediaRecoveryMeter.Response response, int bytes, long first, long last)
    {
        response.Read(1, Stamp(first));
        response.Read(bytes - 1, Stamp(last));
    }

    private static long Stamp(long ms) => ms * Stopwatch.Frequency / 1_000;
}
