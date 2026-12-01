using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

/// <summary>
/// Where a path's folder names are drawn (official #5639): a laid-out TextBlock's character positions, read from the text layout,
/// so a check can prove that two right-to-left folder names keep their left-to-right places instead of trading them.
/// </summary>
internal static class BidiPathOrder
{
    /// <summary>The drawn left edge of the middle character of <paramref name="segment"/> in <paramref name="block"/>, which must hold runs.</summary>
    internal static double X(TextBlock block, string segment)
    {
        foreach (var run in block.Inlines.OfType<Run>())
        {
            var at = run.Text.IndexOf(segment, StringComparison.Ordinal);
            if (at >= 0) return Left(run.ContentStart, at + segment.Length / 2);
        }
        throw new InvalidOperationException($"'{segment}' is not in '{block.Text}'.");
    }

    /// <summary>Whether <paramref name="first"/> is drawn left of <paramref name="second"/>; the positions go to the log.</summary>
    internal static async Task<bool> LeftToRightAsync(TextBlock block, string first, string second, string label)
    {
        // Text set through TextBlock.Text gives no character positions; the same text in one explicit run, drawn once, lays out the same way.
        var text = block.Text;
        var converted = !block.Inlines.OfType<Run>().Any();
        if (converted) { block.Inlines.Clear(); block.Inlines.Add(new Run { Text = text }); block.UpdateLayout(); await Task.Delay(200); block.UpdateLayout(); }
        try
        {
            var (a, b) = (X(block, first), X(block, second));
            Program.Log($"TRACE bidi path {label}: '{first}' at x={a:0.0}, '{second}' at x={b:0.0}");
            return a < b;
        }
        finally { if (converted) { block.Inlines.Clear(); block.Text = text; } }
    }

    private static double Left(TextPointer start, int offset) =>
        (start.GetPositionAtOffset(offset, LogicalDirection.Forward) ?? throw new InvalidOperationException("No text position at " + offset)).GetCharacterRect(LogicalDirection.Forward).X;
}
