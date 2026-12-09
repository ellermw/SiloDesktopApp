using System.Net;
using System.Net.Http.Headers;

namespace SiloPlayer.Core.Services.DirectConnections;

/// <summary>The two values of <c>media_transport</c> (dc-api.md "Media Transport"). A missing or unknown value means regular.</summary>
public static class DirectMediaTransportValues
{
    public const string Regular = "regular";
    public const string Direct = "direct";

    public static string Normalize(string? value) => string.Equals(value, Direct, StringComparison.Ordinal) ? Direct : Regular;
}

/// <summary>
/// "The direct path is unavailable" (app rule 6). Deliberately neither an <see cref="IOException"/> nor an
/// <see cref="HttpRequestException"/>: every media fetcher treats those as transient and retries them, and no fetcher may retry
/// this. Holds no secret: <see cref="Reason"/> is a fixed code.
/// </summary>
public sealed class DirectMediaPathUnavailableException(string reason, long gatewayGeneration, Exception? inner = null)
    : Exception("The direct connection path is unavailable: " + reason, inner)
{
    public string Reason { get; } = reason;
    public long GatewayGeneration { get; } = gatewayGeneration;
}

/// <summary>The one classifier every fetcher shares: which gateway answers and failures mean the direct path is unavailable.</summary>
public static class DirectMediaPathClassifier
{
    public const string Misdirected = "misdirected";
    public const string PathNotReady = "path_not_ready";
    public const string PinMismatch = "pin_mismatch";
    public const string Stopping = "stopping";
    public const string GatewayUnreachable = "gateway_unreachable";
    public const string GatewayProcessMismatch = "gateway_process_mismatch";
    public const string GatewayRetired = "gateway_retired";
    public const string GatewayUnavailable = "gateway_unavailable";

    /// <summary>
    /// <c>421</c> (the server cannot tie the peer to an enrolled device), or a gateway <c>502</c> whose
    /// <c>Silo-Gateway-Error</c> is <c>path_not_ready</c>, <c>pin_mismatch</c> or <c>stopping</c>. Other gateway errors
    /// (<c>upstream_timeout</c>, <c>upstream_failed</c>, <c>busy</c>) are ordinary transient failures. Null when the answer is
    /// not "unavailable".
    /// </summary>
    public static string? Classify(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.StatusCode == HttpStatusCode.MisdirectedRequest) return Misdirected;
        if (response.StatusCode != HttpStatusCode.BadGateway ||
            !response.Headers.TryGetValues(DirectConnectionGateway.ErrorHeader, out var values)) return null;
        foreach (var value in values)
            switch (value.Trim())
            {
                case PathNotReady: return PathNotReady;
                case PinMismatch: return PinMismatch;
                case Stopping: return Stopping;
            }
        return null;
    }

    /// <summary>A failure to use the gateway pipe at all, anywhere in the exception chain; or an earlier classification.</summary>
    public static string? Classify(Exception? error)
    {
        for (var current = error; current != null; current = current.InnerException)
        {
            if (current is DirectMediaPathUnavailableException unavailable) return unavailable.Reason;
            if (current is DirectConnectionGatewayException gateway) return gateway.Reason;
        }
        return null;
    }

    public static bool IsUnavailable(Exception? error) => Classify(error) != null;
}

/// <summary>
/// App rule 5's address test: which request is a direct session's media request. A <c>GET</c> or <c>HEAD</c> whose absolute URL has
/// the saved base URL's scheme, host and port, no user information, and a path inside the saved base URL's path prefix, and that is
/// not one of the control routes below (defence in depth: only media fetchers are ever given the handler).
/// </summary>
public static class DirectMediaRoute
{
    /// <summary>Control and credential routes that never go through the gateway, whatever handler they reach.</summary>
    private static readonly string[] ControlPrefixes =
    [
        "/api/v2/auth", "/api/v2/direct-connections", "/api/v2/capabilities", "/api/v2/system", "/api/v2/admin",
        "/api/v2/users", "/api/v2/profiles", "/api/v2/settings", "/api/v1/", "/auth/",
    ];

