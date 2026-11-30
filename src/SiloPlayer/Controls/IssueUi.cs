using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Controls;

/// <summary>Shared pieces of the viewer's issue pages, matching the WebUI components at bc17dc056.</summary>
internal static class IssueUi
{
    internal static Brush Resource(string key) => (Brush)Application.Current.Resources[key];

    /// <summary>
    /// <c>IssueStatusBadge</c>: the shared Badge (rounded-md, px-2 py-0.5, text-xs font-medium, no wrapping) as
    /// <c>default</c> (primary) for open, <c>secondary</c> for resolved and <c>outline</c> for dismissed.
    /// </summary>
    internal static Border StatusBadge(string status)
    {
        var text = new TextBlock
        {
            Text = IssueText.StatusLabel(status), FontSize = 12, LineHeight = 16, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium, TextWrapping = TextWrapping.NoWrap,
        };
        var badge = new Border
        {
            Child = text, CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2, 8, 2), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
        };
        StyleBadge(badge, status);
        return badge;
    }

    internal static void StyleBadge(Border badge, string status)
    {
        var text = (TextBlock)badge.Child;
        text.Text = IssueText.StatusLabel(status);
        switch (status)
        {
            case "open":
                badge.Background = Resource("AccentBrush"); badge.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                text.Foreground = Resource("AccentForegroundBrush"); break;
            case "resolved":
                badge.Background = Resource("SecondaryBackgroundBrush"); badge.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                text.Foreground = Resource("SecondaryForegroundBrush"); break;
            default:
                badge.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); badge.BorderBrush = Resource("BorderBrush");
                text.Foreground = Resource("PrimaryTextBrush"); break;
        }
    }

    /// <summary><c>hover:bg-accent/50</c>.</summary>
    internal static Brush HoverBrush()
    {
        var color = (Windows.UI.Color)Application.Current.Resources["AccentBackgroundColor"];
        return new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(color.A / 2), color.R, color.G, color.B));
    }

    /// <summary><c>border-border bg-card rounded-lg border</c>.</summary>
    internal static Border Card(UIElement child, Thickness padding) => new()
    {
        Child = child, Padding = padding, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1),
        BorderBrush = Resource("BorderBrush"), Background = Resource("CardBackgroundBrush"),
    };

    /// <summary>A text line in the WebUI's type scale: 12/16 (text-xs), 14/20 (text-sm) or 24/32 (text-2xl).</summary>
    internal static TextBlock Text(string text, double size = 14, bool muted = false, Windows.UI.Text.FontWeight? weight = null, bool wrap = true)
    {
        var line = new TextBlock
        {
            Text = text, FontSize = size, LineHeight = size switch { 12 => 16, 14 => 20, 24 => 32, 30 => 36, _ => size * 1.4 },
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Foreground = Resource(muted ? "SecondaryTextBrush" : "PrimaryTextBrush"),
        };
        if (weight is { } value) line.FontWeight = value;
        if (!wrap) line.TextTrimming = TextTrimming.CharacterEllipsis;
        return line;
    }
}
