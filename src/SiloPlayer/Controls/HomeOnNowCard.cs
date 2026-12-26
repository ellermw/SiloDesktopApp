using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.HomeOnNow;
using SiloPlayer.Helpers;
using Windows.Foundation;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace SiloPlayer.Controls;

/// <summary>What a card needs from the row it stands in.</summary>
internal interface IHomeOnNowCardOwner
{
    DateTimeOffset Now { get; }
    TimeZoneInfo Zone { get; }
    bool IsUnplayable(HomeOnNowChannel channel);
    void Watch(HomeOnNowItem item);
    void ToggleFavorite(HomeOnNowItem item);
}

/// <summary>
/// One channel as a card, the official On Now card without its Details button: the picture, which tunes, then the
/// channel, what it shows and what follows. Its size is fixed, so nothing moves when it is filled or read again.
/// </summary>
internal sealed class HomeOnNowCard : Grid
{
    /// <summary>Below the picture: the channel, a title of up to two lines, the episode or facts, and what is next.</summary>
    internal const double TextHeight = 127;
    private const string StarIcon = "M11.525 2.295a.53.53 0 0 1 .95 0l2.31 4.679a2.123 2.123 0 0 0 1.595 1.16l5.166.756a.53.53 0 0 1 .294.904l-3.736 3.638a2.123 2.123 0 0 0-.611 1.878l.882 5.14a.53.53 0 0 1-.771.56l-4.618-2.428a2.122 2.122 0 0 0-1.973 0L6.396 21.01a.53.53 0 0 1-.77-.56l.881-5.139a2.122 2.122 0 0 0-.611-1.879L2.16 9.795a.53.53 0 0 1 .294-.906l5.165-.755a2.122 2.122 0 0 0 1.597-1.16z";
    private const string PlayIcon = "M6 3l14 9-14 9z";
    private const string CircleOffIcon = "M2 2l20 20 M8.35 2.69A10 10 0 0 1 21.3 15.65 M19.08 19.08A10 10 0 1 1 4.92 4.92";

