using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using Windows.Foundation;

/// <summary>
/// Bounds checks for scrollers that keep content clear of their scrollbars (ScrollbarGutter or a padded list): the scroller must
/// actually overflow, its own bar must be laid out, and no text, icon, image or control inside its content may intersect the bar's
/// column (vertical) or row (horizontal) anywhere in the viewport, at the start and at the end of the scroll range.
/// </summary>
internal static class ScrollbarGutterProbe
{
    /// <summary>The scroller's own bar (template part), not one belonging to a nested scroller in its content.</summary>
    internal static ScrollBar? Bar(ScrollViewer scroller, bool vertical)
    {
        var name = vertical ? "VerticalScrollBar" : "HorizontalScrollBar";
        return Template(scroller).OfType<ScrollBar>().FirstOrDefault(bar => bar.Name == name);

        static IEnumerable<DependencyObject> Template(DependencyObject root)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                yield return child;
                if (child is ScrollContentPresenter) continue;
                foreach (var nested in Template(child)) yield return nested;
            }
        }
    }

    /// <summary>Puts the scroller and its bars in the mouse-over state, bars expanded, so a capture shows bar and content side by side.</summary>
    internal static void ShowBars(ScrollViewer scroller)
    {
        VisualStateManager.GoToState(scroller, "MouseIndicator", false);
        foreach (var bar in new[] { Bar(scroller, true), Bar(scroller, false) })
        {
            if (bar == null) continue;
            bar.IndicatorMode = ScrollingIndicatorMode.MouseIndicator;
            VisualStateManager.GoToState(bar, "MouseIndicator", false);
            VisualStateManager.GoToState(bar, "ExpandedWithoutAnimation", false);
        }
        scroller.UpdateLayout();
    }

    /// <summary>
    /// The scroller overflows on <paramref name="vertical"/>'s axis, reserves its gutter when <paramref name="reservesGutter"/>, and nothing
    /// in its content meets the bar at the start or the end of the range. Leaves the scroller at the end, bars shown.
    /// </summary>
    internal static async Task OverflowAsync(ScrollViewer scroller, bool vertical, string label, bool reservesGutter = true)
    {
        scroller.UpdateLayout(); await Task.Delay(120); scroller.UpdateLayout();
        var range = vertical ? scroller.ScrollableHeight : scroller.ScrollableWidth;
        Require(range > .5, $"{label}: the scroller overflows ({(vertical ? "height" : "width")} range {range:0.#})");
        ShowBars(scroller); await Task.Delay(120); scroller.UpdateLayout();
        var bar = Bar(scroller, vertical);
        Program.Log($"TRACE {label}: bar {(bar == null ? "missing" : $"{bar.Visibility} {bar.ActualWidth:0.#}x{bar.ActualHeight:0.#}")}, computed {(vertical ? scroller.ComputedVerticalScrollBarVisibility : scroller.ComputedHorizontalScrollBarVisibility)}.");
        Require(bar != null || (vertical ? scroller.ComputedVerticalScrollBarVisibility : scroller.ComputedHorizontalScrollBarVisibility) == Visibility.Visible,
            $"{label}: the scroller shows its {(vertical ? "vertical" : "horizontal")} bar");
        var barBox = BarRect(scroller, vertical); var size = vertical ? barBox.Width : barBox.Height;
        var gutter = vertical ? scroller.Padding.Right : scroller.Padding.Bottom;
        if (reservesGutter)
        {
            var wanted = vertical ? ScrollbarGutter.GetWidth(scroller) : ScrollbarGutter.GetHeight(scroller);
            Require(wanted > 0 && gutter >= wanted - .5 && gutter >= size - .5, $"{label}: the overflowing scroller reserves its {wanted:0}px gutter (padding {gutter:0.#}, bar {size:0.#})");
        }
        Clear(scroller, vertical, label + " (start)");
        if (vertical) scroller.ChangeView(null, scroller.ScrollableHeight, null, true); else scroller.ChangeView(scroller.ScrollableWidth, null, null, true);
        await Task.Delay(250); scroller.UpdateLayout();
        Clear(scroller, vertical, label + " (end)");
        ShowBars(scroller);
        Program.Log($"PASS: {label}: overflows by {range:0.#}px, the {size:0.#}px bar sits in a {gutter:0.#}px gutter and no text or control meets it at either end.");
    }

    /// <summary>The scroller fits on that axis and keeps exactly the padding it had without the helper: no gutter, no layout jump.</summary>
    internal static void Fits(ScrollViewer scroller, bool vertical, double expected, string label)
    {
        scroller.UpdateLayout();
        var range = vertical ? scroller.ScrollableHeight : scroller.ScrollableWidth;
        var padding = vertical ? scroller.Padding.Right : scroller.Padding.Bottom;
        Require(range <= .5, $"{label}: content fits (range {range:0.#})");
        Require(Math.Abs(padding - expected) < .5, $"{label}: fitting content keeps its {expected:0}px {(vertical ? "right" : "bottom")} padding, no gutter ({padding:0.#})");
        if (scroller.Content is FrameworkElement content && vertical && content.HorizontalAlignment == HorizontalAlignment.Stretch)
        {
            var width = scroller.ActualWidth - scroller.Padding.Left - scroller.Padding.Right - content.Margin.Left - content.Margin.Right;
            Require(Math.Abs(content.ActualWidth - width) < 1, $"{label}: fitting content uses the full width ({content.ActualWidth:0.#} of {width:0.#})");
        }
        Program.Log($"PASS: {label}: content fits and keeps its {expected:0}px padding, no gutter.");
    }

    /// <summary>No shown text, icon, image or control inside the scroller's viewport intersects its bar's column or row.</summary>
    internal static void Clear(ScrollViewer scroller, bool vertical, string label)
    {
        var barRect = BarRect(scroller, vertical);
        var viewport = new Rect(0, 0, scroller.ActualWidth, scroller.ActualHeight);
        // The bar's whole column (vertical) or row (horizontal) inside the viewport.
        var lane = vertical ? new Rect(barRect.X, 0, barRect.Width, viewport.Height) : new Rect(0, barRect.Y, viewport.Width, barRect.Height);
        if (scroller.Content is not UIElement content) throw new InvalidOperationException(label + ": the scroller has no content");
        var offenders = new List<string>(); var checkedCount = 0;
        foreach (var element in Descendants(content).Prepend(content).OfType<FrameworkElement>())
        {
            if (!IsLeaf(element) || !Shown(element, scroller) || element.ActualWidth <= 0 || element.ActualHeight <= 0) continue;
            var rect = Bounds(element, scroller);
            var visible = Intersect(rect, viewport);
            // A nested scroller (a chip strip inside a scrolling panel) clips what it has scrolled away.
            for (var node = VisualTreeHelper.GetParent(element); node != null && !ReferenceEquals(node, scroller); node = VisualTreeHelper.GetParent(node))
                if (node is ScrollViewer nested) visible = Intersect(visible, Bounds(nested, scroller));
            if (visible.Width < .5 || visible.Height < .5) continue;
            checkedCount++;
            var hit = Intersect(visible, lane);
            if (hit.Width > .5 && hit.Height > .5)
                offenders.Add($"{element.GetType().Name} '{Describe(element)}' [{rect.X:0.#},{rect.Y:0.#} {rect.Width:0.#}x{rect.Height:0.#}]");
        }
        Program.Log($"TRACE {label}: {checkedCount} elements checked against bar lane [{lane.X:0.#},{lane.Y:0.#} {lane.Width:0.#}x{lane.Height:0.#}], padding {scroller.Padding.Right:0.#}/{scroller.Padding.Bottom:0.#}.");
        Require(checkedCount > 0, label + ": some content is in the viewport");
        Require(offenders.Count == 0, $"{label}: {offenders.Count} element(s) under the {(vertical ? "vertical" : "horizontal")} scrollbar: {string.Join("; ", offenders.Take(8))}");
    }

    /// <summary>
    /// The bar's box in scroller coordinates. A bar that has no layout box yet (WinUI lays a horizontal bar out lazily) is taken as the
    /// 12px band where the template draws it: the right edge, or the bottom edge.
    /// </summary>
    internal static Rect BarRect(ScrollViewer scroller, bool vertical)
    {
        if (Bar(scroller, vertical) is { Visibility: Visibility.Visible } bar && (vertical ? bar.ActualWidth : bar.ActualHeight) > 0) return Bounds(bar, scroller);
        return vertical ? new Rect(scroller.ActualWidth - 12, 0, 12, scroller.ActualHeight) : new Rect(0, scroller.ActualHeight - 12, scroller.ActualWidth, 12);
    }

    /// <summary>Applies the app's own text-size walk (AccessibilityService) to a subtree: "default", "large" or "x-large".</summary>
    internal static void TextSize(DependencyObject root, string size)
    {
        var service = new AccessibilityService(null!, null!);
        typeof(AccessibilityService).GetMethod("ApplyTypography", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, [root, AccessibilityTypographyPolicy.ScaleFactor(size), false, null]);
        if (root is UIElement element) element.UpdateLayout();
    }

    internal static Rect Bounds(FrameworkElement element, UIElement relativeTo) =>
        element.TransformToVisual(relativeTo).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static bool IsLeaf(FrameworkElement element) => element switch
    {
        ScrollBar or ScrollViewer or ScrollContentPresenter => false,
        TextBlock or RichTextBlock or IconElement or Image => true,
        Control => true,
        _ => false,
    };

    internal static bool Shown(FrameworkElement element, UIElement stop)
    {
        for (DependencyObject? node = element; node != null && !ReferenceEquals(node, stop); node = VisualTreeHelper.GetParent(node))
            if (node is UIElement ui && (ui.Visibility != Visibility.Visible || ui.Opacity <= 0)) return false;
        return true;
    }

    private static Rect Intersect(Rect a, Rect b)
    {
        var left = Math.Max(a.X, b.X); var top = Math.Max(a.Y, b.Y);
        var right = Math.Min(a.X + a.Width, b.X + b.Width); var bottom = Math.Min(a.Y + a.Height, b.Y + b.Height);
        return right <= left || bottom <= top ? new Rect(0, 0, 0, 0) : new Rect(left, top, right - left, bottom - top);
    }

    private static string Describe(FrameworkElement element) => element switch
    {
        TextBlock text => text.Text.Length > 40 ? text.Text[..40] : text.Text,
        ContentControl { Content: string value } => value,
        _ => element.Name,
    };

    internal static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    internal static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
}
