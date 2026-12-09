using System.Net;

namespace SiloPlayer.Core.Api;

/// <summary>A bounded direct-connections answer: status, validator and at most the caller's byte limit of body.</summary>
internal sealed record DirectConnectionsWireResponse(HttpStatusCode Status, string? ETag, byte[] Body);

public partial class SiloApiClient
{
    /// <summary>Captures only the enrollment DELETE, with the ending session's own URL, bearer, profile and device.</summary>
    internal Func<CancellationToken, Task<DirectConnectionWithdrawOutcome>>? CaptureDirectConnectionWithdrawal(DirectConnectionSession session)
    {
        HttpRequestMessage request;
        lock (_authStateGate)
        {
            if (_authenticationGeneration != session.AuthenticationGeneration ||
                !string.Equals(_baseUrl, session.ServerUrl, StringComparison.OrdinalIgnoreCase) ||
                !Services.DirectConnections.DirectConnectionRules.IsSecureBaseUrl(_baseUrl) ||
                _accessToken == null || string.IsNullOrWhiteSpace(_deviceId)) return null;
            request = CreateRequest(HttpMethod.Delete, DirectConnectionsApi.EnrollmentPath, null, null);
            request.Version = _http.DefaultRequestVersion;
            request.VersionPolicy = _http.DefaultVersionPolicy;
        }

        // This one-shot request may outlive local auth. Never refresh, rebuild its
        // identity from a replacement session, or log its request/response content.
        return async ct =>
        {
            using (request)
            using (var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                return response.StatusCode == HttpStatusCode.NoContent ? DirectConnectionWithdrawOutcome.Withdrawn : DirectConnectionWithdrawOutcome.Failed;
        };
    }

    /// <summary>
    /// Sends one direct-connections request bound to <paramref name="owner"/> with the client's normal headers (access token,
    /// profile and <c>X-Silo-Device-Id</c>). A 304 to a sent validator is returned, not thrown. Other non-success answers throw
    /// <see cref="ApiException"/> exactly as the rest of the client does. The success body is read up to
    /// <paramref name="maxBytes"/>; a longer body is <see cref="InvalidDataException"/>. Nothing in the request or answer is logged.
    /// </summary>
    internal async Task<DirectConnectionsWireResponse> SendDirectConnectionsAsync(ApiIdentityContext owner, HttpMethod method, string path,
        object? body, string? ifNoneMatch, int maxBytes, bool allowTokenRefresh, CancellationToken ct)
    {
        var headers = string.IsNullOrWhiteSpace(ifNoneMatch) ? null : new Dictionary<string, string> { ["If-None-Match"] = ifNoneMatch };
        using var request = CreateIdentityBoundRequest(owner, method, path, body, headers);
        using var response = await SendWithRetryAsync(request, ct, allowTokenRefresh).ConfigureAwait(false);
        if (!IsCurrentIdentityContext(owner)) throw new OperationCanceledException("API context changed.");
        var etag = response.Headers.ETag?.ToString();
        if (response.StatusCode == HttpStatusCode.NotModified && headers != null) return new(response.StatusCode, etag ?? ifNoneMatch, []);
        if (!response.IsSuccessStatusCode) await ThrowApiException(response, request, ct).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > maxBytes) throw new InvalidDataException("The direct connections answer is too large.");
            buffer.Write(chunk, 0, read);
        }
        if (!IsCurrentIdentityContext(owner)) throw new OperationCanceledException("API context changed.");
        return new(response.StatusCode, etag, buffer.ToArray());
    }
}
