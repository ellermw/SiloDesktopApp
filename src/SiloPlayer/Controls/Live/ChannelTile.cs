using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// The tile a channel is known by (WebUI <c>ChannelBadge</c>): its logo, or its initials, on the channel's color. It is
/// decoration: every place that shows it names the channel in text beside it. The initials hold the tile until the logo is there,
/// so one that arrives late, or never, moves nothing. A logo with transparent ground is set on a plate that suits its art, dark
/// under light art and light under dark, unless the channel has a color of its own.
/// </summary>
internal sealed class ChannelTile : Grid
{
    private static readonly ScalarTransition Fade = new() { Duration = TimeSpan.FromMilliseconds(200) };

    private readonly Border _plate = new() { BorderThickness = new(1) };
    private readonly TextBlock _initials;
    private readonly Image _logo = new() { Stretch = Stretch.Uniform, Opacity = 0 };
    private string? _name, _color, _tone;
    private string _identity = "";
    private string? _url;
    private readonly DispatcherTimer _retry = new();
    private CancellationToken? _owner;
    private CancellationTokenSource? _load;
    private int _version;

    internal ChannelTile(double size, double radius, double textSize)
    {
        _initials = LiveUi.Text(textSize, FontWeights.Bold);
        _initials.TextTrimming = TextTrimming.None;
        _initials.HorizontalAlignment = HorizontalAlignment.Center;
        _initials.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(_plate);
        Children.Add(_initials);
        Children.Add(_logo);
        _retry.Tick += (_, _) => TryLoad();
        Loaded += (_, _) => TryLoad();
        Unloaded += (_, _) => { if (!IsLoaded) StopLoad(); };
        this.Decorative();
        Resize(size, radius, textSize);
    }

    /// <summary>Drawn in the player, whose colors are its own whatever the app's are.</summary>
    internal bool OnPlayer { get; init; }

    /// <summary>The art of the channel's logo became known.</summary>
    internal event Action? PaletteKnown;

    /// <param name="textSize">The initials' size; as it was when not given.</param>
    internal void Resize(double size, double radius, double textSize = 0)
    {
        Width = Height = size;
        _plate.CornerRadius = new(radius);
        if (textSize > 0) _initials.FontSize = textSize;
        _logo.Margin = new(size * .12);
    }

    private void StopLoad()
    {
        _retry.Stop();
        _version++;
        _load?.Cancel();
        _load?.Dispose();
        _load = null;
    }

    internal void Show(TvChannel channel) => Show(channel, null);

    // Monitor URLs are already resolved and checked under the stream read's lease.
    internal void Show(TvChannel channel, CancellationToken? owner)
    {
        if (_name != channel.Name)
        {
            _name = channel.Name;
            _initials.Text = ChannelMonogram.Of(channel.Name);
        }
        (_color, _tone) = (channel.Color, channel.LogoTone);
        var url = owner == null ? LiveImages.Resolve(channel.LogoUrl) : owner.Value.CanBeCanceled ? channel.LogoUrl : null;
        _url = url == null ? null : TvImages.Logo(url);
        var identity = url == null ? "" : TvImages.Identity(url);
        if (identity != _identity || owner != _owner)
        {
            StopLoad();
            _owner = owner;
            _identity = identity;
            _logo.OpacityTransition = null;
            _logo.Opacity = 0;
            _logo.Source = null;
            TryLoad();
        }
        Paint();
    }

    private void TryLoad()
    {
        _retry.Stop();
        if (_url == null || _logo.Source != null || _owner?.IsCancellationRequested == true) return;
        if (LiveLogos.TryGet(_identity, out var held))
        {
            Reveal(held!, fade: false);
            Paint();
            return;
        }
        if (!IsLoaded) return;
        var wait = LiveLogos.RetryIn(_identity);
        if (wait <= TimeSpan.Zero)
        {
            if (_owner is { } token) _load ??= CancellationTokenSource.CreateLinkedTokenSource(token);
            _ = LoadAsync(_identity, _url, ++_version, _load?.Token ?? default);
        }
        else
        {
            _retry.Interval = wait;
            _retry.Start();
        }
    }

    private async Task LoadAsync(string identity, string url, int version, CancellationToken ct)
    {
        try
        {
            // A row that only passes by asks for nothing, and nothing is decoded while the page moves fast.
            await Task.Delay(40, ct);
            if (version != _version) return;
            await ArtworkViewport.WaitAsync(this, ct);
            if (version != _version || ct.IsCancellationRequested) return;
            var logo = await LiveLogos.GetAsync(identity, url, ct);
            if (version != _version || ct.IsCancellationRequested) return;
            if (logo == null) { TryLoad(); return; }
            Reveal(logo, fade: SystemMotion.AnimationsEnabled);
            Paint();
            PaletteKnown?.Invoke();
        }
        catch (OperationCanceledException) { }
    }

    private void Reveal(LiveLogos.Logo logo, bool fade)
    {
        _logo.Source = logo.Picture;
        _logo.OpacityTransition = fade ? Fade : null;
        _logo.Opacity = 1;
    }

    private void Paint()
    {
        var shown = _logo.Source != null;
        _initials.Show(!shown);
        if (ChannelColors.Of(_color) is { } color)
        {
            _plate.Background = LiveUi.Solid(color.Tile);
            _plate.BorderBrush = color.Edged ? LiveUi.Solid(color.Accent, 166) : LiveUi.Clear;
            _initials.Foreground = LiveUi.White;
            return;
        }
        // The server's judgment of a stored logo, else the one read from its pixels.
        var tone = !shown ? null : _tone switch { "light" => LogoTone.Light, "dark" => LogoTone.Dark, _ => LiveLogos.PaletteOf(_identity)?.Tone };
        _plate.Background = tone switch
        {
            LogoTone.Dark => LiveUi.Solid(0xF4F4F5),
            LogoTone.Light => LiveUi.Solid(0x27272A),
            _ => OnPlayer ? LiveUi.Solid(0x27272A) : LiveUi.Resource("SecondaryBackgroundBrush"),
        };
        _plate.BorderBrush = OnPlayer ? LiveUi.Solid(0xFFFFFF, 31) : LiveUi.Resource("BorderBrush");
        _initials.Foreground = OnPlayer ? LiveUi.Solid(0xF5F3EF) : LiveUi.Resource("SecondaryForegroundBrush");
    }
}
