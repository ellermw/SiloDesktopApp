using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Api;

public partial class CatalogApi
{
    private readonly SemaphoreSlim _unavailableCapabilityRead = new(1);
    private (ApiRequestContext Context, bool Available)? _unavailableCapability;

    public async Task<bool> CanShowUnavailableEpisodesAsync(CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        await _unavailableCapabilityRead.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Catalog scope changed.", ct);
            if (_unavailableCapability is { } cached && cached.Context == context) return cached.Available;
            bool available;
            try
            {
                var capability = await client.SendRequestAsync<UnavailableEpisodesCapability>(context, HttpMethod.Get,
                    "/api/v2/capabilities/unavailable-episodes", null, ct).ConfigureAwait(false);
                available = capability.IsAvailable;
            }
            catch (ApiException ex) when (ex.StatusCode == 404) { available = false; }
            if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Catalog scope changed.", ct);
            _unavailableCapability = (context, available);
            return available;
        }
        finally { _unavailableCapabilityRead.Release(); }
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
