using SiloPlayer.Core.Services;
using SiloPlayer.Services;

namespace SiloPlayer.Tests;

/// <summary>Official #6456: how top-left badges give way to the watch-status mark, and the mark's sizes. The
/// numbers are upstream's own cases (topBadgeFit and overlayScale).</summary>
public class CardBadgeFitTests
{
    private static TopBadgeMeasure Badge(double available, double text = 60, double media = 0, double gap = 0, double compactGap = 0,
        bool chip = false, bool split = false, bool stack = false)
        => new(available, Border: 2, NormalPadding: 12, CompactPadding: 6, media, text, gap, compactGap, chip, split, stack);

    [Fact]
    public void ABadgeTightensThenCondensesBeforeAnythingElse()
    {
        Assert.Equal(new TopBadgeDecision(TopBadgeForm.Single), TopBadgeFit.Select(Badge(80)));
        Assert.Equal(new TopBadgeDecision(TopBadgeForm.Single, Compact: true), TopBadgeFit.Select(Badge(70)));
        var condensed = TopBadgeFit.Select(Badge(60));
        Assert.True(condensed is { Form: TopBadgeForm.Single, Compact: true, Truncate: false });
        Assert.InRange(condensed.ScaleX, TopBadgeFit.MinimumCondense, .999);
    }

    [Fact]
    public void ACombinedFormatSplitsAndARatingStacksRatherThanCutTheScore()
    {
        Assert.Equal(TopBadgeForm.Split, TopBadgeFit.Select(Badge(50, text: 80, split: true)).Form);
        Assert.Equal(TopBadgeForm.StackRating, TopBadgeFit.Select(Badge(44, text: 26, media: 34, gap: 4, compactGap: 2, chip: true, stack: true)).Form);
        Assert.Equal(TopBadgeForm.StackRating, TopBadgeFit.Select(Badge(44, text: 70, stack: true)).Form);
    }

    [Fact]
    public void APlainLabelIsShortenedAndABadgeWithNoRoomIsHidden()
    {
        Assert.Equal(new TopBadgeDecision(TopBadgeForm.Single, Compact: true, TopBadgeFit.MinimumCondense, Truncate: true),
            TopBadgeFit.Select(Badge(48, text: 110)));
        Assert.Equal(TopBadgeForm.Hidden, TopBadgeFit.Select(Badge(8, text: 110)).Form);
        // A wide uploaded mark leaves no room for the words.
        Assert.Equal(TopBadgeForm.Hidden, TopBadgeFit.Select(Badge(60, text: 40, media: 64, compactGap: 2)).Form);
        Assert.Equal(TopBadgeForm.Hidden, TopBadgeFit.Select(Badge(0)).Form);
    }

    [Theory]
    [InlineData(60, 8, 48, 1d)]
    [InlineData(48, 8, 50, .8)]
    [InlineData(48, 8, 80, TopBadgeFit.MinimumRatingScale)]
    [InlineData(28, 8, 80, null)]
    [InlineData(8, 8, 40, null)]
    public void AStackedRatingShrinksToHalfAtMost(double available, double chrome, double widest, double? expected)
    {
        var scale = TopBadgeFit.StackedRatingScale(available, chrome, widest);
        if (expected is null) Assert.Null(scale);
        else Assert.Equal(expected.Value, scale!.Value, precision: 6);
    }

    [Theory]
    [InlineData(116, 16, 20, 11, 5)]
    [InlineData(185, 20, 24, 13, 8)]
    [InlineData(260, 20, 24, 13, 9)]
    public void APostersWatchMarkIsBounded(double width, double check, double count, double font, double inset)
    {
        var mark = CardOverlayGeometry.ForPoster(width).WatchStatus(1);
        Assert.Equal((check, count, font, inset), (mark.CheckDiameter, mark.CountHeight, mark.FontSize, mark.Inset));
        // Smaller text never shrinks it; large text grows it to 1.35x at most (the digits through the text size).
        Assert.Equal(mark, CardOverlayGeometry.ForPoster(width).WatchStatus(.8));
        var large = CardOverlayGeometry.ForPoster(width).WatchStatus(2);
        Assert.Equal((check * 1.35, count * 1.35, font, inset * 1.35), (large.CheckDiameter, large.CountHeight, large.FontSize, large.Inset));
        Assert.Equal(1.35, large.TextFactor);
    }