    private readonly IHomeOnNowCardOwner _owner;
    private readonly Border _art = new() { CornerRadius = new CornerRadius(12) };
    private readonly Grid _artLayers = new();
    private readonly Grid _pictureLayers = new();
    private readonly Grid _plate = new();
    private readonly Border _wash = new();
    private readonly Border _glow = new();
    private readonly Image _thumbhash = new() { Stretch = Stretch.UniformToFill };
    private readonly Grid _offAir = new();
    private readonly Path _stripes = new() { StrokeThickness = 1, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly HomeOnNowBadge _large = new();
    private readonly Grid _wrapper = new();
    private readonly Image _image = new();
    private readonly HomeOnNowPicture _picture;
    private readonly Button _watch = new();
    private readonly Border _chip = ChipBorder();
    private readonly TextBlock _chipText = Text(12, FontWeights.Bold);
    private readonly Button _star = new();
    private readonly Path _starPath = WebUiIcon.CreatePath(StarIcon);
    private readonly Grid _progress = new() { Height = 4, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Border _progressFill = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Border _play = new() { Width = 36, Height = 36, CornerRadius = new CornerRadius(18), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 10, 14), IsHitTestVisible = false };
    private readonly Path _playPath = WebUiIcon.CreatePath(PlayIcon);
    private readonly StackPanel _text = new() { Margin = new Thickness(2, 10, 2, 0) };
    private readonly HomeOnNowBadge _tile = new() { Width = 24, Height = 24 };
    private readonly TextBlock _number = Text(13, FontWeights.Bold);
    private readonly TextBlock _channel = Text(13, FontWeights.SemiBold);
    private readonly RichTextBlock _title = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, LineHeight = 22, MaxLines = 2, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, IsTextSelectionEnabled = false, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _second = Text(13, FontWeights.Normal);
    private readonly TextBlock _next = Text(13, FontWeights.Normal);
    private HomeOnNowItem? _item;
    private double _width;

    internal HomeOnNowCard(IHomeOnNowCardOwner owner)
    {
        _owner = owner;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition());

        _plate.Children.Add(_wash);
        _plate.Children.Add(_glow);
        _plate.Children.Add(_large);
        _wrapper.Children.Add(_image);
        _picture = new HomeOnNowPicture(_image, new ArtworkReveal(_wrapper, _image, _plate), 640);
        BuildOffAir();
        _pictureLayers.Children.Add(_plate);
        _pictureLayers.Children.Add(_thumbhash);
        _pictureLayers.Children.Add(_wrapper);
        _pictureLayers.Children.Add(_offAir);
        _watch.Padding = new Thickness(0);
        _watch.BorderThickness = new Thickness(0);
        _watch.MinWidth = _watch.MinHeight = 0;
        _watch.CornerRadius = new CornerRadius(12);
        _watch.HorizontalAlignment = HorizontalAlignment.Stretch;
        _watch.VerticalAlignment = VerticalAlignment.Stretch;
        Flat(_watch, Fill(0, 0));
        _watch.Click += (_, _) => { if (_item != null) _owner.Watch(_item); };
        _watch.PointerEntered += (_, _) => PaintPlay(true);
        _watch.PointerExited += (_, _) => PaintPlay(false);
        _watch.GotFocus += (_, _) => PaintPlay(_watch.FocusState == FocusState.Keyboard);
        _watch.LostFocus += (_, _) => PaintPlay(false);
        // As the WebUI does it: the picture, and over it the link that tunes. The button draws nothing of its own.
        _artLayers.Children.Add(_pictureLayers);
        _artLayers.Children.Add(_watch);

        _play.Child = Icon(_playPath, 16);
        PaintPlay(false);
        _artLayers.Children.Add(_play);

        _chip.Child = _chipText;
        _chipText.Foreground = Fill(0xffffff);
        _chip.HorizontalAlignment = HorizontalAlignment.Left;
        _chip.VerticalAlignment = VerticalAlignment.Top;
        _chip.Margin = new Thickness(10, 10, 50, 0);
        _artLayers.Children.Add(_chip);

        _star.Width = _star.Height = 32;
        _star.MinWidth = _star.MinHeight = 0;
        _star.Padding = new Thickness(0);
        _star.BorderThickness = new Thickness(0);
        _star.CornerRadius = new CornerRadius(16);
        _star.HorizontalAlignment = HorizontalAlignment.Right;
        _star.VerticalAlignment = VerticalAlignment.Top;
        _star.Margin = new Thickness(0, 10, 10, 0);
        Flat(_star, Fill(0, 0xb3), Fill(0, 0xd9));
        _star.Content = Icon(_starPath, 16);
        _star.Click += (_, _) => { if (_item != null) _owner.ToggleFavorite(_item); };
        _artLayers.Children.Add(_star);

        _progress.Children.Add(new Border { Background = Fill(0, 0x8c) });
        _progress.Children.Add(_progressFill);
        _progress.IsHitTestVisible = false;
        _artLayers.Children.Add(_progress);
        _art.Child = _artLayers;
        Children.Add(_art);

        var line = new Grid { Height = 24, ColumnSpacing = 8 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition());
        line.Children.Add(_tile);
        _number.FlowDirection = FlowDirection.LeftToRight;
        _number.VerticalAlignment = _channel.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_number, 1);
        Grid.SetColumn(_channel, 2);
        line.Children.Add(_number);
        line.Children.Add(_channel);
        _text.Children.Add(line);
        _text.Children.Add(_title);
        _second.Margin = new Thickness(0, 2, 0, 0);
        _next.Margin = new Thickness(0, 4, 0, 0);
        _text.Children.Add(_second);
        _text.Children.Add(_next);
        Grid.SetRow(_text, 1);
        Children.Add(_text);

