namespace SiloPlayer.Core.Services.Tv;

/// <summary>
/// Where everything stands in the Full Guide's grid (WebUI <c>GuideGrid.tsx</c>), in pixels: time across, channels down. The
/// lanes start after the channel column and the rows under the ruler. Left is how far the lanes are scrolled, so it is also the
/// place in them of what stands at the column's edge; top is how far the rows are.
/// </summary>
/// <param name="LanesWidth">The lanes' part of the view, beside the channel column.</param>
/// <param name="RowsHeight">The rows' part of the view, under the ruler.</param>
public readonly record struct GuideLayout(GuideFrame Frame, double PixelsPerMs, double RowHeight, double LanesWidth, double RowsHeight)
{
    public const double RulerHeight = 36;
    /// <summary>Past the schedule's last instant: room to say that it ends there.</summary>
    public const double TailWidth = 176;
    /// <summary>Programs this far outside the view are made, so a scroll shows them at once.</summary>
    public const double Overscan = 480;
    public const int OverscanRows = 4;
    /// <summary>The programs made for a view are looked at again each time it has moved so far.</summary>
    public const double Step = 120;
    // Room kept before a program that is brought into view, and what must be in view of one that starts there.
    private const double Gap = 16, StartInView = 80;

    public static double RowHeightOf(bool compact, bool tight) => compact ? 44 : tight ? 60 : 76;
    /// <summary>The air over and under a program in its row.</summary>
    public static double InsetOf(double rowHeight) => rowHeight <= 60 ? 4 : 8;

    /// <summary>The width of the whole schedule.</summary>
    public double LaneWidth => (Frame.MaxMs - Frame.MinMs) * PixelsPerMs;
    public double X(long ms) => (ms - Frame.MinMs) * PixelsPerMs;
    public long At(double x) => Frame.MinMs + (long)Math.Round(x / PixelsPerMs);

    public double MaxLeft => Math.Max(0, LaneWidth + TailWidth - LanesWidth);
    public double MaxTop(int rows) => Math.Max(0, rows * RowHeight - RowsHeight);

    public GuideSpan TimeAt(double left) => new(At(left), At(left + LanesWidth));

    /// <summary>The time programs are made for, on whole steps: the view and a little on both sides of it.</summary>
    /// <param name="beside">How much on each side. While the rows go by, what is beside the view waits until they rest.</param>
    public GuideSpan WindowAt(double left, double beside = Overscan)
    {
        var start = Math.Floor(left / Step) * Step;
        return new(At(start - beside), At(start + Step + LanesWidth + beside));
    }

    /// <summary>The rows on screen, the first and the last; (0, -1) for none.</summary>
    public GuideRange RowsAt(double top, int rows)
    {
        if (rows <= 0 || RowsHeight <= 0) return new(0, -1);
        var first = Math.Clamp((int)Math.Floor(top / RowHeight), 0, rows - 1);
        return new(first, Math.Clamp((int)Math.Ceiling((top + RowsHeight) / RowHeight) - 1, first, rows - 1));
    }

    public int PageRows => Math.Max(1, (int)Math.Floor(RowsHeight / RowHeight));

    /// <summary>
    /// Where the rows open for a channel. One on the first screenful does not scroll them; any other is centered, or stands
    /// first where fewer than three rows fit: centering would leave two halves around it.
    /// </summary>
    public double OpeningTop(int row, int rows)
    {
        if ((row + 1) * RowHeight <= RowsHeight) return 0;
        var top = RowsHeight < RowHeight * 3 ? row * RowHeight : row * RowHeight - (RowsHeight - RowHeight) / 2;
        return Math.Clamp(top, 0, MaxTop(rows));
    }

    /// <summary>The least scroll that has a whole row on screen.</summary>
    public double TopFor(int row, double top)
        => row * RowHeight < top ? row * RowHeight : (row + 1) * RowHeight > top + RowsHeight ? Math.Max(0, (row + 1) * RowHeight - RowsHeight) : top;

    /// <summary>
    /// The scroll that shows a program the keyboard came to: none while its start is in view and it does not run off the
    /// right, or starts too near it.
    /// </summary>
    public double LeftFor(GuideCell cell, double left)
    {
        var (start, end) = (X(cell.StartMs), X(cell.EndMs));
        if (start < left) return Math.Max(0, start - Gap);
        return start > left + LanesWidth - StartInView || end > left + LanesWidth ? Math.Min(start - Gap, Math.Max(0, end - LanesWidth + Gap)) : left;
    }

    /// <summary>The scroll that asks for time that is not held, for a step of the keyboard that waits for it.</summary>
    public double LeftFor(GuideStep step, double left)
    {
        var x = X(step.LookMs);
        return step.Look switch
        {
            GuideLook.After => Math.Clamp(x - LanesWidth + Step, 0, MaxLeft),
            GuideLook.Before => Math.Clamp(x - Step, 0, MaxLeft),
            GuideLook.Row when x < left || x >= left + LanesWidth => Math.Clamp(x - LanesWidth / 2, 0, MaxLeft),
            _ => left,
        };
    }
}
