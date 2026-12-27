using System.ComponentModel;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Converters;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Controls;

/// <summary>
/// One "Pick what you love" card: the poster with a heart, the title, and "Movie · 2001". The whole card is the
/// button. A pick draws a red ring around the poster and fills the heart.
/// </summary>
public sealed class TasteSeedCard : Button
{
    // Tailwind red-500 (the filled heart) and red-400 (the picked ring).
    internal static readonly Windows.UI.Color PickedFill = Windows.UI.Color.FromArgb(255, 251, 44, 54);
    internal static readonly Windows.UI.Color PickedRing = Windows.UI.Color.FromArgb(255, 255, 100, 103);
    private static readonly Windows.UI.Color HeartRest = Windows.UI.Color.FromArgb(140, 0, 0, 0);
    private static readonly Windows.UI.Color HeartHover = Windows.UI.Color.FromArgb(191, 0, 0, 0);
    private static readonly UrlToImageSourceConverter Artwork = new();

    private readonly Grid _poster = new();
    private readonly Grid _art = new();
    private readonly DefaultArtwork _fallback = new();
    private readonly Grid _revealed = new();
    private readonly Image _image = new() { Stretch = Stretch.UniformToFill, FlowDirection = FlowDirection.LeftToRight };
    private readonly ArtworkReveal _reveal;
    private readonly Border _heart = new() { Width = 28, Height = 28, CornerRadius = new(14), Margin = new(0, 8, 8, 0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
    private readonly SolidColorBrush _heartBrush = new(HeartRest);
    private readonly Border _ring = new() { Margin = new(-4), BorderThickness = new(2), CornerRadius = new(16), BorderBrush = new SolidColorBrush(PickedRing), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly TextBlock _title = new() { FontWeight = FontWeights.SemiBold, CharacterSpacing = -25, TextTrimming = TextTrimming.CharacterEllipsis, TextReadingOrder = TextReadingOrder.DetectFromContent, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Margin = new(0, 8, 0, 0) };
    private readonly TextBlock _meta = new() { FontSize = 11, FontWeight = FontWeights.Medium, LineHeight = 16, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 2, 0, 0) };
    private TasteSeedItemViewModel? _card;
    private bool _hovered;
    private bool _pressed;
    private bool? _filled;
    private bool? _locked;

    /// <summary>The height under the poster: the title and the meta line.</summary>
    public static double CaptionHeight(bool narrow) => 8 + (narrow ? 16 : 20) + 2 + 16;

    public TasteSeedCard()
    {
        _reveal = new ArtworkReveal(_revealed, _image, _fallback);
        _image.ImageOpened += (_, _) => _reveal.Opened();
        _image.ImageFailed += (_, _) => Missing();
        _art.Background = (Brush)Application.Current.Resources["SurfaceBrush"];
        _revealed.Children.Add(_image);
        _heart.Background = _heartBrush;
        _art.Children.Add(_fallback);
        _art.Children.Add(_revealed);
        _art.Children.Add(_heart);
        _poster.Children.Add(_art);
        _poster.Children.Add(_ring);
        _meta.Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"];
        Content = new StackPanel { Children = { _poster, _title, _meta } };
        _art.SizeChanged += (_, args) => RoundCorners(_art, args.NewSize.Width, args.NewSize.Height, 12);
        SizeChanged += (_, args) => CenterPoint = new Vector3((float)args.NewSize.Width / 2, (float)args.NewSize.Height / 2, 0);
    }

    /// <summary>Rounds a picture's corners in the compositor.</summary>
    internal static void RoundCorners(UIElement element, double width, double height, float radius)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var geometry = visual.Compositor.CreateRoundedRectangleGeometry();
        geometry.Size = new Vector2((float)width, (float)height);
        geometry.CornerRadius = new Vector2(radius);
        visual.Clip = visual.Compositor.CreateGeometricClip(geometry);
    }

    public TasteSeedItemViewModel? Card => _card;

    public void Bind(TasteSeedItemViewModel card, double width, bool narrow)
    {
        var changed = !ReferenceEquals(_card, card);
        if (changed)
        {
            Unbind();
            _card = card;
            card.PropertyChanged += CardChanged;
        }
        Resize(width, narrow);
        _title.Text = card.Title;
        _meta.Text = card.Meta;
        if (changed) ShowArtwork(card, width);
        Refresh();
    }

    public void Unbind()
    {
        if (_card != null) _card.PropertyChanged -= CardChanged;
        _card = null;
        _hovered = _pressed = false;
        _reveal.Hide();
        _image.Source = null;
        Move();
    }

    public void Resize(double width, bool narrow)
    {
        Width = width;
        Height = width * 1.5 + CaptionHeight(narrow);
        _poster.Width = width;
        _poster.Height = width * 1.5;
        _title.FontSize = narrow ? 12 : 14;
        _title.LineHeight = narrow ? 16 : 20;
    }

    private void CardChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_card == null) return;
        if (args.PropertyName == nameof(TasteSeedItemViewModel.Meta)) _meta.Text = _card.Meta;
        Refresh();
    }

    private void Refresh()
    {
        if (_card == null) return;
        IsEnabled = _card.IsEnabled;
        AutomationProperties.SetName(this, _card.AccessibleName);
        AutomationProperties.SetHelpText(this, _card.Meta);
        _ring.Visibility = _card.IsSelected ? Visibility.Visible : Visibility.Collapsed;
        _heartBrush.Color = _card.IsSelected ? PickedFill : _hovered ? HeartHover : HeartRest;
        if (_filled == _card.IsSelected && _locked == _card.IsLocked) return;
        _filled = _card.IsSelected;
        _locked = _card.IsLocked;
        var white = new SolidColorBrush(Colors.White);
        var icon = _card.IsLocked ? WebUiIcon.Create("lock", 16, white) : WebUiIcon.Create("heart", _card.IsSelected ? 17.6 : 16, white);
        if (!_card.IsLocked && _card.IsSelected && icon.Child is Canvas canvas)
            foreach (var path in canvas.Children.OfType<Microsoft.UI.Xaml.Shapes.Path>()) path.Fill = white;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        _heart.Child = icon;
    }

    private async void ShowArtwork(TasteSeedItemViewModel card, double width)
    {
        _reveal.Hide();
        _image.Source = null;
        _fallback.Reset(card.Item.Type, card.Item.PosterThumbhash);
        _fallback.Visibility = Visibility.Visible;
        if (string.IsNullOrWhiteSpace(card.Item.PosterUrl)) return;
        if (!_fallback.ShowLoadingThumbhash()) _fallback.Visibility = Visibility.Collapsed;
        _reveal.Begin();
        var source = Artwork.Convert(card.Item.PosterUrl, typeof(ImageSource), Math.Ceiling(width), "") as ImageSource;
        _image.Source = source;
        if (source == null) { Missing(); return; }
        var outcome = UrlToImageSourceConverter.GetLoadOutcome(source);
        if (outcome == null)
        {
            // A bitmap the converter kept from an earlier card can come back without its outcome: go by the bitmap itself.
            _reveal.Reveal(decoded: source is BitmapImage { PixelWidth: > 0 });
            return;
        }
        // A bitmap that is already decoded shows with the card; one that has to load fades in over its blur.
        if (outcome.IsCompletedSuccessfully && outcome.Result) { _reveal.Reveal(decoded: true); return; }
        var loaded = await outcome;
        if (!ReferenceEquals(source, _image.Source)) return;
        if (!loaded) { Missing(); return; }
        _reveal.Opened();
        _reveal.Reveal();
    }

    private void Missing()
    {
        _image.Source = null;
        _fallback.Visibility = Visibility.Visible;
        _ = _fallback.ShowThumbhashAsync();
    }

    // The WebUI lifts a hovered card 2px and presses it to 97%, only where motion is wanted.
    private void Move()
    {
        var motion = ArtworkReveal.AnimationsEnabled;
        if (motion && TranslationTransition == null)
        {
            TranslationTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(150) };
            ScaleTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(150) };
        }
        Translation = new Vector3(0, motion && _hovered ? -2 : 0, 0);
        var scale = motion && _pressed ? .97f : 1f;
        Scale = new Vector3(scale, scale, 1);
    }

    protected override void OnPointerEntered(PointerRoutedEventArgs e)
    {
        base.OnPointerEntered(e);
        _hovered = IsEnabled;
        Move();
        Refresh();
    }

    protected override void OnPointerExited(PointerRoutedEventArgs e)
    {
        base.OnPointerExited(e);
        _hovered = _pressed = false;
        Move();
        Refresh();
    }

    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        base.OnPointerPressed(e);
        _pressed = IsEnabled;
        Move();
    }

    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        base.OnPointerReleased(e);
        _pressed = false;
        Move();
    }

    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _pressed = false;
        Move();
    }
}
