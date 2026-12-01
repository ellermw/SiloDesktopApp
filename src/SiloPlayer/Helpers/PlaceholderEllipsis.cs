using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace SiloPlayer.Helpers;

/// <summary>
/// A placeholder too long for its box ends in an ellipsis instead of stopping mid-word (official #5470: the shared Input sets
/// text-overflow: ellipsis while its placeholder shows). The WinUI TextBox template draws the placeholder in a TextBlock part that has
/// no trimming; this sets CharacterEllipsis on that part. The part shows only while the box is empty, so a typed value keeps its plain
/// clip, as on the web. Set from the TextBox styles in DarkTheme.xaml.
/// </summary>
public static class PlaceholderEllipsis
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(PlaceholderEllipsis), new PropertyMetadata(false, EnabledChanged));

    public static bool GetEnabled(DependencyObject target) => (bool)target.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject target, bool value) => target.SetValue(EnabledProperty, value);

    private static void EnabledChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not TextBox box) return;
        box.Loaded -= OnLoaded;
        if (!(bool)args.NewValue) return;
        box.Loaded += OnLoaded;
        if (box.IsLoaded) Trim(box);
    }

    private static void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is TextBox box) Trim(box);
    }

    private static void Trim(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock { Name: "PlaceholderTextContentPresenter" } placeholder)
            {
                placeholder.TextTrimming = TextTrimming.CharacterEllipsis;
                return;
            }
            // The placeholder is a template part of this box, never inside its content.
            if (child is not ScrollViewer) Trim(child);
        }
    }
}
