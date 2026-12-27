using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

/// <summary>The keyboard's way through the guide, and where the grid scrolls for it (WebUI <c>GuideGrid.keyboard.test.tsx</c>). Times are minutes from 18:00.</summary>
public sealed class GuideWalkTests
{
    private static readonly GuideFrame Frame = GuideFrame.At(GuideMade.Start);
    private static readonly long Now = GuideMade.Ms(20);

    /// <summary>Channels a, b, c...: each shows a program an hour, the second channel half an hour later than the others.</summary>
    private static SheetBlock Block(int offset, int rows, double from = -60, double to = 300)
        => new(offset, [.. Enumerable.Range(offset, rows).Select(row =>
        {
            var id = Id(row);
            var shift = row % 2 == 1 ? 30 : 0;
            var programs = Enumerable.Range(-60, 120).Select(hour => GuideMade.Program($"{id}{hour}", hour * 60 + shift, hour * 60 + shift + 60)).ToArray();
            var made = GuideMade.Row(id, from, to, programs);
            return new GuideRow(made.Channel, made.Cells.Select(cell => GuideCell.Of(id, cell)).ToArray());
        })], GuideMade.Ms(from), GuideMade.Ms(to), "rev");

    private static string Id(int row) => "c" + row + ":";
    private static GuideSheet Sheet(int total, params SheetBlock[] blocks) => new(total, blocks, "rev", blocks[0].Held);
    private static GuideWalkView View(int first = 0, int last = 9, double from = -30, double to = 150, int page = 10) => new(first, last, new(GuideMade.Ms(from), GuideMade.Ms(to)), page);
    private static string? Title(GuideStep step) => step.Cell?.Program?.Title;

    private sealed class Walk(GuideSheet sheet)
    {
        public readonly GuideWalk Of = new(Frame);
        public GuideSheet Sheet = sheet;
        public GuideWalkView Shown = View();
        public GuideStep Press(GuideKey key) => Of.Press(key, Sheet, Shown, null, Now);
    }

    [Fact]
    public void RightAndLeftWalkTheChannelItsStarAndItsPrograms()
    {
        var walk = new Walk(Sheet(3, Block(0, 3)));
        // It enters at the first channel on screen: the first key already goes on from there.
        Assert.Equal(new GuideActive(Id(0), GuideStop.Favorite), walk.Press(GuideKey.Right).To);
        // Into the lanes at what is on now, not at the start of what is held.
        Assert.Equal("Title c0:0", Title(walk.Press(GuideKey.Right)));
        Assert.Equal("Title c0:1", Title(walk.Press(GuideKey.Right)));
        Assert.Equal("Title c0:0", Title(walk.Press(GuideKey.Left)));
        Assert.Equal(new GuideActive(Id(0), GuideStop.Channel), walk.Press(GuideKey.Home).To);
        // With nowhere to go the key keeps its own meaning.
        Assert.False(walk.Press(GuideKey.Left).Taken);
        Assert.False(walk.Press(GuideKey.Home).Taken);
        Assert.False(walk.Press(GuideKey.Up).Taken);
    }

    [Fact]
    public void DownThenUpIsBackAtTheSameProgram()
    {
        var walk = new Walk(Sheet(3, Block(0, 3)));
        var row = walk.Sheet.RowAt(0)!;
        var later = row.Cells.First(cell => cell.Program!.Id == "c0:2");
        walk.Of.Put(new(Id(0), GuideStop.Cell, later.Key), later, Now);
        // Half an hour off: the program that is on at the first one's start.
        Assert.Equal("Title c1:1", Title(walk.Press(GuideKey.Down)));
        Assert.Equal("Title c2:2", Title(walk.Press(GuideKey.Down)));
        walk.Press(GuideKey.Up);
        Assert.Equal("Title c0:2", Title(walk.Press(GuideKey.Up)));
    }

    [Fact]
    public void AVerticalStepKeepsToTheChannelsOrTheStarsAndStillSelectsWhatIsOn()
    {
        var walk = new Walk(Sheet(3, Block(0, 3)));
        walk.Press(GuideKey.Right);
        var step = walk.Press(GuideKey.Down);
        Assert.Equal((new GuideActive(Id(1), GuideStop.Favorite), "Title c1:-1"), (step.To!.Value, Title(step)));
        Assert.Equal(GuideStop.Favorite, walk.Press(GuideKey.PageDown).To!.Value.Stop);
        Assert.Equal(Id(2), walk.Of.Active!.Value.ChannelId);
    }

