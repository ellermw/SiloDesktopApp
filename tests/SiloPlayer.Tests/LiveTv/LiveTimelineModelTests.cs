using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>The WebUI's <c>liveTimeline.test.ts</c>.</summary>
public sealed class LiveEdgeTests
{
    /// <summary>A channel that publishes a 2-second segment every 2 seconds, its playlist read this long after each.</summary>
    private static List<(double Behind, double Raw)> Run(double seconds, Func<int, long> late)
    {
        var edge = new LiveEdge();
        var readings = new List<(double, double)>();
        var list = new LiveWindow(0, 100, 2, null, true);
        edge.Note(list, late(0));
        for (var ms = 0L; ms < seconds * 1000; ms += 250)
        {
            var round = (int)(ms / 2000);
            var published = 100 + round * 2;
            if (ms - round * 2000 >= late(round) && list.End != published) edge.Note(list = list with { End = published }, ms);
            // A picture that plays steadily 90 s behind the channel.
            var at = 4 + ms / 1000d;
            var now = LivePosition.Of(list, edge.End(ms), at, 1800);
            readings.Add((now.LiveNow - at, now.Live - at));
        }
        return readings;
    }

    private static double Spread(IEnumerable<double> values) => values.Max() - values.Min();

    [Fact]
    public void RunsOnWithTheClockSoASteadyPictureIsASteadyDistanceBehindLive()
    {
        var readings = Run(120, _ => 100);
        // Measured against the playlist as last read, the distance saws by a segment.
        Assert.True(Spread(readings.Select(reading => reading.Raw)) > 1.5);
        Assert.True(Spread(readings.Select(reading => reading.Behind)) < 0.3);
    }

    [Fact]
    public void StaysSteadyWhenThePlaylistIsReadSoonerOrLaterAfterEachSegment()
    {
        Assert.True(Spread(Run(120, round => 100 + round * 370 % 900).Skip(40).Select(reading => reading.Behind)) < 1);
        // Each read later than the one before, until it wraps: every recent one is late by much the same.
        Assert.True(Spread(Run(240, round => round * 150 % 1900).Skip(40).Select(reading => reading.Behind)) < 0.5);
    }

    [Fact]
    public void DoesNotRunPastTwoSegmentsWhenTheSourceHasStalled()
    {
        var edge = new LiveEdge();
        edge.Note(new(0, 100, 2, null, true), 0);
        Assert.Equal(101, edge.End(1_000));
        Assert.Equal(104, edge.End(60_000));
        // Or a burst, where the source sends in bursts.
        edge.Note(new(0, 102, 2, 18, true), 60_000);
        Assert.Equal(120, edge.End(600_000));
    }

    [Fact]
    public void StartsOverWithAnotherTimelineAndWithAClockThatWasSetBack()
    {
        var edge = new LiveEdge();
        Assert.Null(edge.End(0));
        edge.Note(new(0, 600, 2, null, true), 0);
        edge.Note(new(0, 4, 2, null, true), 10_000);
        Assert.Equal(4.5, edge.End(10_500));
        edge.Note(new(0, 6, 2, null, true), 5_000);
        Assert.Equal(6.5, edge.End(5_500));
        edge.Reset();
        Assert.Null(edge.End(11_000));
    }
}

public sealed class LiveTimelineModelTests
{
    private static readonly LiveWindow List = new(100, 600, 2, null, true);

    [Theory]
    [InlineData(588d)]
    [InlineData(592d)]
    [InlineData(594d)]
    [InlineData(597.5)]
    public void AViewerWhoFollowsLiveIsAtTheEndWhereverInItsFewSecondsThePictureIs(double at)
    {
        var view = LiveTimelineView.Of(LivePosition.Of(List, 601.3, at, 300), true, 300);
        Assert.Equal((true, 0d, true, false), (view.AtLive, view.Behind, view.CanBack, view.CanForward));
    }

    [Fact]
    public void AViewerWhoIsBehindIsWhereTheyAreInTheWindowWhichIsTheWholeBar()
        => Assert.Equal(new LiveTimelineView(false, 92, 294, 294, true, true, true), LiveTimelineView.Of(LivePosition.Of(List, 600, 502, 300), false, 300));

    [Fact]
    public void TheBarIsTheSizeOfTheWindowWhileThePlaylistIsStillFilling()
    {
        var view = LiveTimelineView.Of(LivePosition.Of(new(0, 40, 2, null, true), 40, 20, 1800), false, 1800);
        Assert.Equal((1794d, 32d, 14d), (view.Span, view.Available, view.Behind));
    }

    [Fact]
    public void ThereIsNothingToGoBackToAtTheWindowsStartAndNothingToDragWithAShortOne()
    {
        Assert.False(LiveTimelineView.Of(LivePosition.Of(List, 600, 300, 300), false, 300).CanBack);
        var brief = LiveTimelineView.Of(LivePosition.Of(List, 600, 594, 24), true, 24);
        Assert.Equal((false, false, false), (brief.Seekable, brief.CanBack, brief.CanForward));
        var none = LiveTimelineView.Of(null, true, 0);
        Assert.Equal((true, false), (none.AtLive, none.Seekable));
    }

    [Fact]
    public void TheLivePointIsWhereTheSegmentsLengthSays()
    {
        var now = LivePosition.Of(new(300, 600, 6, null, true), 603, 560, 1800);
        Assert.Equal((582d, 585d, 18d), (now.Live, now.LiveNow, now.Delay));
        var view = LiveTimelineView.Of(now, false, 1800);
        Assert.Equal((25d, 1782d), (view.Behind, view.Span));
        // The playlist's own hold-back stands over the usual one.
        Assert.Equal(575, LivePosition.Of(new(300, 600, 6, 25, true), null, 560, 1800).Live);
    }

    [Fact]
    public void TheDistanceShownIsHeldWhileThePicturePlaysAndGrowsWhilePaused()
    {
        Assert.Equal(92, LiveTimelineView.Steady(92, 92.8, true));
        Assert.Equal(92, LiveTimelineView.Steady(92, 91.4, true));
        Assert.Equal(95, LiveTimelineView.Steady(92, 95, true));
        Assert.Equal(92.5, LiveTimelineView.Steady(92, 92.5, false));
        Assert.Equal(12, LiveTimelineView.Steady(null, 12, true));
    }

    [Theory]
    [InlineData(0.4, "−0:00")]
    [InlineData(40.6, "−0:41")]
    [InlineData(92d, "−1:32")]
    [InlineData(3594d, "−59:54")]
    [InlineData(3725d, "−1:02:05")]
    public void TheDistanceIsAClock(double behind, string expected) => Assert.Equal(expected, LiveTimelineView.Clock(behind));
}
