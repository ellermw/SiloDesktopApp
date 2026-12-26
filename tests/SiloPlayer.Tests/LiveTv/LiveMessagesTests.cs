using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

public sealed class LiveMessagesTests
{
    internal static AppLocale English() => new LocaleService().Create(AppLocaleResolution.Resolve("en", [], "en-US"));

    [Theory]
    [InlineData(LiveStreamLimit.Source, "No stream is free", true)]
    [InlineData(LiveStreamLimit.Server, "No stream is free", true)]
    [InlineData(LiveStreamLimit.Account, "No stream is free", true)]
    [InlineData(LiveStreamLimit.Unknown, "No stream is free", true)]
    [InlineData(LiveStreamLimit.ConversionLimit, "No stream is free", true)]
    [InlineData(LiveStreamLimit.ConversionTooSlow, "No stream is free", true)]
    [InlineData(LiveStreamLimit.ConversionOff, "This channel cannot be played", false)]
    public void EachLimitSaysWhetherAnotherTryCanHelp(LiveStreamLimit limit, string title, bool retry)
    {
        var message = LiveRefusalText.For(new(LiveRefusalKind.StreamLimit, limit));
        Assert.Equal((title, retry), (message.Title.English, message.Retry));
        Assert.NotNull(message.Detail);
    }

    [Theory]
    [InlineData(LiveRefusalKind.Unsupported, "This channel cannot be played", false)]
    [InlineData(LiveRefusalKind.SourceRefused, "The channel did not start", false)]
    [InlineData(LiveRefusalKind.Denied, "The channel did not start", true)]
    [InlineData(LiveRefusalKind.NotFound, "This channel isn’t available", false)]
    [InlineData(LiveRefusalKind.Stopped, "The channel stopped", true)]
    [InlineData(LiveRefusalKind.RepeatingClip, "The source isn’t sending this channel", true)]
    [InlineData(LiveRefusalKind.Disabled, "Live channels are not available", false)]
    [InlineData(LiveRefusalKind.Unreachable, "The server cannot be reached", true)]
    [InlineData(LiveRefusalKind.Unavailable, "The channel is not answering", true)]
    [InlineData(LiveRefusalKind.Error, "The channel did not start", true)]
    public void EachRefusalSaysWhatItMeans(LiveRefusalKind kind, string title, bool retry)
    {
        var message = LiveRefusalText.For(new(kind));
        Assert.Equal((title, retry), (message.Title.English, message.Retry));
        Assert.NotNull(message.Detail);
    }

    [Fact]
    public void AChannelTriedAgainByItselfTellsTheWaitInsteadAndOffersATryOnlyWhenOneCanHelp()
    {
        var waiting = new LiveRefusal(LiveRefusalKind.Unavailable, RetryAtMs: 5);
        Assert.Equal((null, false), (LiveRefusalText.For(waiting).Detail, LiveRefusalText.For(waiting).Retry));
        Assert.True(LiveRefusalText.For(waiting with { Again = true }).Retry);
        Assert.True(LiveRefusalText.For(new(LiveRefusalKind.StreamLimit, LiveStreamLimit.ConversionOff, Again: true)).Retry);
    }

    [Theory]
    [InlineData(0, "Trying again by itself in a moment.")]
    [InlineData(44_000, "Trying again by itself in a moment.")]
    [InlineData(44_001, "Its source asked for a pause. Trying again by itself in about 1 minute.")]
    [InlineData(60_000, "Its source asked for a pause. Trying again by itself in about 1 minute.")]
    [InlineData(61_000, "Its source asked for a pause. Trying again by itself in about 2 minutes.")]
    [InlineData(300_000, "Its source asked for a pause. Trying again by itself in about 5 minutes.")]
    public void ALongWaitIsToldInMinutes(long waitMs, string expected)
    {
        using var english = AppStrings.UseForCurrentFlow(English());
        Assert.Equal(expected, LiveRefusalText.WaitText(1_000 + waitMs, 1_000));
    }

    [Theory]
    [InlineData("stopped", true)]
    [InlineData("replaced", true)]
    [InlineData("expired", true)]
    [InlineData("ingest_ended", true)]
    [InlineData("upstream_lost", true)]
    [InlineData("server_stopping", true)]
    [InlineData("source_changed", true)]
    [InlineData("stopped_by_admin", true)]
    [InlineData("repeating_clip", true)]
    [InlineData("outranked", true)]
    [InlineData("access_changed", false)]
    [InlineData("profile_changed", false)]
    [InlineData("signed_out", false)]
    [InlineData("unsupported_source", false)]
    public void EachEndSaysWhyAndWhetherItCanBeTriedAgain(string reason, bool retry)
    {
        var message = LiveEndText.For(reason);
        Assert.Equal(("The channel stopped", retry), (message.Title.English, message.Retry));
        Assert.NotNull(message.Detail);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("a_reason_of_a_newer_server")]
    public void AnUnknownEndSaysNoMore(string? reason) => Assert.Equal(new LiveMessage(new("web.tv.live.ended.title", "The channel stopped")), LiveEndText.For(reason));

