using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.HomeOnNow;
using SiloPlayer.Helpers;
using Windows.Graphics.Imaging;

namespace SiloPlayer.Controls;

/// <summary>
/// One Live TV picture of an On Now card, faded in over what already stands in its box. Live TV URLs are signed again
/// with every read, so the same path is the same picture: a re-read neither downloads nor blinks. The server answers
/// 503 while it is still fetching one, which is asked again after 3, 6 and 12 seconds (official useRetriedImage).
/// </summary>
internal sealed class HomeOnNowPicture(Image image, ArtworkReveal reveal, int decodeWidth)
{
    private static readonly int[] RetryAfter = [0, 3, 6, 12];
    private const int RememberedPalettes = 500;
    private static readonly Dictionary<string, HomeOnNowLogoPalette> Palettes = new(StringComparer.Ordinal);
    // A picture that would not load is not asked for again by any card for ten minutes (official channelLogo.ts).
    private static readonly Dictionary<string, DateTime> Broken = new(StringComparer.Ordinal);
    private string? _identity;
    private string? _url;
    private CancellationTokenSource? _cancellation;

    /// <summary>The picture is on screen or opening.</summary>
    internal bool HasPicture => image.Source != null;

    internal static HomeOnNowLogoPalette? KnownPalette(string identity)
        => Palettes.TryGetValue(identity, out var palette) ? palette : null;

    /// <summary>The address to read and what identifies the picture behind it; null for none.</summary>
    internal static (string Url, string Identity)? Resolve(string? value, int width = 0)
    {
        if (string.IsNullOrWhiteSpace(value) || App.Services.GetRequiredService<SiloApiClient>().ResolveServerUrl(value) is not { } url
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (width > 0 && (uri.AbsolutePath.Contains("/api/v2/tv/channel-logos/", StringComparison.Ordinal)
            || uri.AbsolutePath.Contains("/api/v2/tv/program-images/", StringComparison.Ordinal)))
            url += (uri.Query.Length == 0 ? "?" : "&") + "w=" + width;
        return (url, uri.GetLeftPart(UriPartial.Path));
    }

    /// <summary>Shows the picture at <paramref name="source"/>. <paramref name="loaded"/> is told its palette when asked.</summary>
    internal void Show((string Url, string Identity)? source, string imageType, Action<HomeOnNowLogoPalette>? loaded = null)
    {
        if (source?.Identity == _identity && (_identity == null || HasPicture || _cancellation != null))
        {
            _url = source?.Url;
            return;
        }
        Clear();
        if (source is not { } wanted) return;
        _identity = wanted.Identity;
        _url = wanted.Url;
        if (Broken.TryGetValue(wanted.Identity, out var until) && until > DateTime.UtcNow) return;
        _cancellation = new CancellationTokenSource();
        reveal.Begin();
        _ = LoadAsync(wanted.Url, wanted.Identity, imageType, loaded, _cancellation);
    }

    internal void Clear()
    {
        _cancellation?.Cancel();
        _cancellation = null;
        _identity = null;
        _url = null;
        image.Source = null;
        reveal.Hide();
    }

    private async Task LoadAsync(string url, string identity, string imageType, Action<HomeOnNowLogoPalette>? loaded, CancellationTokenSource owner)
    {
        var ct = owner.Token;
        try
        {
            var images = App.Services.GetRequiredService<ImageService>();
            var http = App.Services.GetRequiredService<HttpClient>();
            var server = App.Services.GetRequiredService<SiloApiClient>().CaptureContext().BaseUrl;
            var retries = url.Contains("/api/v2/tv/", StringComparison.Ordinal);
            var content = "tv-" + identity[(identity.LastIndexOf('/') + 1)..];
            var retriedDecode = false;
            for (var attempt = 0; attempt < (retries ? RetryAfter.Length : 1); attempt++)
            {
                if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(RetryAfter[attempt]), ct);
                url = _url ?? url;
                // A failure is remembered by its exact address, so each try asks under its own.
                var address = attempt == 0 ? url : url + (url.Contains('?') ? "&" : "?") + "retry=" + attempt;
                var artwork = await images.GetImageForDecodeAsync(content, imageType, address, http, ct, serverBaseUrl: server);
                if (ct.IsCancellationRequested) return;
                artwork = await images.ReadForDecodeAsync(artwork, ct);
                if (ct.IsCancellationRequested) return;
                if (artwork.Bytes is not { } bytes)
                {
                    if (images.IsKnownUnavailable(content, imageType, address, server)) break;
                    continue;
                }
                var bitmap = new BitmapImage { DecodePixelWidth = decodeWidth, DecodePixelType = DecodePixelType.Logical };
                try { await EpisodeSpoilerArtwork.SetSourceAsync(bitmap, bytes, ct); }
                catch (Exception error) when (!ct.IsCancellationRequested && error is not OperationCanceledException)
                {
                    images.RejectImageDecode(artwork);
                    if (retriedDecode) throw;
                    retriedDecode = true;
                    attempt = -1; // Retry the current signed URL, not a synthetic transport retry key.
                    continue;
                }
                if (ct.IsCancellationRequested) return;
                image.Source = bitmap;
                // Decoded already: over what stood in the box it fades in, unless it came at once.
                reveal.Opened();
                reveal.Reveal();
                if (loaded != null)
                {
                    var palette = await PaletteAsync(identity, bytes);
                    if (!ct.IsCancellationRequested) loaded(palette);
                }
                return;
            }
            if (Broken.Count >= RememberedPalettes) Broken.Clear();
            Broken[identity] = DateTime.UtcNow.AddMinutes(10);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { LocalLog.AppendException("home_error.txt", ex, "on_now_picture"); }
        finally
        {
            if (ReferenceEquals(_cancellation, owner)) _cancellation = null;
            owner.Dispose();
        }
    }

    // Read once per logo from a 16 by 16 copy of it.
    private static async Task<HomeOnNowLogoPalette> PaletteAsync(string identity, byte[] bytes)
    {
        if (Palettes.TryGetValue(identity, out var known)) return known;
        var palette = default(HomeOnNowLogoPalette);
        try
        {
            using var stream = new MemoryStream(bytes);
            using var source = stream.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(source);
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Straight,
                new BitmapTransform { ScaledWidth = 16, ScaledHeight = 16 }, ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);
            palette = HomeOnNowLogoPalette.Of(pixels.DetachPixelData());
        }
        catch (Exception ex) { LocalLog.AppendException("home_error.txt", ex, "on_now_logo_palette"); }
        if (Palettes.Count >= RememberedPalettes) Palettes.Clear();
        Palettes[identity] = palette;
        return palette;
    }
}
