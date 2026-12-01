using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

public partial class SiloApiClient
{
    // Shared by the viewer and admin APIs on this client.
    private long _serverCollectionsWriteGeneration;
    internal long ServerCollectionsWriteGeneration => Interlocked.Read(ref _serverCollectionsWriteGeneration);
    internal void RecordServerCollectionsWrite() => Interlocked.Increment(ref _serverCollectionsWriteGeneration);

    internal Task<byte[]> AdminCollectionImageAsync(MonitorAuthorityLease lease, string url, CancellationToken ct) =>
        AdminLibraryWithinDeadlineAsync(lease, ct, async token =>
        {
            var origin = new Uri(lease.Context.BaseUrl.TrimEnd('/') + "/");
            if (!Uri.TryCreate(origin, url, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
                throw new InvalidDataException("Invalid collection artwork.");
            var sameOrigin = uri.Scheme == origin.Scheme && uri.Authority.Equals(origin.Authority, StringComparison.OrdinalIgnoreCase);
            // Public artwork may be a signed asset-storage URL. It gets no Silo credentials or diagnostic URL logging.
            using var request = sameOrigin ? CreateContextBoundRequest(lease.Context, HttpMethod.Get, "", null) : new HttpRequestMessage(HttpMethod.Get, uri);
            request.RequestUri = uri;
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            lease.ThrowIfRetired();
            if (!response.IsSuccessStatusCode) throw new InvalidDataException("Collection artwork is unavailable.");
            return await AdminLibraryReadBoundedAsync(response.Content, lease, 2 * 1024 * 1024, token).ConfigureAwait(false);
        });
    // Share the existing bounded admin transport/deadline, but retain response validators.
    // Writes never refresh authentication or replay after an uncertain response.
    internal Task<AdminCollectionSnapshot> AdminCollectionSendAsync(MonitorAuthorityLease lease, HttpMethod method,
        string path, JsonObject? body = null, string? etag = null, CancellationToken ct = default,
        HttpContent? form = null) => AdminLibraryWithinDeadlineAsync(lease, ct, async token =>
    {
        lease.ThrowIfRetired();
        // A JsonObject must travel as a JsonElement: the generic body path reflects on public properties and would send the node's own members.
        object? payload = null;
        if (body != null) { using var document = JsonDocument.Parse(body.ToJsonString()); payload = document.RootElement.Clone(); }
        using var request = CreateContextBoundRequest(lease.Context, method, path, payload);
        if (etag != null) request.Headers.TryAddWithoutValidation("If-Match", etag);
        if (form != null) request.Content = form;
        using var response = await SendWithRetryAsync(request, token, allowTokenRefresh: method == HttpMethod.Get).ConfigureAwait(false);
        lease.ThrowIfRetired();
        if (!response.IsSuccessStatusCode)
            await AdminLibraryThrowBoundedErrorAsync(response, request, lease, token).ConfigureAwait(false);
        // Section edits are not collection edits, and preview POSTs are read-only.
        else if (method != HttpMethod.Get && !path.StartsWith("/api/v2/admin/sections/", StringComparison.Ordinal)
            && path != "/api/v2/admin/collections/preview"
            && !(path.StartsWith("/api/v2/admin/collections/template-bundles/", StringComparison.Ordinal)
                && path.EndsWith("/apply", StringComparison.Ordinal)))
            RecordServerCollectionsWrite();
        var value = new JsonObject();
        if (response.StatusCode != HttpStatusCode.NoContent)
        {
            var bytes = await AdminLibraryReadBoundedAsync(response.Content, lease, AdminLibraryJsonLimit, token).ConfigureAwait(false);
            value = JsonNode.Parse(bytes, documentOptions: new() { MaxDepth = 64 }) as JsonObject
                ?? throw new InvalidDataException("Empty collection administration response.");
        }
        lease.ThrowIfRetired();
        return new AdminCollectionSnapshot(value, response.Headers.ETag?.ToString() ?? "", lease, path);
    });
}
