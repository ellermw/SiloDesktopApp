using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;

namespace SiloPlayer.Controls;

/// <summary>
/// One card of a Home row that has not loaded: the artwork in the row's shape and a caption as high as the caption
/// of the card that replaces it, so the rows below do not move (official #6555). It pulses as one block.
/// </summary>
public sealed class SectionSkeletonCard : SkeletonBox
{
    private readonly StackPanel _stack = new();
    private readonly Border _artwork = Block(12);
    private SectionRowShape _shape = SectionRowShape.For("recently_added", null);
    private double _width;

    public SectionSkeletonCard() : base(filled: false)
    {
        VerticalAlignment = VerticalAlignment.Top;
        Children.Add(_stack);
        SetShape(_shape, 185);
    }

    /// <summary>The audiobook square card's fixed width (<see cref="AudiobookSquareCard"/>).</summary>
    public const double AudiobookSquareWidth = 184;

    /// <summary>The audiobook square card's fixed height.</summary>
    private const double AudiobookSquareHeight = 232;

    public SectionRowShape Shape => _shape;

    /// <summary>The height the artwork takes, without the caption.</summary>
    public double ArtworkHeight => _artwork.Height;

    // Count the full row before gutters, so even a partially visible last card has a placeholder.
    internal static int CountForWidth(double rowWidth, double cardWidth, double spacing)
        => Math.Max(1, (int)Math.Ceiling(rowWidth / (cardWidth + spacing)));

    public void SetShape(SectionRowShape shape, double width)
    {
        width = Math.Max(96, width);
        if (shape == _shape && Math.Abs(width - _width) < 0.1) return;
        _shape = shape;
        _width = width;
        Width = width;
        _artwork.Height = shape.ArtworkHeight(width);
        _stack.Children.Clear();
        _stack.Children.Add(_artwork);
        _stack.Children.Add(Caption(shape, width));
        // The audiobook card is one fixed box.
        if (shape.Card == SectionRowCard.AudiobookSquare) Height = AudiobookSquareHeight;
        else ClearValue(HeightProperty);
    }

    private static FrameworkElement Caption(SectionRowShape shape, double width)
    {
        switch (shape.Card)
        {
            case SectionRowCard.Poster:
                // PosterCard reserves one caption height whatever it holds.
                var fixedCaption = new StackPanel
                {
                    Height = App.Services.GetRequiredService<UICustomizationService>().CardCaptionHeight,
                };
                fixedCaption.Children.Add(Bar(width * .75, 14, new Thickness(4, 14, 4, 0)));
                fixedCaption.Children.Add(Bar(width * .5, 10, new Thickness(4, 10, 4, 0)));
                return fixedCaption;
            case SectionRowCard.AudiobookSquare:
                var square = new StackPanel();
                square.Children.Add(Bar(width * .75, 14, new Thickness(4, 10, 4, 0)));
                square.Children.Add(Bar(width * .5, 10, new Thickness(4, 8, 4, 0)));
                return square;
            default:
                // The progress and collection cards size their captions to their text, so the placeholder measures the
                // same lines (they grow with the Windows text size with the card's).
                // A collection card is a button, whose frame adds 2 under its title.
                var collection = shape.Card == SectionRowCard.Collection;
                var lines = new StackPanel { Margin = new Thickness(2, 10, 2, collection ? 2 : 0), Spacing = collection ? 0 : 2 };
                for (var line = 0; line < shape.CaptionLines; line++)
                    lines.Children.Add(Line(line == 0 ? 13 : 12, width * (line == 0 ? .75 : .5)));
                return lines;
        }
    }

    // An invisible text line gives the slot the height the card's own line takes; the bar sits in it.
    private static Grid Line(double fontSize, double barWidth)
    {
        var slot = new Grid();
        slot.Children.Add(new TextBlock
        {
            Text = "X",
            FontSize = fontSize,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Opacity = 0,
            IsHitTestVisible = false,
        });
        var bar = Bar(barWidth, fontSize - 3, new Thickness(0));
        bar.VerticalAlignment = VerticalAlignment.Center;
        slot.Children.Add(bar);
        return slot;
    }

    private static Border Bar(double width, double height, Thickness margin)
    {
        var bar = Block(4);
        bar.Width = Math.Max(0, width - 8);
        bar.Height = height;
        bar.Margin = margin;
        bar.HorizontalAlignment = HorizontalAlignment.Left;
        return bar;
    }

    private static Border Block(double radius) => new()
    {
        Background = (Brush)Application.Current.Resources["SurfaceRaisedBrush"],
        CornerRadius = new CornerRadius(radius),
    };
}
