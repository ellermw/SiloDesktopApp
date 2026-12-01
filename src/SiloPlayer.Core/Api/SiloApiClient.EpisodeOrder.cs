using System.Net;
using System.Net.Http.Json;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.MediaMaintenance;

namespace SiloPlayer.Core.Api;

public partial class SiloApiClient
{
    internal async Task<EpisodeOrderJobReceipt> PutEpisodeOrderOnceAsync(
        ApiRequestContext owner, string path, object body, string etag, CancellationToken ct)
    {
        using var request = CreateContextBoundRequest(owner, HttpMethod.Put, path, body,
            new Dictionary<string, string> { ["If-Match"] = etag });
        using var response = await SendWithRetryAsync(request, ct, allowTokenRefresh: false).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) await ThrowApiException(response, request, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Accepted)
            throw new InvalidDataException("Expected an accepted episode-order refresh job.");

        var job = await response.Content.ReadFromJsonAsync<MaintenanceJobStatus>(JsonOptions, ct).ConfigureAwait(false);
        return new(job ?? throw new InvalidDataException("Missing episode-order refresh job."),
            response.Headers.Location, ReadRetryAfterSeconds(response));
    }
}
