using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

public sealed class ChannelListPlacementTests
{
    [Theory]
    // Beside the picture: about half, within 320 and 672.
    [InlineData(1440, 900, 768, 0, 672, 900, false)]
    [InlineData(3840, 2160, 3168, 0, 672, 2160, false)]
    [InlineData(1000, 640, 520, 0, 480, 640, false)]
    [InlineData(620, 480, 300, 0, 320, 480, false)]
    // A tall window: a narrower list, and under 768 a sheet below the picture.
    [InlineData(900, 1400, 540, 0, 360, 1400, false)]
    [InlineData(768, 1400, 448, 0, 320, 1400, false)]
    [InlineData(500, 1000, 0, 281.25, 500, 718.75, true)]
    [InlineData(700, 800, 0, 288, 700, 512, true)]
    // A window narrower than the list.
    [InlineData(300, 200, 0, 0, 300, 200, false)]
    public void TheListStandsBesideThePictureOrUnderIt(double width, double height, double x, double y, double listWidth, double listHeight, bool under)
    {
        var at = ChannelListPlacement.For(width, height);
        Assert.Equal((x, y, listWidth, listHeight), (Math.Round(at.X, 3), Math.Round(at.Y, 3), Math.Round(at.Width, 3), Math.Round(at.Height, 3)));
        Assert.Equal(under, at.Under);
    }
}

public sealed class ListScrollerTests
{
    private const double Frame = 1 / 60d;

    private static ListScroller Of(int rows, double view = 640, double at = 0)
    {
        var list = new ListScroller();
        list.Resize(view);
        list.Replace(rows * 64, at, false);
        return list;
    }

    private static double Rest(ListScroller list, Action<double>? step = null)
    {
        for (var frame = 0; list.IsMoving; frame++)
        {
            Assert.True(frame < 600, "It never comes to rest.");
            list.Advance(Frame);
            step?.Invoke(list.Position);
        }
        return list.Position;
    }

    [Fact]
    public void AWheelIsFollowedWithoutAJumpAndNotchesAddUp()
    {
        var list = Of(100);
        Assert.True(list.Follow(96));
        list.Advance(Frame);
        Assert.InRange(list.Position, 1, 40);
        Assert.True(list.Follow(96));
        var last = list.Position;
        Assert.Equal(192, Rest(list, at =>
        {
            Assert.InRange(at, last, 192);
            last = at;
        }));
    }

    [Fact]
    public void ItStopsAtItsEnds()
    {
        var list = Of(100);
        Assert.False(list.Follow(-96));
        list.StandAt(1e9);
        Assert.Equal(100 * 64 - 640, list.Position);
        Assert.False(list.Follow(96));
        list.Drag(-10_000);
        Assert.Equal(0, list.Position);
        list.Glide(-3000);
        Assert.False(list.IsMoving);
        // Fewer rows than the view holds do not move at all.
        list = Of(3);
        Assert.False(list.Follow(96));
        Assert.Equal(0, list.End);
    }

    [Fact]
    public void APagePutInFrontMovesTheRowsWithTheViewAndTheMovementGoesOn()
    {
        var list = Of(60, at: 600);
        list.Follow(-300);
        list.Advance(Frame);
        var before = list.Position;
        // 60 rows more before the ones held: the same rows stay where they are on screen.
        list.Replace(120 * 64, before + 60 * 64, true);
        Assert.Equal(before + 60 * 64, list.Position);
        var last = list.Position;
        Assert.Equal(300 + 60 * 64, Rest(list, at =>
        {
            Assert.True(at <= last && last - at < 100, $"It jumped from {last} to {at}.");
            last = at;
        }), 3);
    }

    [Fact]
    public void AnotherListEndsTheMovement()
    {
        var list = Of(60);
        list.Follow(300);
        list.Advance(Frame);
        list.Replace(60 * 64, 1000, false);
        Assert.False(list.IsMoving);
        list.Advance(Frame);
        Assert.Equal(1000, list.Position);
    }

    [Fact]
    public void AFingerLetGoGlidesToRest()
    {
        var list = Of(100);
        list.Drag(200);
        Assert.Equal(200, list.Position);
        list.Glide(1000);
        var last = 200d;
        Assert.Equal(525, Rest(list, at =>
        {
            Assert.True(at >= last);
            last = at;
        }), 3);
        // A press, or a place asked for, ends it.
        list.Glide(1000);
        list.Stop();
        list.Advance(Frame);
        Assert.Equal(525, list.Position, 3);
    }

    [Fact]
    public void ALateFrameDoesNotJump()
    {
        var list = Of(200);
        list.Follow(640);
        list.Advance(2);
        Assert.InRange(list.Position, 1, 300);
    }

    [Fact]
    public void AShorterViewKeepsItsPlace()
    {
        var list = Of(100, at: 1000);
        list.Resize(400);
        Assert.Equal(1000, list.Position);
        list.StandAt(1e9);
        list.Resize(900);
        Assert.Equal(100 * 64 - 900, list.Position);
    }
}
