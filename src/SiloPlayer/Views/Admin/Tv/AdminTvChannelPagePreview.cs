using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelPageText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// A television with a picture of the chosen shape and the channel's logo over it, as a viewer gets it (WebUI <c>OnScreenLogo</c> in
/// <c>OnScreenLogoPanel</c>). A television is 16:9 whatever it shows: the bars are part of the preview. It has its size before there is any image.
/// </summary>
internal sealed class AdminTvChannelPagePreview : Panel
{
    /// <summary>The longest side an image is decoded at: a fifth of the preview's width at twice its pixels.</summary>
    private const double Decoded = 256;

    private readonly Border _picture = new();
    private readonly Canvas _shade = new() { IsHitTestVisible = false };
    private readonly Image _logo = new() { Stretch = Stretch.Uniform };
    private readonly Layer _over;
    private readonly Func<AdminTvLogos?> _logos;
    private AdminTvOnScreenLogo _set = AdminTvScreenLogo.Unset;
    private double _aspect = AdminTvScreenLogo.Shapes[0].Aspect;
    private bool? _bright;
    private AdminTvImageFile? _file;
    private string _identity = "";
    private bool _white;
    private int _version;
    private (SoftwareBitmapSource Color, SoftwareBitmapSource White, LoadedImageSurface Shape)? _art;
    private SpriteVisual? _shadow;
    private DropShadow? _drop;
    private LoadedImageSurface? _masked;

    /// <summary>The image over the picture is drawn, or there is none to draw.</summary>
    internal bool IsDrawn { get; private set; } = true;
    internal FrameworkElement Picture => _picture;
    internal FrameworkElement Logo => _logo;

