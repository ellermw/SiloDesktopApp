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

    // The client must have automatic redirects disabled. Build each hop afresh
    // so a Location cannot carry an account credential in a header or URL.
    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, Uri destination,
        Func<Uri, HttpRequestMessage> createRequest, CancellationToken ct)
    {
        for (var redirects = 0; ; redirects++)
        {
            using var request = createRequest(PlaybackDeliveryUrl.WithoutAccountToken(destination));
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.RequestMessage ??= request;
            if (redirects >= MaxRedirects ||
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
