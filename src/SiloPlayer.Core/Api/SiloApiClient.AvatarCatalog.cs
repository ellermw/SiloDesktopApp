using System.Text.Json;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

public partial class SiloApiClient
{
    private sealed record AvatarCatalog(ApiIdentityContext Owner, string Locale, DateTimeOffset Expires,
        IReadOnlyList<FarmAvatarCategory> Categories);

    private volatile AvatarCatalog? _avatarCatalog;

    /// <summary>Discovery is optional even on servers that accept farm avatar writes.</summary>
    public async Task<IReadOnlyList<FarmAvatarCategory>> GetAvatarCatalogAsync(
        ApiIdentityContext owner, string locale, CancellationToken ct = default, bool refresh = false)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsCurrentIdentityContext(owner)) throw new OperationCanceledException(ct);
        if (!refresh && _avatarCatalog is { } cached && cached.Owner == owner && cached.Locale == locale &&
            cached.Expires > DateTimeOffset.UtcNow) return cached.Categories;

        var response = await SendIdentityBoundRequestAsync<JsonElement>(owner, HttpMethod.Get,
            "/api/v2/profiles/avatar-catalog?locale=" + Uri.EscapeDataString(locale), null, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!IsCurrentIdentityContext(owner)) throw new OperationCanceledException(ct);
        var categories = FarmAvatars.FromCatalog(response);
        if (!ReferenceEquals(categories, FarmAvatars.Categories))
            _avatarCatalog = new(owner, locale, DateTimeOffset.UtcNow.AddMinutes(5), categories);
        return categories;
    }
}
