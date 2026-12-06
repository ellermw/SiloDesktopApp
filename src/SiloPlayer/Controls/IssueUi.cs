using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

namespace SiloPlayer.Controls;

/// <summary>Shared pieces of the issue views, matching the WebUI components at bc17dc056.</summary>
internal static class IssueUi
{
    private const char AuthorMark = '\uE000';
    internal static Brush Resource(string key) => (Brush)Application.Current.Resources[key];

    /// <summary>
    /// <c>IssueStatusBadge</c>: the shared Badge (rounded-md, px-2 py-0.5, text-xs font-medium, no wrapping) as
    /// <c>default</c> (primary) for open, <c>secondary</c> for resolved and <c>outline</c> for dismissed.
    /// </summary>
    internal static Border StatusBadge(string status)
    {
        var badge = Badge(IssueText.StatusLabel(status));
        StyleBadge(badge, status);
        return badge;
    }

    internal static Border SecondaryBadge(string label)
    {
        var badge = Badge(label);
        ApplySecondaryBadge(badge, (TextBlock)badge.Child);
        return badge;
    }

    /// <summary>A secondary badge at <c>text-[0.625rem]</c> (10px): the timeline's "Sent to tracker" states (rounded-md).</summary>
    internal static Border SmallSecondaryBadge(string label)
    {
        var badge = SecondaryBadge(label);
        var text = (TextBlock)badge.Child;
        text.FontSize = 10;
        text.LineHeight = 14;
        badge.CornerRadius = new CornerRadius(6);
        return badge;
    }

