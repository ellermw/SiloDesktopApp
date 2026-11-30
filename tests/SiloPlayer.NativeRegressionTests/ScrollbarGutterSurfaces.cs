using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

/// <summary>
/// Steps shared by the scrollbar gutter checks on viewer chrome, dialogs and admin surfaces. ScrollbarGutterProbe does the bounds
/// checks; this puts one surface through them at default and Extra Large text, checks that nothing is cut and that a dialog's
/// buttons stay reachable, and captures the surface scrolled to the middle with its bar expanded.
/// </summary>
internal static class ScrollbarGutterSurfaces
{
    internal static readonly string[] Sizes = ["default", "x-large"];

    /// <summary>
    /// Fitting content: nothing to scroll, the scroller keeps <paramref name="expected"/> right padding (no gutter), and its content keeps
    /// the width it had without the helper: the room inside the padding, its own MaxWidth when that is smaller, or its fixed Width.
    /// </summary>
    internal static void Fits(ScrollViewer scroller, double expected, string label)
    {
        scroller.UpdateLayout();
        ScrollbarGutterProbe.Require(scroller.ActualHeight > 0, $"{label}: the scroller is shown");
        ScrollbarGutterProbe.Require(scroller.ScrollableHeight <= .5, $"{label}: content fits (range {scroller.ScrollableHeight:0.#})");
        ScrollbarGutterProbe.Require(Math.Abs(scroller.Padding.Right - expected) < .5, $"{label}: fitting content keeps its {expected:0}px right padding, no gutter ({scroller.Padding.Right:0.#})");
        var width = 0d;
        if (scroller.Content is FrameworkElement content)
        {
            var room = scroller.ActualWidth - scroller.Padding.Left - scroller.Padding.Right - content.Margin.Left - content.Margin.Right;
            var wanted = !double.IsNaN(content.Width) ? content.Width
                : content.HorizontalAlignment == HorizontalAlignment.Stretch ? Math.Max(content.MinWidth, Math.Min(room, content.MaxWidth)) : content.ActualWidth;
            width = content.ActualWidth;
            ScrollbarGutterProbe.Require(Math.Abs(content.ActualWidth - wanted) < 1, $"{label}: fitting content keeps its full width ({content.ActualWidth:0.#} of {wanted:0.#})");
        }
        Program.Log($"PASS: {label}: content fits in {scroller.ActualWidth:0.#}x{scroller.ActualHeight:0.#}, keeps its {expected:0}px right padding and its {width:0.#}px width, no gutter.");
    }

