using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

public partial class SiloApiClient
{
    /// <summary>One custom overlay row, read or changed under the admin lease. Only the read may refresh an expired token.</summary>
    internal Task<AdminCustomOverlay> AdminCustomOverlaySendAsync(MonitorAuthorityLease lease, HttpMethod method, string path, string slug,
        object? body, string? ifMatch, CancellationToken cancellation) => AdminLibraryWithinDeadlineAsync(lease, cancellation, async token =>
    {
        lease.ThrowIfRetired();
        using var request = CreateContextBoundRequest(lease.Context, method, path, body,
            ifMatch == null ? null : new Dictionary<string, string> { ["If-Match"] = ifMatch });
        using var response = await SendWithRetryAsync(request, token, allowTokenRefresh: method == HttpMethod.Get).ConfigureAwait(false);
        lease.ThrowIfRetired();
        if (!response.IsSuccessStatusCode)
            await AdminLibraryThrowBoundedErrorAsync(response, request, lease, token).ConfigureAwait(false);
        var bytes = await AdminLibraryReadBoundedAsync(response.Content, lease, AdminLibraryJsonLimit, token).ConfigureAwait(false);
        lease.ThrowIfRetired();
        var overlay = JsonSerializer.Deserialize<AdminCustomOverlay>(bytes, JsonOptions);
        if (overlay == null || overlay.Slug != slug) throw new InvalidDataException("The server did not answer with the custom overlay.");
        if (string.IsNullOrEmpty(overlay.ETag)) overlay.ETag = response.Headers.ETag?.ToString();
        return overlay;
    });

    internal Task AdminCustomOverlayDeleteAsync(MonitorAuthorityLease lease, string path, string ifMatch, CancellationToken cancellation)
        => AdminLibraryWithinDeadlineAsync(lease, cancellation, async token =>
    {
        lease.ThrowIfRetired();
        using var request = CreateContextBoundRequest(lease.Context, HttpMethod.Delete, path, null,
            new Dictionary<string, string> { ["If-Match"] = ifMatch });
        using var response = await SendWithRetryAsync(request, token, allowTokenRefresh: false).ConfigureAwait(false);
        lease.ThrowIfRetired();
        if (!response.IsSuccessStatusCode)
            await AdminLibraryThrowBoundedErrorAsync(response, request, lease, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NoContent)
            throw new InvalidDataException("The server did not confirm the deletion.");
        return true;
    });
}
