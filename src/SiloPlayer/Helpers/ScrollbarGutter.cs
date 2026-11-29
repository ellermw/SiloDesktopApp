using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace SiloPlayer.Helpers;

/// <summary>
/// Keeps a scroller's content clear of its vertical scrollbar. A browser's scrollbar takes room only on a box that overflows; this widens
/// the scroller's right padding to <see cref="WidthProperty"/> only while the scroller has something to scroll, so content that fits keeps
/// its full width and content that scrolls keeps its text, checkmarks, badges and buttons out from under the bar. A right padding the
/// scroller's own code sets (before or after) stays the minimum.
/// </summary>
public static class ScrollbarGutter
{
    public static readonly DependencyProperty WidthProperty = DependencyProperty.RegisterAttached(
        "Width", typeof(double), typeof(ScrollbarGutter), new PropertyMetadata(0d, WidthChanged));

    // The right padding the scroller's own code last set, and the one this helper last wrote; NaN until the first update.
    private static readonly DependencyProperty BaseRightProperty = DependencyProperty.RegisterAttached(
        "BaseRight", typeof(double), typeof(ScrollbarGutter), new PropertyMetadata(double.NaN));
    private static readonly DependencyProperty WrittenRightProperty = DependencyProperty.RegisterAttached(
        "WrittenRight", typeof(double), typeof(ScrollbarGutter), new PropertyMetadata(double.NaN));

    private static readonly DependencyProperty AttachedProperty = DependencyProperty.RegisterAttached(
        "Attached", typeof(bool), typeof(ScrollbarGutter), new PropertyMetadata(false));

    public static double GetWidth(DependencyObject target) => (double)target.GetValue(WidthProperty);
    public static void SetWidth(DependencyObject target, double value) => target.SetValue(WidthProperty, value);

    /// <summary>Gives <paramref name="scroller"/> a <paramref name="width"/> scrollbar gutter while it scrolls; returns it for initializers.</summary>
    public static ScrollViewer Reserve(ScrollViewer scroller, double width = 16) { SetWidth(scroller, width); return scroller; }

    /// <summary>The same gutter for a list's own template scroller, found once the list is loaded.</summary>
    public static void Reserve(ListViewBase list, double width = 16)
    {
        void Attach(object sender, RoutedEventArgs args)
        {
            if (FindScroller(list) is not { } scroller) return;
            list.Loaded -= Attach;
            SetWidth(scroller, width);
        }
        list.Loaded += Attach;
        if (list.IsLoaded) Attach(list, new RoutedEventArgs());
    }

    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer scroller) return scroller;
            if (FindScroller(child) is { } found) return found;
        }
        return null;
    }

    private static void WidthChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not ScrollViewer scroller) return;
        if (!(bool)scroller.GetValue(AttachedProperty))
        {
            scroller.SetValue(AttachedProperty, true);
            scroller.RegisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty, (sender, _) => Update((ScrollViewer)sender));
            scroller.RegisterPropertyChangedCallback(Control.PaddingProperty, (sender, _) => Update((ScrollViewer)sender));
            scroller.SizeChanged += (sender, _) => Update((ScrollViewer)sender);
            scroller.Loaded += (sender, _) => Update((ScrollViewer)sender);
        }
        if (scroller.IsLoaded) Update(scroller);
    }

    /// <summary>
    /// Stable: the gutter only narrows the content, which can only make it taller, so a scroller that needed the gutter keeps needing
    /// it, and one that fits without it never gains it.
    /// </summary>
    private static void Update(ScrollViewer scroller)
    {
        var padding = scroller.Padding;
        var written = (double)scroller.GetValue(WrittenRightProperty);
        var baseRight = (double)scroller.GetValue(BaseRightProperty);
        // Anything but this helper's own last value came from the scroller's code: that is the new minimum.
        if (double.IsNaN(baseRight) || Math.Abs(padding.Right - written) > .01)
        {
            baseRight = padding.Right;
            scroller.SetValue(BaseRightProperty, baseRight);
        }
        var right = scroller.ScrollableHeight > .5 ? Math.Max(baseRight, GetWidth(scroller)) : baseRight;
        scroller.SetValue(WrittenRightProperty, right);
        if (Math.Abs(padding.Right - right) > .01) scroller.Padding = new Thickness(padding.Left, padding.Top, right, padding.Bottom);
    }
}