    [Fact]
    public void EveryFallbackIsTheCatalogsOwnEnglish()
    {
        using var english = AppStrings.UseForCurrentFlow(English());
        var messages = Enum.GetValues<LiveRefusalKind>().Select(kind => LiveRefusalText.For(new(kind)))
            .Concat(Enum.GetValues<LiveStreamLimit>().Select(limit => LiveRefusalText.For(new(LiveRefusalKind.StreamLimit, limit))))
            .Concat(new[] { "stopped", "replaced", "expired", "ingest_ended", "source_changed", "stopped_by_admin", "repeating_clip", "outranked", "access_changed", "signed_out", "unsupported_source" }.Select(LiveEndText.For));
        foreach (var text in messages.SelectMany(message => new[] { message.Title, message.Detail ?? message.Title }))
            // A catalog without the key gives the fallback, which is what it is for.
            Assert.Equal(text.English, text.Localized);
    }

    // --- running out of video (liveRefill.test.ts)

    private static LiveRefill StoppedBefore()
    {
        var refill = new LiveRefill();
        refill.Stopped(0, 300, 6);
        refill.Stalled(1_000);
        refill.Ended();
        return refill;
    }

    [Fact]
    public void APictureGoesOnAtOnceTheFirstTimeAndIsHeldWhenItStopsAgainWithinFiveMinutes()
    {
        var refill = StoppedBefore();
        refill.Stopped(300_000, 300, 6);
        Assert.True(refill.Holds(300_100, 0));
        refill.Stalled(301_000);
        refill.Ended();
        refill.Stopped(600_001, 300, 6);
        Assert.False(refill.Holds(600_100, 0));

        var blink = new LiveRefill();
        blink.Stopped(0, 300, 6);
        Assert.Null(blink.Stalled(200));
        blink.Ended();
        blink.Stopped(10_000, 300, 6);
        Assert.False(blink.Holds(10_100, 0));
    }

    [Fact]
    public void AHeldPictureGoesOnWithFiveSecondsLoadedOrAfterFiveSecondsAndNotWhereItWouldDropOut()
    {
        var refill = StoppedBefore();
        refill.Stopped(11_000, 300, 6);
        Assert.True(refill.Holds(12_000, 4.9));
        Assert.False(refill.Holds(12_500, 5));
        Assert.False(refill.Holds(12_600, 0.5));

        var late = StoppedBefore();
        late.Stopped(20_000, 300, 6);
        Assert.True(late.Holds(24_999, 4));
        Assert.False(late.Holds(25_000, 0));

        var edge = StoppedBefore();
        edge.Stopped(10_000, 0, 14);
        Assert.True(edge.Holds(10_100, 1));
        edge.Ended();
        edge.Stopped(20_000, 0, 14.5);
        Assert.False(edge.Holds(20_100, 1));
        Assert.Equal(new LiveStallPiece(900, true), edge.Stalled(20_900));
    }

    [Fact]
    public void AStallIsCountedWhileItLastsAndTheTotalStaysWithinWhatTheServerTakes()
    {
        var refill = new LiveRefill();
        refill.Stopped(1_000, 300, 6);
        Assert.Null(refill.Stalled(1_249));
        Assert.Equal(new LiveStallPiece(1_000, true), refill.Stalled(2_000));
        Assert.Equal(new LiveStallPiece(3_000, false), refill.Stalled(5_000));
        refill.Ended();
        Assert.Null(refill.Stalled(9_000));
        Assert.Equal(new TvPlayStalls(100_000, 86_400_000), LiveRefill.Add(new(100_000, 86_399_999), new(5_000, true)));
    }

    // --- how a viewer is kept at live (liveTimeline.test.ts)

    [Theory]
    [InlineData(2, null, 6, 20, 6, 10)]
    [InlineData(0, null, 6, 20, 6, 10)]
    [InlineData(double.NaN, null, 6, 20, 6, 10)]
    [InlineData(4, null, 12, 24, 6, 10)]
    [InlineData(6, null, 18, 34, 8, 12)]
    [InlineData(10, null, 30, 54, 12, 16)]
    [InlineData(2, 12d, 12, 26, 10, 14)]
    [InlineData(2, 0d, 6, 20, 6, 10)]
    public void TheDistancesGrowWithTheSegments(double target, double? holdBack, double delay, double lost, double tolerance, double tooFar)
        => Assert.Equal(new LiveFollow(delay, lost, tolerance, tooFar), LiveFollow.For(target, holdBack));

    [Fact]
    public void AnAbsurdSegmentLengthIsNotTakenAtItsWord() => Assert.Equal(LiveFollow.For(60), LiveFollow.For(3600));
}
