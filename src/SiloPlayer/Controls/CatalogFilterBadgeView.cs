using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;

namespace SiloPlayer.Controls;

/// <summary>The secondary badge and separate remove action used by catalog filters.</summary>
public static partial class CatalogFilterBadgeView
{
    public static Border Build(string label, Action remove)
        => Build(() => label, remove);

    public static Border Build(Func<string> label, Action remove)
    {
        var foreground = (Brush)Application.Current.Resources["SecondaryForegroundBrush"];
        // Constrain only the label. The remove action must remain reachable even for a long translated value.
        var content = new Grid { ColumnSpacing = 4, VerticalAlignment = VerticalAlignment.Center };
        content.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        content.Children.Add(new TextBlock
        {
            FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium, LineHeight = 16,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Foreground = foreground, VerticalAlignment = VerticalAlignment.Center,
        });
        var path = WebUiIcon.CreatePath("M18 6 6 18 M6 6l12 12");
        path.StrokeLineJoin = PenLineJoin.Miter;
        path.Stroke = foreground;
        var canvas = new Canvas { Width = 24, Height = 24, Children = { path } };
        var icon = new Viewbox { Width = 12, Height = 12, Child = canvas };
        var button = new Button
        {
            Width = 16, Height = 16, MinWidth = 0, MinHeight = 0, Padding = new Thickness(2),
            Margin = new Thickness(2, 0, 0, 0), CornerRadius = new CornerRadius(8),
            Content = icon, BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(button, 1);
        content.Children.Add(button);
        var badge = new Border
        {
            Child = content, Background = (Brush)Application.Current.Resources["SecondaryBackgroundBrush"],
            Padding = new Thickness(8, 2, 4, 2), CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(2d / 3), BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            UseLayoutRounding = false, VerticalAlignment = VerticalAlignment.Center,
        };
        MediaItemCardActions.BindText(badge, "Label", element =>
        {
            var value = label();
            ((TextBlock)content.Children[0]).Text = value;
            element.Tag = value;
            AutomationProperties.SetName(button, SiloPlayer.Core.Localization.AppStrings.Get(
                "web.catalog.filters.removeBadge", new Dictionary<string, object?> { ["filter"] = value }));
        });
        button.Click += (_, _) => remove();
        button.PointerEntered += (_, _) => button.Background = (Brush)Application.Current.Resources["MutedBrush"];
        button.PointerExited += (_, _) => button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        return badge;
    }
}
