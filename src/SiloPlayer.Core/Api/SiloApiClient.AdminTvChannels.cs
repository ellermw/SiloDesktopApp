using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

/// <summary>
/// Transport of the administrator's Channels page. It has the bounds and the lease checks of the library administration transport, takes a
/// deadline of its own (a switch or a delete by filter runs up to 90 seconds on the server) and never sends a write twice.
/// </summary>
public partial class SiloApiClient
{
    /// <param name="mayRefresh">A request that writes nothing may refresh an expired access token and be sent again.</param>
    internal Task<T> AdminTvChannelsSendAsync<T>(MonitorAuthorityLease lease, HttpMethod method, string path, JsonObject? body = null,
        string? ifMatch = null, bool mayRefresh = false, int seconds = 30, CancellationToken ct = default) =>
        AdminLibraryWithinDeadlineAsync(lease, ct, async token =>
        {
            using var response = await AdminTvChannelsExchangeAsync(lease, method, path, body, ifMatch, mayRefresh, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NoContent) throw new InvalidDataException("The server answered without the expected channel administration body.");
            var bytes = await AdminLibraryReadBoundedAsync(response.Content, lease, AdminLibraryJsonLimit, token).ConfigureAwait(false);
            lease.ThrowIfRetired();
            return JsonSerializer.Deserialize<T>(bytes, JsonOptions) ?? throw new InvalidDataException("Empty channel administration response.");
        }, TimeSpan.FromSeconds(seconds));

    internal Task AdminTvChannelsSendNoContentAsync(MonitorAuthorityLease lease, HttpMethod method, string path, string? ifMatch,
        CancellationToken ct = default) => AdminLibraryWithinDeadlineAsync(lease, ct, async token =>
    {
        using var response = await AdminTvChannelsExchangeAsync(lease, method, path, null, ifMatch, false, token).ConfigureAwait(false);
        return true;
    });

    private async Task<HttpResponseMessage> AdminTvChannelsExchangeAsync(MonitorAuthorityLease lease, HttpMethod method, string path,
        JsonObject? body, string? ifMatch, bool mayRefresh, CancellationToken token)
    {
        lease.ThrowIfRetired();
        // A JsonObject travels as a JsonElement: the generic body path reflects on public properties and would send the node's own members.
        object? payload = null;
        if (body != null) { using var document = JsonDocument.Parse(body.ToJsonString()); payload = document.RootElement.Clone(); }
        using var request = CreateContextBoundRequest(lease.Context, method, path, payload);
        if (ifMatch != null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        var response = await SendWithRetryAsync(request, token, allowTokenRefresh: method == HttpMethod.Get || mayRefresh).ConfigureAwait(false);
        try
        {
            lease.ThrowIfRetired();
            if (!response.IsSuccessStatusCode) await AdminLibraryThrowBoundedErrorAsync(response, request, lease, token).ConfigureAwait(false);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
