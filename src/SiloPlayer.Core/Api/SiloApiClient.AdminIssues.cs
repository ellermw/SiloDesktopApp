using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

public partial class SiloApiClient
{
    private static class AdminIssueWriteJson
    {
        internal static readonly JsonSerializerOptions Options = new(JsonOptions)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
    }

    internal static JsonElement AdminIssueBody<T>(T body) => JsonSerializer.SerializeToElement(body, AdminIssueWriteJson.Options);

    internal async Task<T> AdminIssueSendAsync<T>(MonitorAuthorityLease lease, HttpMethod method, string path,
        HttpStatusCode expected, JsonElement? body, string? etag, CancellationToken ct)
    {
        lease.ThrowIfRetired();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lease.Token, ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = CreateContextBoundRequest(lease.Context, method, path, body,
            etag == null ? null : new Dictionary<string, string> { ["If-Match"] = etag });
        try
        {
            // A lost write response needs reconciliation by the caller, never an authentication replay.
            using var response = await SendWithRetryAsync(request, deadline.Token, allowTokenRefresh: method == HttpMethod.Get).ConfigureAwait(false);
            lease.ThrowIfRetired();
            if (response.IsSuccessStatusCode && response.StatusCode != expected)
                throw new InvalidDataException("Unexpected issue administration response status.");
            if (response.StatusCode == expected && expected is HttpStatusCode.Accepted or HttpStatusCode.NoContent)
                return default!;

            const int maxBytes = 8 * 1024 * 1024;
            var bytes = await MonitorLogsReadBoundedAsync(response.Content, lease, maxBytes, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                response.Content.Dispose();
                response.Content = new ByteArrayContent(bytes);
                await ThrowApiException(response, request, deadline.Token).ConfigureAwait(false);
            }
            deadline.Token.ThrowIfCancellationRequested();
            return JsonSerializer.Deserialize<T>(bytes, JsonOptions) ?? throw new InvalidDataException("Empty issue administration response.");
        }
        finally { lease.ThrowIfRetired(); }
    }
}
