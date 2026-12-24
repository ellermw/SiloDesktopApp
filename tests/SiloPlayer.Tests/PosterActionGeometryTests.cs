using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class PosterActionGeometryTests
{
    [Theory]
    [InlineData("favorites")]
    [InlineData("watchlist")]
    public void Create_UsesNarrowGeometryForPersonalPosterGrids(string source)
    {
        var geometry = PosterActionGeometryFactory.Create(source, "standard", 1280);

        Assert.Equal(24, geometry.TriggerSize);
        Assert.Equal(12, geometry.IconSize);
        Assert.Equal(6, geometry.EdgeInset);
        Assert.Equal(2, geometry.Gap);
    }

    [Fact]
    public void Create_UsesCompactDesktopGeometryForCompactPosterPreference()
    {
        var geometry = PosterActionGeometryFactory.Create("library", "compact", 1280);

        Assert.Equal(28, geometry.TriggerSize);
        Assert.Equal(14, geometry.IconSize);
        Assert.Equal(8, geometry.EdgeInset);
        Assert.Equal(4, geometry.Gap);
    }

    [Fact]
    public void Create_UsesStandardDesktopGeometryForStandardPosterPreference()
    {
        var geometry = PosterActionGeometryFactory.Create("library", "standard", 1280);

        Assert.Equal(32, geometry.TriggerSize);
        Assert.Equal(16, geometry.IconSize);
        Assert.Equal(10, geometry.EdgeInset);
        Assert.Equal(6, geometry.Gap);
    }

    [Fact]
    public void Create_UsesSmallViewportGeometryBelowWebUiBreakpoint()
    {
        var geometry = PosterActionGeometryFactory.Create("library", "standard", 639);

        Assert.Equal(24, geometry.TriggerSize);
        Assert.Equal(12, geometry.IconSize);
        Assert.Equal(6, geometry.EdgeInset);
        Assert.Equal(2, geometry.Gap);
    }

    [Theory]
    [InlineData("standard", 178, 2, 32, PosterActionArrangement.Row)]
    [InlineData("standard", 128, 2, 32, PosterActionArrangement.Row)]
    [InlineData("standard", 127, 2, 32, PosterActionArrangement.Stacked)]
    [InlineData("standard", 90, 2, 32, PosterActionArrangement.Stacked)]
    [InlineData("standard", 85, 2, 28, PosterActionArrangement.Stacked)]   // the library card at a 1024 window
    [InlineData("standard", 85, 1, 28, PosterActionArrangement.Stacked)]
    [InlineData("standard", 85, 0, 32, PosterActionArrangement.Row)]
    [InlineData("compact", 73, 2, 24, PosterActionArrangement.Stacked)]
    [InlineData("standard", 61, 2, 24, PosterActionArrangement.MenuOnly)]
    [InlineData("standard", 48, 2, 24, PosterActionArrangement.MenuOnly)]
    public void Arrange_KeepsActionsOffOneAnother(string size, double width, int quick, double trigger, PosterActionArrangement arrangement)
    {
        var layout = PosterActionGeometryFactory.Arrange(PosterActionGeometryFactory.Create("library", size, 1280), width, quick);

        Assert.Equal(arrangement, layout.Arrangement);
        Assert.Equal(trigger, layout.Geometry.TriggerSize);
        var g = layout.Geometry;
        // More sits against the right edge; whatever shares the bottom row ends before it.
        var moreLeft = width - g.EdgeInset - g.TriggerSize;
        Assert.True(moreLeft >= 0);
        if (quick == 0 || arrangement == PosterActionArrangement.MenuOnly) return;
        var columns = arrangement == PosterActionArrangement.Row ? quick : 1;
        Assert.True(g.EdgeInset + columns * g.TriggerSize + (columns - 1) * g.Gap + g.Gap <= moreLeft);
    }

    [Fact]
    public void Arrange_LeavesAnUnmeasuredCardAsTheWindowSizedIt()
    {
        var preferred = PosterActionGeometryFactory.Create("library", "standard", 1280);

        Assert.Equal(new PosterActionLayout(preferred, PosterActionArrangement.Row), PosterActionGeometryFactory.Arrange(preferred, double.NaN, 2));
    }
}
