using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Api;

/// <summary>In-memory equality check for one viewer's discover rows. Never persist or log the header.</summary>
public sealed class DiscoverScope
{
    private readonly ApiRequestContext _owner;
    private readonly string _value;

    private DiscoverScope(ApiRequestContext owner, string value) => (_owner, _value) = (owner, value);

    internal static DiscoverScope? Read(ApiRequestContext owner, HttpResponseMessage response)
    {
        if (string.IsNullOrWhiteSpace(owner.ProfileId) ||
            !response.Headers.TryGetValues("X-Silo-Discover-Scope", out var values)) return null;
        using var iterator = values.GetEnumerator();
        if (!iterator.MoveNext()) return null;
        var value = iterator.Current.Trim();
        return value.Length == 0 || value.Contains(',') || iterator.MoveNext() ? null : new(owner, value);
    }

    public bool Matches(DiscoverScope? previous) =>
        previous != null && previous._owner == _owner && previous._value == _value;

    public bool Confirms(DiscoverScope? previous, Exception failure) =>
        failure is ApiException { StatusCode: 429 or >= 500 and <= 599 } && Matches(previous);
}

public partial class SiloApiClient
{
    internal async Task<BrowseCollection<DiscoverRow>> ReadDiscoverAsync(ApiRequestContext owner,
        Action<DiscoverScope?> observe, CancellationToken ct)
    {
        using var request = CreateContextBoundRequest(owner, HttpMethod.Get, Artwork.Append(RecommendationsApi.DiscoverPath, Services.ArtworkSurface.Row), null);
        using var localizedRead = LocalizedReads.Begin(request, ct);
        ct = localizedRead?.Token ?? ct;
        using var response = await SendWithRetryAsync(request, ct).ConfigureAwait(false);
        // Only the final HTTP response can confirm this read, including a rejected refresh.
        observe(DiscoverScope.Read(owner, response));
        var result = await ReadJsonResponseAsync<BrowseCollection<DiscoverRow>>(response, request, ct).ConfigureAwait(false);
        localizedRead?.EnsureCurrent();
        if (!IsCurrentContext(owner)) throw new OperationCanceledException("API context changed.", ct);
        return result ?? throw new InvalidDataException("Empty recommendations response.");
    }
}
