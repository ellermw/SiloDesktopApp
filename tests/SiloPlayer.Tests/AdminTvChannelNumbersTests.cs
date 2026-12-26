using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>The rules of moving and numbering channels (WebUI <c>channelList.ts</c>, <c>ChannelNumbersDialog.tsx</c>).</summary>
public sealed class AdminTvChannelNumbersTests
{
    private static AdminTvListChannel Channel(string id, string? number) => new() { Id = id, Name = "Channel " + id, Number = number };
    private static AdminTvNumberChange Change(string id, bool placed, string from = "1", string to = "2") => new() { ChannelId = id, Name = id, From = from, To = to, Placed = placed };

    [Fact]
    public void ChosenChannelsGoInTheLineupsOrder()
    {
        var numbers = new[] { "10", null, "5.10", "5.2", "9", "5", "5-1" };
        Assert.Equal(["5", "5-1", "5.2", "5.10", "9", "10", null], AdminTvChannelNumbers.InOrder(numbers.Select((number, index) => Channel(index.ToString(), number))).Select(row => row.Number));
    }

    [Theory]
    [InlineData("1", 1L)]
    [InlineData(" 2001 ", 2001L)]
    [InlineData("99999999", 99_999_999L)]
    [InlineData("0", null)]
    [InlineData("100000000", null)]
    [InlineData("5.1", null)]
    [InlineData("-5", null)]
    [InlineData("", null)]
    public void OnlyAWholeNumberIsAPlace(string typed, long? number) => Assert.Equal(number, AdminTvChannelNumbers.ParseTyped(typed));

    // Rows: a 1, b 2, c (no number), d 4, e 5.
    [Theory]
    [InlineData(0, 3, "a", "after d")]
    [InlineData(4, 1, "e", "before b")]
    // Past the row without a number, onwards first.
    [InlineData(0, 2, "a", "before d")]
    [InlineData(4, 2, "e", "after b")]
    // Among rows that move too: the nearest one that stays.
    [InlineData(0, 4, "ade", "after b")]
    [InlineData(4, 0, "abe", "before d")]
    // None that stays has a number.
    [InlineData(0, 1, "abde", null)]
    public void ADropIsBesideTheNearestRowThatStays(int from, int to, string moving, string? place)
    {
        AdminTvListChannel[] rows = [Channel("a", "1"), Channel("b", "2"), Channel("c", null), Channel("d", "4"), Channel("e", "5")];
        var dropped = AdminTvChannelNumbers.DropPlace(rows, from, to, row => moving.Contains(row.Id));
        Assert.Equal(place, dropped == null ? null : (dropped.After ? "after " : "before ") + dropped.Anchor.Id);
    }

    [Fact]
    public void ThePreviewShowsTheChannelTheyGoBesideWhereItIs()
    {
        var anchor = new AdminTvNumberAnchor("z", "Zulu", "8");
        AdminTvNumberChange[] changes = [Change("a", true), Change("b", true), Change("c", false)];
        static string Lines(IReadOnlyList<AdminTvNumberRun> runs) => string.Join(" | ", runs.Select(run => string.Join(' ', run.Lines.Select(line => line.Change?.ChannelId ?? line.Stays!.Id))));
        Assert.Equal("z | a b | c", Lines(AdminTvChannelNumbers.Runs(changes, new AdminTvNumberPlace.Beside(anchor, true))));
        Assert.Equal("a b | z c", Lines(AdminTvChannelNumbers.Runs(changes, new AdminTvNumberPlace.Beside(anchor, false))));
        Assert.Equal("a b | c", Lines(AdminTvChannelNumbers.Runs(changes, new AdminTvNumberPlace.At(8))));
        // One that makes room itself is a change already.
        Assert.Equal("a b | c", Lines(AdminTvChannelNumbers.Runs(changes, new AdminTvNumberPlace.Beside(new("c", "c", "9"), true))));
    }

    [Fact]
    public void ALongRunShowsItsStartAndItsEndUntilItIsOpened()
    {
        var run = AdminTvChannelNumbers.Runs([.. Enumerable.Range(0, 300).Select(index => Change("c" + index, true))], new AdminTvNumberPlace.At(9)).Single();
        var (first, hidden, last) = run.Shown(0);
        Assert.Equal((4, 294, 2), (first.Count, hidden, last.Count));
        Assert.Equal("c299", last[1].Change!.ChannelId);
        Assert.Equal((204, 94), (run.Shown(AdminTvNumberRun.More).First.Count, run.Shown(AdminTvNumberRun.More).Hidden));
        Assert.Equal((300, 0, 0), (run.Shown(400).First.Count, run.Shown(400).Hidden, run.Shown(400).Last.Count));
        var eight = AdminTvChannelNumbers.Runs([.. Enumerable.Range(0, 8).Select(index => Change("c" + index, true))], new AdminTvNumberPlace.At(9)).Single();
        Assert.Equal(0, eight.Shown(0).Hidden);
    }
}
