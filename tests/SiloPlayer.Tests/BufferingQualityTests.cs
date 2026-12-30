using System.Diagnostics;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public class BufferingQualityTests
{
    [Theory]
    [InlineData(16_000, false)]
    [InlineData(17_000, true)]
    public void WatchdogEndsQualityStallWhileNativeResumeReadIsPending(long tick, bool lower)
    {
        var c = Controller();
        var wait = new BufferingObservation(10_900, true, false, false, false, false, 0, 3_000);
        c.ObserveRecovery(wait);
        c.Observe(wait with { AtMs = 11_000 });

        // The native resume was timestamped first but its mpv read finishes last.
        var resume = wait with { AtMs = tick - 10, Waiting = false };
        var action = c.Observe(resume with { AtMs = tick }, cacheTransitionPending: true);
        Assert.Equal(lower ? "replan" : null, action?.Kind);
        Assert.Equal(tick - 11_000, c.Summary.StallLongestMs);
        Assert.Equal(10_900, c.Summary.CleanPlayedMs);
        c.ObserveRecovery(resume);
        Assert.Null(c.Observe(resume with { AtMs = tick + 1_000 }));
        Assert.Equal(1_010, c.Summary.CleanPlayedMs);
    }

    private static long MeterStamp(long ms) => ms * Stopwatch.Frequency / 1_000;

    private static void RecordHeadroom(MediaRecoveryMeter meter, long start)
    {
        using var response = meter.BeginResponse(isSegment: false);
        response.Read(100_000, MeterStamp(start));
        response.Read(900_000, MeterStamp(start + 1_000));
        Assert.Equal(8_000, meter.HeadroomKbps(120_000));
    }

    [Theory]
    [InlineData(160, true)]
    [InlineData(160, false)]
    [InlineData(103, true)]
    public void OverlappingWatchdogCannotConsumeNativeHlsSeekJump(double position, bool explicitSeek)
    {
        var c = Controller();
        c.Observe(new(124_000, false, false, false, false, false, 6, null, PositionSeconds: 100));
        var outage = NativeBufferingSignalPolicy.IsOutage(true, false, 16_000, segmented: true);
        Assert.True(outage);
        var wait = new BufferingObservation(125_000, true, false, false, outage, false, 0, null, PositionSeconds: position);
        // The watchdog finishes first. By the time the native read returns, mpv has cleared Seeking.
        c.Observe(wait with { AtMs = 125_100, Seeking = explicitSeek }, cacheTransitionPending: true);
        Assert.Equal(124_000, c.Summary.CleanPlayedMs);
        c.ObserveRecovery(wait);
        c.Observe(wait with { AtMs = 125_250 });
        c.SetRecoveryPlaying(125_500);
        Assert.Equal(125_500, c.Stop(126_000).CleanPlayedMs);
    }

    [Theory]
    [InlineData(124_900)]
    [InlineData(125_100)]
    public void NativeWaitFinishingFirstStillHonorsOverlappingShortHlsSeek(long watchdogAt)
    {
        long now = 0;
        var meter = new MediaRecoveryMeter();
        var c = new BufferingQualityController("always", () => meter.ResetRecovery(MeterStamp(now)));
        c.Adopt(Controller().Plan!, now);
        c.SetRecoveryPlaying(now);
        RecordHeadroom(meter, 1_000);
        c.Observe(new(124_000, false, false, false, false, false, 6, null, PositionSeconds: 100));
        now = 125_100;
        var silent = NativeBufferingSignalPolicy.IsOutage(true, false, 16_000, segmented: true);
        var wait = new BufferingObservation(125_000, true, false, false, silent, false, 0, null, PositionSeconds: 103);
        c.ObserveRecovery(wait, watchdogPending: true);
        c.Observe(wait with { AtMs = watchdogAt, Seeking = true });
        c.Observe(wait with { AtMs = 126_100 });
        c.SetRecoveryPlaying(126_500);
        Assert.Equal(125_500, c.Stop(127_000).CleanPlayedMs);
        Assert.Equal(8_000, meter.HeadroomKbps(120_000));
    }

    [Theory]
    [InlineData(true, 125_900)]
    [InlineData(false, 900)]
    public void WatchdogSeekTiedWithNativeResumeExcludesOnlyAnObservedWait(bool waiting, long expectedClean)
    {
        var c = Controller();
        c.Observe(new(124_000, false, false, false, false, false, 6, null, PositionSeconds: 100));
        var wait = new BufferingObservation(125_000, true, false, false,
            NativeBufferingSignalPolicy.IsOutage(true, false, 16_000, segmented: true), false, 0, null, PositionSeconds: 103);
        c.ObserveRecovery(wait, watchdogPending: true);
        c.ObserveRecovery(wait with { AtMs = 125_100, Waiting = false, Outage = false }, watchdogPending: true);
        c.Observe(wait with { AtMs = 125_100, Waiting = waiting, Seeking = true, Outage = waiting });
        Assert.Equal(expectedClean, c.Stop(126_000).CleanPlayedMs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WatchdogJumpDoesNotExcludeStarvationAfterNativeSeekResume(bool silent)
    {
        var c = Controller();
        c.Observe(new(124_000, false, false, false, false, false, 6, null, PositionSeconds: 100));
        var seek = new BufferingObservation(125_000, true, false, true, true, false, 0, null, PositionSeconds: 160);
        c.ObserveRecovery(seek);
        c.ObserveRecovery(seek with { AtMs = 125_200, Waiting = false, Seeking = false, Outage = false });
        var wait = seek with { AtMs = 125_400, Seeking = false, Outage = false, PositionSeconds = 160.2 };
        c.ObserveRecovery(wait);
        Assert.Equal(125_200, c.Summary.CleanPlayedMs);

        // Only the quality sampler still has position 100 as its previous observation.
        c.Observe(wait with { AtMs = 126_000, Outage = silent, MeasuredKbps = 3_000 }, qualityPositionJump: true);
        Assert.Null(c.Summary.ThroughputKbps);
        Assert.Equal(silent ? 0 : 125_200, c.Summary.CleanPlayedMs);
        c.SetRecoveryPlaying(126_500);
        Assert.Equal(0, c.Summary.CleanPlayedMs);
    }

    [Fact]
    public void UnknownCacheDurationDoesNotExcludeLaterStarvation()
    {
        long now = 0;
        var meter = new MediaRecoveryMeter();
        var c = new BufferingQualityController("always", () => meter.ResetRecovery(MeterStamp(now)));
        c.Adopt(Controller().Plan!, now);
        c.SetRecoveryPlaying(now);
        RecordHeadroom(meter, 1_000);
        now = 125_000;
        c.Observe(new(now, true, false, false, false, false, double.NaN, null));
        now = 126_000;
        c.Observe(new(now, true, false, false, false, false, 0, null));
        now = 127_000;
        c.Observe(new(now, true, false, false, false, false, 0, null));
        now = 128_000;
        c.Observe(new(now, false, false, false, false, false, 2, null));
        Assert.Equal(1, c.Summary.StallCount);
        Assert.Equal(2_000, c.Summary.StallTotalMs);
        Assert.Equal(0, c.Summary.CleanPlayedMs);
        Assert.Null(meter.HeadroomKbps(120_000));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProlongedWaitBelowResumeBufferDiscardsCleanTimeAndHeadroom(bool silent)
    {
        long now = 0;
        var meter = new MediaRecoveryMeter();
        var c = new BufferingQualityController("always", () => meter.ResetRecovery(MeterStamp(now)));
        c.Adopt(Controller().Plan!, now);
        c.SetRecoveryPlaying(now);
        RecordHeadroom(meter, 1_000);
        for (now = 125_000; now < 131_000; now += 1_000)
        {
            var outage = NativeBufferingSignalPolicy.IsOutage(true, false, silent ? now - 125_000 : 0);
            c.Observe(new(now, true, false, false, outage, false, 1.5, null));
            Assert.Equal(outage ? 0 : 125_000, c.Summary.CleanPlayedMs);
        }
        c.Observe(new(now, false, false, false, false, false, 2, null));
        Assert.Equal(0, c.Summary.CleanPlayedMs);
        Assert.Null(meter.HeadroomKbps(120_000));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void RendererDeadlineUsesLatestSilenceBeforeResumeOrSummary(bool resume, bool stillSilent)
    {
        long now = 0;
        var meter = new MediaRecoveryMeter();
        var c = new BufferingQualityController("always", () => meter.ResetRecovery(MeterStamp(now)));
        c.Adopt(Controller().Plan!, now);
        c.SetRecoveryPlaying(now);
        RecordHeadroom(meter, 1_000);
        now = 125_000;
        var wait = new BufferingObservation(now, true, false, false, true, false, 1.5, null);
        c.ObserveRecovery(wait);
        now = 127_900;
        c.Observe(wait with { AtMs = now, Outage = stillSilent });
        Assert.Equal(125_000, c.Summary.CleanPlayedMs);

        // The renderer deadline passed, but only 500 ms of starvation would count so far.
        now = 128_500;
        if (resume) c.SetRecoveryPlaying(now);
        Assert.Equal(stillSilent ? 0 : 125_000, c.Stop(now).CleanPlayedMs);
        Assert.Equal<int?>(stillSilent ? null : 8_000, meter.HeadroomKbps(120_000));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OverlappingResumeUsesRendererSilenceBeforeDeadline(bool nativeFirst, bool silent)
    {
        long now = 0;
        var meter = new MediaRecoveryMeter();
        var c = new BufferingQualityController("always", () => meter.ResetRecovery(MeterStamp(now)));
        c.Adopt(Controller().Plan!, now);
        c.SetRecoveryPlaying(now);
        RecordHeadroom(meter, 1_000);
        var wait = new BufferingObservation(125_000, true, false, false, !silent, false, 1.5, null);
        c.ObserveRecovery(wait);
        var resume = wait with { AtMs = 128_100, Waiting = false, Outage = false };
        now = resume.AtMs;
        if (nativeFirst) c.ObserveRecovery(resume, watchdogPending: true);
        c.Observe(wait with { AtMs = 127_900, Outage = silent }, cacheTransitionPending: !nativeFirst);
        if (!nativeFirst) c.ObserveRecovery(resume);
        Assert.Equal(silent ? 0 : 125_000, c.Summary.CleanPlayedMs);
        Assert.Equal<int?>(silent ? null : 8_000, meter.HeadroomKbps(120_000));
    }

    [Fact]
    public void LaterSilenceCannotResetAnEarlierRendererWait()
    {
        var c = Controller();
        var wait = new BufferingObservation(125_000, true, false, false, false, false, 1.5, null);
        c.ObserveRecovery(wait);
        c.Observe(wait with { AtMs = 128_200, Outage = true, BufferedSeconds = 0 }, cacheTransitionPending: true);
        c.ObserveRecovery(wait with { AtMs = 128_100, Waiting = false });
        Assert.Equal(125_100, c.Stop(128_200).CleanPlayedMs);
    }

    [Theory]
    [InlineData(1.5, 3_999, 125_000)]
    [InlineData(1.5, 4_000, 0)]
    [InlineData(2, 6_000, 125_000)]
    public void RendererWaitCountsOnlyStallTimeAfterThreeSecondsBelowResumeBuffer(double buffered, long duration, long clean)
    {
        var c = Controller();
        c.ObserveRecovery(new(125_000, true, false, false, false, false, buffered, null));
        c.SetRecoveryPlaying(125_000 + duration);
        Assert.Equal(clean, c.Summary.CleanPlayedMs);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 6)]
    public void SeekOrAmpleBufferCancelsRendererDeadlineUntilPlaybackRuns(bool seeking, double buffered)
    {
        var c = Controller();
        c.ObserveRecovery(new(125_000, true, false, false, false, false, 1.5, null));
        c.ObserveRecovery(new(126_000, true, false, seeking, false, false, buffered, null));
        c.ObserveRecovery(new(130_000, true, false, false, true, false, 0, null));
        c.SetRecoveryPlaying(131_000);
        Assert.Equal(125_000, c.Summary.CleanPlayedMs);
    }

    [Fact]
    public void StallDuringPostOutageCooldownDiscardsCleanTimeAndHeadroom()
    {
        long now = 0;
        var meter = new MediaRecoveryMeter();
        var c = new BufferingQualityController("always", () => meter.ResetRecovery(MeterStamp(now)));
        c.Adopt(Controller().Plan!, now);
        c.SetRecoveryPlaying(now);
        now = 100_000;
        c.Observe(new(now, true, false, false, true, false, 0, null));
        now = 101_000;
        c.Observe(new(now, false, false, false, false, false, 0, null));
        RecordHeadroom(meter, now);
        now = 102_000;
        c.Observe(new(now, true, false, false, false, false, 0, null));
        now = 104_000;
        Assert.Null(c.Observe(new(now, false, false, false, false, false, 0, null)));
        Assert.Null(meter.HeadroomKbps(120_000));
        var summary = c.Stop(223_000);
        Assert.Equal(119_000, summary.CleanPlayedMs);
        Assert.Equal(0, summary.StallCount);
    }

    [Theory]
    [InlineData(true, 0, false)]
    [InlineData(false, 2, false)]
    [InlineData(false, 6, false)]
    [InlineData(true, 0, true)]
    [InlineData(false, 6, true)]
    public void NativeSeekOrRendererWaitIgnoresStaleHlsBytesButNotTransportFailure(
        bool seeking, double buffered, bool failing)
    {
        long now = 0;
        var meter = new MediaRecoveryMeter();
        var c = new BufferingQualityController("always", () => meter.ResetRecovery(MeterStamp(now)));
        c.Adopt(Controller().Plan!, now);
        c.SetRecoveryPlaying(now);
        RecordHeadroom(meter, 1_000);
        now = 125_000;
        var outage = NativeBufferingSignalPolicy.IsOutage(true, failing, 16_000, segmented: true);
        Assert.True(outage);
        c.ObserveRecovery(new(now, true, false, seeking, outage, false, buffered, null, TransportTrouble: failing));
        if (seeking || buffered >= 5)
        {
            now = 125_250;
            c.Observe(new(now, true, false, false, outage, false, 0, null, TransportTrouble: failing));
        }
        now = 125_500;
        c.ObserveRecovery(new(now, false, false, false, false, false, 0, null));
        var summary = c.Stop(126_000);
        Assert.Equal(failing ? 500 : 125_500, summary.CleanPlayedMs);
        Assert.Equal<int?>(failing ? null : 8_000, meter.HeadroomKbps(120_000));
    }

    [Theory]
    [InlineData(130_100, 131_500, 3_500)]
    [InlineData(130_700, 131_500, 134_200)]
    public void NativeCacheWaitUsesEventTimeAcrossWatchdogTicks(long start, long restart, long expectedClean)
    {
        var c = Controller();
        c.ObserveRecovery(new(start, true, false, false, false, false, 0, null));
        c.Observe(new(131_000, true, false, false, false, false, 0, null));
        c.SetRecoveryPlaying(restart);
        c.Observe(new(132_000, false, false, false, false, false, 0, null));
        Assert.Equal(expectedClean, c.Stop(135_000).CleanPlayedMs);
    }

    [Theory]
    [InlineData(false, 5_000, 7_000, false)]
    [InlineData(true, 5_000, 7_000, false)]
    [InlineData(false, 9_000, 10_999, false)]
    [InlineData(true, 9_000, 10_999, false)]
    [InlineData(false, 9_000, 11_000, true)]
    [InlineData(true, 9_000, 11_000, true)]
    public void OnlyStarvationAfterGraceCanDiscardRecoveryEvidence(bool room, long start, long resume, bool reset)
    {
        static long Stamp(long ms) => ms * Stopwatch.Frequency / 1_000;
        var meter = new MediaRecoveryMeter();
        long now = 0;
        var c = new BufferingQualityController("always", () => meter.ResetRecovery(Stamp(now)));
        c.Adopt(Controller().Plan!, now);
        c.Observe(new(now, false, false, false, false, room, 0, null));
        using (var response = meter.BeginResponse(isSegment: false))
        {
            response.Read(100_000, Stamp(1_000));
            response.Read(900_000, Stamp(2_000));
        }
        now = start;
        c.Observe(new(now, true, false, false, false, room, 0, null));
        now = resume;
        c.Observe(new(now, false, false, false, false, room, 0, null));
        var summary = c.Stop(124_000);
        Assert.Equal(124_000 - resume + (reset ? 0 : start), summary.CleanPlayedMs);
        Assert.Equal(reset && !room ? 1 : 0, summary.StallCount);
        Assert.Equal<int?>(reset ? null : 8_000, meter.HeadroomKbps(124_000));
    }

    [Fact]
    public void EndingSummaryDoesNotSplitLiveStallOrClearPrompt()
    {
        var c = Controller("ask");
        c.Observe(new(11_000, true, false, false, false, false, 0, 3_000));
        var snapshot = Assert.IsType<BufferingPlanSummary>(c.EndSummary(13_000));
        Assert.Equal(2_000, snapshot.StallTotalMs);
        Assert.Equal("prompt", c.Observe(new(17_000, true, false, false, false, false, 0, 3_000))?.Kind);
        Assert.Null(c.EndSummary(17_001));
        Assert.Equal("prompt", c.Pill);
        Assert.NotNull(c.Accept(17_002));
        Assert.Equal("none", snapshot.BufferingAction);
        c.Stop(18_000);
        Assert.Null(c.Plan);
    }

    [Fact]
    public void CleanWindowSkipsBriefWaitsAndRestartsWhenAStallCounts()
    {
        var restarts = 0;
        var c = new BufferingQualityController("never", () => restarts++);
        c.Adopt(Controller().Plan!, 0);
        c.SetRecoveryPlaying(0);
        c.Observe(new(60_000, true, false, false, false, false, 0, null));
        c.Observe(new(60_500, false, false, false, false, false, 0, null));
        Assert.Equal(60_000, c.Summary.CleanPlayedMs);
        Assert.Equal(1, restarts);
        c.Observe(new(70_500, true, false, false, false, false, 0, null));
        c.Observe(new(72_000, false, false, false, false, false, 0, null));
        Assert.Equal(2, restarts);
        Assert.Equal(125_000, c.Stop(197_000).CleanPlayedMs);
    }

    [Fact]
    public void WatchPartyStallRestartsTheCleanWindowAndMeterWithoutQualityActions()
    {
        static long Stamp(long ms) => ms * Stopwatch.Frequency / 1_000;
        var meter = new MediaRecoveryMeter();
        long now = 0;
        var c = new BufferingQualityController("always", () => meter.ResetRecovery(Stamp(now)));
        c.Adopt(Controller().Plan!, now);
        Assert.Null(c.Observe(new(now, false, false, false, false, true, 0, 3_000)));
        using (var response = meter.BeginResponse(isSegment: false))
        {
            response.Read(100_000, Stamp(1_000));
            response.Read(900_000, Stamp(2_000));
        }
        Assert.Equal(8_000, meter.HeadroomKbps(130_000));

        now = 100_000;
        Assert.Null(c.Observe(new(now, true, false, false, false, true, 0, 3_000)));
        now = 105_000;
        Assert.Null(c.Observe(new(now, false, false, false, false, true, 0, 3_000)));
        Assert.Null(c.Pill);
        Assert.Null(c.KeptEstimateKbps);
        Assert.Null(meter.HeadroomKbps(130_000));

        var summary = c.Stop(135_000);
        Assert.Equal(30_000, summary.CleanPlayedMs);
        Assert.Equal("none", summary.BufferingAction);
        Assert.Equal(0, summary.StallCount);
        Assert.DoesNotContain("headroom_kbps",
            summary.Diagnostics(8_000, true, meter.HeadroomKbps(summary.CleanPlayedMs)).Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CleanWindowRestartsOnPauseResumeAndTransportOrSilentLinkTrouble(bool silentLink)
    {
        var restarts = 0;
        var c = new BufferingQualityController("never", () => restarts++);
        c.Adopt(Controller().Plan!, 0);
        c.SetRecoveryPlaying(0);
        c.SetRecoveryPaused(true, 150_000);
        Assert.Equal(0, c.Summary.CleanPlayedMs);
        c.SetRecoveryPaused(false, 400_000);
        c.SetRecoveryPlaying(400_000);
        c.Observe(new(530_000, silentLink, false, false, silentLink, false, 0, null,
            TransportTrouble: !silentLink));
        Assert.Equal(4, restarts);
        c.Observe(new(535_000, false, false, false, false, false, 0, null));
        Assert.Equal(silentLink ? 5_000 : 10_000, c.Stop(540_000).CleanPlayedMs);
    }

    [Fact]
    public void AdoptionDiscardsThePreviousWindowAndNaturalEndKeepsWhatPlayed()
    {
        var c = Controller();
        c.Adopt(c.Plan! with { AdoptionId = "replacement" }, 100_000);
        c.Observe(new(101_000, false, false, false, false, false, 0, null, HasOutput: false));
        c.SetRecoveryPlaying(102_000);
        c.Observe(new(227_000, false, true, false, false, false, 0, null, Ended: true));
        var summary = c.Stop(230_000, ended: true);
        Assert.Equal(125_000, summary.CleanPlayedMs);
        Assert.Equal("125000", summary.Diagnostics(8_000, true)["clean_played_ms"]);
        Assert.Equal("10000", summary.Diagnostics(8_000, true, 10_000)["headroom_kbps"]);
    }

    [Fact]
    public void ShortCleanWindowReportsTimeWithoutHeadroom()
    {
        var summary = Controller().Stop(119_999);
        var diagnostics = summary.Diagnostics(8_000, true, headroomKbps: 10_000);
        Assert.Equal("119999", diagnostics["clean_played_ms"]);
        Assert.DoesNotContain("headroom_kbps", diagnostics.Keys);
    }

    [Fact]
    public void FlushingAPlanClearsThePlanAndItsPill()
    {
        var c = Controller("ask");
        c.Observe(new(11_000, true, false, false, false, false, 0, 3_000));
        Assert.Equal("prompt", c.Observe(new(17_001, true, false, false, false, false, 0, 3_000))?.Kind);
        Assert.NotNull(c.Pill);
        var summary = c.Stop(17_002);
        Assert.Equal(1, summary.StallCount);
        Assert.Null(c.Plan);
        Assert.Null(c.Pill);
        Assert.Null(c.Observe(new(25_000, true, false, false, false, false, 0, 3_000)));
    }

    private static BufferingQualityController Controller(string mode = "always", string quality = "auto")
    {
        var c = new BufferingQualityController(mode);
        c.Adopt(new("plan", "adoption", quality, "1080p", 8000,
            [new() { Label = "1080p", BitrateKbps = 8000 }, new() { Label = "720p", BitrateKbps = 4000 }]), 0);
        c.Observe(new(0, false, false, false, false, false, 0, null));
        return c;
    }

    [Fact] public void AutoLowersFromMeasuredStallsAndKeepsEstimateWithoutRelearning()
    {
        var c = Controller();
        c.Observe(new(11000, true, false, false, false, false, 0, 3000));
        c.Observe(new(12000, true, false, false, false, false, 0, 3000));
        var action = c.Observe(new(17001, true, false, false, false, false, 0, 3000));
        Assert.Equal("replan", action?.Kind);
        Assert.Equal(5600, action?.Replan?.BandwidthEstimateKbps);
        Assert.Equal("observed_rebuffer", action?.Replan?.BandwidthEstimateSource);
        Assert.Equal(3000, action?.Replan?.ObservedThroughputKbps);
        Assert.Equal(5600, c.KeptEstimateKbps);
    }

    // Official #6921: a stall while the media arrived fast enough, or with nothing measured, is no evidence of a slow link.
    [Theory] [InlineData(null)] [InlineData(8000)] [InlineData(12000)]
    public void AutoLowersWithoutTeachingALimitUnlessTheMediaArrivedSlowly(int? measured)
    {
        var c = Controller();
        c.Observe(new(11000, true, false, false, false, false, 0, measured));
        c.Observe(new(12000, true, false, false, false, false, 0, measured));
        var action = c.Observe(new(17001, true, false, false, false, false, 0, measured));
        Assert.Equal("replan", action?.Kind);
        Assert.Equal("auto", action?.Replan?.QualityPreference);
        Assert.Equal(5600, action?.Replan?.BandwidthEstimateKbps);
        Assert.Null(action?.Replan?.BandwidthEstimateSource);
        Assert.Null(action?.Replan?.ObservedThroughputKbps);
        // The estimate still holds for the rest of this playback.
        Assert.Equal(5600, c.KeptEstimateKbps);
    }

    [Fact]
    public void SlowPlaybackSampleDoesNotTeachALimitDuringAnUnmeasuredHlsStall()
    {
        var c = Controller();
        c.Observe(new(10000, false, false, false, false, false, 2, 3000));
        c.Observe(new(11000, true, false, false, false, false, 0, null));
        var outage = NativeBufferingSignalPolicy.IsOutage(true, false, 7001, segmented: true);
        var action = c.Observe(new(17001, true, false, false, outage, false, 0, null));
        Assert.Equal(5600, action?.Replan?.BandwidthEstimateKbps);
        Assert.Null(action?.Replan?.BandwidthEstimateSource);
        Assert.Null(action?.Replan?.ObservedThroughputKbps);
        Assert.Equal(3000, c.Summary.ThroughputKbps);
    }

    [Theory] [InlineData(6000, 6000)] [InlineData(5000, 5000)] [InlineData(12000, 3600)]
    public void TwoTickBurstDuringLongStallDoesNotTeachALimit(int first, int last)
    {
        var c = Controller();
        var buffered = (first + last) / 8000.0;
        c.Observe(new(11000, true, false, false, false, false, 0, null));
        c.Observe(new(12000, true, false, false, false, false, 0, null));
        c.Observe(new(13000, true, false, false, false, false, first / 8000.0, first));
        c.Observe(new(14000, true, false, false, false, false, buffered, last));
        c.Observe(new(15000, true, false, false, false, false, buffered, null));
        c.Observe(new(16000, true, false, false, false, false, buffered, null));
        var action = c.Observe(new(17000, true, false, false, false, false, buffered, null));
        Assert.Equal(5600, action?.Replan?.BandwidthEstimateKbps);
        Assert.Null(action?.Replan?.BandwidthEstimateSource);
        Assert.Null(action?.Replan?.ObservedThroughputKbps);
    }

    [Theory] [InlineData(3000)] [InlineData(4000)] [InlineData(5000)]
    public void PartialTicksAfterSilenceDoNotTeachALimitAcrossTwoShortStalls(int resumeAfterMs)
    {
        var c = Controller();
        BufferingQualityAction? Stall(long start)
        {
            c.Observe(new(start, true, false, false, false, false, 0, null));
            c.Observe(new(start + 1000, true, false, false, false, false, 0, null));
            c.Observe(new(start + 2000, true, false, false, false, false, 0.75, 6000));
            if (resumeAfterMs > 3000) c.Observe(new(start + 3000, true, false, false, false, false, 1.5, 6000));
            if (resumeAfterMs > 4000) c.Observe(new(start + 4000, true, false, false, false, false, 1.5, null));
            return c.Observe(new(start + resumeAfterMs, false, false, false, false, false, 2, 12000));
        }
        Assert.Null(Stall(11000));
        var action = Stall(20000);
        Assert.Equal(5600, action?.Replan?.BandwidthEstimateKbps);
        Assert.Null(action?.Replan?.BandwidthEstimateSource);
        Assert.Null(action?.Replan?.ObservedThroughputKbps);
    }

    [Theory] [InlineData(6000, null)] [InlineData(null, 6000)]
    public void LongStallIgnoresFirstWaitingTickAndFirstTickAfterSilence(int? first, int? last)
    {
        var c = Controller();
        c.Observe(new(10000, false, false, false, false, false, 2, 12000));
        c.Observe(new(11000, true, false, false, false, false, 0, first));
        c.Observe(new(16000, true, false, false, false, false, 0, null));
        var action = c.Observe(new(17000, true, false, false, false, false, 0, last));
        Assert.Equal(5600, action?.Replan?.BandwidthEstimateKbps);
        Assert.Null(action?.Replan?.BandwidthEstimateSource);
        Assert.Null(action?.Replan?.ObservedThroughputKbps);
    }

    [Theory] [InlineData(7000, 7000)] [InlineData(8000, null)] [InlineData(null, null)]
    public void TwoWaitingTicksNeedASlowResumeToConfirmSlowThroughput(int? resumeRate, int? expectedRate)
    {
        var c = Controller();
        BufferingQualityAction? Stall(long start)
        {
            c.Observe(new(start, true, false, false, false, false, 0, 7000));
            c.Observe(new(start + 1000, true, false, false, false, false, 1, 7000));
            return c.Observe(new(start + 2000, false, false, false, false, false, 2, resumeRate));
        }
        Assert.Null(Stall(11000));
        var action = Stall(20000);
        Assert.Equal("replan", action?.Kind);
        Assert.Equal(5600, action?.Replan?.BandwidthEstimateKbps);
        Assert.Equal(expectedRate == null ? null : "observed_rebuffer", action?.Replan?.BandwidthEstimateSource);
        Assert.Equal(expectedRate, action?.Replan?.ObservedThroughputKbps);
    }

    [Theory] [InlineData(3000)] [InlineData(null)]
    public void FastResumeDoesNotReplaceThroughputFromTwoShortStalls(int? secondRate)
    {
        var c = Controller();
        c.Observe(new(11000, true, false, false, false, false, 0, 3000));
        c.Observe(new(12000, true, false, false, false, false, 0, 3000));
        c.Observe(new(13000, true, false, false, false, false, 0, 6000));
        c.Observe(new(14000, false, false, false, false, false, 2, 12000));
        c.Observe(new(15000, true, false, false, false, false, 0, secondRate));
        c.Observe(new(16000, true, false, false, false, false, 0, secondRate));
        var action = c.Observe(new(17000, false, false, false, false, false, 2, 12000));
        Assert.Equal("observed_rebuffer", action?.Replan?.BandwidthEstimateSource);
        Assert.Equal(3000, action?.Replan?.ObservedThroughputKbps);
        Assert.Equal(12000, c.Summary.ThroughputKbps);
    }

    [Theory] [InlineData(12000, 3000, null)] [InlineData(3000, 12000, 3000)]
    public void AcceptUsesThroughputAtPromptNotSubsequentPlayback(int stallRate, int playbackRate, int? expectedRate)
    {
        var c = Controller("ask");
        c.Observe(new(11000, true, false, false, false, false, 0, stallRate));
        c.Observe(new(12000, true, false, false, false, false, 0, stallRate));
        c.Observe(new(13000, true, false, false, false, false, 0, 6000));
        Assert.Equal("prompt", c.Observe(new(17001, true, false, false, false, false, 0, null))?.Kind);
        c.Observe(new(18000, false, false, false, false, false, 2, playbackRate));
        var action = c.Accept(19000);
        Assert.Equal(5600, action?.Replan?.BandwidthEstimateKbps);
        Assert.Equal(expectedRate == null ? null : "observed_rebuffer", action?.Replan?.BandwidthEstimateSource);
        Assert.Equal(expectedRate, action?.Replan?.ObservedThroughputKbps);
        Assert.Equal(playbackRate, c.Summary.ThroughputKbps);
    }

    [Theory] [InlineData("ask", "auto")] [InlineData("always", "1080p")]
    public void ConsentRequiredForAskOrFixedQuality(string mode, string quality)
    {
        var c = Controller(mode, quality);
        c.Observe(new(11000, true, false, false, false, false, 0, 3000));
        Assert.Equal("prompt", c.Observe(new(17001, true, false, false, false, false, 0, 3000))?.Kind);
        Assert.Equal("prompt", c.Pill);
        Assert.NotNull(c.Accept(18000));
    }

    [Theory] [InlineData(true,false,false,false,0)] [InlineData(false,true,false,false,0)]
    [InlineData(false,false,true,false,0)] [InlineData(false,false,false,true,0)] [InlineData(false,false,false,false,6)]
    public void PauseSeekOutageRoomAndAmpleBufferDoNotLower(bool pause,bool seek,bool outage,bool room,double cache)
    {
        var c = Controller();
        c.Observe(new(11000, true, pause, seek, outage, room, cache, null));
        Assert.Null(c.Observe(new(18000, true, pause, seek, outage, room, cache, null)));
        Assert.Null(c.KeptEstimateKbps);
        Assert.Equal("none", c.Summary.BufferingAction);
    }

    [Fact] public void StartupNeedsMeasuredInsufficientMediaAndNeverOnlyReports()
    {
        var c = new BufferingQualityController("always");
        c.Adopt(new("plan", "adoption", "auto", "1080p", 8000,
            [new() { Label = "720p", BitrateKbps = 4000 }]), 0);
        c.Observe(new(11000, true, false, false, false, false, 0, null));
        Assert.Null(c.Observe(new(18000, true, false, false, false, false, 0, null)));
        Assert.Equal("replan", c.Observe(new(18001, true, false, false, false, false, 0, 2000))?.Kind);
        c = Controller("never");
        c.Observe(new(11000, true, false, false, false, false, 0, 2000));
        Assert.Null(c.Observe(new(18000, true, false, false, false, false, 0, 2000)));
        Assert.Equal("ignored", c.Summary.BufferingAction);
    }

    [Fact] public void NativeMeterDiscardsPauseSeekSilenceAndReset()
    {
        var m = new NativeMediaThroughputMeter();
        Assert.Null(m.Observe(0, 1000, false, false));
        Assert.Null(m.Observe(1000, 2000, true, false));
        Assert.Null(m.Observe(2000, 3000, false, false));
        Assert.Equal(8000, m.Observe(3000, 1003000, false, false));
        Assert.Null(m.Observe(8000, 1003000, false, false));
        Assert.Null(m.Observe(9000, 10, false, true));
    }
    [Fact] public void TwoShortStallsTriggerAndUndoClearsTheLearnedLimit()
    {
        var c = Controller();
        c.Observe(new(11000,true,false,false,false,false,0,3000));
        c.Observe(new(12000,true,false,false,false,false,0,3000));
        Assert.Null(c.Observe(new(13000,false,false,false,false,false,0,3000)));
        c.Observe(new(14000,true,false,false,false,false,0,3000));
        c.Observe(new(15000,true,false,false,false,false,0,3000));
        var action = c.Observe(new(16000,false,false,false,false,false,0,3000));
        Assert.Equal("replan", action?.Kind);
        Assert.Equal("observed_rebuffer", action?.Replan?.BandwidthEstimateSource);
        var summary = c.Stop(16100);
        Assert.Equal(2, summary.StallCount); Assert.Equal(4000, summary.StallTotalMs);
        c.Adopt(new("lower","lowered","auto","720p",4000,[new(){Label="360p",BitrateKbps=300}]),17000);
        Assert.Equal("undo",c.Pill);
        Assert.Equal("clear",c.Restore(18000)?.Replan?.LearnedLimit);
        Assert.Null(c.KeptEstimateKbps);
    }
    [Fact] public void LaterAutoAdoptionKeepsStepDownAndKeepAnswerAcrossSeekReplans()
    {
        var c=Controller();
        c.Observe(new(11000,true,false,false,false,false,0,3000));
        c.Observe(new(17000,true,false,false,false,false,0,3000));
        c.Stop(18000);
        c.Adopt(new("lower","lowered","auto","720p",4000,[new(){Label="360p",BitrateKbps=300}]),18001);
        c.Observe(new(34000,false,false,false,false,false,0,3000));
        c.Stop(34001);
        c.Adopt(new("seek","seek-adoption","auto","720p",4000,[new(){Label="360p",BitrateKbps=300}]),35000);
        Assert.Equal(5600,c.KeptEstimateKbps);
    }
    [Fact] public void StartupDeadlineOnlyLowersFromVerifiedInsufficientMedia()
    {
        var c=Controller();
        c.Observe(new(14000,true,false,false,false,false,0,null));
        Assert.Null(c.StartDeadlinePassed(15000));
        c.Observe(new(15001,true,false,false,false,false,0,3000));
        c.Observe(new(16001,true,false,false,false,false,0,3000));
        c.Observe(new(17001,true,false,false,false,false,0,3000));
        Assert.Equal("observed_rebuffer",c.StartDeadlinePassed(17002)?.Replan?.BandwidthEstimateSource);
    }
    [Fact] public void StartupDeadlineDoesNotTeachALimitOnFirstTickAfterSilence()
    {
        var c = Controller();
        c.Observe(new(14000, true, false, false, false, false, 0, null));
        c.Observe(new(15001, true, false, false, false, false, 0, 6000));
        var action = c.StartDeadlinePassed(15002);
        Assert.Equal(5600, action?.Replan?.BandwidthEstimateKbps);
        Assert.Null(action?.Replan?.BandwidthEstimateSource);
        Assert.Null(action?.Replan?.ObservedThroughputKbps);
    }
    [Fact] public void HiddenPromptTimerFreezesAndBackKeepsQuality()
    {
        var c=Controller("ask");
        c.Observe(new(11000,true,false,false,false,false,0,3000));
        c.Observe(new(17000,true,false,false,false,false,0,3000));
        c.Observe(new(40000,true,false,false,false,false,0,3000,true));
        Assert.Equal("prompt",c.Pill);
        c.Keep();
        Assert.Null(c.Observe(new(50000,true,false,false,false,false,0,3000)));
        Assert.Equal("kept",c.Summary.BufferingAction);
    }
    [Fact] public void StartupDeadlineWaitsForSixHealthySecondsAfterOutage()
    {
        var c=Controller();
        c.Observe(new(11000,true,false,false,true,false,0,null));
        c.Observe(new(12000,true,false,false,false,false,0,2000));
        Assert.Null(c.StartDeadlinePassed(12000));
        Assert.Null(c.StartDeadlinePassed(17999));
        Assert.Equal("replan",c.StartDeadlinePassed(18000)?.Kind);
    }
    [Fact] public void ShortPostRetryAbsenceDoesNotKeepRearmingTheStartupGrace()
    {
        var c=Controller();
        for(var at=11000;at<=18000;at+=1000)
        {
            var outage=NativeBufferingSignalPolicy.IsOutage(true,false,at%2000==0?1100:25);
            var action=c.Observe(new(at,true,false,false,outage,false,0,at%2000==0?null:500));
            if(at==17000)Assert.Equal("replan",action?.Kind);
        }
        Assert.Equal("lowered",c.Summary.BufferingAction);
        Assert.False(NativeBufferingSignalPolicy.IsOutage(true,false,14999,true));
        Assert.True(NativeBufferingSignalPolicy.IsOutage(true,false,15000,true));
        Assert.False(NativeBufferingSignalPolicy.IsOutage(false,true,5000));
    }

    [Fact]
    public void BufferingObservationReadsLibMpvBeforeTakingTheGateTheUiThreadShares()
    {
        // libmpv property reads may wait for a busy core; the UI thread takes
        // _bufferingGate for pill reads, key handling and Keep/obscure updates.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "SiloPlayer.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var source = File.ReadAllText(Path.Combine(root.FullName, "src", "SiloPlayer", "Services", "PlayerService.BufferingQuality.cs"));
        var start = source.IndexOf("private void ObserveBufferingQuality()", StringComparison.Ordinal);
        var method = source[start..source.IndexOf("public void SetBufferingPillObscured(", start, StringComparison.Ordinal)];
        var gate = method.IndexOf("lock (_bufferingGate)", StringComparison.Ordinal);
        Assert.True(gate > 0);
        foreach (var read in new[] { "_readBufferingNetwork(mpv)", "CaptureUserPausedState()", "CurrentMediaPosition", "IsBufferingForCache" })
        {
            var at = method.IndexOf(read, StringComparison.Ordinal);
            Assert.True(at >= 0 && at < gate, read + " must be read before the buffering gate.");
            Assert.Equal(-1, method.IndexOf(read, gate, StringComparison.Ordinal));
        }
        Assert.Contains("!ReferenceEquals(_mpv, mpv)", method[gate..]);
        // Reads outside the gate need their own ordering: a single sample at a
        // time, dropped when a plan was adopted or ended while libmpv was read.
        var singleFlight = method.IndexOf("Interlocked.Exchange(ref _bufferingSampling, 1) != 0", StringComparison.Ordinal);
        var planCapture = method.IndexOf("var plan = Interlocked.Read(ref _bufferingPlanGeneration);", StringComparison.Ordinal);
        Assert.True(singleFlight >= 0 && singleFlight < planCapture && planCapture < method.IndexOf("_readBufferingNetwork(mpv)", StringComparison.Ordinal));
        Assert.Contains("plan != _bufferingPlanGeneration", method[gate..]);
        Assert.Contains("Volatile.Write(ref _bufferingSampling, 0);", method);
        var adopt = source[source.IndexOf("private void AdoptBufferingQualityPlan()", StringComparison.Ordinal)..];
        Assert.Contains("_bufferingPlanGeneration++;", adopt[..adopt.IndexOf("FlushBufferingSummaryCore();", StringComparison.Ordinal)]);
        var flush = source[source.IndexOf("private void FlushBufferingSummaryCore(", StringComparison.Ordinal)..];
        Assert.Contains("_bufferingController.Stop(Environment.TickCount64, ended)", flush[..flush.IndexOf("ReportRouteEventAsync", StringComparison.Ordinal)]);
        var end = source[source.IndexOf("private void EndBufferingQuality()", StringComparison.Ordinal)..];
        Assert.Contains("_bufferingPlanGeneration++;", end[..end.IndexOf("SetConnectionMediaActive(false);", StringComparison.Ordinal)]);
    }
}
