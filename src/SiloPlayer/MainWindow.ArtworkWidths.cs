using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;

namespace SiloPlayer;

// Artwork is read at the width it is drawn at (official #2627). The window reports its size, scale and poster size
// here; the reads pick them up when they are built, so a resize costs nothing and reloads nothing.
public sealed partial class MainWindow
{
    private XamlRoot? _artworkScaleRoot;

    private void ReportArtworkViewport()
    {
        if (_windowClosed || RootGrid.ActualWidth <= 0 || RootGrid.ActualHeight <= 0 || RootGrid.XamlRoot is not { } root) return;
        if (!ReferenceEquals(_artworkScaleRoot, root))
        {
            _artworkScaleRoot = root;
            // Moving to a display with another scale need not change the layout size.
            root.Changed += (_, _) => ReportArtworkViewport();
        }
        var window = new ArtworkWindow(RootGrid.ActualWidth, RootGrid.ActualHeight, root.RasterizationScale,
            _uiCustomizationService?.CardPresentation.PosterSize);
        if (_apiClient is { } client && client.Artwork.Window != window) client.Artwork.Window = window;
    }

    private Task LearnArtworkWidthsAsync(CancellationToken ct) => new ImagesApi(_apiClient).ReadCapabilitiesAsync(ct);

    private void OnArtworkCapabilitiesChanged(string server, SiloPlayer.Core.Models.Images.ArtworkLadders? ladders)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_windowClosed) return;
            var settings = _settingsService.Load();
            var saved = settings.ArtworkLadders.GetValueOrDefault(server);
            if (JsonSerializer.Serialize(saved) == JsonSerializer.Serialize(ladders)) return;
            if (ladders is null) settings.ArtworkLadders.Remove(server);
            else settings.ArtworkLadders[server] = ladders;
            _ = SaveArtworkWidthsAsync(settings);
        });
    }

    private async Task SaveArtworkWidthsAsync(SiloPlayer.Core.Models.AppSettings settings)
    {
        try { await _settingsService.SaveInBackground(settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LocalLog.AppendException("catalog_errors.txt", ex, "artwork_widths_save"); }
    }
}
