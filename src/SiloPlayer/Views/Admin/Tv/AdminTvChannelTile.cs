using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using Windows.Graphics.Imaging;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The tile a channel is known by (WebUI <c>ChannelBadge</c>): its logo, or its initials, on the channel's color. It is decoration: the channel is
/// named in text beside it. The initials hold the tile until the logo is there, so one that arrives late, or never, moves nothing. A logo with
/// transparent ground is set on a plate that suits its art, unless the channel has a color of its own.
/// </summary>
internal sealed class AdminTvChannelTile : Grid
{
    private static readonly ScalarTransition Fade = new() { Duration = TimeSpan.FromMilliseconds(200) };

    private readonly Border _plate = new() { BorderThickness = new(1) };
    private readonly TextBlock _initials;
    private readonly Image _logo = new() { Stretch = Stretch.Uniform, Opacity = 0 };
    private readonly Func<AdminTvLogos?> _logos;
    private string? _name, _color;
    private string _identity = "";
    private AdminTvImageFile? _file;
    private bool? _light;
    private int _version;

    /// <param name="logos">Reads the logos while the page is shown; null when it is not.</param>
    internal AdminTvChannelTile(double width, double height, double radius, double textSize, Func<AdminTvLogos?> logos)
    {
        _logos = logos;
        _plate.CornerRadius = new(radius);
        _initials = AdminTvChannelsUi.Text("", textSize, wrap: false);
        _initials.TextTrimming = TextTrimming.None;
        if (textSize > 20) _initials.LineHeight = textSize;
        _initials.FontWeight = FontWeights.Bold;
        _initials.HorizontalAlignment = HorizontalAlignment.Center;
        Children.Add(_plate);
        Children.Add(_initials);
        Children.Add(_logo);
        AdminTvChannelsUi.Decorative(this);
        AdminTvChannelsUi.Decorative(_initials);
        Resize(width, height);
    }

    internal void Resize(double width, double height)
    {
        if (Width == width && Height == height) return;
        Width = width;
        Height = height;
        // CSS padding in percent is of the width on every side.
        _logo.Margin = new(width * .12);
    }

    internal void Show(AdminTvListChannel channel) => Show(channel.Name, channel.Color, channel.LogoUrl);

    /// <param name="file">An image chosen from the computer and not sent yet. It is drawn in place of the address.</param>
    internal void Show(string name, string? color, string? logoUrl, AdminTvImageFile? file = null)
    {
        if (_name != name)
        {
            _name = name;
            _initials.Text = Presentation.Monogram(name);
        }
        _color = color;
        var url = file != null || string.IsNullOrWhiteSpace(logoUrl) ? null : App.Services.GetRequiredService<SiloApiClient>().ResolveServerUrl(logoUrl);
        var identity = url == null ? "" : Presentation.LogoIdentity(url);
        if (identity != _identity || !ReferenceEquals(file, _file))
        {
            // The image that was chosen here stays until the one it became is read.
            var stays = _file != null && url != null;
            (_identity, _file) = (identity, file);
            _version++;
            if (!stays) Clear();
            if (file is { Bytes.Length: > 0 }) _ = LoadAsync(file, _version);
            else if (url != null)
            {
                if (AdminTvLogos.TryGet(identity, out var held)) Reveal(held!, AdminTvLogos.LightOf(identity), fade: false);
                else if (_logos() is { } logos && !AdminTvLogos.IsBroken(identity)) _ = LoadAsync(logos, identity, url, _version);
                else Clear();
            }
        }
        Paint();
    }

    private async Task LoadAsync(AdminTvLogos logos, string identity, string url, int version)
    {
        try
        {
            await Task.Delay(40, logos.Token);
            if (version != _version) return;
            await ArtworkViewport.WaitAsync(this, logos.Token);
            if (version != _version) return;
            var logo = await logos.GetAsync(identity, url);
            if (version != _version) return;
            if (logo == null) Clear();
            else Reveal(logo, AdminTvLogos.LightOf(identity), SystemMotion.AnimationsEnabled && _logo.Source == null);
            Paint();
        }
        catch (OperationCanceledException) { }
    }