    /// <summary>
    /// <c>IssueCategoryBadge</c>: a secondary badge with the category's icon (size-3, opacity-75) before its name, so types scan quickly.
    /// Video is a film, audio a speaker, subtitles captions, metadata an image, version layers and anything else an alert circle.
    /// </summary>
    internal static Border CategoryBadge(string? category)
    {
        var known = IssuesApi.KnownCategory(category);
        var badge = Badge(IssueText.CategoryLabel(category));
        ApplySecondaryBadge(badge, (TextBlock)badge.Child);
        var label = (TextBlock)badge.Child;
        var icon = Icon(known switch
        {
            "video" => "film", "audio" => "volume-2", "subtitles" => "subtitles", "metadata" => "image", "version" => "layers", _ => "circle-alert",
        }, 12, label.Foreground);
        icon.Opacity = .75;
        badge.Child = null; // The label moves under a panel with the icon.
        badge.Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { icon, label } };
        AutomationProperties.SetName(badge, label.Text);
        return badge;
    }

    private static Border Badge(string label)
    {
        var text = new TextBlock
        {
            Text = label, FontSize = 12, LineHeight = 16, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.NoWrap,
        };
        return new Border
        {
            Child = text, CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 2, 8, 2), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
        };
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
                ApplySecondaryBadge(badge, text);
                break;
            default:
                badge.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); badge.BorderBrush = Resource("BorderBrush");
                text.Foreground = Resource("PrimaryTextBrush"); break;
        }
    }

    private static void ApplySecondaryBadge(Border badge, TextBlock text)
    {
        badge.Background = Resource("SecondaryBackgroundBrush");
        badge.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        text.Foreground = Resource("SecondaryForegroundBrush");
    }

    /// <summary>
    /// A Lucide icon at the given size: the issue sheet's own strokes first, then the shared ones (film, tv, volume-2, circle-alert,
    /// check and the SVG set: copy, clock, chevrons, external-link).
    /// </summary>
    internal static FrameworkElement Icon(string name, double size = 16, Brush? foreground = null)
    {
        var data = name switch
        {
            "link-2" => "M9 17H7A5 5 0 0 1 7 7h2 M15 7h2a5 5 0 1 1 0 10h-2 M8 12h8",
            "file-text" => "M6 22a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h8a2.4 2.4 0 0 1 1.704.706l3.588 3.588A2.4 2.4 0 0 1 20 8v12a2 2 0 0 1-2 2z M14 2v5a1 1 0 0 0 1 1h5 M10 9H8 M16 13H8 M16 17H8",
            "folder-open" => "m6 14 1.5-2.9A2 2 0 0 1 9.24 10H20a2 2 0 0 1 1.94 2.5l-1.54 6a2 2 0 0 1-1.95 1.5H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h3.9a2 2 0 0 1 1.69.9l.81 1.2a2 2 0 0 0 1.67.9H18a2 2 0 0 1 2 2v2",
            "layers" => "M12.83 2.18a2 2 0 0 0-1.66 0L2.6 6.08a1 1 0 0 0 0 1.83l8.58 3.91a2 2 0 0 0 1.66 0l8.58-3.9a1 1 0 0 0 0-1.83z M2 12a1 1 0 0 0 .58.91l8.6 3.91a2 2 0 0 0 1.65 0l8.58-3.9A1 1 0 0 0 22 12 M2 17a1 1 0 0 0 .58.91l8.6 3.91a2 2 0 0 0 1.65 0l8.58-3.9A1 1 0 0 0 22 17",
            "subtitles" => "M7 13h4 M15 13h2 M7 9h2 M13 9h4 M4 3h16a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z",
            "image" => "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z M9 8a1 1 0 1 1-2 0 1 1 0 0 1 2 0 M21 15l-3.086-3.086a2 2 0 0 0-2.828 0L6 21",
            _ => null,
        };
        if (data == null) return WebUiIcon.Create(name, size, foreground);
        var path = WebUiIcon.CreatePath(data);
        path.Stroke = foreground ?? Resource("PrimaryTextBrush");
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Child = canvas, IsHitTestVisible = false };
    }

    internal static string MediumDateTime(DateTimeOffset date) =>
        $"{DateTimeDisplay.FormatDate(date, medium: true)}, {DateTimeDisplay.FormatTime(date)}";

    internal static StackPanel Fact(string label, string value)
    {
        var labelText = Text(label, 12, muted: true);
        var valueText = Text(value);
        valueText.Margin = new Thickness(0, 2, 0, 0);
        valueText.TextReadingOrder = TextReadingOrder.DetectFromContent;
        var fact = new StackPanel { Children = { labelText, valueText } };
        AutomationProperties.SetName(fact, $"{label}: {value}");
        return fact;
    }

    internal static void LayoutFacts(Grid grid, int columns)
    {
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        for (var index = 0; index < columns; index++)
            grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        for (var index = 0; index < grid.Children.Count; index++)
        {
            if (index % columns == 0) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var fact = (FrameworkElement)grid.Children[index];
            Grid.SetColumn(fact, index % columns);
            Grid.SetRow(fact, index / columns);
        }
    }

    internal static StackPanel ActivityItem(string author, DateTimeOffset createdAt, string kind, string? statusTo,
        string? message, Panel? bylineHost = null)
    {
        var date = MediumDateTime(createdAt);
        var line = AppStrings.Get("web.issues.activity.byline", new Dictionary<string, object?>
        {
            ["author"] = AuthorMark.ToString(),
            ["date"] = date,
        });
        var byline = Text("", 12, muted: true);
        var at = line.IndexOf(AuthorMark);
        if (at < 0) byline.Text = line;
        else
        {
            byline.Inlines.Add(new Run { Text = line[..at] });
            byline.Inlines.Add(new Run { Text = author, FontWeight = FontWeights.Medium, Foreground = Resource("PrimaryTextBrush") });
            byline.Inlines.Add(new Run { Text = line[(at + 1)..] });
        }

        var item = new StackPanel { Spacing = 4 };
        if (bylineHost != null) bylineHost.Children.Insert(0, byline);
        item.Children.Add(bylineHost is null ? byline : bylineHost);
        if (kind == "status")
            item.Children.Add(Text(IssueText.StatusChangeText(statusTo), weight: FontWeights.Medium));
        if (!string.IsNullOrEmpty(message))
        {
            var body = Text(message);
            body.TextReadingOrder = TextReadingOrder.DetectFromContent;
            body.IsTextSelectionEnabled = true;
            item.Children.Add(body);
        }
        return item;
    }

    internal static Brush MutedHalf()
    {
        var color = (Windows.UI.Color)Application.Current.Resources["MutedColor"];
        return new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(color.A / 2), color.R, color.G, color.B));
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
