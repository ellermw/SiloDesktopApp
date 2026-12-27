using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Api;

public partial class CatalogApi
{
    // An administrator can turn the feature on or off while the app is open, so the answer ages
    // out after the official client's minute (useUnavailableEpisodesAvailable).
    private static readonly TimeSpan UnavailableCapabilityLifetime = TimeSpan.FromSeconds(60);
    internal TimeProvider UnavailableCapabilityClock { get; set; } = TimeProvider.System;
    private readonly SemaphoreSlim _unavailableCapabilityRead = new(1);
    private (ApiRequestContext Context, bool Available, long ReadAt)? _unavailableCapability;

    public async Task<bool> CanShowUnavailableEpisodesAsync(CancellationToken ct = default)
    {
        var context = client.CaptureContext();
        await _unavailableCapabilityRead.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Catalog scope changed.", ct);
            if (_unavailableCapability is { } cached && cached.Context == context
                && UnavailableCapabilityClock.GetElapsedTime(cached.ReadAt) < UnavailableCapabilityLifetime) return cached.Available;
            bool available;
            try
            {
                var capability = await client.SendRequestAsync<UnavailableEpisodesCapability>(context, HttpMethod.Get,
                    "/api/v2/capabilities/unavailable-episodes", null, ct).ConfigureAwait(false);
                available = capability.IsAvailable;
            }
            catch (ApiException ex) when (ex.StatusCode == 404) { available = false; }
            if (!client.IsCurrentContext(context)) throw new OperationCanceledException("Catalog scope changed.", ct);
            _unavailableCapability = (context, available, UnavailableCapabilityClock.GetTimestamp());
            return available;
        }
        finally { _unavailableCapabilityRead.Release(); }
    }

    public async Task<EpisodesResponse> GetUnavailableEpisodesAsync(string seasonId, int? libraryId, CancellationToken ct = default)
        => new()
        {
            Episodes = (await ReadScopedAsync<Episode>(
                $"/api/v2/catalog/items/{Uri.EscapeDataString(seasonId)}/unavailable-episodes", libraryId, ct, SiloPlayer.Core.Services.ArtworkSurface.Episodes)
                .ConfigureAwait(false)).Items,
        };

    public Task<CatalogSeasonRequestState> GetSeasonRequestStateAsync(string seasonId, int? libraryId, CancellationToken ct = default)
        => ReadScopedResourceAsync<CatalogSeasonRequestState>(
            $"/api/v2/catalog/items/{Uri.EscapeDataString(seasonId)}/request-state", libraryId, ct);
}
