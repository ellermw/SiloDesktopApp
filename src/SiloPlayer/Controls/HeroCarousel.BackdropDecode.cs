using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using Windows.Graphics.Imaging;

namespace SiloPlayer.Controls;

// The backdrop is decoded at the size the hero draws it, and again only when the hero grows past those pixels.
public sealed partial class HeroCarousel
{
    private sealed record BackdropPicture(BitmapImage Bitmap, int SourceWidth, int SourceHeight, int DecodeWidth, string Url);
    private sealed record ShownBackdrop(MediaItem Item, BackdropImage Layer, BackdropPicture? Picture, bool Hidden, string? PlaceholderHash)
    {
        public bool MatchesArtwork(MediaItem latest) => Picture != null
            ? ImageService.SameImageForCache(Picture.Url, latest.BackdropUrl)
            : PlaceholderHash != null && PlaceholderHash == latest.BackdropThumbhash;
    }

    // Both layers can be visible during a fade, including when one holds only a thumbhash.
    private ShownBackdrop? _shownBackdrop;
    private ShownBackdrop? _outgoingBackdrop;
    private CancellationTokenSource? _backdropGrowth;
    private XamlRoot? _scaleRoot;

    private bool HideBackdrop(MediaItem item, MediaItem? watchState = null)
    {
        watchState ??= item;
        return EpisodeSpoilerPolicy.HideImage(item.Type, item.BackdropIsEpisodeStill, watchState.UserState?.Played,
            watchState.UserState?.IsInProgress, watchState.PositionSeconds, _spoilerPreferences?.HideImages == true);
    }

    private async Task<(byte[]? Bytes, bool Hidden, string? Url)> ReadBackdropAsync(MediaItem item, CancellationToken ct)
    {
        _spoilerPreferences ??= App.Services.GetService<EpisodeSpoilerPreferences>();
        if (item.Type == "episode" && _spoilerPreferences != null) await _spoilerPreferences.EnsureLoadedAsync(ct);
        var hidden = HideBackdrop(item);
        var url = item.BackdropUrl;
        if (string.IsNullOrEmpty(url)) return (null, hidden, null);

        var imageService = App.Services.GetRequiredService<ImageService>();
        var httpClient = App.Services.GetRequiredService<HttpClient>();
        var bytes = await imageService.GetImageAsync(item.ContentId, "backdrop", url, httpClient, ct);
        ct.ThrowIfCancellationRequested();
        if (!hidden || bytes == null) return (bytes, hidden, url);

        // Win2D loads the original before scaling it for the blur. Reject unsafe inputs before that allocation.
        using var stream = new MemoryStream(bytes);
        var header = await BitmapDecoder.CreateAsync(stream.AsRandomAccessStream());
        ct.ThrowIfCancellationRequested();
        if (!HeroBackdropDecode.FitsSource(header.PixelWidth, header.PixelHeight)) return (null, true, url);
        return (await ArtworkEffects.BlurEpisodeStillAsync(bytes, ct), true, url);
    }

    // The hero's size in DIPs and the screen's scale. Before the first layout, the window's width and the height the
    // hero is about to have; a hero that is in no window yet has no scale and uses the source up to the decode limit.
    private (double Width, double Height, double Scale) BackdropFrame()
        => (ActualWidth > 0 ? ActualWidth : XamlRoot?.Size.Width ?? 0,
            ActualHeight > 0 ? ActualHeight : MinHeight,
            XamlRoot?.RasterizationScale ?? 0);

    // Complete when it returns, so assigning it never blanks the layer.
    private async Task<BackdropPicture> DecodeBackdropAsync(byte[] bytes, string url, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes);
        var source = stream.AsRandomAccessStream();
        var header = await BitmapDecoder.CreateAsync(source);
        var sourceWidth = checked((int)header.OrientedPixelWidth);
        var sourceHeight = checked((int)header.OrientedPixelHeight);
        if (sourceWidth == 0 || sourceHeight == 0) throw new InvalidDataException("Invalid backdrop dimensions.");
        ct.ThrowIfCancellationRequested();
        source.Seek(0);
        var width = BackdropWidth(sourceWidth, sourceHeight);
        var bitmap = new BitmapImage { DecodePixelWidth = width };
        await bitmap.SetSourceAsync(source);
        return new(bitmap, sourceWidth, sourceHeight, width, url);
    }

    private int BackdropWidth(int sourceWidth, int sourceHeight)
    {
        var frame = BackdropFrame();
        return HeroBackdropDecode.Width(frame.Width, frame.Height, frame.Scale, sourceWidth, sourceHeight);
    }

    // The hero grew past the pixels of its backdrop: decode again at the next step. The picture stays until the sharper
    // one is ready, so nothing blanks or moves; a hero that shrinks keeps what it has.
    private async void GrowBackdrop()
    {
        if (!IsLoaded || XamlRoot == null || _backdropGrowth != null || _shownBackdrop is not { Picture: { } current } shown
            || !ReferenceEquals(shown.Layer.Source, current.Bitmap)) return;
        bool NeedsGrowth() => HeroBackdropDecode.Outgrown(current.DecodeWidth, BackdropWidth(current.SourceWidth, current.SourceHeight));
        if (!NeedsGrowth()) return;

        using var growth = new CancellationTokenSource();
        _backdropGrowth = growth;
        var ct = growth.Token;
        try
        {
            var (bytes, hidden, url) = await ReadBackdropAsync(shown.Item, ct);
            if (bytes == null || url == null || hidden != shown.Hidden || !NeedsGrowth()) return;
            var picture = await DecodeBackdropAsync(bytes, url, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(_shownBackdrop, shown) || hidden != HideBackdrop(shown.Item)
                || !ReferenceEquals(shown.Layer.Source, current.Bitmap) || !NeedsGrowth()) return;
            var wanted = BackdropWidth(picture.SourceWidth, picture.SourceHeight);
            var result = HeroBackdropDecode.AfterGrowth(current.DecodeWidth, picture.DecodeWidth, wanted, picture.SourceWidth);
            if (result == HeroBackdropDecode.GrowthResult.Keep) return;
            if (result == HeroBackdropDecode.GrowthResult.Replace)
            {
                _shownBackdrop = shown with { Picture = picture };
                shown.Layer.Source = picture.Bitmap;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { LocalLog.AppendException("ui_errors.txt", ex, "hero-backdrop-grow"); return; }
        finally { if (ReferenceEquals(_backdropGrowth, growth)) _backdropGrowth = null; }
        GrowBackdrop(); // Reconcile only after releasing the slot, including a discarded stale decode.
    }

    private void CancelBackdropGrowth()
    {
        _backdropGrowth?.Cancel();
        _backdropGrowth = null;
    }

    // A move to a screen with a larger scale changes no size of the hero's own.
    private void AttachScaleRoot()
    {
        DetachScaleRoot();
        _scaleRoot = XamlRoot;
        if (_scaleRoot != null) _scaleRoot.Changed += ScaleRoot_Changed;
    }

    private void DetachScaleRoot()
    {
        if (_scaleRoot != null) _scaleRoot.Changed -= ScaleRoot_Changed;
        _scaleRoot = null;
    }

    private void ScaleRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => GrowBackdrop();
}
