using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

public class RecommendationsApi(SiloApiClient client)
{
    internal const string DiscoverPath = "/api/v2/recommendations/discover";
    public long LanguageGeneration => client.LocalizedReads.Generation;
    public ApiRequestContext CaptureContext() => client.CaptureContext();
    public ApiIdentityContext CaptureIdentityContext() => client.CaptureIdentityContext();
    public bool IsCurrentContext(ApiRequestContext context) => client.IsCurrentContext(context);
    public Task<RecommendationsResponse> GetForYouRowsAsync(CancellationToken ct = default)
        => GetForYouRowsAsync(CaptureContext(), ct);

    public async Task<RecommendationsResponse> GetForYouRowsAsync(ApiRequestContext owner, CancellationToken ct = default)
        => new() { Rows = (await client.SendRequestAsync<BrowseCollection<RecommendationRow>>(owner,
            HttpMethod.Get, client.Artwork.Append("/api/v2/recommendations/for-you/rows", ArtworkSurface.Row), null, ct)).Items };

    public Task<SimilarResponse> GetSimilarAsync(string itemId, CancellationToken ct = default)
        => client.GetAsync<SimilarResponse>(client.Artwork.Append($"/api/v2/recommendations/similar/{Uri.EscapeDataString(itemId)}", ArtworkSurface.Row), ct);

    public Task<TasteProfileResponse> GetTasteProfileAsync(CancellationToken ct = default)
        => client.GetAsync<TasteProfileResponse>("/api/v2/recommendations/taste-profile", ct);

    public Task<DiscoverResponse> GetDiscoverAsync(CancellationToken ct = default)
        => GetDiscoverAsync(CaptureContext(), _ => { }, ct);

    public async Task<DiscoverResponse> GetDiscoverAsync(ApiRequestContext owner, Action<DiscoverScope?> observe,
        CancellationToken ct = default)
        => new() { Rows = (await client.ReadDiscoverAsync(owner, observe, ct)).Items };

    public Task<RecommendationSectionResponse> GetSectionAsync(string kind, string? key = null, CancellationToken ct = default)
    {
        var path = $"/api/v2/recommendations/section/{Uri.EscapeDataString(kind)}";
        if (!string.IsNullOrWhiteSpace(key))
            path += $"?key={Uri.EscapeDataString(key)}";
        return client.GetAsync<RecommendationSectionResponse>(client.Artwork.Append(path, ArtworkSurface.Grid), ct);
    }

    public async Task<TasteSeedItemsPage> GetTasteSeedItemsAsync(int limit = 30, int offset = 0,
        CancellationToken ct = default)
    {
        var page = await BrowseV2.WindowAsync<MediaItem>(client, client.Artwork.Append("/api/v2/recommendations/taste-seed/items", ArtworkSurface.TasteSeed), Math.Clamp(limit, 1, 60), offset, ct);
        return new() { Items = page.Items, NextOffset = page.Page?.HasMore == true ? Math.Max(0, offset) + page.Items.Count : null };
    }

    public Task<TasteSeedSubmitResponse> SubmitTasteSeedAsync(IEnumerable<string> itemIds,
        CancellationToken ct = default)
        => client.PostAsync<TasteSeedSubmitResponse>("/api/v2/recommendations/taste-seed",
            new Dictionary<string, object?> { ["item_ids"] = itemIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToArray() },
            ct);
}

public sealed class TasteSeedItemsPage
{
    public List<MediaItem> Items { get; set; } = [];
    public int? NextOffset { get; set; }
}

public sealed class TasteSeedSubmitResponse
{
    public int Added { get; set; }
}