    private async Task LoadAsync(AdminTvImageFile file, int version)
    {
        try
        {
            var light = await Task.Run(() => AdminTvLogos.ReadToneAsync(file.Bytes));
            var picture = new BitmapImage { DecodePixelWidth = 128, DecodePixelType = DecodePixelType.Physical };
            using (var stream = new MemoryStream(file.Bytes)) await picture.SetSourceAsync(stream.AsRandomAccessStream());
            if (version != _version) return;
            Reveal(new(picture), light, SystemMotion.AnimationsEnabled);
            Paint();
        }
        // A file that is no picture: the initials stand, and the server says so when it is sent.
        catch (Exception) { }
    }

    private void Clear()
    {
        _logo.OpacityTransition = null;
        _logo.Opacity = 0;
        _logo.Source = null;
    }

    private void Reveal(AdminTvLogos.Logo logo, bool? light, bool fade)
    {
        _light = light;
        _logo.Source = logo.Picture;
        _logo.OpacityTransition = fade ? Fade : null;
        _logo.Opacity = 1;
    }

    private void Paint()
    {
        var shown = _logo.Source != null;
        AdminTvChannelsUi.Show(_initials, !shown);
        if (Fill(_color) is { } fill)
        {
            _plate.Background = Solid(fill.Tile);
            _plate.BorderBrush = fill.Edge == null ? AdminTvChannelsUi.Clear : Ui.Solid(ColorOf(fill.Edge.Value), .65);
            _initials.Foreground = Solid(0xFFFFFF);
            return;
        }
        _plate.Background = (shown ? _light : null) switch
        {
            true => Solid(0x27272A),
            false => Solid(0xF4F4F5),
            null => Ui.Brush("SecondaryBackgroundBrush"),
        };
        _plate.BorderBrush = AdminTvChannelsUi.Line;
        _initials.Foreground = Ui.Brush("SecondaryForegroundBrush");
    }

    /// <summary>
    /// The fill of a channel color under white text, with the edge of those that sit close to a dark page (WebUI <c>app.css</c>, "TV channel
    /// colors"). A color this app does not know reads as none.
    /// </summary>
    internal static (uint Tile, uint? Edge)? Fill(string? color) => color switch
    {
        "red" => (0xDC2626, null),
        "orange" => (0xC2410C, null),
        "amber" => (0xB45309, null),
        "green" => (0x15803D, null),
        "teal" => (0x0F766E, null),
        "cyan" => (0x0E7490, null),
        "blue" => (0x2563EB, null),
        "indigo" => (0x4F46E5, 0x818CF8),
        "purple" => (0x7E22CE, 0xC084FC),
        "pink" => (0xBE185D, null),
        "slate" => (0x475569, 0x94A3B8),
        _ => null,
    };

    internal static Windows.UI.Color ColorOf(uint rgb) => Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    private static SolidColorBrush Solid(uint rgb) => new(ColorOf(rgb));
}

/// <summary>
/// The logos of the Channels page, each read and decoded once for every row that shows it. A logo's address is signed again with every read of the
/// channels: it is known by the image it names. One the server has not got is not asked for again for ten minutes; one it is still fetching is
/// asked for again after 3, 6 and 12 seconds. UI thread only; what is on its way ends with the page.
/// </summary>
internal sealed class AdminTvLogos : IDisposable
{
    // Pictures of 128 pixels: about 8 MB at most.
    private const int KeptPictures = 120;
    private const int KeptFindings = 1000;
    private const int Sample = 16;
    private const string Owner = "live-tv", Kind = "tv-logo";
    private static readonly TimeSpan BrokenFor = TimeSpan.FromMinutes(10), UnknownFor = TimeSpan.FromMinutes(1);

    internal sealed record Logo(BitmapImage Picture);

