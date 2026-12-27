namespace SiloPlayer.Core.Services.Tv;

/// <summary>What the keyboard can be on in a row of the guide: the channel, its star, then its programs.</summary>
public enum GuideStop { Channel, Favorite, Cell }

/// <summary>Where the keyboard is. A cell is known by its key, not by its place.</summary>
public readonly record struct GuideActive(string ChannelId, GuideStop Stop, string? CellKey = null);

public enum GuideKey { Left, Right, Up, Down, PageUp, PageDown, Home, End }

/// <summary>What the grid shows as a key is pressed.</summary>
/// <param name="PageRows">How many whole rows fit.</param>
public readonly record struct GuideWalkView(int FirstRow, int LastRow, GuideSpan Time, int PageRows);

/// <summary>What the grid has to bring on screen for time that is not read yet: that is what asks for it.</summary>
public enum GuideLook
{
    None,
    /// <summary>The start of what is held, with a little of the time before it.</summary>
    Before,
    /// <summary>The end of what is held, with a little of the time after it.</summary>
    After,
    /// <summary>A row, and an instant in it.</summary>
    Row,
}

/// <summary>What a key did.</summary>
/// <param name="Taken">False: the key had nowhere to go here, and keeps its own meaning.</param>
/// <param name="To">Where the keyboard is now; the grid brings it on screen. Null when it stays.</param>
/// <param name="Row">The row of <paramref name="Cell"/>.</param>
/// <param name="Cell">The program that is selected with the move.</param>
public readonly record struct GuideStep(bool Taken, GuideActive? To = null, GuideRow? Row = null, GuideCell? Cell = null, GuideLook Look = GuideLook.None, long LookMs = 0, int LookRow = 0);

/// <summary>
/// The guide's keyboard (WebUI <c>GuideGrid.tsx</c>): Right and Left walk a row, Up and Down keep the instant, so Down then Up
/// is back at the same program. The guide is read in parts, so a step can lead off what is held: it is then remembered and
/// taken once the row or the time is in (<see cref="Settle"/>). Data never moves the keyboard: a program whose time is not
/// held any more is still where it is, and is walked on from when its time is back.
/// </summary>
public sealed class GuideWalk(GuideFrame frame)
{
    private readonly record struct WaitingStep(string ChannelId, string FromKey, int Direction);
    private readonly record struct WaitingRow(int Row, long AtMs, GuideStop Stop);

    // The instant vertical moves keep to.
    private long? _anchorMs;
    private WaitingStep? _step;
    private WaitingRow? _row;

    public GuideActive? Active { get; private set; }
    public bool IsWaiting => _step != null || _row != null;

    /// <summary>The instant inside a cell that vertical moves keep to: now, when the cell holds it.</summary>
    public static long AnchorIn(GuideCell cell, long nowMs) => Math.Max(cell.StartMs, Math.Min(nowMs, cell.EndMs - 1));

    /// <summary>The viewer pressed something: a step still waiting is not taken.</summary>
    public void Put(GuideActive active, GuideCell? cell, long nowMs)
    {
        Drop();
        Active = active;
        if (cell != null) _anchorMs = AnchorIn(cell, nowMs);
    }

    /// <summary>Forgets the step that waits: the focus went elsewhere, or the viewer moves the guide by hand.</summary>
    public void Drop() => (_step, _row) = (null, null);

    /// <summary>Forgets where the keyboard was: the viewer went to another time, or another list.</summary>
    public void Forget()
    {
        Drop();
        (Active, _anchorMs) = (null, null);
    }

    public static bool Holds(GuideSheet sheet, GuideActive active)
        => sheet.RowOf(active.ChannelId) is { } row && (active.Stop != GuideStop.Cell || CellOf(row, active.CellKey) >= 0);

    /// <summary>Where the keyboard enters the guide: where it was, else the selected program, else the first channel on screen.</summary>
    public GuideActive? Enter(GuideSheet sheet, GuideActive? selected, GuideWalkView view)
    {
        if (Active is { } active && Holds(sheet, active)) return active;
        if (selected is { } picked && Holds(sheet, picked)) return Active = picked;
        for (var row = view.FirstRow; row <= view.LastRow; row++)
            if (sheet.RowAt(row) is { } shown) return Active = new(shown.Channel.Id, GuideStop.Channel);
        return Active = sheet.Rows.FirstOrDefault() is { } first ? new(first.Channel.Id, GuideStop.Channel) : null;
    }

