using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Controls;

internal static class RequestAppAttribution
{
    internal static FrameworkElement? Build(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var label = new TextBlock { FontSize = 12 };
        MediaItemCardActions.BindText(label, "Text", element =>
            element.Text = AppStrings.Get("web.settings.appKeys.row.kindApp", fallback: "App"));
        var badge = new Border { BorderBrush = Application.Current.Resources["BorderBrush"] as Brush,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1, 5, 1), Child = label };
        var panel = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 4 };
        panel.Children.Add(badge);
        panel.Children.Add(new TextBlock { Text = name, FontSize = 12, TextWrapping = TextWrapping.Wrap,
            TextReadingOrder = TextReadingOrder.DetectFromContent, Foreground = Application.Current.Resources["SecondaryTextBrush"] as Brush });
        AutomationProperties.SetAutomationId(panel, "RequestedByApp");
        return panel;
    }
}
