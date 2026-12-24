using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Api;

public partial class CatalogApi
{
    public async Task<bool> CanShowUnavailableEpisodesAsync(CancellationToken ct = default)
    {
        try
        {
            var capability = await ReadScopedResourceAsync<UnavailableEpisodesCapability>(
                "/api/v2/capabilities/unavailable-episodes", null, ct).ConfigureAwait(false);
            return capability.IsAvailable;
        }
        catch (ApiException ex) when (ex.StatusCode == 404)
        {
            return false;
        }
    }

    public async Task<EpisodesResponse> GetUnavailableEpisodesAsync(string seasonId, int? libraryId, CancellationToken ct = default)
        => new()
        {
            Episodes = (await ReadScopedAsync<Episode>(
                $"/api/v2/catalog/items/{Uri.EscapeDataString(seasonId)}/unavailable-episodes", libraryId, ct)
                .ConfigureAwait(false)).Items,
        };

    public Task<CatalogSeasonRequestState> GetSeasonRequestStateAsync(string seasonId, int? libraryId, CancellationToken ct = default)
        => ReadScopedResourceAsync<CatalogSeasonRequestState>(
            $"/api/v2/catalog/items/{Uri.EscapeDataString(seasonId)}/request-state", libraryId, ct);
}