    [Theory]
    [InlineData(240, 135, 18)]
    [InlineData(280, 158, 20)]
    [InlineData(400, 225, 24)]
    public void AWideCardsCheckFollowsTheStillsHeight(double width, double height, double check)
        => Assert.Equal(check, CardOverlayGeometry.ForWideCard(width, height).WatchStatus(1).CheckDiameter);

    [Theory]
    // Twice the corner inset, never under 14 from the edge.
    [InlineData(185, 16)]
    [InlineData(96, 14)]
    [InlineData(260, 22.486486486486488)]
    public void BottomBadgesClearAProgressBar(double width, double expected)
    {
        var geometry = CardOverlayGeometry.ForPoster(width);
        Assert.Equal(expected, geometry.BadgeBottomInset(true), precision: 6);
        Assert.Equal(geometry.EdgeInset, geometry.BadgeBottomInset(false), precision: 6);
    }

    [Theory]
    [InlineData("resolution_hdr_audio", "2160p", "DV", "Atmos", "4K DV|Atmos")]
    [InlineData("resolution_hdr_audio", null, null, "DTS-HD MA", "DTS-HD MA")]
    [InlineData("resolution_hdr_audio", "1080p", "HDR10", null, "1080p|HDR")]
    [InlineData("resolution_hdr", "2160p", "HDR10+", "Atmos", "4K|HDR10+")]
    [InlineData("resolution_hdr", null, "DV", null, "")]
    [InlineData("resolution", "2160p", "DV", "Atmos", "")]
    public void ACombinedFormatSplitsAsTheWebUiSplitsIt(string id, string? resolution, string? hdr, string? audio, string expected)
        => Assert.Equal(expected, string.Join('|', OverlayRegistry.FormatLines(id, new() { Resolution = resolution, Hdr = hdr, Audio = audio })));

    // Compact spacing is measured as it is drawn: capped at 3 and 2, then scaled with the card.
    [Theory]
    [InlineData(.5, 1.5, 1)]
    [InlineData(1, 3, 2)]
    [InlineData(2, 6, 4)]
    public void CompactSpacingFollowsTheCardScale(double scale, double padding, double gap)
        => Assert.Equal((padding, gap), TopBadgeFit.Compact(8, 4, scale));

    [Theory]
    // A 40px label in a 1px-bordered pill: compact needs 41 + twice the scaled padding.
    [InlineData(.5, 44, true)]   // 44 fits at half size; unscaled padding would have asked for 47
    [InlineData(.5, 43, false)]
    [InlineData(2, 53, true)]
    [InlineData(2, 52, false)]   // at double size the padding is 6 a side, not 3
    public void TheCompactThresholdIsTheWidthTheBadgeIsDrawnAt(double scale, double available, bool fitsWithoutCondensing)
    {
        var padding = TopBadgeFit.Compact(8, 4, scale).Padding;
        // A label alone has no icon gap.
        var decision = TopBadgeFit.Select(new TopBadgeMeasure(available, 1, 16 * scale, 2 * padding, 0, 40, 0, 0, false, false, false));

        Assert.Equal(TopBadgeForm.Single, decision.Form);
        Assert.Equal(fitsWithoutCondensing, decision.ScaleX == 1 && !decision.Truncate);
    }

    [Theory]
    // The floor is half a text-scaled line plus 6; a card's own doubled inset still wins when it is larger.
    [InlineData(96, 1, 14)]
    [InlineData(96, 1.25, 16)]
    [InlineData(260, 1.25, 22.486486486486488)]
    public void TheProgressBarFloorFollowsTheTextSize(double width, double textFactor, double expected)
        => Assert.Equal(expected, CardOverlayGeometry.ForPoster(width).BadgeBottomInset(true, textFactor), precision: 6);

    [Theory]
    [InlineData("classic", 370, 3)]
    [InlineData("minimal", 370, 3)]
    [InlineData("band", 370, 16)]   // the band keeps its corner inset, scaled with the card
    [InlineData("band", 92.5, 4)]
    public void TheWatchGapFollowsThePreset(string preset, double width, double gap)
        => Assert.Equal(gap, CardOverlayGeometry.ForPoster(width, preset).WatchGap, precision: 6);
}