    /// <summary>Waits (up to two seconds) until a virtualized list has realized shown content in view after a jump.</summary>
    internal static async Task Realized(ScrollViewer viewer)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            viewer.UpdateLayout();
            if (viewer.Content is UIElement content && ScrollbarGutterProbe.Descendants(content).OfType<FrameworkElement>().Any(element => element is TextBlock or Control
                && element.ActualWidth > 0 && ScrollbarGutterProbe.Shown(element, viewer) && InView(element, viewer))) return;
            await Task.Delay(50);
        }
        Program.Log($"TRACE {viewer.Name}: no shown content in view after two seconds (offset {viewer.VerticalOffset:0.#} of {viewer.ScrollableHeight:0.#}).");
        static bool InView(FrameworkElement element, ScrollViewer viewer)
        {
            var box = ScrollbarGutterProbe.Bounds(element, viewer);
            return box.Bottom > 0 && box.Top < viewer.ActualHeight && box.Right > 0 && box.Left < viewer.ActualWidth;
        }
    }

    /// <summary>The content is no wider than the room inside the scroller's padding: a fixed-width body is not cut by the gutter.</summary>
    internal static void NotCut(ScrollViewer scroller, string label)
    {
        if (scroller.Content is not FrameworkElement content) return;
        var room = scroller.ActualWidth - scroller.Padding.Left - scroller.Padding.Right;
        var used = content.ActualWidth + content.Margin.Left + content.Margin.Right;
        ScrollbarGutterProbe.Require(used <= room + .5, $"{label}: the {used:0.#}px content (desired {content.DesiredSize.Width:0.#}) fits the {room:0.#}px beside the gutter, nothing is cut");
    }

    /// <summary>
    /// The scroller overflows at default and Extra Large text (applied to <paramref name="textRoot"/>): nothing meets its bar at either end,
    /// nothing is cut, <paramref name="also"/> holds, and <paramref name="capture"/> is captured mid-range with the bar expanded as
    /// <paramref name="name"/>-default.png and <paramref name="name"/>-x-large.png. A list that takes its gutter on its own padding passes
    /// <paramref name="reservesGutter"/> false.
    /// </summary>
    internal static async Task OverflowAsync(Func<ScrollViewer> scroller, DependencyObject textRoot, string label, FrameworkElement capture, string name,
        Action<ScrollViewer, string>? also = null, bool reservesGutter = true)
    {
        try
        {
            foreach (var size in Sizes)
            {
                ScrollbarGutterProbe.TextSize(textRoot, size);
                var viewer = scroller();
                viewer.UpdateLayout(); await Task.Delay(200); viewer.UpdateLayout();
                viewer.ChangeView(null, 0, null, true); await Task.Delay(150); await Realized(viewer);
                var at = $"{label}, {size}";
                await ScrollbarGutterProbe.OverflowAsync(viewer, true, at, reservesGutter);
                also?.Invoke(viewer, at);
                viewer.ChangeView(null, viewer.ScrollableHeight / 2, null, true); await Task.Delay(200); await Realized(viewer);
                ScrollbarGutterProbe.ShowBars(viewer);
                await MediaParityNativeFixture.CaptureAsync(capture, $"{name}-{size}.png");
                NotCut(viewer, at);
            }
        }
        finally { ScrollbarGutterProbe.TextSize(textRoot, "default"); }
    }

    /// <summary>
    /// A flyout: opened by <paramref name="open"/>, its scroller (<paramref name="find"/>, or the flyout's content) overflows at both text
    /// sizes with nothing at its bar and nothing cut. A flyout's popup is its own window, which a capture cannot see, so the same content
    /// (rows, text size and gutter unchanged) then moves onto a popover surface of the presenter's width in <paramref name="host"/>, is
    /// checked again there and captured as <paramref name="name"/>-default.png and -x-large.png, and goes back to the flyout.
    /// </summary>
    internal static async Task FlyoutAsync(Flyout flyout, Func<Task> open, Panel host, string label, string name, Func<ScrollViewer>? find = null)
    {
        foreach (var size in Sizes)
        {
            await open(); await Task.Delay(250);
            var viewer = find?.Invoke() ?? (ScrollViewer)flyout.Content;
            var at = $"{label}, {size}";
            ScrollbarGutterProbe.TextSize(viewer, size); viewer.UpdateLayout(); await Task.Delay(200); viewer.UpdateLayout();
            // The popover's size at this text size, for the surface the capture uses.
            var presenter = Ancestor<FlyoutPresenter>(viewer);
            var width = presenter?.ActualWidth ?? double.NaN; var padding = presenter?.Padding ?? new Thickness(8);
            Program.Log($"TRACE {at}: popover {width:0.#}px wide, scroller {viewer.ActualWidth:0.#}x{viewer.ActualHeight:0.#}.");
            viewer.ChangeView(null, 0, null, true); await Task.Delay(150);
            await ScrollbarGutterProbe.OverflowAsync(viewer, true, at);
            NotCut(viewer, at);
            flyout.Hide(); await Task.Delay(300);
            var content = (UIElement)flyout.Content; flyout.Content = null;
            var surface = new Border
            {
                Background = (Brush)Application.Current.Resources["PopoverBrush"], BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
                BorderThickness = new(1), CornerRadius = new(12), Padding = padding, Width = width, Margin = new(24),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Child = content,
            };
            Grid.SetRowSpan(surface, 64); Grid.SetColumnSpan(surface, 64); Canvas.SetZIndex(surface, 10000);
            host.Children.Add(surface);
            try
            {
                surface.UpdateLayout(); await Task.Delay(250); surface.UpdateLayout();
                viewer.ChangeView(null, 0, null, true); await Task.Delay(150);
                await ScrollbarGutterProbe.OverflowAsync(viewer, true, at + " (in window)");
                NotCut(viewer, at + " (in window)");
                viewer.ChangeView(null, viewer.ScrollableHeight / 2, null, true); await Task.Delay(200);
                ScrollbarGutterProbe.ShowBars(viewer);
                await MediaParityNativeFixture.CaptureAsync(surface, $"{name}-{size}.png");
            }
            finally
            {
                surface.Child = null; host.Children.Remove(surface); flyout.Content = content;
                ScrollbarGutterProbe.TextSize(viewer, "default");
            }
        }
    }

    /// <summary>The dialog's own command buttons (template parts) that are shown.</summary>
    internal static List<FrameworkElement> Commands(ContentDialog dialog) =>
        ScrollbarGutterProbe.Descendants(dialog).OfType<Button>()
            .Where(button => button.Name is "PrimaryButton" or "SecondaryButton" or "CloseButton" && button.Visibility == Visibility.Visible && button.ActualWidth > 0)
            .Cast<FrameworkElement>().ToList();

    /// <summary>Every button sits outside the scroll area and wholly inside the window.</summary>
    internal static void Reachable(IReadOnlyCollection<FrameworkElement> buttons, ScrollViewer scroller, string label)
    {
        ScrollbarGutterProbe.Require(buttons.Count > 0, $"{label}: the dialog shows its buttons");
        foreach (var button in buttons)
        {
            for (var node = VisualTreeHelper.GetParent(button); node != null; node = VisualTreeHelper.GetParent(node))
                ScrollbarGutterProbe.Require(!ReferenceEquals(node, scroller), $"{label}: '{Text(button)}' sits outside the scroll area");
            var window = button.XamlRoot.Size;
            var box = button.TransformToVisual(null).TransformBounds(new(0, 0, button.ActualWidth, button.ActualHeight));
            ScrollbarGutterProbe.Require(box.Width > 0 && box.Height > 0 && box.X >= -.5 && box.Y >= -.5 && box.Right <= window.Width + .5 && box.Bottom <= window.Height + .5,
                $"{label}: '{Text(button)}' is wholly inside the {window.Width:0}x{window.Height:0} window ({box.X:0.#},{box.Y:0.#} {box.Width:0.#}x{box.Height:0.#})");
        }
        Program.Log($"PASS: {label}: {string.Join(", ", buttons.Select(Text))} stay outside the scroll area and wholly inside the window.");
    }

    internal static T? Ancestor<T>(DependencyObject element) where T : class
    {
        for (var node = VisualTreeHelper.GetParent(element); node != null; node = VisualTreeHelper.GetParent(node))
            if (node is T match) return match;
        return null;
    }

    private static string Text(FrameworkElement element) => element switch
    {
        ContentControl { Content: string text } => text,
        ContentControl { Content: TextBlock block } => block.Text,
        _ => element.Name,
    };
}