    [Fact]
    public void AStepOffWhatIsHeldWaitsForTheTimeAndIsThenTaken()
    {
        var walk = new Walk(Sheet(1, Block(0, 1)));
        var last = walk.Sheet.RowAt(0)!.Cells[^1];
        walk.Of.Put(new(Id(0), GuideStop.Cell, last.Key), last, Now);
        var step = walk.Press(GuideKey.Right);
        Assert.Equal((true, null, GuideLook.After, GuideMade.Ms(300)), (step.Taken, step.To, step.Look, step.LookMs));
        // An answer that does not bring it changes nothing.
        Assert.False(walk.Of.Settle(walk.Sheet, Now).Taken);
        Assert.True(walk.Of.IsWaiting);
        walk.Sheet = Sheet(1, Block(0, 1, -60, 660));
        Assert.Equal("Title c0:5", Title(walk.Of.Settle(walk.Sheet, Now)));
        Assert.False(walk.Of.IsWaiting);

        var first = walk.Sheet.RowAt(0)!.Cells[0];
        walk.Of.Put(new(Id(0), GuideStop.Cell, first.Key), first, Now);
        var back = walk.Press(GuideKey.Left);
        Assert.Equal((GuideLook.Before, GuideMade.Ms(-60)), (back.Look, back.LookMs));
        // The viewer does something else meanwhile: the step is not taken any more.
        walk.Of.Drop();
        Assert.False(walk.Of.Settle(Sheet(1, Block(0, 1, -420, 660)), Now).Taken);
    }

    [Fact]
    public void TheEndsOfTheScheduleAreTheEndsOfTheWalk()
    {
        var (from, to) = ((Frame.MinMs - GuideMade.Ms(0)) / 60_000d, (Frame.MaxMs - GuideMade.Ms(0)) / 60_000d);
        var walk = new Walk(Sheet(1, Block(0, 1, from, -2820)));
        var first = walk.Sheet.RowAt(0)!.Cells[0];
        walk.Of.Put(new(Id(0), GuideStop.Cell, first.Key), first, Now);
        Assert.Equal(GuideStop.Favorite, walk.Press(GuideKey.Left).To!.Value.Stop);
        walk.Sheet = Sheet(1, Block(0, 1, to - 60, to));
        var last = walk.Sheet.RowAt(0)!.Cells[^1];
        walk.Of.Put(new(Id(0), GuideStop.Cell, last.Key), last, Now);
        Assert.False(walk.Press(GuideKey.Right).Taken);
    }

    [Fact]
    public void AStepOntoARowThatIsNotReadWaitsForItAndKeysHeldGoOnFromThere()
    {
        var walk = new Walk(Sheet(200, Block(0, 50)));
        var row = walk.Sheet.RowAt(49)!;
        var cell = row.CellAt(Now)!;
        walk.Of.Put(new(Id(49), GuideStop.Cell, cell.Key), cell, Now);
        var step = walk.Press(GuideKey.Down);
        Assert.Equal((true, null, GuideLook.Row, 50, Now), (step.Taken, step.To, step.Look, step.LookRow, step.LookMs));
        Assert.Equal(51, walk.Press(GuideKey.Down).LookRow);
        Assert.Equal(61, walk.Press(GuideKey.PageDown).LookRow);
        // Its row is read but at another time: it waits for its time too.
        Assert.False(walk.Of.Settle(Sheet(200, Block(0, 50), Block(50, 50, 600, 900)), Now).Taken);
        Assert.Equal("Title c61:-1", Title(walk.Of.Settle(Sheet(200, Block(0, 50), Block(50, 50)), Now)));
        Assert.Equal(Id(61), walk.Of.Active!.Value.ChannelId);
    }

    [Fact]
    public void EndGoesToTheLastProgramOnScreen()
    {
        var walk = new Walk(Sheet(1, Block(0, 1)));
        walk.Press(GuideKey.Right);
        Assert.False(walk.Press(GuideKey.End).Taken);
        walk.Press(GuideKey.Right);
        Assert.Equal("Title c0:2", Title(walk.Press(GuideKey.End)));
    }

    [Fact]
    public void AProgramWhoseTimeIsNotHeldAnyMoreIsNotLost()
    {
        var walk = new Walk(Sheet(3, Block(0, 3)));
        var cell = walk.Sheet.RowAt(1)!.CellAt(Now)!;
        walk.Of.Put(new(Id(1), GuideStop.Cell, cell.Key), cell, Now);
        // Days away: the walk goes on from where the viewer looks, on the same channel.
        walk.Sheet = Sheet(3, Block(0, 3, 2880, 3240));
        walk.Shown = View(from: 2900, to: 3080);
        Assert.Equal("Title c1:47", Title(walk.Press(GuideKey.Right)));
        // Its channel left the list: it starts again at the first one on screen.
        walk.Sheet = Sheet(60, Block(50, 3));
        walk.Shown = View(first: 50, last: 52);
        Assert.Equal(new GuideActive(Id(50), GuideStop.Favorite), walk.Press(GuideKey.Right).To);
    }

