using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Converters;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Controls;

/// <summary>
/// A profile's round picture over its initial, as the wide header draws it: the initial shows while the picture
/// loads, and stays when it cannot be opened.
/// </summary>
internal static class ProfilePicture
{
    private static readonly UrlToImageSourceConverter Pictures = new();

    /// <summary>The picture alone, clear until it has opened; null without an absolute address.</summary>
    internal static Ellipse? Face(string? address, double size)
        => Pictures.Convert(address!, typeof(ImageSource), size, "") is ImageSource picture
            ? new Ellipse { Width = size, Height = size, Fill = new ImageBrush { ImageSource = picture, Stretch = Stretch.UniformToFill } }
            : null;

    /// <summary>The initial on the muted circle, under the picture when the profile has one.</summary>
    internal static Grid Create(string name, string? address, double size)
    {
        var circle = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        circle.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(size / 2),
            Background = (Brush)Application.Current.Resources["MutedBrush"],
            // The edge keeps the circle apart from a button of the same muted colour, as the sidebar's avatar does.
            BorderBrush = (Brush)Application.Current.Resources["BorderBrush"], BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = AvatarInitials.One(name), FontSize = Math.Round(size * 0.45), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsTextScaleFactorEnabled = false,
            },
        });
        if (Face(address, size) is { } face) circle.Children.Add(face);
        // Decorative: the name is written beside it.
        AutomationProperties.SetAccessibilityView(circle.Children[0], AccessibilityView.Raw);
        return circle;
    }
}
