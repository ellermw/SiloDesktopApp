using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>The on-screen logo's settings and the place the preview draws it at (WebUI <c>onScreenLogo.ts</c>, <c>OnScreenLogo.tsx</c>).</summary>
public sealed class AdminTvScreenLogoTests
{
    private static readonly AdminTvOnScreenLogo Logo = new() { WidthPercent = 10, MarginXPercent = 5, MarginYPercent = 2 };

    private static void Near(AdminTvPreviewBox expected, AdminTvPreviewBox actual)
    {
        Assert.Equal(expected.X, actual.X, 6);
        Assert.Equal(expected.Y, actual.Y, 6);
        Assert.Equal(expected.Width, actual.Width, 6);
        Assert.Equal(expected.Height, actual.Height, 6);
    }

    [Fact]
    public void ThePictureIsAsLargeAsFitsInTheMiddle()
    {
        Near(new(0, 0, 1600, 900), AdminTvScreenLogo.Picture(1600, 900, 16d / 9));
        Near(new(200, 0, 1200, 900), AdminTvScreenLogo.Picture(1600, 900, 4d / 3));
        Near(new(0, 50, 1600, 800), AdminTvScreenLogo.Picture(1600, 900, 2));
    }

    [Theory]
    [InlineData("bottom_right", 1360, 708)]
    [InlineData("bottom_left", 80, 708)]
    [InlineData("top_right", 1360, 32)]
    [InlineData("top_left", 80, 32)]
    public void EveryCornerKeepsItsDistancesInPercentOfTheWidth(string corner, double x, double y) =>
        Near(new(x, y, 160, 160), AdminTvScreenLogo.Place(Logo with { Corner = corner }, 1600, 900, 16d / 9));

    [Fact]
    public void ALogoOverThePictureStaysInsideItAndOneFixedOnTheScreenDoesNotMoveWithItsShape()
    {
        // The picture is 1200 wide, from 200.
        Near(new(1220, 756, 120, 120), AdminTvScreenLogo.Place(Logo, 1600, 900, 4d / 3));
        Near(new(1360, 708, 160, 160), AdminTvScreenLogo.Place(Logo with { Anchor = "screen" }, 1600, 900, 4d / 3));
    }

    [Fact]
    public void AShowingIsAlwaysShorterThanItsPeriod()
    {
        Assert.Equal([0, 300, 600, 900, 1800, 3600], AdminTvScreenLogo.EveryChoices(new()));
        Assert.Equal([0, 45, 300, 600, 900, 1800, 3600], AdminTvScreenLogo.EveryChoices(new() { EverySeconds = 45 }));
        Assert.Equal([10, 20, 30, 60, 120, 300, 480], AdminTvScreenLogo.ShowChoices(new()));
        Assert.Equal([10, 20, 30, 60, 90, 120], AdminTvScreenLogo.ShowChoices(new() { EverySeconds = 300, ShowSeconds = 90 }));
        Assert.Equal((300, 20), Times(AdminTvScreenLogo.WithEvery(new() { ShowSeconds = 300 }, 300)));
        Assert.Equal((300, 120), Times(AdminTvScreenLogo.WithEvery(new() { ShowSeconds = 120 }, 300)));
        Assert.Equal((0, 480), Times(AdminTvScreenLogo.WithEvery(new() { ShowSeconds = 480 }, 0)));
        static (int, int) Times(AdminTvOnScreenLogo logo) => (logo.EverySeconds, logo.ShowSeconds);
    }

    [Fact]
    public void AnOpaqueLogoThatNeverLeavesCanBurnIn()
    {
        var always = new AdminTvOnScreenLogo { EverySeconds = 0, OpacityPercent = 55 };
        Assert.True(AdminTvScreenLogo.RisksBurnIn(always));
        Assert.False(AdminTvScreenLogo.RisksBurnIn(always with { OpacityPercent = 50 }));
        Assert.False(AdminTvScreenLogo.RisksBurnIn(always with { EverySeconds = 300 }));
        Assert.False(AdminTvScreenLogo.RisksBurnIn(always with { Enabled = false }));
    }
}
