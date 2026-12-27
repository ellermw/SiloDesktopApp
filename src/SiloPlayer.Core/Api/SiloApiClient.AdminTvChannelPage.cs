using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

/// <summary>
/// Transport of one channel's page. It is the transport of the Channels page, with the validator of the answer: every guarded write of a save is sent
/// under the validator the write before it answered. A write is never sent twice.
/// </summary>
public partial class SiloApiClient
{
    internal Task<ApiResponse<T>> AdminTvChannelPageSendAsync<T>(MonitorAuthorityLease lease, HttpMethod method, string path, JsonObject? body = null,
        string? ifMatch = null, int seconds = 30, CancellationToken ct = default) =>
        AdminLibraryWithinDeadlineAsync(lease, ct, async token =>
        {
            using var response = await AdminTvChannelsExchangeAsync(lease, method, path, body, ifMatch, false, token).ConfigureAwait(false);
            return await AdminTvChannelPageReadAsync<T>(response, lease, token).ConfigureAwait(false);
        }, TimeSpan.FromSeconds(seconds));

    /// <summary>An image as <c>multipart/form-data</c> with one <c>image</c> part.</summary>
    internal Task<ApiResponse<T>> AdminTvChannelPageSendImageAsync<T>(MonitorAuthorityLease lease, string path, AdminTvImageFile image, string ifMatch,
        CancellationToken ct = default) => AdminLibraryWithinDeadlineAsync(lease, ct, async token =>
    {
        lease.ThrowIfRetired();
        using var request = CreateContextBoundRequest(lease.Context, HttpMethod.Put, path, null);
        request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        var part = new ByteArrayContent(image.Bytes);
        part.Headers.ContentType = new MediaTypeHeaderValue(image.MediaType);
        // The server goes by the bytes. The file's own name stays on this computer.
        request.Content = new MultipartFormDataContent { { part, "image", "channel-image" } };
        using var response = await SendWithRetryAsync(request, token, allowTokenRefresh: false, transport: _backupsHttp).ConfigureAwait(false);
        lease.ThrowIfRetired();
        if (!response.IsSuccessStatusCode) await AdminLibraryThrowBoundedErrorAsync(response, request, lease, token).ConfigureAwait(false);
        return await AdminTvChannelPageReadAsync<T>(response, lease, token).ConfigureAwait(false);
    }, AdminAppearanceUploadDeadline(image.Bytes.Length));

    private static async Task<ApiResponse<T>> AdminTvChannelPageReadAsync<T>(HttpResponseMessage response, MonitorAuthorityLease lease, CancellationToken token)
    {
        var bytes = await AdminLibraryReadBoundedAsync(response.Content, lease, AdminLibraryJsonLimit, token).ConfigureAwait(false);
        lease.ThrowIfRetired();
        var body = JsonSerializer.Deserialize<T>(bytes, JsonOptions) ?? throw new InvalidDataException("Empty channel administration response.");
        return new(body, response.Headers.TryGetValues("ETag", out var values) ? values.FirstOrDefault() : null);
    }
}
