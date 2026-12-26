using System.Text.Json;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>What is chosen on the Channels page (WebUI <c>AdminTvChannels.tsx</c>).</summary>
public sealed class AdminTvChannelSelectionTests
{
    private static AdminTvListChannel[] Rows(int from, int count) =>
        [.. Enumerable.Range(from, count).Select(number => new AdminTvListChannel { Id = "c" + number, Name = "Channel " + number, Number = number.ToString() })];

    [Fact]
    public void ShiftTakesEveryRowFromTheLastOneTickedWithinThePage()
    {
        var selection = new AdminTvChannelSelection();
        var rows = Rows(1, 50);
        selection.ChooseRow(rows, rows[6], true, false);
        selection.ChooseRow(rows, rows[2], true, true);
        Assert.Equal(5, selection.Count);
        Assert.True(selection.Contains(rows[4]));
        Assert.False(selection.Contains(rows[7]));
        // The first tick stays the range's start; clearing with Shift lets a range go.
        selection.ChooseRow(rows, rows[8], true, true);
        Assert.Equal(7, selection.Count);
        selection.ChooseRow(rows, rows[8], false, false);
        selection.ChooseRow(rows, rows[5], false, true);
        Assert.Equal(3, selection.Count);
        // The last tick is not on the next page: Shift takes only the row pressed.
        var next = Rows(51, 50);
        selection.ChooseRow(next, next[9], true, true);
        Assert.Equal(4, selection.Count);
        Assert.Equal(1, selection.CountOn(next));
    }

    [Fact]
    public void TheLimitCutsARangeOutwardsFromItsStart()
    {
        var selection = new AdminTvChannelSelection();
        var first = Rows(1, 195);
        selection.Choose(first, first, true);
        var rows = Rows(301, 50);
        selection.ChooseRow(rows, rows[20], true, false);
        selection.ChooseRow(rows, rows[5], true, true);
        Assert.Equal(AdminTvChannelSelection.Limit, selection.Count);
        Assert.True(selection.AtLimit);
        // In one piece, from the last row ticked: 321 to 317.
        Assert.Equal(["c321", "c320", "c319", "c318", "c317"], selection.Ids.Skip(195));
        Assert.False(selection.CanToggle(rows[0]));
        Assert.True(selection.CanToggle(rows[20]));
        selection.Choose(rows, [rows[0]], true);
        Assert.False(selection.Contains(rows[0]));
    }

    [Fact]
    public void AWholeChoiceBelongsToItsFilterAndDoesNotComeBack()
    {
        var selection = new AdminTvChannelSelection();
        var filter = new AdminTvChannelFilter { Enabled = false };
        var rows = Rows(1, 3);
        selection.ChooseRow(rows, rows[0], true, false);
        selection.ChooseWhole(filter);
        Assert.Equal(0, selection.Count);
        Assert.True(selection.Contains(rows[2]));
        Assert.Equal(3, selection.CountOn(rows));
        Assert.False(selection.AtLimit);
        Assert.False(selection.Follow(new AdminTvChannelFilter { Enabled = false }, true));
        // A search being typed is another list already.
        Assert.True(selection.Follow(filter, false));
        Assert.False(selection.Follow(filter, true));
        Assert.True(selection.IsEmpty);

        // Letting go of one row leaves the rest of the page chosen one by one.
        selection.ChooseWhole(filter);
        selection.ChooseRow(rows, rows[1], false, false);
        Assert.False(selection.IsWhole);
        Assert.Equal(["c1", "c3"], selection.Ids);
    }

    [Fact]
    public void DeleteIsOfferedOnlyForChannelsThatStayAway()
    {
        var virtualOne = new AdminTvListChannel { Id = "v", ScheduleRule = JsonDocument.Parse("{}").RootElement };
        var listed = new AdminTvListChannel { Id = "l", Live = new() { Present = true } };
        var gone = new AdminTvListChannel { Id = "g", Live = new() { Present = false } };
        var rows = new[] { virtualOne, listed, gone };
        var selection = new AdminTvChannelSelection();
        selection.Choose(rows, [virtualOne, gone], true);
        Assert.True(selection.CanDelete);
        Assert.True(selection.MayHoldLive);
        selection.Choose(rows, [listed], true);
        Assert.False(selection.CanDelete);
        selection.ChooseWhole(new() { Kind = "scheduled" });
        Assert.True(selection.CanDelete);
        Assert.False(selection.MayHoldLive);
        selection.ChooseWhole(new() { Available = true });
        Assert.False(selection.CanDelete);
        Assert.True(selection.MayHoldLive);
    }
}
