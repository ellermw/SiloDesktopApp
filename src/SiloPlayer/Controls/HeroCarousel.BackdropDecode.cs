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
    private sealed record ShownBackdrop(MediaItem Item, BackdropImage Layer, BackdropPicture Picture);

    // The decoded picture last put on screen; it counts only while its layer still holds it.
    private ShownBackdrop? _shownBackdrop;
    private CancellationTokenSource? _backdropGrowth;
    private int _growingWidth;
    private XamlRoot? _scaleRoot;

    private async Task<byte[]?> ReadBackdropAsync(MediaItem item, CancellationToken ct)
    {
        var imageService = App.Services.GetRequiredService<ImageService>();
        var httpClient = App.Services.GetRequiredService<HttpClient>();
        var bytes = await imageService.GetImageAsync(item.ContentId, "backdrop", item.BackdropUrl!, httpClient, ct);
        if (ct.IsCancellationRequested || bytes == null) return null;

        _spoilerPreferences ??= App.Services.GetService<EpisodeSpoilerPreferences>();
        if (item.Type == "episode" && _spoilerPreferences != null) await _spoilerPreferences.EnsureLoadedAsync(ct);
        return EpisodeSpoilerPolicy.HideImage(item.Type, item.BackdropIsEpisodeStill, item.UserState?.Played, item.UserState?.IsInProgress, item.PositionSeconds, _spoilerPreferences?.HideImages == true)
            ? await ArtworkEffects.BlurEpisodeStillAsync(bytes, ct)
            : bytes;
    }

    // The hero's size in DIPs and the screen's scale. Before the first layout, the window's width and the height the
    // hero is about to have; a hero that is in no window yet has no scale and decodes whole.
    private (double Width, double Height, double Scale) BackdropFrame()
        => (ActualWidth > 0 ? ActualWidth : XamlRoot?.Size.Width ?? 0,
            ActualHeight > 0 ? ActualHeight : MinHeight,
            XamlRoot?.RasterizationScale ?? 0);

    private int BackdropWidth(int sourceWidth, int sourceHeight)
    {
        var (width, height, scale) = BackdropFrame();
        return HeroBackdropDecode.Width(width, height, scale, sourceWidth, sourceHeight);
    }

    // Complete when it returns, so assigning it never blanks the layer.
    private async Task<BackdropPicture> DecodeBackdropAsync(byte[] bytes, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes);
        var source = stream.AsRandomAccessStream();
        int sourceWidth = 0, sourceHeight = 0;
        try
        {
            var header = await BitmapDecoder.CreateAsync(source);
            sourceWidth = (int)header.OrientedPixelWidth;
            sourceHeight = (int)header.OrientedPixelHeight;
        }
        catch (Exception) { /* A picture whose size cannot be read is decoded whole. */ }
        ct.ThrowIfCancellationRequested();
        source.Seek(0);
        var width = BackdropWidth(sourceWidth, sourceHeight);
        var bitmap = new BitmapImage { DecodePixelWidth = width };
        await bitmap.SetSourceAsync(source);
        return new(bitmap, sourceWidth, sourceHeight, width);
    }

    // The hero grew past the pixels of its backdrop: decode again at the next step. The picture stays until the sharper
    // one is ready, so nothing blanks or moves; a hero that shrinks keeps what it has.
    private async void GrowBackdrop()
    {
        if (!IsLoaded || XamlRoot == null || _shownBackdrop is not { } shown
            || !ReferenceEquals(shown.Layer.Source, shown.Picture.Bitmap)) return;
        var wanted = BackdropWidth(shown.Picture.SourceWidth, shown.Picture.SourceHeight);
        if (!HeroBackdropDecode.Outgrown(shown.Picture.DecodeWidth, wanted)) return;
        if (_backdropGrowth != null && !HeroBackdropDecode.Outgrown(_growingWidth, wanted)) return;

        CancelBackdropGrowth();
        using var growth = new CancellationTokenSource();
        _backdropGrowth = growth;
        _growingWidth = wanted;
        var ct = growth.Token;
        try
        {
            var bytes = await ReadBackdropAsync(shown.Item, ct);
            if (bytes == null) return;
            var picture = await DecodeBackdropAsync(bytes, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(shown.Layer.Source, shown.Picture.Bitmap)) return;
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