        foreach (var text in new[] { _number, _channel, _second, _next })
            text.TextReadingOrder = TextReadingOrder.DetectFromContent;
        _title.TextReadingOrder = TextReadingOrder.DetectFromContent;
        _number.Foreground = _channel.Foreground = Theme("PrimaryTextBrush");
        _second.Foreground = _next.Foreground = Theme("SecondaryForegroundBrush");
    }

    internal HomeOnNowItem? Item => _item;

    internal void SetWidth(double width, double textHeight)
    {
        var picture = Math.Round(width * 9 / 16);
        if (_width == width && Height == picture + textHeight) return;
        _width = width;
        Width = width;
        Height = picture + textHeight;
        _art.Width = width;
        _art.Height = picture;
        _stripes.Data = Stripes(width, picture);
        var tile = Math.Min(112, width * .46);
        _large.Width = _large.Height = tile;
        if (_item != null) Bind(_item);
    }

    /// <summary>Fills or refreshes the card. The same pictures stay as they are.</summary>
    internal void Bind(HomeOnNowItem item)
    {
        if (_item?.Channel.Id != item.Channel.Id)
        {
            _picture.Clear();
            _large.Reset();
            _tile.Reset();
        }
        _item = item;
        var channel = item.Channel;
        var card = HomeOnNowCardText.Describe(item, _owner.Now);
        var unplayable = _owner.IsUnplayable(channel);
        var look = HomeOnNowChannelLook.Color(channel.Color);
        var name = string.IsNullOrEmpty(channel.Number) ? channel.Name : channel.Number + " " + channel.Name;

        BindPicture(item, card, look);
        _pictureLayers.Opacity = unplayable ? .4 : 1;
        _play.Visibility = card.Plays && !unplayable ? Visibility.Visible : Visibility.Collapsed;
        var chip = unplayable ? HomeOnNowText.T("web.tv.live.unplayable", "Can\u2019t be played")
            : card.Plays ? card.Left : HomeOnNowText.T("web.tv.onNow.offAir", "Off air");
        _chipText.Text = chip ?? "";
        _chip.Visibility = string.IsNullOrEmpty(chip) ? Visibility.Collapsed : Visibility.Visible;

        _progress.Visibility = !card.Plays || card.Unlisted || card.Ended ? Visibility.Collapsed : Visibility.Visible;
        _progressFill.Width = Math.Max(1, _width * card.Progress);
        _progressFill.Background = look is { } colored ? Fill(colored.Accent) : Theme("AccentBrush");

        var favorite = HomeOnNowText.T(channel.Favorite ? "web.tv.channel.removeFavorite" : "web.tv.channel.addFavorite",
            channel.Favorite ? $"Remove {name} from favorites" : $"Add {name} to favorites", ("channel", name));
        AutomationProperties.SetName(_star, favorite);
        ToolTipService.SetToolTip(_star, favorite);
        var amber = Theme("WarningLabelBrush");
        _starPath.Stroke = channel.Favorite ? amber : Fill(0xffffff);
        _starPath.Fill = channel.Favorite ? amber : null;

        var watch = HomeOnNowText.T("web.tv.channel.watch", $"Watch {name}", ("channel", name));
        if (unplayable) watch += " \u00b7 " + HomeOnNowText.T("web.tv.live.unplayable", "Can\u2019t be played");
        AutomationProperties.SetName(_watch, watch);
        ToolTipService.SetToolTip(_watch, !card.Plays && item.Reason == "no_program" && channel.Mode != "live"
            ? HomeOnNowText.T("web.tv.player.nothingPlaying.body", "This channel has nothing scheduled. It starts by itself when something comes on.")
            : null);

        _tile.Show(channel, look);
        _number.Text = channel.Number ?? "";
        _number.Visibility = string.IsNullOrEmpty(channel.Number) ? Visibility.Collapsed : Visibility.Visible;
        _channel.Text = channel.Name;
        Title(card, unplayable);
        _second.Text = card.SecondLine;
        _second.Visibility = card.SecondLine.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Next(card);
        AutomationProperties.SetName(this, card.Heading);
    }

    private void BindPicture(HomeOnNowItem item, HomeOnNowCardText card, (uint Tile, uint Accent)? look)
    {
        var channel = item.Channel;
        _offAir.Visibility = card.Plays ? Visibility.Collapsed : Visibility.Visible;
        _wrapper.Visibility = card.Plays ? Visibility.Visible : Visibility.Collapsed;
        if (!card.Plays)
        {
            _picture.Clear();
            _thumbhash.Source = null;
            _plate.Visibility = Visibility.Collapsed;
            return;
        }
        var summary = item.Now?.Summary;
        var image = card.Unlisted ? null : item.Now?.Program.ImageUrl;
        var backdrop = First(summary?.BackdropUrl, string.IsNullOrEmpty(summary?.PosterUrl) ? image : null);
        var source = HomeOnNowPicture.Resolve(First(backdrop, summary?.PosterUrl), 640);
        _image.Stretch = backdrop != null ? Stretch.UniformToFill : Stretch.Uniform;
        _image.Margin = backdrop != null ? new Thickness(0) : new Thickness(0, 8, 0, 8);
        Wash(channel, look);
        _picture.Show(source, "backdrop");
        // Under the picture until it is there; the reveal takes it away once the picture covers it.
        if (!_picture.HasPicture) _plate.Visibility = Visibility.Visible;
        _ = BlurAsync(backdrop != null ? summary?.BackdropThumbhash : summary?.PosterThumbhash, channel.Id);
    }

    private static string? First(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    // The blurred stand-in the server sends with library artwork, over the channel's plate until the picture is there.
    private async Task BlurAsync(string? hash, string channelId)
    {
        if (string.IsNullOrEmpty(hash)) { _thumbhash.Source = null; return; }
        var picture = await ThumbhashBitmaps.GetAsync(hash, false);
        if (_item?.Channel.Id == channelId) _thumbhash.Source = picture;
    }

    // Washed in the channel's colour, else its logo's, else one of the theme's by its name, under its logo or initials.
    private void Wash(HomeOnNowChannel channel, (uint Tile, uint Accent)? look)
    {
        var logo = HomeOnNowPicture.Resolve(channel.LogoUrl, 128);
        uint? wash = look?.Tile;
        if (wash == null && logo is { } known) wash = HomeOnNowPicture.KnownPalette(known.Identity)?.Color;
        if (wash == null && logo == null) wash = HomeOnNowChannelLook.Color(HomeOnNowChannelLook.PlaceholderColor(channel.Name))?.Tile;
        PaintWash(wash);
        _large.Visibility = Visibility.Visible;
        if (logo != null)
            _large.Show(channel, look, palette => { if (look == null && _item?.Channel.Id == channel.Id) PaintWash(palette.Color); });
        else
            _large.ShowInitials(channel, _width);
    }

    private void PaintWash(uint? color)
    {
        var card = ((SolidColorBrush)Theme("CardBackgroundBrush")).Color;
        var under = (uint)(card.R << 16 | card.G << 8 | card.B);
        var tone = color ?? Value(((SolidColorBrush)Theme("SecondaryTextBrush")).Color);
        _wash.Background = Fill(HomeOnNowChannelLook.Mix(tone, under, .22));
        _glow.Background = Glow(tone);
    }

    [ThreadStatic] private static Dictionary<uint, RadialGradientBrush>? t_glows;

    private static RadialGradientBrush Glow(uint tone)
    {
        var glows = t_glows ??= [];
        if (glows.TryGetValue(tone, out var glow)) return glow;
        // A logo's own colour can be any one: keep the set small.
        if (glows.Count >= 128) glows.Clear();
        glow = new RadialGradientBrush { Center = new Point(.5, 0), GradientOrigin = new Point(.5, 0), RadiusX = 1.2, RadiusY = .9 };
        glow.GradientStops.Add(new GradientStop { Color = Rgb(tone, 0x8c), Offset = 0 });
        glow.GradientStops.Add(new GradientStop { Color = Rgb(tone, 0), Offset = .7 });
        return glows[tone] = glow;
    }

    private static uint Value(Windows.UI.Color color) => (uint)(color.R << 16 | color.G << 8 | color.B);

    private void BuildOffAir()
    {
        _offAir.Background = Theme("SurfaceBrush");
        _stripes.Stroke = Theme("BorderBrush");
        _offAir.Children.Add(_stripes);
        var path = WebUiIcon.CreatePath(CircleOffIcon);
        path.Stroke = Theme("SecondaryTextBrush");
        _offAir.Children.Add(Icon(path, 28));
    }

    // The off-air plate's stripes: one pixel in every ten, at 45 degrees (official repeating-linear-gradient). Drawn as
    // lines: a repeating gradient brush here faded the controls of the cards beside it.
    private static GeometryGroup Stripes(double width, double height)
    {
        var lines = new GeometryGroup();
        var step = 10 * Math.Sqrt(2);
        for (var across = step; across < width + height; across += step)
        {
            double from = Math.Max(0, across - height), to = Math.Min(width, across);
            lines.Children.Add(new LineGeometry { StartPoint = new Point(from, across - from), EndPoint = new Point(to, across - to) });
        }
        return lines;
    }

    private void Title(HomeOnNowCardText card, bool unplayable)
    {
        _title.Blocks.Clear();
        var paragraph = new Paragraph();
        paragraph.Inlines.Add(new Run { Text = card.Heading });
        _title.Foreground = Theme(card.Unlisted || unplayable ? "SecondaryTextBrush" : "PrimaryTextBrush");
        _title.FontSize = card.Unlisted ? 14 : 16;
        _title.FontWeight = card.Unlisted ? FontWeights.Medium : FontWeights.SemiBold;
        if (card.Badge is { } badge)
        {
            var live = badge == "live";
            var label = Theme(live ? "ErrorLabelBrush" : "InfoLabelBrush");
            var color = ((SolidColorBrush)label).Color;
            paragraph.Inlines.Add(new Run { Text = " " });
            paragraph.Inlines.Add(new InlineUIContainer
            {
                Child = new Border
                {
                    CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), Padding = new Thickness(4, 0, 4, 0), Height = 16,
                    Margin = new Thickness(2, 0, 0, -2),
                    BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x4d, color.R, color.G, color.B)),
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x1a, color.R, color.G, color.B)),
                    Child = new TextBlock
                    {
                        Text = (badge switch
                        {
                            "live" => HomeOnNowText.T("web.tv.detail.live", "Live"),
                            "premiere" => HomeOnNowText.T("web.tv.detail.premiere", "Premiere"),
                            _ => HomeOnNowText.T("web.tv.onNow.new", "New"),
                        }).ToUpper(CultureInfo.CurrentCulture),
                        FontSize = 10, LineHeight = 14, FontWeight = FontWeights.Bold, Foreground = label,
                    },
                },
            });
        }
        _title.Blocks.Add(paragraph);
        ToolTipService.SetToolTip(_title, card.Heading);
    }

    private void Next(HomeOnNowCardText card)
    {
        _next.Visibility = card.Unlisted ? Visibility.Collapsed : Visibility.Visible;
        _next.Inlines.Clear();
        if (card.Unlisted) return;
        if (card.NextAt is not { } at || card.NextHeading is not { } heading)
        {
            _next.Inlines.Add(new Run { Text = HomeOnNowText.T("web.tv.onNow.nothingNext", "Nothing scheduled next") });
            return;
        }
        _next.Inlines.Add(new Run { Text = HomeOnNowText.T("web.tv.onNow.upNext", "Up next") + "  " });
        _next.Inlines.Add(new Run { Text = Time(at, _owner.Zone) + "  " });
        _next.Inlines.Add(new Run { Text = heading, FontWeight = FontWeights.SemiBold, Foreground = Theme("PrimaryTextBrush") });
    }

    /// <summary>A clock time in the Live TV zone, in the viewer's 12 or 24 hour choice.</summary>
    internal static string Time(DateTimeOffset value, TimeZoneInfo zone)
    {
        var there = TimeZoneInfo.ConvertTime(value, zone);
        return App.Services.GetService<SettingsService>()?.Load().UiTimeFormat switch
        {
            "12h" => there.ToString("h:mm tt", CultureInfo.InvariantCulture),
            "24h" => there.ToString("HH:mm", CultureInfo.InvariantCulture),
            _ => there.ToString("t", AppStrings.FormatCulture),
        };
    }

    private void PaintPlay(bool over)
    {
        _play.Background = over ? Fill(0xffffff) : Fill(0, 0x99);
        _playPath.Stroke = _playPath.Fill = over ? Fill(0) : Fill(0xffffff);
    }

    private static Border ChipBorder() => RoundedBadge.Apply(new Border { Background = Fill(0, 0xb3), Padding = new Thickness(10, 4, 10, 5), IsHitTestVisible = false }, 9999);

    private static TextBlock Text(double size, Windows.UI.Text.FontWeight weight)
        => new() { FontSize = size, FontWeight = weight, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };

    internal static Viewbox Icon(Path path, double size)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Child = canvas, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    }

    private static void Flat(Button button, Brush fill, Brush? over = null)
    {
        button.Background = fill;
        button.Resources["ButtonBackground"] = fill;
        button.Resources["ButtonBackgroundPointerOver"] = over ?? fill;
        button.Resources["ButtonBackgroundPressed"] = over ?? fill;
    }

    private static Windows.UI.Color Rgb(uint value, byte alpha = 255)
        => Windows.UI.Color.FromArgb(alpha, (byte)(value >> 16), (byte)(value >> 8), (byte)value);

    [ThreadStatic] private static Dictionary<(uint, byte), SolidColorBrush>? t_brushes;

    /// <summary>One brush per colour, never one per card.</summary>
    internal static SolidColorBrush Fill(uint value, byte alpha = 255)
    {
        var brushes = t_brushes ??= [];
        if (!brushes.TryGetValue((value, alpha), out var brush)) brushes[(value, alpha)] = brush = new SolidColorBrush(Rgb(value, alpha));
        return brush;
    }

    internal static Brush Theme(string key) => (Brush)Application.Current.Resources[key];
}

