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
    public long AccessGeneration => client.CaptureContext().AccessGeneration;
    private Services.TasteSeedPages? _tasteSeedPages;
    public Services.TasteSeedPages TasteSeedPages => LazyInitializer.EnsureInitialized(ref _tasteSeedPages, () => new Services.TasteSeedPages(this));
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

    // "Pick what you love". Every read and write is bound to the profile that drew the picker (official #6451).

    public bool IsCurrentIdentityContext(ApiIdentityContext owner) => client.IsCurrentIdentityContext(owner);

    /// <summary>One page of the lineup, by the server's cursor.</summary>
    public async Task<TasteSeedItemsPage> GetTasteSeedPageAsync(ApiIdentityContext owner, int limit, string? cursor,
        CancellationToken ct = default)
    {
        var path = $"/api/v2/recommendations/taste-seed/items?limit={Math.Clamp(limit, 1, 60)}";
        if (!string.IsNullOrEmpty(cursor)) path += "&cursor=" + Uri.EscapeDataString(cursor);
        var artwork = client.Artwork.QueryFor(cursor, ArtworkSurface.TasteSeed);
        var page = await client.SendIdentityBoundRequestAsync<TasteSeedLineup>(owner, HttpMethod.Get,
            ArtworkWidths.Append(path, artwork), null, ct);
        // Reject the whole page before the shared read can cache a partial or unusable lineup.
        if (page.Items == null || page.Items.Any(item => string.IsNullOrWhiteSpace(item?.ContentId)))
            throw new InvalidDataException("Invalid taste seed items");
        var items = page.Items.DistinctBy(item => item.ContentId, StringComparer.Ordinal).ToList();
        foreach (var item in items)
        {
            item.Genres ??= [];
            item.Genres.RemoveAll(genre => genre == null);
        }
        return new() { Items = items, NextCursor = string.IsNullOrEmpty(page.Page?.NextCursor) ? null : page.Page.NextCursor };
    }

    public Task<TasteSeedSubmitResponse> SubmitTasteSeedAsync(ApiIdentityContext owner, IReadOnlyList<string> itemIds,
        CancellationToken ct = default)
        => client.SendIdentityBoundRequestAsync<TasteSeedSubmitResponse>(owner, HttpMethod.Post,
            "/api/v2/recommendations/taste-seed", new Dictionary<string, object?> { ["item_ids"] = itemIds.ToArray() }, ct);

    public Task RemoveFavoriteAsync(ApiIdentityContext owner, string itemId, CancellationToken ct = default)
        => client.SendIdentityBoundNoContentAsync(owner, HttpMethod.Delete,
            $"/api/v2/favorites/{Uri.EscapeDataString(itemId)}", null, ct);

    /// <summary>The newest favorites. Presence proves membership; absence from this one page proves nothing.</summary>
    public async Task<List<string>> GetNewestFavoriteIdsAsync(ApiIdentityContext owner, int limit, CancellationToken ct = default)
        => (await client.SendIdentityBoundRequestAsync<BrowseCollection<MediaItem>>(owner, HttpMethod.Get,
            $"/api/v2/favorites?limit={limit}", null, ct)).Items.Select(item => item.ContentId).ToList();

    public async Task<bool> SupportsFavoriteMembershipAsync(ApiIdentityContext owner, CancellationToken ct = default)
        => (await client.SendIdentityBoundRequestAsync<TasteSeedListsCapability>(owner, HttpMethod.Get,
            "/api/v2/capabilities/personal-lists", null, ct)).MembershipSupported;

    /// <summary>Whether the title is a favorite, or null when the answer is for another title or carries no flag.</summary>
    public async Task<bool?> ReadFavoriteMembershipAsync(ApiIdentityContext owner, string itemId, CancellationToken ct = default)
    {
        var answer = await client.SendIdentityBoundRequestAsync<TasteSeedMembership>(owner, HttpMethod.Get,
            $"/api/v2/favorites/{Uri.EscapeDataString(itemId)}/membership", null, ct);
        return answer.ItemId == itemId ? answer.IsMember : null;
    }

    // Unlike BrowseCollection, distinguish a missing items field from an empty lineup.
    internal sealed class TasteSeedLineup
    {
        public List<MediaItem>? Items { get; set; }
        public BrowsePage? Page { get; set; }
    }

    private sealed class TasteSeedListsCapability { public bool MembershipSupported { get; set; } }
    private sealed class TasteSeedMembership { public string? ItemId { get; set; } public bool? IsMember { get; set; } }
}

public sealed class TasteSeedItemsPage
{
    public List<MediaItem> Items { get; set; } = [];
    public string? NextCursor { get; set; }
}

public sealed class TasteSeedSubmitResponse
{
    public int Added { get; set; }
}
