using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// A program's picture in a wide box (WebUI <c>ProgramArtwork</c>): its backdrop, or its poster whole over a blur of itself, or the
/// picture its guide names. Where there is none yet the box is washed in the channel's color under its logo or initials, so it is
/// never an empty grey, and the picture fades in over that inside a box that has its size. It is decoration: the program's title
/// is always in text beside it.
/// </summary>
internal sealed class ProgramArtworkView : Grid
{
    private readonly Grid _under = new(), _wrapper = new() { Opacity = 0 };
    private readonly Image _image = new() { Opacity = 0, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly ArtworkReveal _reveal;
    private Grid? _plate;
    private Border? _flat, _glow;
    private ChannelTile? _tile;
    private TextBlock? _initials;
    private Image? _blur;
    private TvChannel? _channel;
    private string? _hash;
    // What is drawn or on its way: the picture's identity, and the address to read it at, which is signed again with every answer.
    private string _identity = "";
    private string? _url;
    private bool _wide, _served, _active = true;
    private double _width;
    private CancellationTokenSource? _load;
    private DecodedArtworkCache.Key? _key;

    internal ProgramArtworkView()
    {
        Background = LiveUi.Resource("CardBackgroundBrush");
        _wrapper.Children.Add(_image);
        Children.Add(_under);
        Children.Add(_wrapper);
        this.Decorative();
        _reveal = new(_wrapper, _image, _under);
        _image.ImageOpened += (_, _) =>
        {
            _reveal.Opened();
            if (_image.Source is BitmapImage bitmap) DecodedArtworkCache.Remember(_key, bitmap, this);
        };
        _image.ImageFailed += (_, _) => Fail();
        SizeChanged += (_, args) => Fit(args.NewSize.Width);
        Loaded += (_, _) => Start();
        Unloaded += (_, _) => { if (!IsLoaded) Stop(); };
    }

    /// <param name="width">How wide the box is drawn, which decides the size that is asked for and decoded.</param>
    internal void Show(TvProgramSummary? summary, TvProgram? program, TvChannel channel, double width)
    {
        _channel = channel;
        _width = width;
        // A guide's picture is a wide still, drawn as a backdrop is, where the library has no artwork.
        var backdrop = First(summary?.BackdropUrl, string.IsNullOrEmpty(summary?.PosterUrl) ? program?.ImageUrl : null);
        var url = LiveImages.Resolve(backdrop ?? summary?.PosterUrl);
        var hash = backdrop == null ? summary?.PosterThumbhash : backdrop == summary?.BackdropUrl ? summary?.BackdropThumbhash : null;
        var identity = url == null ? "" : TvImages.Identity(url);
        var renewed = _url != url;
        _url = url;
        if (identity != _identity)
        {
            Stop();
            _identity = identity;
            (_wide, _served) = (backdrop != null, url != null && TvImages.IsServed(url));
            _reveal.Hide();
            _image.Source = null;
            _key = null;
            _under.Show(true);
            _image.Stretch = _wide ? Stretch.UniformToFill : Stretch.Uniform;
            _image.Margin = new(0, _wide ? 0 : 8, 0, _wide ? 0 : 8);
            ShowBlur(hash);
            Start();
        }
        else if (renewed) Start();
        // The plate shows until the picture covers it.
        if (_under.Visibility == Visibility.Visible) ShowPlate();
    }

    /// <summary>Lets the picture go while the box is far from the screen, and reads it again when it is back.</summary>
    internal void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (active) Start();
        else
        {
            Stop();
            _reveal.Hide();
            _image.Source = null;
            _under.Show(true);
            ShowPlate();
        }
    }

    private static string? First(string? a, string? b) => !string.IsNullOrEmpty(a) ? a : !string.IsNullOrEmpty(b) ? b : null;

    private void Start(bool canRetry = true)
    {
        if (!_active || _load != null || _url == null || _image.Source != null || !IsLoaded) return;
        _load = new();
        _ = LoadAsync(_identity, _served ? TvImages.Program(_url, _width * (XamlRoot?.RasterizationScale ?? 1)) : _url, _load, canRetry);
    }

    private void Stop()
    {
        _load?.Cancel();
        _load = null;
    }

