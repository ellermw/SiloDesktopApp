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
        // A block set through TextBlock.Text holds one implicit run that gives no character positions (x=0), even redrawn. The same
        // text in the same font and direction, in an explicit run of a fresh block shown on the same window, lays out the same way and
        // does. A block built from several explicit runs is measured where it is drawn.
        var measured = block;
        Microsoft.UI.Xaml.Controls.Primitives.Popup? shown = null;
        if (block.Inlines.Count <= 1)
        {
            measured = new TextBlock { FontFamily = block.FontFamily, FontSize = block.FontSize, FontWeight = block.FontWeight, FlowDirection = block.FlowDirection };
            measured.Inlines.Add(new Run { Text = block.Text });
            shown = new Microsoft.UI.Xaml.Controls.Primitives.Popup { XamlRoot = block.XamlRoot, Child = measured, IsOpen = true };
            await Task.Delay(200); measured.UpdateLayout();
        }
        try
        {
            var (a, b) = (X(measured, first), X(measured, second));
            Program.Log($"TRACE bidi path {label}: '{first}' at x={a:0.0}, '{second}' at x={b:0.0}{(shown != null ? " (same text drawn in a fresh block)" : "")}");
            return a < b;
        }
        finally { if (shown != null) shown.IsOpen = false; }
    }

    private static double Left(TextPointer start, int offset) =>
        (start.GetPositionAtOffset(offset, LogicalDirection.Forward) ?? throw new InvalidOperationException("No text position at " + offset)).GetCharacterRect(LogicalDirection.Forward).X;
}