/// <summary>
/// The tile a channel is known by: its logo, or a monogram of its name, on the channel's colour. The monogram holds the
/// tile until the logo has loaded, so a late logo moves nothing.
/// </summary>
internal sealed class HomeOnNowBadge : Grid
{
    private readonly Border _fill = new() { BorderThickness = new Thickness(1) };
    private readonly TextBlock _monogram = new() { FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsTextScaleFactorEnabled = false };
    private readonly Grid _wrapper = new();
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly HomeOnNowPicture _picture;
    private (uint Tile, uint Accent)? _look;
    private string? _tone;
    private Action<HomeOnNowLogoPalette>? _loaded;

    internal HomeOnNowBadge()
    {
        _wrapper.Children.Add(_image);
        _picture = new HomeOnNowPicture(_image, new ArtworkReveal(_wrapper, _image, _monogram), 128);
        Children.Add(_fill);
        Children.Add(_monogram);
        Children.Add(_wrapper);
        SizeChanged += (_, args) => Resize(args.NewSize.Width);
    }

    private void Resize(double side)
    {
        if (side <= 0) return;
        _fill.CornerRadius = new CornerRadius(Math.Round(side * .22));
        _monogram.FontSize = Math.Round(side * .36);
        _image.Margin = new Thickness(Math.Round(side * .12));
    }

