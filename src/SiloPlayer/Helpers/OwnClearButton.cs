using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace SiloPlayer.Helpers;

/// <summary>
/// A search box that draws its own clear button leaves out the WinUI TextBox's, so only one shows (official #5983 hides the browser's).
/// The template part is zero-sized rather than collapsed, because the box's visual states set its visibility while it has focus.
/// </summary>
public static class OwnClearButton
{
    public static readonly DependencyProperty ReplacesBuiltInProperty = DependencyProperty.RegisterAttached(
        "ReplacesBuiltIn", typeof(bool), typeof(OwnClearButton), new PropertyMetadata(false, Changed));

    public static bool GetReplacesBuiltIn(DependencyObject target) => (bool)target.GetValue(ReplacesBuiltInProperty);
    public static void SetReplacesBuiltIn(DependencyObject target, bool value) => target.SetValue(ReplacesBuiltInProperty, value);

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not TextBox box) return;
        box.Loaded -= OnTemplateReady;
        box.SizeChanged -= OnTemplateReady;
        box.GotFocus -= OnTemplateReady;
        if (!(bool)args.NewValue) return;
        // A collapsed search can load before its first measure. Check again when
        // it gets a size and on focus, when WinUI can show a new template's button.
        box.Loaded += OnTemplateReady;
        box.SizeChanged += OnTemplateReady;
        box.GotFocus += OnTemplateReady;
        if (box.IsLoaded) Remove(box);
    }

    private static void OnTemplateReady(object sender, object args)
    {
        if (sender is TextBox box) Remove(box);
    }

    private static void Remove(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button { Name: "DeleteButton" } button)
            {
                button.Width = button.MinWidth = 0;
                button.Margin = button.Padding = button.BorderThickness = new Thickness(0);
                button.Opacity = 0;
                button.IsHitTestVisible = false;
                return;
            }
            Remove(child);
        }
    }
}
