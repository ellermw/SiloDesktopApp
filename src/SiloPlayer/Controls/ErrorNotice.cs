using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace SiloPlayer.Controls;

internal static class ErrorNotice
{
    /// <param name="icon">An icon before the label, for the WebUI's notices that lead with one; <paramref name="gap"/> apart.</param>
    /// <param name="detail">Lines under the label (the label then reads as their heading), <paramref name="gap"/> below it.</param>
    internal static Border Wrap(TextBlock label, Thickness padding, double borderOpacity, UIElement? icon = null, double gap = 8, TextBlock? detail = null)
    {
        var resources = Application.Current.Resources;
        foreach (var text in detail == null ? new[] { label } : new[] { label, detail })
        {
            text.Foreground = (Brush)resources["ErrorLabelBrush"];
            text.TextWrapping = TextWrapping.Wrap;
            AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Assertive);
        }
        var edge = new SolidColorBrush { Opacity = borderOpacity };
        BindingOperations.SetBinding(edge, SolidColorBrush.ColorProperty, new Binding
        {
            Source = resources["ErrorBrush"],
            Path = new PropertyPath(nameof(SolidColorBrush.Color)),
        });
        FrameworkElement child = detail == null ? label : new StackPanel { Spacing = gap, Children = { label, detail } };
        if (icon != null)
        {
            var row = new Grid { ColumnSpacing = gap };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(child, 1); row.Children.Add(icon); row.Children.Add(child); child = row;
        }
        return new Border
        {
            Child = child,
            Background = (Brush)resources["ErrorTintBrush"],
            BorderBrush = edge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = padding,
        };
    }
}
