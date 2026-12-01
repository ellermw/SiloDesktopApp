using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace SiloPlayer.Controls;

internal static class ErrorNotice
{
    internal static Border Wrap(TextBlock label, Thickness padding, double borderOpacity)
    {
        var resources = Application.Current.Resources;
        label.Foreground = (Brush)resources["ErrorLabelBrush"];
        label.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Assertive);
        var edge = new SolidColorBrush { Opacity = borderOpacity };
        BindingOperations.SetBinding(edge, SolidColorBrush.ColorProperty, new Binding
        {
            Source = resources["ErrorBrush"],
            Path = new PropertyPath(nameof(SolidColorBrush.Color)),
        });
        return new Border
        {
            Child = label,
            Background = (Brush)resources["ErrorTintBrush"],
            BorderBrush = edge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = padding,
        };
    }
}
