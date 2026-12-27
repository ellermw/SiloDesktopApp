using System.Net;

namespace SiloPlayer.Core.Api;

/// <summary>
/// Creates the HTTP transport used for Silo API requests.
/// </summary>
public static class SiloHttpClientFactory
{
    /// <summary>
    /// Creates the hardened transport handler used by the Silo API client.
    /// </summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        // Authenticated Silo requests carry profile headers that .NET can retain
        // across redirects. Surface redirects to the caller instead of risking a
        // credential-bearing retry to another origin or a cleartext endpoint.
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        MaxConnectionsPerServer = 16,
        EnableMultipleHttp2Connections = true,
    };

    /// <summary>Backups enforce operation deadlines across both headers and bounded body reads.</summary>
    public static HttpClient CreateBackupsClient()
    {
        var client = CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }

    /// <summary>
    /// Creates a Silo API HTTP client with compression, HTTP/2, pooling, and
    /// credential-safe redirect behavior configured consistently.
    /// </summary>
    public static HttpClient CreateClient() => new(new ConnectTimeoutHandler(CreateHandler()))
    {
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
    };

    internal static readonly HttpRequestOptionsKey<bool> ReportConnectTimeout = new("SiloPlayer.ReportConnectTimeout");
    internal sealed class ConnectTimeoutException(OperationCanceledException error)
        : TaskCanceledException(error.Message, error.InnerException, error.CancellationToken) { }

    internal sealed class ConnectTimeoutHandler(SocketsHttpHandler sockets) : DelegatingHandler(sockets)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.Options.TryGetValue(ReportConnectTimeout, out var report) && report
                ? SendTrackedAsync(request, cancellationToken) : base.SendAsync(request, cancellationToken);

        private async Task<HttpResponseMessage> SendTrackedAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Below HttpClient, its timeout and the caller's deadline both cancel this token. For a buffered
            // JSON request the sockets handler's own timeout here is ConnectTimeout, including TLS setup.
            try { return await base.SendAsync(request, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && error.InnerException is TimeoutException)
            {
                throw new ConnectTimeoutException(error);
            }
        }
    }
}
