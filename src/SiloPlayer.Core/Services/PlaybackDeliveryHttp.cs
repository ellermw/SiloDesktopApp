using System.Net;
using System.Net.Http.Headers;

namespace SiloPlayer.Core.Services;

internal static class PlaybackDeliveryHttp
{
    private const int MaxRedirects = 10;

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
    };

    internal static HttpRequestMessage CreateRequest(HttpMethod method, Uri destination,
        Uri? serverOrigin, Func<string?>? accessTokenProvider = null)
    {
        var request = new HttpRequestMessage(method, destination);
        if (PlaybackDeliveryUrl.IsServerOrigin(serverOrigin, destination) && InstalledClientVersion.Current is { } release)
            request.Headers.TryAddWithoutValidation(InstalledClientVersion.HeaderName, release);
        if (accessTokenProvider != null && PlaybackDeliveryUrl.AllowsAccountToken(serverOrigin, destination) &&
            accessTokenProvider() is { } token && !string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    internal static Task<HttpResponseMessage> SendAsync(HttpClient client, Uri destination,
        Func<Uri, HttpRequestMessage> createRequest, CancellationToken ct)
        => SendWithRedirectsAsync(client, destination, uri => createRequest(PlaybackDeliveryUrl.WithoutAccountToken(uri)), ct, MaxRedirects);

    // Sidecars use the advertised URL verbatim, without adding account headers. Recheck the origin
    // on each hop rather than letting an automatic redirect forward the version to a worker.
    internal static Task<HttpResponseMessage> SendSidecarAsync(HttpClient client, Uri url, Uri? serverOrigin,
        CancellationToken ct, bool refresh = false)
        => SendWithRedirectsAsync(client, url, destination =>
        {
            var request = CreateRequest(HttpMethod.Get, destination, serverOrigin);
            if (refresh) request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
            return request;
        }, ct, refresh ? 5 : 50);

    // The client must have automatic redirects disabled. Build each hop afresh.
    private static async Task<HttpResponseMessage> SendWithRedirectsAsync(HttpClient client, Uri destination,
        Func<Uri, HttpRequestMessage> createRequest, CancellationToken ct, int maxRedirects)
    {
        for (var redirects = 0; ; redirects++)
        {
            using var request = createRequest(destination);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.RequestMessage ??= request;
            if (redirects >= maxRedirects ||
                response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) ||
                response.Headers.Location is not { } location ||
                !Uri.TryCreate(request.RequestUri!, location, out var next) ||
                !PlaybackDeliveryUrl.IsHttpUrl(next) ||
                (destination.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps))
                return response;

            response.Dispose();
            destination = next;
        }
    }
}
