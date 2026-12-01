using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace SiloPlayer.Helpers;

/// <summary>
/// Keeps a scroller's content clear of its scrollbars. A browser's scrollbar takes room only on a box that overflows; this widens the
/// scroller's right padding to <see cref="WidthProperty"/> only while it has something to scroll vertically, and its bottom padding to
/// <see cref="HeightProperty"/> only while it has something to scroll horizontally. Content that fits keeps its full size; content that
/// scrolls keeps its text, checkmarks, badges, buttons and last table row out from under the bar. A padding the scroller's own code sets
/// (before or after) stays the minimum.
/// </summary>
public static class ScrollbarGutter
{
    public static readonly DependencyProperty WidthProperty = DependencyProperty.RegisterAttached(
        "Width", typeof(double), typeof(ScrollbarGutter), new PropertyMetadata(0d, GutterChanged));

    public static readonly DependencyProperty HeightProperty = DependencyProperty.RegisterAttached(
        "Height", typeof(double), typeof(ScrollbarGutter), new PropertyMetadata(0d, GutterChanged));

    // The padding the scroller's own code last set, and the one this helper last wrote; null until the first update.
    private static readonly DependencyProperty BaseProperty = DependencyProperty.RegisterAttached(
        "Base", typeof(object), typeof(ScrollbarGutter), new PropertyMetadata(null));
    private static readonly DependencyProperty WrittenProperty = DependencyProperty.RegisterAttached(
        "Written", typeof(object), typeof(ScrollbarGutter), new PropertyMetadata(null));

    private static readonly DependencyProperty AttachedProperty = DependencyProperty.RegisterAttached(
        "Attached", typeof(bool), typeof(ScrollbarGutter), new PropertyMetadata(false));

    public static double GetWidth(DependencyObject target) => (double)target.GetValue(WidthProperty);
    public static void SetWidth(DependencyObject target, double value) => target.SetValue(WidthProperty, value);
    public static double GetHeight(DependencyObject target) => (double)target.GetValue(HeightProperty);
    public static void SetHeight(DependencyObject target, double value) => target.SetValue(HeightProperty, value);

    /// <summary>Gives <paramref name="scroller"/> a <paramref name="width"/> scrollbar gutter while it scrolls vertically; returns it for initializers.</summary>
    public static ScrollViewer Reserve(ScrollViewer scroller, double width = 16) { SetWidth(scroller, width); return scroller; }

    /// <summary>Gives <paramref name="scroller"/> a <paramref name="height"/> gutter under its last row while it scrolls horizontally.</summary>
    public static ScrollViewer ReserveBottom(ScrollViewer scroller, double height = 16) { SetHeight(scroller, height); return scroller; }

    /// <summary>
    /// The vertical gutter for a list. A list lays its items out across its template scroller's full width whatever that scroller's
    /// padding, so the gutter goes on the list's own padding (its items area) while the template scroller has something to scroll.
    /// The list's padding when this is called, or as its code later sets it, stays the minimum.
    /// </summary>
    public static void Reserve(ListViewBase list, double width = 16)
    {
        Thickness? written = null; var baseline = list.Padding;
        void Apply(ScrollViewer scroller)
        {
            var padding = list.Padding;
            if (written is not { } last || !Same(padding, last)) baseline = padding;
            var right = scroller.ScrollableHeight > .5 ? Math.Max(baseline.Right, width) : baseline.Right;
            var next = new Thickness(padding.Left, padding.Top, right, padding.Bottom);
            written = next;
            if (!Same(padding, next)) list.Padding = next;
        }
        void Attach(object sender, RoutedEventArgs args)
        {
            if (FindScroller(list) is not { } scroller) return;
            list.Loaded -= Attach;
            scroller.RegisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty, (_, _) => Apply(scroller));
            scroller.SizeChanged += (_, _) => Apply(scroller);
            list.RegisterPropertyChangedCallback(Control.PaddingProperty, (_, _) => Apply(scroller));
            Apply(scroller);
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

    private static void GutterChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not ScrollViewer scroller) return;
        if (!(bool)scroller.GetValue(AttachedProperty))
        {
            scroller.SetValue(AttachedProperty, true);
            scroller.RegisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty, (sender, _) => Update((ScrollViewer)sender));
            scroller.RegisterPropertyChangedCallback(ScrollViewer.ScrollableWidthProperty, (sender, _) => Update((ScrollViewer)sender));
            scroller.RegisterPropertyChangedCallback(ScrollViewer.VerticalScrollBarVisibilityProperty, (sender, _) => Update((ScrollViewer)sender));
            scroller.RegisterPropertyChangedCallback(ScrollViewer.HorizontalScrollBarVisibilityProperty, (sender, _) => Update((ScrollViewer)sender));
            scroller.RegisterPropertyChangedCallback(Control.PaddingProperty, (sender, _) => Update((ScrollViewer)sender));
            scroller.SizeChanged += (sender, _) => Update((ScrollViewer)sender);
            scroller.Loaded += (sender, _) => Update((ScrollViewer)sender);
        }
        if (scroller.IsLoaded) Update(scroller);
    }

    /// <summary>
    /// Stable: a gutter only shrinks the viewport, which can only add to what there is to scroll, so a scroller that needed a gutter
    /// keeps needing it, and one that fits without it never gains it.
    /// </summary>
    private static void Update(ScrollViewer scroller)
    {
        var padding = scroller.Padding;
        var written = scroller.GetValue(WrittenProperty) as Thickness?;
        var baseline = scroller.GetValue(BaseProperty) as Thickness?;
        // Anything but this helper's own last value came from the scroller's code: that is the new minimum.
        if (baseline is null || written is not { } last || !Same(padding, last))
        {
            baseline = padding;
            scroller.SetValue(BaseProperty, padding);
        }
        var floor = baseline.Value;
        var right = scroller.ScrollableHeight > .5 && (scroller.VerticalScrollBarVisibility is ScrollBarVisibility.Auto or ScrollBarVisibility.Visible)
            ? Math.Max(floor.Right, GetWidth(scroller)) : floor.Right;
        // Carousel rails can overflow even though their horizontal scrollbar is hidden.
        var bottom = scroller.ScrollableWidth > .5 && (scroller.HorizontalScrollBarVisibility is ScrollBarVisibility.Auto or ScrollBarVisibility.Visible)
            ? Math.Max(floor.Bottom, GetHeight(scroller)) : floor.Bottom;
        var next = new Thickness(padding.Left, padding.Top, right, bottom);
        scroller.SetValue(WrittenProperty, next);
        if (Same(padding, next)) return;
        scroller.Padding = next;
        // Content that fills its width (wrapped or trimmed text, stretched rows) keeps the width it was last measured at unless it is
        // measured again for the room beside the new gutter.
        (scroller.Content as UIElement)?.InvalidateMeasure();
    }

    private static bool Same(Thickness a, Thickness b) =>
        Math.Abs(a.Left - b.Left) < .01 && Math.Abs(a.Top - b.Top) < .01 && Math.Abs(a.Right - b.Right) < .01 && Math.Abs(a.Bottom - b.Bottom) < .01;
}
