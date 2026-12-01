using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

/// <summary>
/// Where a path's folder names are drawn (official #5639): a laid-out TextBlock's character positions, read from the text layout,
/// so a check can prove that two right-to-left folder names keep their left-to-right places instead of trading them.
/// </summary>
internal static class BidiPathOrder
{
    /// <summary>The drawn left edge of the middle character of <paramref name="segment"/> in <paramref name="block"/>.</summary>
    internal static double X(TextBlock block, string segment)
    {
        var runs = block.Inlines.OfType<Run>().ToArray();
        foreach (var run in runs)
        {
            var at = run.Text.IndexOf(segment, StringComparison.Ordinal);
            if (at >= 0) return Left(run.ContentStart, at + segment.Length / 2);
        }
        var text = block.Text;
        var index = text.IndexOf(segment, StringComparison.Ordinal);
        if (index < 0) throw new InvalidOperationException($"'{segment}' is not in '{text}'.");
        return Left(block.ContentStart, index + segment.Length / 2);
    }

    /// <summary>Whether <paramref name="first"/> is drawn left of <paramref name="second"/>; the positions go to the log.</summary>
    internal static bool LeftToRight(TextBlock block, string first, string second, string label)
    {
        var (a, b) = (X(block, first), X(block, second));
        Program.Log($"TRACE bidi path {label}: '{first}' at x={a:0.0}, '{second}' at x={b:0.0}");
        return a < b;
    }

    private static double Left(TextPointer start, int offset) =>
        (start.GetPositionAtOffset(offset, LogicalDirection.Forward) ?? throw new InvalidOperationException("No text position at " + offset)).GetCharacterRect(LogicalDirection.Forward).X;
}