    /// <summary>The origin-form target sent to the gateway (base path removed), or null when the request is not routed.</summary>
    public static string? GatewayTarget(Uri savedBaseUrl, HttpMethod method, Uri? requestUri)
    {
        ArgumentNullException.ThrowIfNull(savedBaseUrl);
        if (requestUri is not { IsAbsoluteUri: true } || (method != HttpMethod.Get && method != HttpMethod.Head)) return null;
        if (requestUri.Scheme != Uri.UriSchemeHttps || savedBaseUrl.Scheme != Uri.UriSchemeHttps ||
            requestUri.UserInfo.Length > 0 || requestUri.Fragment.Length > 0 ||
            !string.Equals(requestUri.IdnHost, savedBaseUrl.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            requestUri.Port != savedBaseUrl.Port) return null;
        var prefix = savedBaseUrl.AbsolutePath.TrimEnd('/');
        var path = requestUri.AbsolutePath;
        string stripped;
        if (prefix.Length == 0) stripped = path;
        else if (path.StartsWith(prefix + "/", StringComparison.Ordinal)) stripped = path[prefix.Length..];
        else return null;
        if (stripped.Length < 2 || stripped[0] != '/') return null;
        foreach (var control in ControlPrefixes)
            if (stripped.StartsWith(control, StringComparison.OrdinalIgnoreCase) &&
                (control.EndsWith('/') || stripped.Length == control.Length || stripped[control.Length] is '/' or '?'))
                return null;
        return stripped + requestUri.Query;
    }
}

/// <summary>
/// The media transport of one playback session whose plan answered <c>direct</c>. It is bound to one gateway generation: when that
/// gateway goes away, or any fetcher sees a classified failure, the transport becomes unavailable once and for all, raises
/// <see cref="Unavailable"/> once, and from then on fails every routed request at once, without touching the pipe. A replan to the
/// regular path makes a new session state with no transport. Holds the gateway token only inside the gateway handler it uses.
/// </summary>
public sealed class DirectMediaSessionTransport
{
    private readonly DirectMediaRouting? _owner;
    private readonly DirectConnectionGatewayClient? _client;
    private readonly Uri _savedBaseUrl;
    private int _unavailable;
    private string? _reason;

    internal DirectMediaSessionTransport(DirectMediaRouting? owner, DirectConnectionGatewayClient? client, Uri savedBaseUrl, long generation)
    {
        _owner = owner;
        _client = client;
        _savedBaseUrl = savedBaseUrl;
        GatewayGeneration = generation;
        if (client == null) MarkUnavailable(DirectMediaPathClassifier.GatewayUnavailable);
    }

    public long GatewayGeneration { get; }
    public Uri SavedBaseUrl => _savedBaseUrl;
    public bool IsUnavailable => Volatile.Read(ref _unavailable) != 0;
    public string? UnavailableReason => Volatile.Read(ref _reason);

    /// <summary>Raised once, from whichever thread saw the failure. Handlers must not block.</summary>
    public event Action<DirectMediaSessionTransport, string>? Unavailable;

    /// <summary>
    /// Marks the path unavailable (idempotent). <c>pin_mismatch</c> also asks the service to refetch the capability document.
    /// Returns true for the call that made the change.
    /// </summary>
    public bool MarkUnavailable(string reason)
    {
        Volatile.Write(ref _reason, Volatile.Read(ref _reason) ?? reason);
        if (Interlocked.Exchange(ref _unavailable, 1) != 0) return false;
        _owner?.OnTransportUnavailable(this, reason);
        var handlers = Unavailable;
        if (handlers != null)
            foreach (Action<DirectMediaSessionTransport, string> handler in handlers.GetInvocationList())
            {
                try { handler(this, reason); }
                catch { /* A subscriber's failure must not reach the fetcher that saw the failure. */ }
            }
        return true;
    }

    /// <summary>
    /// The handler one fetcher uses for this session: routed media requests go to the gateway, everything else to
    /// <paramref name="regular"/> exactly as before. Disposing it disposes <paramref name="regular"/> (when owned) but never the
    /// shared gateway connection pool.
    /// </summary>
    public HttpMessageHandler CreateHandler(HttpMessageHandler regular, bool disposeRegular = true)
        => new DirectMediaHttpHandler(this, regular, disposeRegular);

    internal DirectConnectionGatewayClient? GatewayClient => _client;

    /// <summary>The session no longer uses this transport (a later plan replaced it).</summary>
    public void Retire() => _owner?.Forget(this);
}

/// <summary>
/// App rule 5's one HTTP handler. A routed request is mapped to the gateway only while it is sent: its URL becomes the origin-form
/// target on a fixed placeholder origin, it carries <c>Silo-Gateway-Token</c>, it goes over HTTP/1.1, and afterwards the request
/// (and so the response's <see cref="HttpResponseMessage.RequestMessage"/>) holds the logical URL, version and headers again. No
/// redirect is followed. Nothing else is added.
/// </summary>
public sealed class DirectMediaHttpHandler : HttpMessageHandler
{
    private readonly DirectMediaSessionTransport _transport;
    private readonly HttpMessageInvoker _regular;