    internal AdminTvChannelPagePreview(Func<AdminTvLogos?> logos)
    {
        _logos = logos;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Black);
        // Left is left in the picture, whichever way the page is read.
        FlowDirection = FlowDirection.LeftToRight;
        AdminTvChannelsUi.Named(this, "TvChannelPagePreview");
        AdminTvChannelsUi.Named(_logo, "TvChannelPagePreviewLogo", Text.T("channels.screenLogo.preview"));
        Children.Add(_picture);
        Children.Add(_over = new(this));
        Loaded += (_, _) => Shade();
        Unloaded += (_, _) => { if (!IsLoaded) DropShade(); };
        SetPicture(false);
        Align();
    }

    internal void SetShape(double aspect)
    {
        if (_aspect == aspect) return;
        _aspect = aspect;
        InvalidateArrange();
        Place();
    }

    /// <summary>What a dark and a bright picture are drawn with (<c>slate-800, indigo-950, stone-900</c>; <c>sky-200, stone-100, amber-100</c>).</summary>
    internal void SetPicture(bool bright)
    {
        if (_bright == bright) return;
        _bright = bright;
        uint[] colors = bright ? [0xB8E6FE, 0xF5F5F4, 0xFEF3C6] : [0x1D293D, 0x1E1A4D, 0x1C1917];
        var ground = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 1) };
        for (var at = 0; at < colors.Length; at++) ground.GradientStops.Add(new() { Color = AdminTvChannelTile.ColorOf(colors[at]), Offset = at / 2d });
        _picture.Background = ground;
    }

    internal void Show(AdminTvOnScreenLogo set, AdminTvShownLogo shown)
    {
        if (_set != set)
        {
            _set = set;
            Align();
        }
        var white = set.Style == "white";
        var url = shown.Url == null ? null : App.Services.GetRequiredService<SiloApiClient>().ResolveServerUrl(shown.Url);
        var identity = url == null ? "" : Presentation.LogoIdentity(url);
        if (identity != _identity || !ReferenceEquals(shown.File, _file))
        {
            (_identity, _file) = (identity, shown.File);
            var version = ++_version;
            if (shown.IsEmpty) Clear();
            else
            {
                IsDrawn = false;
                _ = LoadAsync(identity, url, shown.File, version);
            }
        }
        if (_white == white) return;
        _white = white;
        if (_art is { } art) _logo.Source = white ? art.White : art.Color;
    }

    private void Align()
    {
        _logo.HorizontalAlignment = AdminTvScreenLogo.IsLeft(_set) ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        _logo.VerticalAlignment = AdminTvScreenLogo.IsTop(_set) ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        // The logo and its shadow fade as one: the shadow does not show through the logo.
        _over.Opacity = _set.OpacityPercent / 100d;
        Place();
    }

    /// <summary>The logo and its shadow go where the settings put them.</summary>
    private void Place()
    {
        _over.InvalidateMeasure();
        _over.InvalidateArrange();
    }

    private void Clear()
    {
        _art?.Shape.Dispose();
        _art = null;
        _logo.Source = null;
        IsDrawn = true;
        Shade();
    }

    /// <summary>The image shown before stays until this one is there. One that cannot be read leaves the picture as it is.</summary>
    private async Task LoadAsync(string identity, string? url, AdminTvImageFile? file, int version)
    {
        try
        {
            var bytes = file?.Bytes ?? (url != null && _logos() is { } logos && !AdminTvLogos.IsBroken(identity) ? await logos.ReadAsync(identity, url) : null);
            if (version != _version) return;
            if (bytes is not { Length: > 0 }) { Clear(); return; }
            var (color, white, outline) = await Task.Run(() => DecodeAsync(bytes));
            if (version != _version) return;
            var art = (Color: new SoftwareBitmapSource(), White: new SoftwareBitmapSource(), Shape: LoadedImageSurface.StartLoadFromStream(outline));
            art.Shape.LoadCompleted += (_, _) => outline.Dispose();
            await art.Color.SetBitmapAsync(color);
            await art.White.SetBitmapAsync(white);
            if (version != _version) { art.Shape.Dispose(); return; }
            _art?.Shape.Dispose();
            _art = art;
            _logo.Source = _white ? art.White : art.Color;
            IsDrawn = true;
            Place();
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (version == _version) Clear(); }
    }

    /// <summary>The image as it is, with every pixel white under its own transparency, and stored once more for the compositor, which reads its shape from it.</summary>
    private static async Task<(SoftwareBitmap Color, SoftwareBitmap White, InMemoryRandomAccessStream Outline)> DecodeAsync(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var decoder = await BitmapDecoder.CreateAsync(stream.AsRandomAccessStream());
        var scale = Math.Min(1, Decoded / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * scale)), ScaledHeight = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * scale)),
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        var color = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb);
        var pixels = new byte[4 * color.PixelWidth * color.PixelHeight];
        color.CopyToBuffer(pixels.AsBuffer());
        for (var at = 0; at + 3 < pixels.Length; at += 4) pixels[at] = pixels[at + 1] = pixels[at + 2] = pixels[at + 3];
        var white = SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8, color.PixelWidth, color.PixelHeight, BitmapAlphaMode.Premultiplied);
        var outline = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outline);
        encoder.SetSoftwareBitmap(white);
        await encoder.FlushAsync();
        outline.Seek(0);
        return (color, white, outline);
    }

    // --- Layout ---------------------------------------------------------------------------

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsFinite(available.Width) ? available.Width : 480;
        var size = new Size(width, width * 9 / 16);
        _picture.Measure(size);
        _over.Measure(size);
        return size;
    }

    protected override Size ArrangeOverride(Size final)
    {
        var picture = AdminTvScreenLogo.Picture(final.Width, final.Height, _aspect);
        _picture.Arrange(new(picture.X, picture.Y, picture.Width, picture.Height));
        _over.Arrange(new(0, 0, final.Width, final.Height));
        return final;
    }

    /// <summary>What stands over the picture, as large as the television: the logo in its corner, and its shadow under it.</summary>
    private sealed class Layer : Panel
    {
        private readonly AdminTvChannelPagePreview _preview;

        internal Layer(AdminTvChannelPagePreview preview)
        {
            _preview = preview;
            IsHitTestVisible = false;
            Children.Add(preview._shade);
            Children.Add(preview._logo);
        }

        private AdminTvPreviewBox Box(Size size) => AdminTvScreenLogo.Place(_preview._set, size.Width, size.Height, _preview._aspect);

        protected override Size MeasureOverride(Size available)
        {
            var box = Box(available);
            _preview._shade.Measure(available);
            _preview._logo.Measure(new(box.Width, box.Height));
            return available;
        }

        protected override Size ArrangeOverride(Size final)
        {
            var box = Box(final);
            _preview._shade.Arrange(new(0, 0, final.Width, final.Height));
            _preview._logo.Arrange(new(box.X, box.Y, box.Width, box.Height));
            _preview.Shade();
            return final;
        }
    }

    // --- The soft shadow under the logo ---------------------------------------------------------

    /// <summary>A shadow of the image's own shape, as thick as in the player: 0.15 percent of the frame's width.</summary>
    private void Shade()
    {
        var size = _logo.DesiredSize;
        if (_art is not { } art || !IsLoaded || size.Width <= 0 || size.Height <= 0)
        {
            if (_shadow != null) _shadow.IsVisible = false;
            return;
        }
        if (_shadow == null)
        {
            var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
            _drop = compositor.CreateDropShadow();
            _drop.Color = Microsoft.UI.Colors.Black;
            _drop.Opacity = .45f;
            _drop.Offset = Vector3.Zero;
            _shadow = compositor.CreateSpriteVisual();
            _shadow.Shadow = _drop;
            ElementCompositionPreview.SetElementChildVisual(_shade, _shadow);
        }
        if (!ReferenceEquals(_masked, art.Shape))
        {
            _masked = art.Shape;
            var mask = _shadow.Compositor.CreateSurfaceBrush(art.Shape);
            mask.Stretch = CompositionStretch.Fill;
            _drop!.Mask?.Dispose();
            _drop.Mask = mask;
        }
        // The image stands in its corner of the square it is fitted into.
        var (width, height) = (DesiredSize.Width, DesiredSize.Height);
        var place = AdminTvScreenLogo.Place(_set, width, height, _aspect);
        _drop!.BlurRadius = (float)((_set.Anchor == "screen" ? width : AdminTvScreenLogo.Picture(width, height, _aspect).Width) * .003);
        _shadow.Size = new((float)size.Width, (float)size.Height);
        _shadow.Offset = new((float)(AdminTvScreenLogo.IsLeft(_set) ? place.X : place.X + place.Width - size.Width),
            (float)(AdminTvScreenLogo.IsTop(_set) ? place.Y : place.Y + place.Height - size.Height), 0);
        _shadow.IsVisible = true;
    }

    private void DropShade()
    {
        if (_shadow == null) return;
        ElementCompositionPreview.SetElementChildVisual(_shade, null);
        _shadow.Dispose();
        _drop?.Dispose();
        (_shadow, _drop, _masked) = (null, null, null);
    }
}