    private async Task LoadAsync(string identity, string url, CancellationTokenSource load, bool canRetry)
    {
        var ct = load.Token;
        var retry = false;
        _reveal.Begin();
        try
        {
            var images = App.Services.GetRequiredService<ImageService>();
            var width = (int)Math.Ceiling(_wide ? _width : _width * 9 / 16 * 2 / 3);
            var key = DecodedArtworkCache.Capture(images, App.Services.GetService<SiloApiClient>(), identity, width, false,
                target: DecodedArtworkCache.Surface.Library, scale: XamlRoot?.RasterizationScale ?? 0);
            if (DecodedArtworkCache.TryGet(key, out var cached))
            {
                _key = key;
                _image.Source = cached;
                _reveal.Reveal(decoded: true);
                return;
            }
            // A card that only passes by reads nothing.
            await Task.Delay(ArtworkViewport.IsDeferred(this) ? 300 : 25, ct);
            var found = await LiveImages.GetAsync(images, _wide ? "tv-backdrop" : "tv-poster", url, ct);
            if (found is { Path: null, Bytes: null } || !DecodedArtworkCache.IsCurrent(key)) return;
            await ArtworkViewport.EnterDecodeAsync(this, ArtworkDecodeGate.BitmapCreateLock, ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                found = await images.ReadForDecodeAsync(found, ct);
                if (found.Bytes is not { } bytes || !DecodedArtworkCache.IsCurrent(key)) return;
                var bitmap = new BitmapImage { DecodePixelWidth = width, DecodePixelType = DecodePixelType.Logical };
                try { await EpisodeSpoilerArtwork.SetSourceAsync(bitmap, bytes, ct); }
                catch (Exception error) when (!ct.IsCancellationRequested && error is not OperationCanceledException)
                {
                    images.RejectImageDecode(found);
                    retry = canRetry;
                    throw;
                }
                if (ct.IsCancellationRequested || !DecodedArtworkCache.IsCurrent(key)) return;
                _key = key;
                _image.Source = bitmap;
                _reveal.Opened();
                DecodedArtworkCache.Remember(key, bitmap, this);
                _reveal.Reveal();
            }
            finally { ArtworkDecodeGate.BitmapCreateLock.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!ct.IsCancellationRequested) Fail();
            LocalLog.AppendLine("live_images.txt", $"program_picture_failed error={error.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_load, load))
            {
                _load = null;
                if (retry) Start(canRetry: false);
            }
            load.Dispose();
        }
    }

    private void Fail()
    {
        _reveal.Hide();
        _image.Source = null;
        _under.Show(true);
        ShowPlate();
    }

    private void ShowBlur(string? hash)
    {
        _hash = string.IsNullOrEmpty(hash) ? null : hash;
        if (_blur != null) _blur.Source = null;
        if (_hash == null)
        {
            _blur?.Show(false);
            return;
        }
        if (_blur == null)
        {
            _blur = new Image { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            _under.Children.Add(_blur);
        }
        _blur.Show(true);
        if (ThumbhashBitmaps.TryGet(_hash, false, out var ready)) SetBlur(ready);
        else _ = BlurAsync(_hash);
    }

    private async Task BlurAsync(string hash)
    {
        var picture = await ThumbhashBitmaps.GetAsync(hash, false);
        if (_hash == hash) SetBlur(picture);
    }

    private void SetBlur(ImageSource? picture)
    {
        _blur!.Source = picture;
        if (picture != null) return;
        _hash = null;
        _blur.Show(false);
        if (_under.Visibility == Visibility.Visible) ShowPlate();
    }

    private void ShowPlate()
    {
        if (_channel == null) return;
        if (_hash != null)
        {
            _plate?.Show(false);
            return;
        }
        if (_plate == null)
        {
            _flat = new Border();
            _glow = new Border();
            _plate = new Grid { Children = { _flat, _glow } };
            _under.Children.Insert(0, _plate);
        }
        _plate.Show(true);
        var logo = !string.IsNullOrEmpty(_channel.LogoUrl);
        if (logo && _tile == null)
        {
            _tile = new ChannelTile(80, 17, 24) { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            _tile.PaletteKnown += Wash;
            _plate.Children.Add(_tile);
        }
        if (!logo && _initials == null)
        {
            _initials = LiveUi.Text(32, FontWeights.ExtraBold);
            _initials.TextTrimming = TextTrimming.None;
            _initials.HorizontalAlignment = HorizontalAlignment.Center;
            _initials.VerticalAlignment = VerticalAlignment.Center;
            _plate.Children.Add(_initials);
        }
        _tile?.Show(logo);
        _initials?.Show(!logo);
        if (logo) _tile!.Show(_channel);
        else _initials!.Set(ChannelMonogram.Of(_channel.Name));
        Fit(ActualWidth > 0 ? ActualWidth : _width);
        Wash();
    }

    /// <summary>The channel's color, else its logo's, else one of the theme's by its name.</summary>
    private void Wash()
    {
        if (_flat == null || _channel == null) return;
        var own = ChannelColors.Of(_channel.Color) ?? (string.IsNullOrEmpty(_channel.LogoUrl) ? ChannelColors.Placeholder(_channel.Name) : null);
        // SecondaryText, the page's own grey, until the logo says.
        var color = own?.Tile ?? 0xA4A4AEu;
        if (own == null && LiveImages.Resolve(_channel.LogoUrl) is { } url && LiveLogos.PaletteOf(TvImages.Identity(url))?.Color is (var red, var green, var blue))
            color = (uint)(red << 16 | green << 8 | blue);
        _flat.Background = LiveUi.Solid(color, 56);
        _glow!.Background = LiveUi.Glow(color);
        if (_initials != null) _initials.Foreground = LiveUi.Solid(own?.Accent ?? 0xA4A4AEu, 179);
    }

    private void Fit(double width)
    {
        if (width <= 0) return;
        if (_initials != null) _initials.FontSize = Math.Clamp(width * .22, 16, 56);
        if (_tile == null) return;
        var size = Math.Round(Math.Min(112, width * .46));
        if (_tile.Width != size) _tile.Resize(size, size * .22, Math.Max(9, size * .3));
    }
}