    [Fact]
    public void TheKeyboardEntersAtTheSelectedProgramBeforeTheFirstChannel()
    {
        var sheet = Sheet(3, Block(0, 3));
        var walk = new GuideWalk(Frame);
        var cell = sheet.RowAt(2)!.CellAt(Now)!;
        Assert.Equal(new GuideActive(Id(2), GuideStop.Cell, cell.Key), walk.Enter(sheet, new(Id(2), GuideStop.Cell, cell.Key), View()));
        walk.Forget();
        Assert.Equal(new GuideActive(Id(1), GuideStop.Channel), walk.Enter(sheet, null, View(first: 1)));
    }

    // ---- where things stand ------------------------------------------------------------------------------------------

    // Three hours of lanes at five pixels a minute, over ten roomy rows.
    private static readonly GuideLayout Layout = new(Frame, 5 / 60_000d, 76, 900, 760);

    [Fact]
    public void TheLanesAreTheWholeScheduleAndWhatIsNearTheScreenIsMade()
    {
        Assert.Equal((Frame.MaxMs - Frame.MinMs) / 60_000d * 5, Layout.LaneWidth, 3);
        var left = Layout.X(GuideMade.Ms(0));
        Assert.Equal(new GuideSpan(GuideMade.Ms(0), GuideMade.Ms(180)), Layout.TimeAt(left));
        // The same programs until the view has moved a whole step.
        Assert.Equal(Layout.WindowAt(left + 1), Layout.WindowAt(left + 119));
        Assert.NotEqual(Layout.WindowAt(left + 1), Layout.WindowAt(left + 121));
        var window = Layout.WindowAt(left + 60);
        Assert.True(window.FromMs <= GuideMade.Ms(-84) && window.ToMs >= GuideMade.Ms(264));
        Assert.Equal(new GuideRange(0, 9), Layout.RowsAt(0, 1000));
        Assert.Equal(new GuideRange(0, 10), Layout.RowsAt(1, 1000));
        Assert.Equal(new GuideRange(990, 999), Layout.RowsAt(Layout.MaxTop(1000), 1000));
        Assert.Equal(new GuideRange(0, 2), Layout.RowsAt(0, 3));
        Assert.Equal(new GuideRange(0, -1), Layout.RowsAt(0, 0));
    }

    [Fact]
    public void TheGuideOpensWithItsChannelCenteredUnlessTheFirstScreenHasIt()
    {
        Assert.Equal(0, Layout.OpeningTop(9, 1000));
        Assert.Equal(10 * 76 - (760 - 76) / 2d, Layout.OpeningTop(10, 1000));
        Assert.Equal(Layout.MaxTop(1000), Layout.OpeningTop(999, 1000));
        // Where fewer than three rows fit the channel stands first.
        Assert.Equal(20 * 76, (Layout with { RowsHeight = 200 }).OpeningTop(20, 1000));
    }

    [Fact]
    public void AMoveOfTheKeyboardScrollsNoFurtherThanItHasTo()
    {
        Assert.Equal(76, Layout.TopFor(5, 76));
        Assert.Equal(76, Layout.TopFor(1, 200));
        Assert.Equal(11 * 76 - 760, Layout.TopFor(10, 0));

        var left = Layout.X(GuideMade.Ms(0));
        GuideCell Cell(double from, double to) => GuideCell.Of("c", GuideMade.Program("p", from, to));
        Assert.Equal(left, Layout.LeftFor(Cell(30, 90), left));
        // Its start is off the left: it comes in with a little room before it.
        Assert.Equal(left - 150 - 16, Layout.LeftFor(Cell(-30, 30), left), 3);
        // It runs off the right: as far as its end needs, and never past its start.
        Assert.Equal(Layout.X(GuideMade.Ms(210)) - 900 + 16, Layout.LeftFor(Cell(150, 210), left), 3);
        Assert.Equal(Layout.X(GuideMade.Ms(100)) - 16, Layout.LeftFor(Cell(100, 500), left), 3);
        Assert.Equal(Layout.X(GuideMade.Ms(300)) - 900 + 120, Layout.LeftFor(new GuideStep(true, Look: GuideLook.After, LookMs: GuideMade.Ms(300)), left), 3);
        Assert.Equal(Layout.X(GuideMade.Ms(-60)) - 120, Layout.LeftFor(new GuideStep(true, Look: GuideLook.Before, LookMs: GuideMade.Ms(-60)), left), 3);
        Assert.Equal(left, Layout.LeftFor(new GuideStep(true, Look: GuideLook.Row, LookMs: GuideMade.Ms(60)), left));
        Assert.Equal(Layout.X(GuideMade.Ms(600)) - 450, Layout.LeftFor(new GuideStep(true, Look: GuideLook.Row, LookMs: GuideMade.Ms(600)), left), 3);
    }
}
