using System.Globalization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

public partial class CatalogApi
{
    public async Task<SeasonsResponse> GetSeasonsAsync(string seriesId, int? libraryId, CancellationToken ct = default)
        => new() { Seasons = (await ReadScopedAsync<Season>($"/api/v2/catalog/series/{Uri.EscapeDataString(seriesId)}/seasons", libraryId, ct, ArtworkSurface.Seasons)).Items };

    public async Task<EpisodesResponse> GetEpisodesAsync(string seriesId, int seasonNumber, int? libraryId, CancellationToken ct = default,
        ArtworkSurface artwork = ArtworkSurface.Episodes)
        => new() { Episodes = (await ReadScopedAsync<Episode>($"/api/v2/catalog/series/{Uri.EscapeDataString(seriesId)}/seasons/{seasonNumber}/episodes", libraryId, ct, artwork)).Items };

    public async Task<EpisodesResponse> GetItemEpisodesAsync(string seasonContentId, int? libraryId, CancellationToken ct = default)
        => new() { Episodes = (await ReadScopedAsync<Episode>($"/api/v2/catalog/items/{Uri.EscapeDataString(seasonContentId)}/episodes", libraryId, ct, ArtworkSurface.Episodes)).Items };

    private Task<BrowseCollection<T>> ReadScopedAsync<T>(string path, int? libraryId, CancellationToken ct, ArtworkSurface artwork)
        => ReadScopedResourceAsync<BrowseCollection<T>>(path, libraryId, ct, client.Artwork.Query(artwork));

    private async Task<T> ReadScopedResourceAsync<T>(string path, int? libraryId, CancellationToken ct, string artwork = "")
    {
        var context = client.CaptureContext();
        var result = await client.SendRequestAsync<T>(context, HttpMethod.Get, ArtworkWidths.Append(LibraryScopedPath(path, libraryId), artwork), null, ct)
            .ConfigureAwait(false);
        if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Catalog scope changed.", ct);
        return result;
    }

    private static string LibraryScopedPath(string path, int? libraryId)
        => libraryId.HasValue ? path + "?library_id=" + libraryId.Value.ToString(CultureInfo.InvariantCulture) : path;
}