    internal DirectMediaHttpHandler(DirectMediaSessionTransport transport, HttpMessageHandler regular, bool disposeRegular)
    {
        _transport = transport;
        _regular = new HttpMessageInvoker(regular, disposeRegular);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var target = DirectMediaRoute.GatewayTarget(_transport.SavedBaseUrl, request.Method, request.RequestUri);
        if (target == null) return await _regular.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var generation = _transport.GatewayGeneration;
        if (_transport.IsUnavailable || _transport.GatewayClient is not { } client)
            throw new DirectMediaPathUnavailableException(_transport.UnavailableReason ?? DirectMediaPathClassifier.GatewayUnavailable, generation);

        var logical = request.RequestUri!;
        var version = request.Version;
        var policy = request.VersionPolicy;
        HttpResponseMessage response;
        try
        {
            request.RequestUri = new Uri(DirectConnectionGatewayClient.PlaceholderOrigin + target, UriKind.Absolute);
            request.Version = HttpVersion.Version11;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            request.Headers.Remove(DirectConnectionGateway.TokenHeader);
            request.Headers.TryAddWithoutValidation(DirectConnectionGateway.TokenHeader, client.Token);
            response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (DirectMediaPathClassifier.Classify(error) is { } reason)
        {
            _transport.MarkUnavailable(reason);
            throw new DirectMediaPathUnavailableException(reason, generation);
        }
        catch (ObjectDisposedException)
        {
            // The pool of a gateway that went away was closed under this request.
            _transport.MarkUnavailable(DirectMediaPathClassifier.GatewayRetired);
            throw new DirectMediaPathUnavailableException(DirectMediaPathClassifier.GatewayRetired, generation);
        }
        finally
        {
            request.Headers.Remove(DirectConnectionGateway.TokenHeader);
            request.RequestUri = logical;
            request.Version = version;
            request.VersionPolicy = policy;
        }

        if (DirectMediaPathClassifier.Classify(response) is { } unavailable)
        {
            response.Dispose();
            _transport.MarkUnavailable(unavailable);
            throw new DirectMediaPathUnavailableException(unavailable, generation);
        }
        // No redirect is followed off the direct path: a fetcher that follows redirects itself reads this as a failed answer.
        response.Headers.Location = null;
        response.RequestMessage = request;
        return response;
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        => SendAsync(request, cancellationToken).GetAwaiter().GetResult();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _regular.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// The pooled HTTP/1.1 client of one gateway generation, shared by every fetcher of every direct session on that generation, so
/// pipe connections are reused. Each connection comes from <see cref="DirectConnectionGateway.ConnectAsync"/>, which checks the
/// pipe's owner and serving process. No proxy, no cookies, no credentials, no decompression, no redirects.
/// </summary>
internal sealed class DirectConnectionGatewayClient : IDisposable
{
    /// <summary>A name that never resolves: the connection always comes from the pipe, and the gateway ignores <c>Host</c>.</summary>
    public const string PlaceholderOrigin = "http://silo-direct-gateway.invalid";
    private readonly DirectConnectionGateway _gateway;
    private readonly HttpMessageInvoker _invoker;

    public DirectConnectionGatewayClient(DirectConnectionGateway gateway)
    {
        _gateway = gateway;
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) => await gateway.ConnectAsync(ct).ConfigureAwait(false),
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            Credentials = null,
            PreAuthenticate = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = DirectConnectionGateway.ConnectTimeout + TimeSpan.FromSeconds(1),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90),
            // The gateway serves at most 64 requests at once and 128 connections.
            MaxConnectionsPerServer = 32,
            EnableMultipleHttp2Connections = false,
        };
        _invoker = new HttpMessageInvoker(handler, disposeHandler: true);
    }

    public long Generation => _gateway.Generation;
    internal string Token => _gateway.Token;

    public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => _invoker.SendAsync(request, ct);

    public void Dispose() => _invoker.Dispose();

    public override string ToString() => $"DirectConnectionGatewayClient {{ Generation = {Generation}, Token = <redacted> }}";
}

/// <summary>Rule 9's labels: the plan's answered transport plus the helper's path class. Local is never shown on the desktop.</summary>
public static class DirectConnectionPathLabel
{
    public const string Direct = "Direct";
    public const string DirectMapped = "Direct (mapped port)";
    public const string Regular = "Regular";

    public static string For(string? answeredTransport, DirectConnectionPathClass pathClass)
        => DirectMediaTransportValues.Normalize(answeredTransport) != DirectMediaTransportValues.Direct ? Regular
            : pathClass == DirectConnectionPathClass.DirectMapped ? DirectMapped : Direct;
}
