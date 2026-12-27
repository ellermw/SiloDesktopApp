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
    private sealed record BackdropPicture(BitmapImage Bitmap, int SourceWidth, int SourceHeight, int DecodeWidth);
    private sealed record ShownBackdrop(MediaItem Item, BackdropImage Layer, BackdropPicture? Picture,
        bool Hidden, string? Artwork, string? Placeholder);

    // The decoded picture last put on screen; it counts only while its layer still holds it.
    private ShownBackdrop? _shownBackdrop;
    private ShownBackdrop? _outgoingBackdrop;
    private CancellationTokenSource? _backdropGrowth;
    private XamlRoot? _scaleRoot;

    private bool HideBackdrop(MediaItem item) => EpisodeSpoilerPolicy.HideImage(item.Type, item.BackdropIsEpisodeStill,
        item.UserState?.Played, item.UserState?.IsInProgress, item.PositionSeconds, _spoilerPreferences?.HideImages == true);

    private static string? ArtworkKey(MediaItem item) => string.IsNullOrEmpty(item.BackdropUrl)
        ? null : ImageService.NormalizeImageUrlForCache(item.BackdropUrl);

    // Both layers can be visible. A renewed signature or a new thumbhash does not make an exposed still safe.
    private void RemoveExposedStill(ref ShownBackdrop? layer)
    {
        if (layer is not { Hidden: false } shown) return;
        if (!HideBackdrop(shown.Item) && _items?.Any(item => HideBackdrop(item) &&
            (item.ContentId == shown.Item.ContentId || (shown.Artwork != null && shown.Artwork == ArtworkKey(item))
                || (shown.Placeholder != null && shown.Placeholder == item.BackdropThumbhash))) != true) return;
        layer = null;
        shown.Layer.ClearValue(BackdropImage.SourceProperty);
    }

    private void ShowBackdrop(MediaItem item)
    {
        CancelBackdropLoad(clearImages: false);
        RemoveExposedStill(ref _outgoingBackdrop);
        RemoveExposedStill(ref _shownBackdrop);
        var hidden = HideBackdrop(item);
        if (_shownBackdrop is { } shown && shown.Item.ContentId == item.ContentId && shown.Hidden == hidden
            && (shown.Picture != null ? shown.Artwork == ArtworkKey(item)
                : string.IsNullOrEmpty(item.BackdropUrl) && shown.Placeholder == (hidden ? null : item.BackdropThumbhash)))
        {
            _shownBackdrop = shown with { Item = item };
            GrowBackdrop();
            return;
        }

        _ = LoadBackdropAsync(item, _imageLoadGate.BeginNextLoad());
    }

    private async Task<byte[]?> ReadBackdropAsync(MediaItem item, bool hidden, CancellationToken ct)
    {
        var imageService = App.Services.GetRequiredService<ImageService>();
        var httpClient = App.Services.GetRequiredService<HttpClient>();
        var bytes = await imageService.GetImageAsync(item.ContentId, "backdrop", item.BackdropUrl!, httpClient, ct);
        if (ct.IsCancellationRequested || bytes == null) return null;

        return hidden ? await ArtworkEffects.BlurEpisodeStillAsync(bytes, ct) : bytes;
    }

    // The hero's size in DIPs and the screen's scale. Before the first layout, the window's width and the height the
    // hero is about to have; without a scale the source is still subject to the decode budget.
    private (double Width, double Height, double Scale) BackdropFrame()
        => (ActualWidth > 0 ? ActualWidth : XamlRoot?.Size.Width ?? 0,
            ActualHeight > 0 ? ActualHeight : MinHeight,
            XamlRoot?.RasterizationScale ?? 0);

    private int BackdropWidth(int sourceWidth, int sourceHeight)
    {
        var (width, height, scale) = BackdropFrame();
        return HeroBackdropDecode.Width(width, height, scale, sourceWidth, sourceHeight);
    }

    // Check at the point of publication: the frame can change in either direction during SetSourceAsync.
    private bool FitsBackdropFrame(BackdropPicture picture)
        => picture.DecodeWidth == BackdropWidth(picture.SourceWidth, picture.SourceHeight);

    // Complete when it returns, so assigning it never blanks the layer.
    private async Task<BackdropPicture> DecodeBackdropAsync(byte[] bytes, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes);
        var source = stream.AsRandomAccessStream();
        var header = await BitmapDecoder.CreateAsync(source);
        var sourceWidth = checked((int)header.OrientedPixelWidth);
        var sourceHeight = checked((int)header.OrientedPixelHeight);
        if (sourceWidth <= 0 || sourceHeight <= 0) throw new InvalidDataException("Invalid backdrop dimensions.");

        ct.ThrowIfCancellationRequested();
        source.Seek(0);
        var width = BackdropWidth(sourceWidth, sourceHeight);
        var bitmap = new BitmapImage
        {
            DecodePixelWidth = width,
            DecodePixelHeight = HeroBackdropDecode.Height(width, sourceWidth, sourceHeight)
        };
        await bitmap.SetSourceAsync(source);
        return new(bitmap, sourceWidth, sourceHeight, width);
    }

    // The hero grew past the pixels of its backdrop: decode again at the next step. The picture stays until the sharper
    // one is ready, so nothing blanks or moves; a hero that shrinks keeps what it has.
    private async void GrowBackdrop()
    {
        if (!IsLoaded || XamlRoot == null || _imageCts != null || _shownBackdrop is not { Picture: { } current } shown
            || !ReferenceEquals(shown.Layer.Source, current.Bitmap) || shown.Hidden != HideBackdrop(shown.Item)) return;
        var wanted = BackdropWidth(current.SourceWidth, current.SourceHeight);
        if (!HeroBackdropDecode.Outgrown(current.DecodeWidth, wanted))
        {
            CancelBackdropGrowth();
            return;
        }
        if (_backdropGrowth != null) return; // The running decode rechecks the frame before returning.

        using var growth = new CancellationTokenSource();
        _backdropGrowth = growth;
        var ct = growth.Token;
        try
        {
            if (shown.Item.Type == "episode" && _spoilerPreferences != null) await _spoilerPreferences.EnsureLoadedAsync(ct);
            if (ct.IsCancellationRequested || shown.Hidden != HideBackdrop(shown.Item)) return;
            var bytes = await ReadBackdropAsync(shown.Item, shown.Hidden, ct);
            if (bytes == null) return;
            BackdropPicture picture;
            do
            {
                picture = await DecodeBackdropAsync(bytes, ct);
                if (ct.IsCancellationRequested || !ReferenceEquals(_backdropGrowth, growth) || !ReferenceEquals(_shownBackdrop, shown)
                    || !ReferenceEquals(shown.Layer.Source, current.Bitmap) || shown.Hidden != HideBackdrop(shown.Item)) return;
            } while (!FitsBackdropFrame(picture));
            if (!HeroBackdropDecode.Outgrown(current.DecodeWidth, picture.DecodeWidth)) return;
            _shownBackdrop = shown with { Picture = picture };
            shown.Layer.Source = picture.Bitmap;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { LocalLog.AppendException("ui_errors.txt", ex, "hero-backdrop-grow"); }
        finally { if (ReferenceEquals(_backdropGrowth, growth)) _backdropGrowth = null; }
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
