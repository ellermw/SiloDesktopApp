using System.Text.Json.Serialization;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Api;

/// <summary>One server-defined custom card overlay (official AdminCustomOverlay, #6447). Definitions are made over the API only.</summary>
public sealed record AdminCustomOverlay
{
    public string Slug { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Description { get; init; }
    /// <summary>"items" (an explicit title list) or "collection".</summary>
    public string Source { get; init; } = "";
    /// <summary>The tool that keeps the title list in sync, when it named itself.</summary>
    public string? ManagedBy { get; init; }
    public long ItemCount { get; init; }
    public bool DefaultEnabled { get; init; }
    public string DefaultPosition { get; init; } = "";
    /// <summary>Guards this row's next change or delete.</summary>
    [JsonPropertyName("etag")] public string? ETag { get; init; }
    public string? LastErrorCode { get; init; }
    public override string ToString() => nameof(AdminCustomOverlay);
}

public sealed class AdminCustomOverlayList
{
    public List<AdminCustomOverlay>? Items { get; set; }
}

/// <summary>The one thing a row's control changes; the other member is not sent.</summary>
public sealed record AdminCustomOverlayPatch(string? DefaultPosition = null, bool? DefaultEnabled = null)
{
    public Dictionary<string, object?> Body()
    {
        var body = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (DefaultPosition != null) body["default_position"] = DefaultPosition;
        if (DefaultEnabled != null) body["default_enabled"] = DefaultEnabled;
        return body;
    }
}

public sealed partial class AdminAppearanceApi
{
    private const string CustomOverlaysPath = "/api/v2/admin/overlays";

    /// <summary>The server's stable slug rule; anything else never becomes part of a path.</summary>
    public static bool IsCustomOverlaySlug(string? slug) => slug is { Length: > 0 and <= 48 } && slug[0] != '-' &&
        slug.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    public async Task<IReadOnlyList<AdminCustomOverlay>> GetCustomOverlaysAsync(MonitorAuthorityLease lease, CancellationToken cancellation = default)
    {
        var list = await client.AdminLibrarySendAsync<AdminCustomOverlayList>(lease, HttpMethod.Get, CustomOverlaysPath, ct: cancellation).ConfigureAwait(false);
        var items = list.Items ?? throw new InvalidDataException("The custom overlay list is missing its items.");
        return items.Where(overlay => overlay != null && IsCustomOverlaySlug(overlay.Slug)).DistinctBy(overlay => overlay.Slug).ToArray();
    }

    /// <summary>One row with its entity tag, for a list that carried none.</summary>
    public Task<AdminCustomOverlay> GetCustomOverlayAsync(MonitorAuthorityLease lease, string slug, CancellationToken cancellation = default)
        => client.AdminCustomOverlaySendAsync(lease, HttpMethod.Get, CustomOverlayPath(slug), slug, null, null, cancellation);

    /// <summary>Sent once, guarded by the row's entity tag; the answer is the row with its next tag.</summary>
    public Task<AdminCustomOverlay> UpdateCustomOverlayAsync(MonitorAuthorityLease lease, string slug, string? etag,
        AdminCustomOverlayPatch patch, CancellationToken cancellation = default)
        => client.AdminCustomOverlaySendAsync(lease, HttpMethod.Patch, CustomOverlayPath(slug), slug, patch.Body(),
            AdminValidators.RequireStrong(etag), cancellation);

    public Task DeleteCustomOverlayAsync(MonitorAuthorityLease lease, string slug, string? etag, CancellationToken cancellation = default)
        => client.AdminCustomOverlayDeleteAsync(lease, CustomOverlayPath(slug), AdminValidators.RequireStrong(etag), cancellation);

    private static string CustomOverlayPath(string slug) => IsCustomOverlaySlug(slug)
        ? CustomOverlaysPath + "/" + slug
        : throw new ArgumentException("Invalid custom overlay slug.", nameof(slug));

    /// <summary>What a failed change or delete says: the server's own words, else the official fallback.</summary>
    public static string CustomOverlayErrorText(Exception error, bool delete)
    {
        var fallback = AdminAppearanceText.T(delete
            ? "web.admin.settings.appearance.customOverlays.error.deleteFailed"
            : "web.admin.settings.appearance.customOverlays.error.updateFailed");
        if (error is not ApiException api) return fallback;
        var text = api.FieldErrors.Select(field => field.Detail).FirstOrDefault(detail => !string.IsNullOrWhiteSpace(detail))
            ?? api.ProblemDetail ?? api.ProblemTitle;
        return Bound(text) ?? fallback;
    }
}
