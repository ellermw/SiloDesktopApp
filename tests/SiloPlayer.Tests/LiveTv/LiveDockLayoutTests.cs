using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

public sealed class LiveDockLayoutTests
{
    [Theory]
    // min(26vw, 24dvh, 16rem): the height, the cap and the width in turn.
    [InlineData(1440, 900, 216, 122, 122, true, false, false)]
    [InlineData(1920, 1200, 256, 144, 144, true, false, false)]
    [InlineData(620, 900, 161, 91, 91, false, false, false)]
    // A short window: the bar keeps room for its buttons.
    [InlineData(1000, 300, 72, 41, 56, true, false, false)]
    [InlineData(460, 640, 119, 67, 67, false, true, false)]
    // Below 23rem of width, min(21vw, 24dvh).
    [InlineData(360, 640, 75, 42, 56, false, true, true)]
    public void TheBarsSizesComeFromTheWindowAlone(double width, double height, double pictureWidth, double pictureHeight, double row,
        bool labelled, bool tight, bool small)
        => Assert.Equal(new LiveDockLayout(pictureWidth, pictureHeight, row, labelled, tight, small), LiveDockLayout.For(width, height));

    [Fact]
    public void AWindowWithoutASizeHasABarAllTheSame()
    {
        var layout = LiveDockLayout.For(0, 0);
        Assert.Equal(0, layout.PictureWidth);
        Assert.Equal(LiveDockLayout.BarHeight, layout.Height);
    }
}
