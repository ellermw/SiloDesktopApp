using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Windows.Foundation;
using Windows.Graphics.Imaging;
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
    private readonly Image _shade = new() { Stretch = Stretch.Fill };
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
    private (SoftwareBitmapSource Color, SoftwareBitmapSource White)? _art;
    private Shape? _shape;
    // The shadow drawn, or on its way: of which image, and at what size of the logo.
    private (Shape Shape, int WidthPercent)? _shaded;
    private double _shadeRoom;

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
        AdminTvChannelsUi.Decorative(_shade);
        Children.Add(_over = new(this));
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
        _ = ShadeAsync();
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
        (_art, _shape) = (null, null);
        _logo.Source = null;
        IsDrawn = true;
        _ = ShadeAsync();
    }

    /// <summary>The image shown before stays until this one is there. One that cannot be read leaves the picture as it is.</summary>
    private async Task LoadAsync(string identity, string? url, AdminTvImageFile? file, int version)
    {
        try
        {
            var bytes = file?.Bytes ?? (url != null && _logos() is { } logos && !AdminTvLogos.IsBroken(identity) ? await logos.ReadAsync(identity, url) : null);
            if (version != _version) return;
            if (bytes is not { Length: > 0 }) { Clear(); return; }
            var (color, white, shape) = await Task.Run(() => DecodeAsync(bytes));
            if (version != _version) return;
            var art = (Color: new SoftwareBitmapSource(), White: new SoftwareBitmapSource());
            await art.Color.SetBitmapAsync(color);
            await art.White.SetBitmapAsync(white);
            if (version != _version) return;
            (_art, _shape) = (art, shape);
            _logo.Source = _white ? art.White : art.Color;
            IsDrawn = true;
            _ = ShadeAsync();
            Place();
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (version == _version) Clear(); }
    }

    /// <summary>How opaque an image is at each of its pixels.</summary>
    private sealed record Shape(byte[] Alpha, int Width, int Height);

    /// <summary>The image as it is, with every pixel white under its own transparency, and its shape.</summary>
    private static async Task<(SoftwareBitmap Color, SoftwareBitmap White, Shape Shape)> DecodeAsync(byte[] bytes)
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
        var alpha = new byte[pixels.Length / 4];
        for (var at = 0; at < alpha.Length; at++) alpha[at] = pixels[4 * at] = pixels[4 * at + 1] = pixels[4 * at + 2] = pixels[4 * at + 3];
        var white = SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8, color.PixelWidth, color.PixelHeight, BitmapAlphaMode.Premultiplied);
        return (color, white, new(alpha, color.PixelWidth, color.PixelHeight));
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

        /// <summary>Where the image itself is: in its corner of the square it is fitted into.</summary>
        private Rect Logo(Size size)
        {
            var (box, logo) = (Box(size), _preview._logo.DesiredSize);
            return new(AdminTvScreenLogo.IsLeft(_preview._set) ? box.X : box.X + box.Width - logo.Width, AdminTvScreenLogo.IsTop(_preview._set) ? box.Y : box.Y + box.Height - logo.Height, logo.Width, logo.Height);
        }

        private Rect Shadow(Size size)
        {
            var logo = Logo(size);
            var room = Math.Max(logo.Width, logo.Height) * _preview._shadeRoom;
            return new(logo.X - room, logo.Y - room, logo.Width + 2 * room, logo.Height + 2 * room);
        }

        protected override Size MeasureOverride(Size available)
        {
            var box = Box(available);
            _preview._logo.Measure(new(box.Width, box.Height));
            var shadow = Shadow(available);
            _preview._shade.Measure(new(shadow.Width, shadow.Height));
            return available;
        }

        protected override Size ArrangeOverride(Size final)
        {
            var box = Box(final);
            _preview._shade.Arrange(Shadow(final));
            _preview._logo.Arrange(new(box.X, box.Y, box.Width, box.Height));
            return final;
        }
    }

    // --- The soft shadow under the logo ---------------------------------------------------------

    /// <summary>
    /// A shadow of the image's own shape, as thick as in the player: its blur is 0.15 percent of the frame's width. It is left out where the logo covers it,
    /// so that a logo that is not solid has the picture behind it and not its own shadow.
    /// </summary>
    private async Task ShadeAsync()
    {
        try
        {
            if (_shape is not { } shape)
            {
                _shaded = null;
                _shade.Source = null;
                return;
            }
            var wanted = (shape, _set.WidthPercent);
            if (_shaded == wanted) return;
            _shaded = wanted;
            var (shadow, room) = await Task.Run(() => ShadowOf(shape, wanted.WidthPercent));
            if (_shaded != wanted) return;
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(shadow);
            if (_shaded != wanted) return;
            (_shade.Source, _shadeRoom) = (source, room);
            Place();
        }
        // The logo stands without one.
        catch (Exception) { }
    }

    /// <summary>The shadow, and the room it needs on each side, as a share of the image's longer side.</summary>
    private static (SoftwareBitmap Shadow, double Room) ShadowOf(Shape shape, int widthPercent)
    {
        var longest = Math.Max(shape.Width, shape.Height);
        // The longer side is at most the logo's share of the frame's width.
        var blur = .15 * longest / Math.Max(1, widthPercent);
        var room = (int)Math.Ceiling(3 * blur);
        var weights = Enumerable.Range(-room, 2 * room + 1).Select(at => (float)Math.Exp(-at * at / (2 * blur * blur))).ToArray();
        var sum = weights.Sum();
        var (width, height) = (shape.Width + 2 * room, shape.Height + 2 * room);
        var across = new float[width * shape.Height];
        for (var y = 0; y < shape.Height; y++)
            for (var x = 0; x < shape.Width; x++)
            {
                if (shape.Alpha[y * shape.Width + x] is not (> 0 and var alpha)) continue;
                for (var at = 0; at < weights.Length; at++) across[y * width + x + at] += alpha * weights[at] / sum;
            }
        var pixels = new byte[4 * width * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var value = 0f;
                for (var at = Math.Max(0, y - 2 * room); at <= Math.Min(shape.Height - 1, y); at++) value += across[at * width + x] * weights[y - at] / sum;
                var (column, row) = (x - room, y - room);
                var covered = column >= 0 && row >= 0 && column < shape.Width && row < shape.Height ? shape.Alpha[row * shape.Width + column] / 255f : 0;
                pixels[4 * (y * width + x) + 3] = (byte)(value * .45f * (1 - covered));
            }
        return (SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied), (double)room / longest);
    }
}
