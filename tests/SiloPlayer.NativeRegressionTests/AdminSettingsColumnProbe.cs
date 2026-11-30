using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

internal static class AdminSettingsColumnProbe
{
    internal static void CheckLayout(Action<bool, string> check, FrameworkElement scrollContent, string viewport,
        bool sideBySide, params Control[] editors)
    {
        // The shell also inserts its restart banner into the scroll content.
        var column = ((StackPanel)scrollContent).Children.OfType<StackPanel>()
            .Single(panel => panel.HorizontalAlignment == HorizontalAlignment.Left);
        var expectedWidth = Math.Min(1120, scrollContent.ActualWidth);
        check(expectedWidth > 0 && Math.Abs(column.ActualWidth - expectedWidth) < 1.5,
            $"{viewport}: settings column fills the scroll content up to 1120px ({column.ActualWidth:0.0} / {expectedWidth:0.0})");

        var first = editors[0];
        var label = (FrameworkElement)AutomationProperties.GetLabeledBy(first);
        var labelBounds = Bounds(label, column);
        var editorBounds = Bounds(first, column);
        var correctFlow = sideBySide
            ? editorBounds.Left >= labelBounds.Right && editorBounds.Top < labelBounds.Bottom && editorBounds.Bottom > labelBounds.Top
            : editorBounds.Top >= labelBounds.Bottom && Math.Abs(editorBounds.Left) < 1.5;
        check(correctFlow, $"{viewport}: {AutomationProperties.GetName(first)} label and control are {(sideBySide ? "side by side" : "stacked")}");

        // Wide rows reserve 64px for units and an 8px right margin. Stacked editors fill the column.
        var expectedRight = expectedWidth - (sideBySide ? 72 : 0);
        var rightEdges = editors.Select(editor => Bounds(editor, column).Right).ToArray();
        check(rightEdges.All(edge => Math.Abs(edge - expectedRight) < 1.5) && rightEdges.Max() - rightEdges.Min() < 1.5,
            $"{viewport}: settings controls share the right edge ({string.Join(", ", rightEdges.Select(edge => edge.ToString("0.0")))} / {expectedRight:0.0})");
    }

    private static Rect Bounds(FrameworkElement element, FrameworkElement column) =>
        element.TransformToVisual(column).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
}
