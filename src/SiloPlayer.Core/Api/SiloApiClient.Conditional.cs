using System.Net;
using System.Net.Http.Json;

namespace SiloPlayer.Core.Api;

/// <summary>A conditional read: <see cref="NotModified"/> when the server answered 304 to the sent validator.</summary>
public sealed record ConditionalRead<T>(bool NotModified, T? Value, string? ETag) where T : class;

public partial class SiloApiClient
{
    /// <summary>
    /// GET under <paramref name="context"/>, sending <c>If-None-Match</c> when a validator is held.
    /// A 304 returns <see cref="ConditionalRead{T}.NotModified"/> with no body; the caller keeps its copy.
    /// </summary>
    public async Task<ConditionalRead<T>> GetConditionalAsync<T>(ApiRequestContext context, string path,
        string? ifNoneMatch, CancellationToken ct = default) where T : class
    {
        var headers = string.IsNullOrWhiteSpace(ifNoneMatch) ? null
            : new Dictionary<string, string> { ["If-None-Match"] = ifNoneMatch };
        using var request = CreateContextBoundRequest(context, HttpMethod.Get, path, null, headers);
        using var response = await SendWithRetryAsync(request, ct).ConfigureAwait(false);
        if (!IsCurrentContext(context)) throw new OperationCanceledException("API context changed.", ct);
        var etag = response.Headers.ETag?.ToString();
        if (response.StatusCode == HttpStatusCode.NotModified) return new(true, null, etag ?? ifNoneMatch);
        if (!response.IsSuccessStatusCode) await ThrowApiException(response, request, ct).ConfigureAwait(false);
        var value = await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false);
        if (!IsCurrentContext(context)) throw new OperationCanceledException("API context changed.", ct);
        return new(false, value ?? throw new InvalidDataException("Empty API response."), etag);
    }
}
