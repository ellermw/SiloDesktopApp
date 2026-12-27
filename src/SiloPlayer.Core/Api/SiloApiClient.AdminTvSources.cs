using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

/// <summary>
/// Transport of the administrator's Sources pages. It has the bounds and the lease checks of the library administration transport and never sends a
/// write twice. A request's address and body are never named in an error.
/// </summary>
public partial class SiloApiClient
{
    /// <param name="mayRefresh">A request that writes nothing, or that may be repeated, can refresh an expired access token and be sent again.</param>
    /// <returns>The answer's object, or an empty one for an answer without a body.</returns>
    internal Task<JsonObject> AdminTvSourcesSendAsync(MonitorAuthorityLease lease, HttpMethod method, string path, JsonObject? body = null,
        string? ifMatch = null, bool mayRefresh = false, int seconds = 30, CancellationToken ct = default) =>
        AdminLibraryWithinDeadlineAsync(lease, ct, async token =>
        {
            lease.ThrowIfRetired();
            // A JsonObject travels as a JsonElement: the generic body path reflects on public properties and would send the node's own members.
            object? payload = null;
            if (body != null) { using var document = JsonDocument.Parse(body.ToJsonString()); payload = document.RootElement.Clone(); }
            using var request = CreateContextBoundRequest(lease.Context, method, path, payload);
            if (ifMatch != null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            using var response = await SendWithRetryAsync(request, token, allowTokenRefresh: method == HttpMethod.Get || mayRefresh).ConfigureAwait(false);
            lease.ThrowIfRetired();
            if (!response.IsSuccessStatusCode) await AdminLibraryThrowBoundedErrorAsync(response, request, lease, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NoContent) return new JsonObject();
            var bytes = await AdminLibraryReadBoundedAsync(response.Content, lease, AdminLibraryJsonLimit, token).ConfigureAwait(false);
            lease.ThrowIfRetired();
            return JsonNode.Parse(bytes, documentOptions: new() { MaxDepth = 64 }) as JsonObject
                ?? throw new InvalidDataException("Empty source administration response.");
        }, TimeSpan.FromSeconds(seconds));

    internal static T AdminTvSourcesParse<T>(JsonNode? node) => node.Deserialize<T>(JsonOptions)
        ?? throw new InvalidDataException("Empty source administration response.");
}
