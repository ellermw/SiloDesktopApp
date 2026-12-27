using System.Globalization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

public partial class CatalogApi
{
    /// <summary>Library-scoped item details bound to an identity, so a reconnect does not end an editor's read.</summary>
    public Task<MediaItemDetail> GetItemDetailAsync(ApiIdentityContext owner, string contentId, int? libraryId, CancellationToken ct)
        => client.SendIdentityBoundRequestAsync<MediaItemDetail>(owner, HttpMethod.Get,
            client.Artwork.Append(LibraryScopedPath($"/api/v2/catalog/items/{Uri.EscapeDataString(contentId)}", libraryId), ArtworkSurface.Detail), null, ct);

    /// <summary>Library-scoped item details used by the recommendation listening deck.</summary>
    public Task<MediaItemDetail> GetItemDetailAsync(string contentId, int? libraryId, CancellationToken ct = default)
        => GetItemDetailAsync(contentId, libraryId, ct, ArtworkSurface.Detail);

    public async Task<MediaItemDetail> GetItemDetailAsync(string contentId, int? libraryId, CancellationToken ct, ArtworkSurface artwork)
    {
        var context = client.CaptureContext();
        var path = $"/api/v2/catalog/items/{Uri.EscapeDataString(contentId)}";
        if (libraryId.HasValue)
            path += "?library_id=" + Uri.EscapeDataString(libraryId.Value.ToString(CultureInfo.InvariantCulture));
        var result = await client.SendRequestAsync<MediaItemDetail>(context, HttpMethod.Get, client.Artwork.Append(path, artwork), null, ct);
        if (!client.IsCurrentContext(context))
            throw new OperationCanceledException("Hero detail authority changed.", ct);
        return result;
    }
}
