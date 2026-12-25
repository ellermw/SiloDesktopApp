using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using Windows.Foundation;

/// <summary>
/// Bounds checks for text at Large and Extra Large text size. A shown TextBlock is cut when a copy with the same text and typography,
/// measured at the same width, needs more height than the block was arranged with, or (when it neither wraps nor trims) more width.
/// </summary>
internal static class TextClipProbe
{
    /// <summary>Applies the app's own text-size walk (AccessibilityService) to a subtree: "default", "large" or "x-large".</summary>
    internal static void TextSize(DependencyObject root, string size)
    {
        var service = new AccessibilityService(null!, null!);
        typeof(AccessibilityService).GetMethod("ApplyTypography", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, [root, AccessibilityTypographyPolicy.ScaleFactor(size), false, null]);
        if (root is UIElement element) element.UpdateLayout();
    }

    /// <summary>No shown, non-empty TextBlock under <paramref name="root"/> is cut vertically, or horizontally unless it trims on purpose.</summary>
    internal static void NotCut(DependencyObject root, string label)
    {
        if (root is UIElement element) element.UpdateLayout();
        var offenders = new List<string>(); var count = 0;
        foreach (var text in Descendants(root).Prepend(root).OfType<TextBlock>())
        {
            if (string.IsNullOrEmpty(text.Text) || text.ActualWidth <= 0 || !Shown(text)) continue;
            count++;
            var wraps = text.TextWrapping != TextWrapping.NoWrap;
            var probe = new TextBlock
            {
                Text = text.Text, FontSize = text.FontSize, FontFamily = text.FontFamily, FontWeight = text.FontWeight, FontStyle = text.FontStyle,
                FontStretch = text.FontStretch, CharacterSpacing = text.CharacterSpacing, LineHeight = text.LineHeight,
                LineStackingStrategy = text.LineStackingStrategy, TextWrapping = text.TextWrapping, MaxLines = text.MaxLines,
                TextLineBounds = text.TextLineBounds, Padding = text.Padding,
            };
            // Text that fits one line within its width (1px allows for layout rounding) needs one line; longer text is measured at its width.
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var natural = probe.DesiredSize;
            if (wraps && natural.Width > text.ActualWidth + 1)
            {
                probe.Measure(new Size(text.ActualWidth + 1, double.PositiveInfinity));
                natural = probe.DesiredSize;
            }
            if (natural.Height > text.ActualHeight + 1)
                offenders.Add($"'{Short(text.Text)}' needs {natural.Height:0.#}px height, has {text.ActualHeight:0.#} (font {text.FontSize:0.#})");
            else if (!wraps && text.TextTrimming == TextTrimming.None && natural.Width > text.ActualWidth + 1)
                offenders.Add($"'{Short(text.Text)}' needs {natural.Width:0.#}px width, has {text.ActualWidth:0.#} and does not trim (font {text.FontSize:0.#})");
        }
        Program.Log($"TRACE {label}: {count} shown text blocks measured.");
        Require(count > 0, label + ": some text is shown");
        Require(offenders.Count == 0, $"{label}: {offenders.Count} text block(s) cut: {string.Join("; ", offenders.Take(8))}");
        Program.Log($"PASS: {label}: {count} text blocks, none cut.");
    }

    /// <summary>Two elements' bounds do not intersect.</summary>
    internal static void Apart(FrameworkElement first, FrameworkElement second, UIElement relativeTo, string label)
    {
        var a = Bounds(first, relativeTo); var b = Bounds(second, relativeTo);
        var overlap = Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X) > .5 && Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y) > .5;
        Require(first.ActualWidth > 0 && second.ActualWidth > 0, $"{label}: both are laid out");
        Require(!overlap, $"{label}: [{a.X:0.#},{a.Y:0.#} {a.Width:0.#}x{a.Height:0.#}] overlaps [{b.X:0.#},{b.Y:0.#} {b.Width:0.#}x{b.Height:0.#}]");
    }

    /// <summary>Every shown text block and control under <paramref name="root"/> stays inside its horizontal bounds.</summary>
    internal static void InsideWidth(FrameworkElement root, string label)
    {
        root.UpdateLayout();
        var offenders = Descendants(root).OfType<FrameworkElement>()
            .Where(element => element is TextBlock or Control && element.ActualWidth > 0 && Shown(element))
            .Select(element => (element, rect: Bounds(element, root)))
            .Where(item => item.rect.X < -1 || item.rect.X + item.rect.Width > root.ActualWidth + 1)
            .Select(item => $"{item.element.GetType().Name} '{(item.element is TextBlock text ? Short(text.Text) : item.element.Name)}' [{item.rect.X:0.#}..{item.rect.X + item.rect.Width:0.#}]")
            .ToList();
        Require(offenders.Count == 0, $"{label}: {offenders.Count} element(s) run past the {root.ActualWidth:0.#}px width: {string.Join("; ", offenders.Take(8))}");
    }

    internal static Rect Bounds(FrameworkElement element, UIElement relativeTo) =>
        element.TransformToVisual(relativeTo).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    internal static bool Shown(FrameworkElement element)
    {
        for (DependencyObject? node = element; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement ui && (ui.Visibility != Visibility.Visible || ui.Opacity <= 0)) return false;
        return true;
    }

    internal static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static string Short(string text) => text.Length > 40 ? text[..40] : text;
    private static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
}