    internal void Reset()
    {
        _picture.Clear();
        _tone = null;
    }

    internal void Show(HomeOnNowChannel channel, (uint Tile, uint Accent)? look, Action<HomeOnNowLogoPalette>? loaded = null)
    {
        _look = look;
        _loaded = loaded;
        _monogram.Text = HomeOnNowChannelLook.Monogram(channel.Name);
        var source = HomeOnNowPicture.Resolve(channel.LogoUrl, 128);
        var known = source is { } logo ? HomeOnNowPicture.KnownPalette(logo.Identity) : null;
        _tone = channel.LogoTone ?? known?.Tone;
        var edge = look != null && HomeOnNowChannelLook.HasEdge(channel.Color);
        Resize(ActualWidth);
        _picture.Show(source, "logo", palette =>
        {
            _tone ??= palette.Tone;
            Paint(edge);
            _loaded?.Invoke(palette);
        });
        if (!_picture.HasPicture) _monogram.Visibility = Visibility.Visible;
        Paint(edge);
    }

    /// <summary>A large tile without a logo: the initials stand on the wash itself.</summary>
    internal void ShowInitials(HomeOnNowChannel channel, double cardWidth)
    {
        Reset();
        _fill.Background = null;
        _fill.BorderBrush = null;
        _monogram.Visibility = Visibility.Visible;
        _monogram.Opacity = 1;
        _monogram.Text = HomeOnNowChannelLook.Monogram(channel.Name);
        _monogram.FontSize = Math.Clamp(cardWidth * .22, 16, 56);
        _monogram.Foreground = HomeOnNowCard.Theme("PrimaryTextBrush");
    }

    // A logo with no colour behind it gets the plate that suits its art: light under dark art, dark under light.
    private void Paint(bool edge)
    {
        var plate = _look == null && _picture.HasPicture ? _tone : null;
        _fill.Background = _look is { } color ? HomeOnNowCard.Fill(color.Tile)
            : plate == "dark" ? HomeOnNowCard.Fill(0xf4f4f5)
            : plate == "light" ? HomeOnNowCard.Fill(0x27272a)
            : HomeOnNowCard.Theme("SecondaryBackgroundBrush");
        _fill.BorderBrush = _look is { } edged ? edge ? HomeOnNowCard.Fill(edged.Accent, 0xa6) : null : HomeOnNowCard.Theme("BorderBrush");
        _monogram.Foreground = _look == null ? HomeOnNowCard.Theme("SecondaryForegroundBrush") : HomeOnNowCard.Fill(0xffffff);
    }
}
