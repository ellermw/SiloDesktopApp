using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Controls;

internal static class EpisodeRangeBadge
{
    internal static Border Create(int count)
    {
        var foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"];
        var text = MediaItemCardActions.BindText(new TextBlock
        {
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = foreground,
            VerticalAlignment = VerticalAlignment.Center,
        }, "Text", element => element.Text = EpisodeRange.Badge(count));
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        content.Children.Add(WebUiIcon.Navigation("layers", 12, foreground));
        content.Children.Add(text);
        return new Border
        {
            Name = "EpisodeRangeBadge",
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"],
            Background = (Brush)Application.Current.Resources["SurfaceBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 1, 6, 1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = content,
        };
    }
}