    private static readonly Dictionary<string, LinkedListNode<(string Identity, Logo Logo)>> Held = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Identity, Logo Logo)> Recent = new();
    private static readonly Dictionary<string, bool?> Light = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, DateTime> Broken = new(StringComparer.Ordinal);

    private readonly CancellationTokenSource _page = new();
    private readonly Dictionary<string, Task<Logo?>> _pending = new(StringComparer.Ordinal);

    internal AdminTvLogos() => Token = _page.Token;

    internal CancellationToken Token { get; }

    internal static bool TryGet(string identity, out Logo? logo)
    {
        logo = null;
        if (!Held.TryGetValue(identity, out var node)) return false;
        Recent.Remove(node);
        Recent.AddFirst(node);
        logo = node.Value.Logo;
        return true;
    }

    /// <summary>Whether a logo's art is light (true) or dark (false); null for one that brings its own ground, or is neither.</summary>
    internal static bool? LightOf(string identity) => Light.GetValueOrDefault(identity);

    internal static bool IsBroken(string identity) => Broken.TryGetValue(identity, out var until) && until > DateTime.UtcNow;

    internal Task<Logo?> GetAsync(string identity, string url)
    {
        if (TryGet(identity, out var held)) return Task.FromResult(held);
        if (IsBroken(identity)) return Task.FromResult<Logo?>(null);
        if (_pending.TryGetValue(identity, out var pending)) return pending;
        pending = LoadAsync(identity, url);
        if (!pending.IsCompleted) _pending[identity] = pending;
        return pending;
    }

    /// <summary>A picture as it is stored, or null when it cannot be had. One its server is still fetching is waited for.</summary>
    internal async Task<byte[]?> ReadAsync(string identity, string url)
    {
        var images = App.Services.GetRequiredService<ImageService>();
        var http = App.Services.GetRequiredService<HttpClient>();
        var source = Presentation.LogoSource(url);
        for (var tries = 0; ; tries++)
        {
            var found = await images.GetImageDiskPathOrBytesAsync(Owner, Kind, source, http, Token);
            if ((found.Bytes ?? (found.Path == null ? null : await File.ReadAllBytesAsync(found.Path, Token))) is { } bytes) return bytes;
            var gone = images.IsKnownUnavailable(Owner, Kind, source);
            if (gone || !Presentation.IsSourceLogo(url) || tries >= Presentation.LogoRetries.Count)
            {
                Forget(identity, gone ? BrokenFor : UnknownFor);
                return null;
            }
            await Task.Delay(Presentation.LogoRetries[tries], Token);
        }
    }

    private async Task<Logo?> LoadAsync(string identity, string url)
    {
        try
        {
            if (await ReadAsync(identity, url) is not { } bytes) return null;
            var light = await Task.Run(() => ReadToneAsync(bytes), Token);
            var picture = new BitmapImage { DecodePixelWidth = 128, DecodePixelType = DecodePixelType.Physical };
            using (var stream = new MemoryStream(bytes)) await picture.SetSourceAsync(stream.AsRandomAccessStream());
            var logo = new Logo(picture);
            Keep(identity, logo, light);
            return logo;
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { return null; }
        // Art that cannot be decoded: the initials stand.
        catch (Exception)
        {
            Forget(identity, BrokenFor);
            return null;
        }
        finally { _pending.Remove(identity); }
    }

    private static void Forget(string identity, TimeSpan time)
    {
        if (Broken.Count >= KeptFindings) Broken.Clear();
        Broken[identity] = DateTime.UtcNow + time;
    }

    private static void Keep(string identity, Logo logo, bool? light)
    {
        if (Held.Remove(identity, out var before)) Recent.Remove(before);
        Held[identity] = Recent.AddFirst((identity, logo));
        while (Held.Count > KeptPictures)
        {
            Held.Remove(Recent.Last!.Value.Identity);
            Recent.RemoveLast();
        }
        if (Light.Count >= KeptFindings) Light.Clear();
        Light[identity] = light;
    }

    /// <summary>The tone of the art, judged from its opaque pixels in a 16 by 16 copy (WebUI <c>channelLogo.ts</c> <c>toneOf</c>).</summary>
    internal static async Task<bool?> ReadToneAsync(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var decoder = await BitmapDecoder.CreateAsync(stream.AsRandomAccessStream());
        var small = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform { ScaledWidth = Sample, ScaledHeight = Sample, InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        return ToneOf(small.DetachPixelData());
    }

    private static bool? ToneOf(byte[] bgra)
    {
        double weight = 0, light = 0;
        var clear = 0;
        for (var at = 0; at + 3 < bgra.Length; at += 4)
        {
            var alpha = bgra[at + 3] / 255d;
            if (alpha < .5) clear++;
            if (alpha == 0) continue;
            light += (.2126 * bgra[at + 2] + .7152 * bgra[at + 1] + .0722 * bgra[at]) / 255 * alpha;
            weight += alpha;
        }
        if (weight == 0 || clear < bgra.Length / 4 * .05) return null;
        return (light / weight) switch { >= .6 => true, <= .45 => false, _ => (bool?)null };
    }

    public void Dispose()
    {
        _page.Cancel();
        _page.Dispose();
    }
}