    public GuideStep Press(GuideKey key, GuideSheet sheet, GuideWalkView view, GuideActive? selected, long nowMs)
    {
        var waiting = _row;
        Drop();
        // Its channel is not in the list, or not read: the walk starts again from what is on screen.
        if (Active == null || sheet.IndexOf(Active.Value.ChannelId) == null)
        {
            Active = null;
            if (Enter(sheet, selected, view) == null) return default;
        }
        var active = Active!.Value;
        var index = sheet.IndexOf(active.ChannelId)!.Value;
        var row = sheet.RowAt(index)!;
        var held = sheet.BlockAt(index)!.Held;
        var at = active.Stop == GuideStop.Cell ? CellOf(row, active.CellKey) : -1;
        // Where the viewer is looking. The end of the schedule can fill the lanes: no program is past it.
        var stationMs = view.Time.Contains(nowMs) ? nowMs : Math.Clamp(view.Time.FromMs, frame.MinMs, frame.MaxMs - 1);

        switch (key)
        {
            case GuideKey.Right:
                if (active.Stop == GuideStop.Channel) return To(row, GuideStop.Favorite);
                if (active.Stop == GuideStop.Favorite || at < 0) return To(row, row.CellAt(stationMs), nowMs);
                if (at + 1 < row.Cells.Count) return To(row, row.Cells[at + 1], nowMs);
                // The schedule goes on past what is held: the step waits for it.
                return held.ToMs < frame.MaxMs ? StepOff(row, at, 1, GuideLook.After, held.ToMs) : default;
            case GuideKey.Left:
                if (active.Stop == GuideStop.Channel) return default;
                if (active.Stop == GuideStop.Favorite) return To(row, GuideStop.Channel);
                if (at > 0) return To(row, row.Cells[at - 1], nowMs);
                return at == 0 && held.FromMs > frame.MinMs ? StepOff(row, at, -1, GuideLook.Before, held.FromMs) : To(row, GuideStop.Favorite);
            case GuideKey.Up or GuideKey.Down or GuideKey.PageUp or GuideKey.PageDown:
                var rows = key is GuideKey.PageUp or GuideKey.PageDown ? Math.Max(1, view.PageRows) : 1;
                var from = waiting?.Row ?? index;
                var to = Math.Clamp(from + (key is GuideKey.Down or GuideKey.PageDown ? rows : -rows), 0, sheet.Total - 1);
                if (to == from && waiting == null) return default;
                var ms = waiting?.AtMs ?? (active.Stop != GuideStop.Cell ? stationMs : _anchorMs ?? (at >= 0 ? AnchorIn(row.Cells[at], nowMs) : stationMs));
                if (active.Stop == GuideStop.Cell) _anchorMs = ms;
                if (ToRow(sheet, to, ms, active.Stop) is { } step) return step;
                _row = new(to, ms, active.Stop);
                return new(true, Look: GuideLook.Row, LookMs: ms, LookRow: to);
            case GuideKey.Home:
                // The row's first stop is its channel: the first program held is two days back, wherever reading stopped.
                return active.Stop == GuideStop.Channel ? default : To(row, GuideStop.Channel);
            case GuideKey.End:
                // The last program on screen: the schedule's own end is two weeks away.
                if (active.Stop != GuideStop.Cell || row.CellAt(view.Time.ToMs - 1) is not { } last) return default;
                var end = To(row, last, nowMs);
                _anchorMs = last.StartMs;
                return end;
            default: return default;
        }
    }

    /// <summary>More of the guide is in: takes the step that waited for it.</summary>
    public GuideStep Settle(GuideSheet sheet, long nowMs)
    {
        if (_step is { } step)
        {
            var row = sheet.RowOf(step.ChannelId);
            var at = row == null ? -1 : CellOf(row, step.FromKey);
            if (at < 0) _step = null;
            // The program after the one it left, which the read may also have made longer.
            else if (at + step.Direction is var next && next >= 0 && next < row!.Cells.Count)
            {
                _step = null;
                return To(row, row.Cells[next], nowMs);
            }
        }
        // Read, but maybe still at another time: the step waits for its time too.
        if (_row is not { } waiting || ToRow(sheet, waiting.Row, waiting.AtMs, waiting.Stop) is not { } taken) return default;
        _row = null;
        return taken;
    }

    private static int CellOf(GuideRow row, string? key)
    {
        for (var at = 0; at < row.Cells.Count; at++) if (row.Cells[at].Key == key) return at;
        return -1;
    }

    private GuideStep StepOff(GuideRow row, int at, int direction, GuideLook look, long edgeMs)
    {
        _step = new(row.Channel.Id, row.Cells[at].Key, direction);
        return new(true, Look: look, LookMs: edgeMs);
    }

    /// <summary>A vertical move keeps to the channel, the star or the programs, and selects what is on at the instant.</summary>
    private GuideStep? ToRow(GuideSheet sheet, int index, long ms, GuideStop stop)
    {
        if (sheet.BlockAt(index) is not { } block || !block.Held.Contains(ms)) return null;
        var row = sheet.RowAt(index)!;
        var cell = row.CellAt(ms);
        Active = stop == GuideStop.Cell && cell != null ? new(row.Channel.Id, stop, cell.Key) : new(row.Channel.Id, stop == GuideStop.Cell ? GuideStop.Channel : stop);
        return new(true, Active, row, cell);
    }

    private GuideStep To(GuideRow row, GuideStop stop)
    {
        Active = new(row.Channel.Id, stop);
        return new(true, Active);
    }

    private GuideStep To(GuideRow row, GuideCell? cell, long nowMs)
    {
        if (cell == null) return default;
        _anchorMs = AnchorIn(cell, nowMs);
        Active = new(row.Channel.Id, GuideStop.Cell, cell.Key);
        return new(true, Active, row, cell);
    }
}
