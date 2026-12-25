namespace SiloPlayer.Core.Services;

/// <summary>The item held at the top of a grid, how far into its row the view was, and the offset that gave.</summary>
public readonly record struct GridAnchor(int Item, double Fraction, double Offset);

public static class VirtualGridScrollGate
{
    public static double GetMaxVerticalOffset(int totalItems, int columns, double rowHeight, double viewportHeight)
    {
        if (totalItems <= 0 || columns <= 0 || rowHeight <= 0)
            return 0;
        return Math.Max(0, Math.Ceiling(totalItems / (double)columns) * rowHeight - Math.Max(0, viewportHeight));
    }

    public static double GetItemTop(int itemIndex, int columns, double rowHeight, double verticalOffset) =>
        columns <= 0 ? 0 : (Math.Max(0, itemIndex) / columns) * rowHeight - verticalOffset;

    public static double GetWheelOffsetDelta(int mouseWheelDelta) => -mouseWheelDelta;

    public static int GetFirstVisibleRow(double verticalOffset, double rowHeight)
    {
        if (rowHeight <= 0)
            return 0;

        return Math.Max(0, (int)Math.Floor(Math.Max(0, verticalOffset) / rowHeight));
    }

    /// <summary>
    /// Where a grid whose columns or row height changed should scroll so the item at the top stays there. A held
    /// anchor is reused while the offset is still the one it produced, so several changes in a row come back to the
    /// same item and the same part of its row. A position settled within a pixel above a row boundary (scaled
    /// displays land a jump a fraction short) counts as that row's start. The result stays inside the new extent.
    /// </summary>
    public static GridAnchor Reanchor(GridAnchor? held, double offset, int oldColumns, double oldRowHeight,
        int columns, double rowHeight, int totalItems, double viewportHeight)
    {
        int item;
        double fraction;
        if (held is { } kept && Math.Abs(kept.Offset - offset) < 1)
            (item, fraction) = (kept.Item, kept.Fraction);
        else
        {
            var row = GetFirstVisibleRow(offset + 1, oldRowHeight);
            item = row * oldColumns;
            fraction = oldRowHeight > 0 ? Math.Max(0, offset - row * oldRowHeight) / oldRowHeight : 0;
        }
        var target = columns > 0 ? (item / columns + fraction) * rowHeight : 0;
        return new(item, fraction, Math.Min(target, GetMaxVerticalOffset(totalItems, columns, rowHeight, viewportHeight)));
    }

    public static int GetVisibleRowCount(double viewportHeight, double rowHeight, double verticalOffset = 0)
    {
        if (viewportHeight <= 0 || rowHeight <= 0)
            return 1;

        var partialFirstRow = Math.Max(0, verticalOffset) % rowHeight;
        return Math.Max(1, (int)Math.Ceiling((viewportHeight + partialFirstRow) / rowHeight));
    }

    public static (int StartIndex, int EndIndex) ClampRealizedItemRange(
        int totalItems,
        int columns,
        int firstVisibleRow,
        int startIndex,
        int endIndex,
        int maxRealizedItems)
    {
        if (totalItems <= 0 || columns <= 0 || maxRealizedItems <= 0 || endIndex < startIndex)
            return (startIndex, endIndex);

        if (endIndex - startIndex + 1 <= maxRealizedItems)
            return (startIndex, endIndex);

        var visibleStartIndex = Math.Min(totalItems - 1, Math.Max(0, firstVisibleRow) * columns);
        var clampedStartIndex = Math.Clamp(visibleStartIndex, 0, totalItems - 1);
        var clampedEndIndex = Math.Min(totalItems - 1, clampedStartIndex + maxRealizedItems - 1);
        return (clampedStartIndex, clampedEndIndex);
    }

    public static (int StartIndex, int EndIndex) GetWindowedItemRange(
        int totalItems,
        int columns,
        int firstVisibleRow,
        int visibleRows,
        int overscanRows,
        int maxItems)
    {
        if (totalItems <= 0 || columns <= 0 || maxItems <= 0)
            return (0, -1);

        var clampedFirstRow = Math.Max(0, firstVisibleRow);
        var windowStartRow = Math.Max(0, clampedFirstRow - Math.Max(0, overscanRows));
        var rowCount = Math.Max(1, visibleRows) + Math.Max(0, overscanRows) * 2;
        var startIndex = Math.Min(totalItems - 1, windowStartRow * columns);
        var endIndex = Math.Min(totalItems - 1, ((windowStartRow + rowCount) * columns) - 1);

        return ClampRealizedItemRange(
            totalItems,
            columns,
            clampedFirstRow,
            startIndex,
            endIndex,
            Math.Max(columns, maxItems));
    }
}
