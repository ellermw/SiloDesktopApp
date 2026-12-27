using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Tv;
using Windows.Graphics.Imaging;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// The channels' logos, each read and decoded once for every tile that shows it, with what its art says of the plate to set it
/// on. A logo's address is signed again with every read of the channels: it is known by the image it names. One the server has
/// not got is asked for by no tile for ten minutes; one it is still fetching is asked for again a few times, waiting longer each
/// time. UI thread only.
/// </summary>
internal static class LiveLogos
{
    // Pictures of 128 pixels: about 16 MB at most.
    private const int KeptPictures = 240, KeptPalettes = 1000;
    private static readonly TimeSpan BrokenFor = TimeSpan.FromMinutes(10), UnknownFor = TimeSpan.FromMinutes(1);

    internal sealed record Logo(BitmapImage Picture, LogoPalette Palette);

    private static readonly Dictionary<string, LinkedListNode<(string Identity, Logo Logo)>> Held = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Identity, Logo Logo)> Recent = new();
    private static readonly Dictionary<string, LogoPalette> Palettes = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, DateTime> Broken = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Task<Logo?>> Pending = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> PendingUrls = new(StringComparer.Ordinal);

    internal static void Renew(string identity, string url)
    {
        if (Pending.ContainsKey(identity)) PendingUrls[identity] = url;
    }

    internal static bool TryGet(string identity, out Logo? logo)
    {
        logo = null;
        if (!Held.TryGetValue(identity, out var node)) return false;
        Recent.Remove(node);
        Recent.AddFirst(node);
        logo = node.Value.Logo;
        return true;
    }

    /// <summary>What is known of a logo's art, also after its picture was let go.</summary>
    internal static LogoPalette? PaletteOf(string identity) => Palettes.TryGetValue(identity, out var palette) ? palette : null;

    internal static TimeSpan RetryIn(string identity) => Broken.TryGetValue(identity, out var until) ? until - DateTime.UtcNow : TimeSpan.Zero;

    /// <summary>The logo, or null when it cannot be had. Tiles asking for one on its way share it.</summary>
    internal static Task<Logo?> GetAsync(string identity, string url)
    {
        if (TryGet(identity, out var held)) return Task.FromResult(held);
        if (RetryIn(identity) > TimeSpan.Zero) return Task.FromResult<Logo?>(null);
        Broken.Remove(identity);
        PendingUrls[identity] = url;
        if (Pending.TryGetValue(identity, out var pending)) return pending;
        pending = LoadAsync(identity);
        if (!pending.IsCompleted) Pending[identity] = pending;
        return pending;
    }

    private static async Task<Logo?> LoadAsync(string identity)
    {
        try
        {
            var images = App.Services.GetRequiredService<ImageService>();
            for (var attempt = 0; ; attempt++)
            {
                var url = PendingUrls[identity];
                var artwork = await LiveImages.GetAsync(images, "tv-logo", url, default);
                artwork = await images.ReadForDecodeAsync(artwork, default);
                if (artwork.Bytes is not { } bytes)
                {
                    if (attempt == 0 && PendingUrls[identity] != url) continue;
                    Broken[identity] = DateTime.UtcNow + (images.IsKnownUnavailable(LiveImages.Owner, "tv-logo", url, LiveImages.ServerBaseUrl) ? BrokenFor : UnknownFor);
                    return null;
                }
                Logo logo;
                try
                {
                    var palette = await Task.Run(() => ReadPaletteAsync(bytes));
                    var picture = new BitmapImage { DecodePixelWidth = TvImages.LogoWidth, DecodePixelType = DecodePixelType.Physical };
                    using var stream = new MemoryStream(bytes);
                    await picture.SetSourceAsync(stream.AsRandomAccessStream());
                    logo = new Logo(picture, palette);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    images.RejectImageDecode(artwork);
                    if (attempt == 0) continue;
                    Broken[identity] = DateTime.UtcNow + BrokenFor;
                    return null;
                }
                Keep(identity, logo);
                return logo;
            }
        }
        // Only a decode failure is lasting. A download or cache read can fail temporarily.
        catch (Exception)
        {
            Broken[identity] = DateTime.UtcNow + UnknownFor;
            return null;
        }
        finally { Pending.Remove(identity); PendingUrls.Remove(identity); }
    }

    private static void Keep(string identity, Logo logo)
    {
        if (Held.Remove(identity, out var before)) Recent.Remove(before);
        Held[identity] = Recent.AddFirst((identity, logo));
        while (Held.Count > KeptPictures)
        {
            Held.Remove(Recent.Last!.Value.Identity);
            Recent.RemoveLast();
        }
        if (Palettes.Count >= KeptPalettes) Palettes.Clear();
        Palettes[identity] = logo.Palette;
    }

    private static async Task<LogoPalette> ReadPaletteAsync(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var decoder = await BitmapDecoder.CreateAsync(stream.AsRandomAccessStream());
        var small = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform { ScaledWidth = LogoPalette.SampleSize, ScaledHeight = LogoPalette.SampleSize, InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        return LogoPalette.OfBgra(small.DetachPixelData());
    }
}

/// <summary>Reads the pictures of live channels and their programs through the app's artwork cache.</summary>
internal static class LiveImages
{
    /// <summary>The cache's owner for pictures that belong to no library title. The address says which picture.</summary>
    internal const string Owner = "live-tv";
    internal static string ServerBaseUrl => App.Services.GetRequiredService<SiloApiClient>().CaptureContext().BaseUrl;

    /// <summary>An address of the server's answer as one to read, or null.</summary>
    internal static string? Resolve(string? url) => string.IsNullOrWhiteSpace(url) ? null : App.Services.GetRequiredService<SiloApiClient>().ResolveServerUrl(url);

    /// <summary>
    /// The picture as a file or its bytes; both null when it cannot be had. The server may still be fetching one of its own
    /// (503) or refuse for its rate limit (429): it is asked again after 3, 6 and 12 seconds, and then given up. One it has not
    /// got is not asked for again, nor is an image from anywhere else.
    /// </summary>
    internal static async Task<ImageService.ArtworkSource> GetAsync(ImageService images, string type, string url, CancellationToken ct)
    {
        var http = App.Services.GetRequiredService<HttpClient>();
        var server = ServerBaseUrl;
        for (var retries = 0; ; retries++)
        {
            ImageService.ArtworkSource found;
            try { found = await images.GetImageForDecodeAsync(Owner, type, url, http, ct, waitForSharedDownload: true, serverBaseUrl: server); }
            catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or IOException or TimeoutException or OperationCanceledException)
            {
                found = default;
            }
            if (found is not { Path: null, Bytes: null } || !TvImages.IsServed(url) || retries >= TvImages.RetryAfter.Count || images.IsKnownUnavailable(Owner, type, url, server)) return found;
            await Task.Delay(TvImages.RetryAfter[retries], ct);
        }
    }

    internal static async Task<byte[]?> ReadAsync(ImageService images, string type, string url, CancellationToken ct)
    {
        var found = await GetAsync(images, type, url, ct);
        return (await images.ReadForDecodeAsync(found, ct)).Bytes;
    }
}
