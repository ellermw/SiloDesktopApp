using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.Json.Serialization;
using SiloPlayer.Core.Models;

namespace SiloPlayer.Core.Api;

public class ApiException(string errorCode, string message, int statusCode, string? errorLocation = null, double? retryAfterSeconds = null) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
    public int StatusCode { get; } = statusCode;
    /// <summary>The server returned 401 again on replay with the current refreshed credential.</summary>
    public bool RefreshReplayRejected { get; init; }
    public string? ErrorLocation { get; } = errorLocation;
    public double? RetryAfterSeconds { get; } = retryAfterSeconds;
    /// <summary>Every delivery of a replan was refused before a replacement could commit.</summary>
    public bool ReplanPreservedTransport { get; internal set; }
    /// <summary>The v2 problem identifier (final segment of <c>type</c>), when the body was a Problem Details document.</summary>
    public string? ProblemType { get; init; }
    /// <summary>Recognized reason codes from a final playback response. Never display the raw body.</summary>
    public string? ProblemReason { get; init; }
    /// <summary>The problem's English <c>title</c> and <c>detail</c> exactly as sent; <see cref="Exception.Message"/> is unchanged.</summary>
    public string? ProblemTitle { get; init; }
    public string? ProblemDetail { get; init; }
    /// <summary>The server's current ETag on a rejected conditional request, when provided.</summary>
    public string? CurrentETag { get; init; }
    /// <summary>Every field-level error in order. Display through <c>ApiProblemText</c>; branch only on codes.</summary>
    public IReadOnlyList<ApiFieldError> FieldErrors { get; init; } = [];
}

/// <summary>One RFC 9457 field error: where, a stable machine code, and the server's safe English detail.</summary>
public sealed record ApiFieldError(string? Location, string Code, string? Detail);

public readonly record struct ProfileVerificationContext(
    long AuthenticationGeneration,
    long RequestContextGeneration,
    string? ProfileId);

public readonly record struct ApiRequestContext(long AuthenticationGeneration, long RequestContextGeneration, string BaseUrl, string? ProfileId)
{
    /// <summary>Permission changes only; transport catch-up leaves this authority intact.</summary>
    public long AccessGeneration { get; init; }
}
public readonly record struct SettingsRequestContext(ApiRequestContext Request, string? DeviceId, long DeviceGeneration);
public readonly record struct SettingsIdentityContext(ApiIdentityContext Identity, string? DeviceId, long DeviceGeneration);
/// <summary>Account/profile ownership, stable across read-cache/access refreshes.</summary>
public readonly record struct ApiIdentityContext(long AuthenticationGeneration, long IdentityGeneration, string BaseUrl, string? ProfileId);
public sealed record ApiResponse<T>(T Body, string? ETag);

public partial class SiloApiClient
{
    public Services.LocalizedMediaReads LocalizedReads { get; } = new();
    /// <summary>The widths this app draws artwork at, for the reads that return it.</summary>
    public Services.ArtworkWidths Artwork { get; }
    public const string DefaultClientName = "Silo for Windows";
    public const string ClientFamily = "desktop";
    public event Action? ContextInvalidated;
    public event Action? ServerChanged;
    internal event Action? PlaybackConnectionAuthorityChanged;
    private long _requestStatusRevision;
    internal long RequestStatusRevision => Interlocked.Read(ref _requestStatusRevision);
    internal void InvalidateRequestStatus() => Interlocked.Increment(ref _requestStatusRevision);

    private static readonly HttpRequestOptionsKey<long> AuthenticationGenerationOption =
        new("SiloPlayer.AuthenticationGeneration");
    private static readonly HttpRequestOptionsKey<long> RequestContextGenerationOption =
        new("SiloPlayer.RequestContextGeneration");
    private static readonly HttpRequestOptionsKey<bool> RefreshReplayRejectedOption =
        new("SiloPlayer.RefreshReplayRejected");
    private static readonly HttpRequestOptionsKey<bool> DeviceBootstrapOption =
        new("SiloPlayer.DeviceBootstrap");
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private readonly HttpClient _http;
    private readonly HttpClient _backupsHttp;
    private readonly object _authStateGate = new();
    private string? _accessToken;
    private string? _profileId;
    private string? _profileToken;
    private string? _deviceId;
    private long _settingsDeviceGeneration;
    private string? _deviceName;
    private string? _devicePlatform;
    private string _clientName = DefaultClientName;
    private string? _clientVersion;
    private string _baseUrl = "";
    private long _authenticationGeneration;
    private long _requestContextGeneration;
    private long _transportCatchUpGeneration;
    private long _accessGeneration;
    private long _identityGeneration;
    private Func<CancellationToken, Task<bool>>? _tokenRefresher;
    private Action<ProfileVerificationContext>? _profileVerificationRequired;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    // The last refresh that came back refused, and how many have. Written under _refreshLock;
    // the count is also read by a request as its 401 arrives, before it queues for the lock.
    private long _refusedRefreshes;
    private (string? Token, long AuthenticationGeneration, long RequestContextGeneration) _refusedRefresh;

    public SiloApiClient(HttpClient http, HttpClient? backupsHttp = null) { _http = http; _backupsHttp = backupsHttp ?? http; Artwork = new(() => BaseUrl); }

    public ApiRequestContext CaptureContext()
    {
        lock (_authStateGate) return new(_authenticationGeneration, _requestContextGeneration, _baseUrl, _profileId) { AccessGeneration = _accessGeneration };
    }
    internal (ApiRequestContext Request, ApiRequestContext Authority) CaptureMonitorContext()
        => CaptureTransportStableContext();

    // State ownership survives transport catch-up, but not any other context
    // change (including profile proofs and device changes). The authority key is
    // only for comparison; requests must use the unmodified Request value.
    internal (ApiRequestContext Request, ApiRequestContext Authority) CaptureTransportStableContext()
    {
        lock (_authStateGate)
        {
            var request = CaptureContext();
            return (request, request with { RequestContextGeneration = _requestContextGeneration - _transportCatchUpGeneration });
        }
    }
    public bool IsCurrentContext(ApiRequestContext context) => CaptureContext() == context;
    public string? DeviceId { get { lock (_authStateGate) return _deviceId; } }
    public SettingsRequestContext CaptureSettingsContext()
    {
        lock (_authStateGate) return new(CaptureContext(), _deviceId, _settingsDeviceGeneration);
    }

    public SettingsIdentityContext CaptureSettingsIdentityContext()
    {
        lock (_authStateGate) return new(new(_authenticationGeneration, _identityGeneration, _baseUrl, _profileId), _deviceId, _settingsDeviceGeneration);
    }

    /// <summary>Current request authority for an accepted settings identity, or null once that identity retires.</summary>
    public SettingsRequestContext? CaptureSettingsContext(SettingsIdentityContext owner)
    {
        lock (_authStateGate) return CaptureSettingsIdentityContext() == owner ? CaptureSettingsContext() : null;
    }

    public ApiIdentityContext CaptureIdentityContext()
    {
        lock (_authStateGate) return new(_authenticationGeneration, _identityGeneration, _baseUrl, _profileId);
    }
    public bool IsCurrentIdentityContext(ApiIdentityContext context) => CaptureIdentityContext() == context;

    public async Task<T> SendIdentityBoundRequestAsync<T>(ApiIdentityContext context, HttpMethod method,
        string path, object? body, CancellationToken ct = default, IReadOnlyDictionary<string, string>? headers = null)
    {
        using var request = CreateIdentityBoundRequest(context, method, path, body, headers);
        return await SendAsync<T>(request, ct).ConfigureAwait(false);
    }

    public async Task SendIdentityBoundNoContentAsync(ApiIdentityContext context, HttpMethod method,
        string path, object? body, CancellationToken ct = default, IReadOnlyDictionary<string, string>? headers = null)
    {
        using var request = CreateIdentityBoundRequest(context, method, path, body, headers);
        await SendNoContentAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Identity-bound send that never repeats the request: no token-refresh replay and no automatic retry.
    /// For a write whose second delivery could do harm, such as creating a credential.
    /// </summary>
    public async Task<T> SendIdentityBoundRequestWithoutRefreshAsync<T>(ApiIdentityContext context, HttpMethod method,
        string path, object? body, CancellationToken ct = default)
    {
        using var request = CreateIdentityBoundRequest(context, method, path, body);
        return await SendAsync<T>(request, ct, allowTokenRefresh: false).ConfigureAwait(false);
    }

    private HttpRequestMessage CreateIdentityBoundRequest(ApiIdentityContext context, HttpMethod method, string path, object? body,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        lock (_authStateGate)
        {
            if (!IsCurrentIdentityContext(context)) throw new OperationCanceledException("Playback identity changed.");
            return CreateRequest(method, path, body, headers);
        }
    }

    /// <summary>Retire reads authorized by old account access without changing credentials or the selected PIN grant.</summary>
    public ApiRequestContext InvalidateAccessContext()
    {
        ApiRequestContext result;
        lock (_authStateGate)
        {
            _requestContextGeneration++;
            _accessGeneration++;
            result = CaptureContext();
        }
        ContextInvalidated?.Invoke();
        return result;
    }

    public bool TryInvalidateAccessContext(ApiRequestContext expected, out ApiRequestContext updated, bool transportCatchUp = false)
    {
        lock (_authStateGate)
        {
            updated = CaptureContext();
            if (updated != expected) return false;
            _requestContextGeneration++;
            // Reconnect catch-up retires requests, not the catalog's access authority.
            if (transportCatchUp) _transportCatchUpGeneration++;
            else _accessGeneration++;
            updated = CaptureContext();
        }
        ContextInvalidated?.Invoke();
        return true;
    }

    public HttpRequestMessage CreateAuthenticatedRequest(HttpMethod method, string path)
    {
        lock (_authStateGate)
        {
            var origin = new Uri(_baseUrl.TrimEnd('/') + "/");
            var target = new Uri(origin, path);
            if (target.Scheme != origin.Scheme || target.Host != origin.Host || target.Port != origin.Port)
                throw new ArgumentException("Authenticated downloads must use the connected server origin.", nameof(path));
            Services.NativeApiRetirement.RequireCurrentResource(target.AbsoluteUri);
            var request = new HttpRequestMessage(method, target);
            AddHeaders(request);
            return request;
        }
    }

    /// <summary>Captures headers only while the initiating plugin/download owner is current.</summary>
    public HttpRequestMessage CreateAuthenticatedRequest(ApiRequestContext owner, HttpMethod method, string path)
    {
        lock (_authStateGate)
        {
            if (!IsCurrentContext(owner)) throw new OperationCanceledException("The initiating profile changed. Reopen this page to continue.");
            return CreateAuthenticatedRequest(method, path);
        }
    }

    public async Task<T> SendRequestAsync<T>(HttpMethod method, string path, object? body,
        IReadOnlyDictionary<string, string>? headers, CancellationToken ct = default)
    {
        using var request = CreateRequest(method, path, body, headers);
        return await SendAsync<T>(request, ct).ConfigureAwait(false);
    }

    public async Task SendNoContentRequestAsync(HttpMethod method, string path, object? body,
        IReadOnlyDictionary<string, string>? headers, CancellationToken ct = default)
    {
        using var request = CreateRequest(method, path, body, headers);
        await SendNoContentAsync(request, ct).ConfigureAwait(false);
    }

    public async Task<T> SendRequestAsync<T>(ApiRequestContext context, HttpMethod method, string path,
        object? body, CancellationToken ct = default)
    {
        using var request = CreateContextBoundRequest(context, method, path, body);
        return await SendAsync<T>(request, ct).ConfigureAwait(false);
    }

    public async Task SendNoContentRequestAsync(ApiRequestContext context, HttpMethod method, string path,
        object? body, CancellationToken ct = default)
    {
        using var request = CreateContextBoundRequest(context, method, path, body);
        await SendNoContentAsync(request, ct).ConfigureAwait(false);
    }

    public async Task<T> SendRequestWithoutRefreshAsync<T>(ApiRequestContext context, HttpMethod method,
        string path, object? body, CancellationToken ct = default, bool allowNoContent = false,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var request = CreateContextBoundRequest(context, method, path, body, headers);
        return await SendAsync<T>(request, ct, allowTokenRefresh: false, allowNoContent: allowNoContent).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends one multipart request exactly once: no token-refresh replay and no automatic retry, so a
    /// rejected or interrupted upload is never sent a second time without the person choosing it again.
    /// </summary>
    public async Task<T> SendMultipartOnceAsync<T>(ApiRequestContext context, HttpMethod method, string path,
        MultipartFormDataContent form, CancellationToken ct = default)
    {
        using var request = CreateContextBoundRequest(context, method, path, null);
        request.Content = form;
        return await SendAsync<T>(request, ct, allowTokenRefresh: false).ConfigureAwait(false);
    }

    public async Task SendNoContentRequestWithoutRefreshAsync(ApiRequestContext context, HttpMethod method,
        string path, object? body, CancellationToken ct = default)
    {
        using var request = CreateContextBoundRequest(context, method, path, body);
        await SendNoContentAsync(request, ct, allowTokenRefresh: false).ConfigureAwait(false);
    }

    private HttpRequestMessage CreateContextBoundRequest(ApiRequestContext context, HttpMethod method,
        string path, object? body, IReadOnlyDictionary<string, string>? headers = null)
    {
        // Check and capture identity atomically. Refresh retries also check these
        // request generations, so a profile switch cannot re-author this write.
        lock (_authStateGate)
        {
            if (!IsCurrentContext(context)) throw new OperationCanceledException("API context changed.");
            return CreateRequest(method, path, body, headers);
        }
    }

    public async Task<ApiResponse<T>> GetWithETagAsync<T>(ApiRequestContext context, string path, CancellationToken ct = default)
    {
        using var request = CreateContextBoundRequest(context, HttpMethod.Get, path, null);
        using var localizedRead = LocalizedReads.Begin(request, ct);
        ct = localizedRead?.Token ?? ct;
        using var response = await SendWithRetryAsync(request, ct).ConfigureAwait(false);
        var value = await ReadJsonResponseAsync<T>(response, request, ct).ConfigureAwait(false);
        localizedRead?.EnsureCurrent();
        if (!IsCurrentContext(context)) throw new OperationCanceledException("API context changed.", ct);
        return new(value ?? throw new InvalidDataException("Empty API response."), response.Headers.ETag?.ToString());
    }

    public async Task<ApiResponse<T>> PutWithETagWithoutRefreshAsync<T>(ApiRequestContext context, string path,
        object body, string etag, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(etag) || etag.StartsWith("W/", StringComparison.Ordinal))
            throw new ArgumentException("A strong validator is required.", nameof(etag));
        using var request = CreateContextBoundRequest(context, HttpMethod.Put, path, body,
            new Dictionary<string, string> { ["If-Match"] = etag });
        using var response = await SendWithRetryAsync(request, ct, allowTokenRefresh: false).ConfigureAwait(false);
        var value = await ReadJsonResponseAsync<T>(response, request, ct).ConfigureAwait(false);
        if (!IsCurrentContext(context)) throw new OperationCanceledException("API context changed.", ct);
        return new(value ?? throw new InvalidDataException("Empty API response."), response.Headers.ETag?.ToString());
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path, object? body, IReadOnlyDictionary<string, string>? headers)
    {
        var request = new HttpRequestMessage(method, BuildUrl(path));
        AddHeaders(request);
        if (body != null) request.Content = CreateJsonContent(body);
        if (headers != null) foreach (var (key, value) in headers)
        {
            // Request-local capability/validator headers must never replace identity.
            if (key is not ("X-Room-Token" or "If-Match" or "If-None-Match"))
                throw new ArgumentException("Unsupported request-local header.", nameof(headers));
            request.Headers.Add(key, value);
        }
        return request;
    }

    public async Task<List<T>> GetAllItemsAsync<T>(string path, CancellationToken ct = default)
    {
        var context = CaptureContext();
        using var owner = new HttpRequestMessage(HttpMethod.Get, BuildUrl(path));
        using var localizedRead = LocalizedReads.Begin(owner, ct);
        ct = localizedRead?.Token ?? ct;
        var result = new List<T>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pagePath = path;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsCurrentContext(context)) throw new OperationCanceledException("API context changed.", ct);
            var page = await GetAsync<ApiCollectionPage<T>>(pagePath, ct).ConfigureAwait(false);
            localizedRead?.EnsureCurrent();
            if (!IsCurrentContext(context)) throw new OperationCanceledException("API context changed.", ct);
            result.AddRange(page.Items);
            if (page.Page?.HasMore != true) return result;
            var cursor = page.Page.NextCursor;
            if (string.IsNullOrWhiteSpace(cursor) || !seen.Add(cursor)) throw new InvalidDataException("Invalid API pagination cursor.");
            pagePath = path + (path.Contains('?') ? "&" : "?") + "cursor=" + Uri.EscapeDataString(cursor);
        }
    }

    /// <summary>
    /// Registers a callback that attempts to refresh the access token.
    /// Called automatically on 401 responses before retrying the request.
    /// </summary>
    public void SetTokenRefresher(Func<CancellationToken, Task<bool>> refresher) => _tokenRefresher = refresher;
    public void SetProfileVerificationRequiredHandler(Action<ProfileVerificationContext> handler) =>
        _profileVerificationRequired = handler;

    public bool TryClearProfile(ProfileVerificationContext context)
    {
        lock (_authStateGate)
        {
            if (_authenticationGeneration != context.AuthenticationGeneration ||
                _requestContextGeneration != context.RequestContextGeneration ||
                !string.Equals(_profileId, context.ProfileId, StringComparison.Ordinal))
            {
                return false;
            }

            _requestContextGeneration++;
            _identityGeneration++;
            _profileId = null;
            _profileToken = null;
            return true;
        }
    }

    public void SetBaseUrl(string baseUrl)
    {
        var normalized = baseUrl.TrimEnd('/');
        lock (_authStateGate)
        {
            if (string.Equals(_baseUrl, normalized, StringComparison.OrdinalIgnoreCase))
                return;

            _baseUrl = normalized;
            _authenticationGeneration++;
            _requestContextGeneration++;
            _identityGeneration++;
            _accessToken = null;
            _profileId = null;
            _profileToken = null;
        }
        PlaybackConnectionAuthorityChanged?.Invoke();
        ServerChanged?.Invoke();
    }
    public string BaseUrl
    {
        get { lock (_authStateGate) return _baseUrl; }
    }

    /// <summary>Resolves a server-returned absolute or root-relative asset URL.</summary>
    public string? ResolveServerUrl(string? value)
        => ResolveServerUrl(value, BaseUrl);

    internal static string? ResolveServerUrl(string? value, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (Services.NativeApiRetirement.IsRetiredResource(trimmed)) return null;
        // Unix parses "/path" as an absolute file URI; Windows does not.
        // Root-relative server paths resolve against the server everywhere.
        if (!trimmed.StartsWith('/') && Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute))
            return absolute.ToString();

        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var origin))
            return null;
        // Bare Silo artwork and farm avatar routes belong to the deployment. Already-prefixed
        // paths and other host-root assets keep their leading slash.
        if (trimmed.StartsWith("/api/v2/artwork/", StringComparison.Ordinal) ||
            (trimmed.StartsWith('/') && Services.FarmAvatars.IsPresetPath(trimmed.Split('?', 2)[0])))
            return Uri.TryCreate(origin, trimmed[1..], out var asset) ? asset.AbsoluteUri : null;
        return Uri.TryCreate(origin, trimmed, out var resolved) ? resolved.ToString() : null;
    }

    public void SetAccessToken(string? token)
    {
        lock (_authStateGate)
            _accessToken = string.IsNullOrWhiteSpace(token) ? null : token;
    }
    public void BeginAuthenticationSession(string? accessToken)
    {
        lock (_authStateGate)
        {
            _authenticationGeneration++;
            _requestContextGeneration++;
            _identityGeneration++;
            _accessToken = string.IsNullOrWhiteSpace(accessToken) ? null : accessToken;
            _profileId = null;
            _profileToken = null;
        }
        PlaybackConnectionAuthorityChanged?.Invoke();
    }
    /// <param name="keepIdentity">The profile that is already active is chosen again, perhaps with a new PIN proof: what
    /// it is playing goes on. Another profile always starts a new identity.</param>
    public void SetProfile(string profileId, string? profileToken = null, bool keepIdentity = false)
    {
        lock (_authStateGate)
        {
            _requestContextGeneration++;
            if (!keepIdentity || !string.Equals(_profileId, profileId, StringComparison.Ordinal)) _identityGeneration++;
            _profileId = profileId;
            _profileToken = profileToken;
        }
    }
    public void ClearProfile()
    {
        lock (_authStateGate)
        {
            _requestContextGeneration++;
            _identityGeneration++;
            _profileId = null;
            _profileToken = null;
        }
    }
    public void SetDeviceMetadata(string deviceId, string deviceName, string devicePlatform)
    {
        lock (_authStateGate)
        {
            if (!string.Equals(_deviceId, deviceId, StringComparison.Ordinal))
            {
                _requestContextGeneration++;
                _settingsDeviceGeneration++;
            }
            _deviceId = deviceId;
            _deviceName = deviceName;
            _devicePlatform = devicePlatform;
        }
    }
    public void SetClientMetadata(string clientName, string? clientVersion = null)
    {
        lock (_authStateGate)
        {
            _clientName = string.IsNullOrWhiteSpace(clientName) ? DefaultClientName : clientName.Trim();
            _clientVersion = string.IsNullOrWhiteSpace(clientVersion) ? null : clientVersion.Trim();
        }
    }
    public void ClearAuth()
    {
        lock (_authStateGate)
        {
            _authenticationGeneration++;
            _requestContextGeneration++;
            _identityGeneration++;
            _accessToken = null;
            _profileId = null;
            _profileToken = null;
        }
        PlaybackConnectionAuthorityChanged?.Invoke();
    }

    public string? AccessToken
    {
        get { lock (_authStateGate) return _accessToken; }
    }
    public string? GetAccessTokenForIdentity(ApiIdentityContext identity)
    {
        lock (_authStateGate) return IsCurrentIdentityContext(identity) ? _accessToken : null;
    }
    public string? ProfileId
    {
        get { lock (_authStateGate) return _profileId; }
    }
    public string? ProfileToken
    {
        get { lock (_authStateGate) return _profileToken; }
    }

    public ApiRequestContext AdoptProfileProof(ApiRequestContext owner, string profileToken)
    {
        lock (_authStateGate)
        {
            if (!IsCurrentContext(owner)) throw new OperationCanceledException("The profile authority changed.");
            if (string.IsNullOrWhiteSpace(profileToken)) throw new ArgumentException("A verified profile proof is required.", nameof(profileToken));
            _requestContextGeneration++;
            _profileToken = profileToken;
            return CaptureContext();
        }
    }

    private string BuildUrl(string path)
    {
        lock (_authStateGate)
            return _baseUrl + path;
    }

    public async Task<T> GetAsync<T>(string path, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl(path));
        AddHeaders(request);
        return await SendAsync<T>(request, ct);
    }

    public async Task<T> GetUnauthenticatedAsync<T>(string path, CancellationToken ct = default)
        => await GetUnauthenticatedAsync<T>(BaseUrl, path, ct);

    public async Task<T> GetUnauthenticatedAsync<T>(string baseUrl, string path, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + path);
        AddDeviceHeaders(request);
        return await SendAsync<T>(request, ct, allowTokenRefresh: false);
    }

    public async Task<T> GetWithBearerAsync<T>(
        string baseUrl,
        string path,
        string accessToken,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            baseUrl.TrimEnd('/') + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        AddDeviceHeaders(request);
        return await SendAsync<T>(request, ct, allowTokenRefresh: false);
    }

    public async Task<T> PostAsync<T>(string path, object body, CancellationToken ct = default, bool allowTokenRefresh = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl(path));
        AddHeaders(request);
        request.Content = CreateJsonContent(body);
        return await SendAsync<T>(request, ct, allowTokenRefresh);
    }

    /// <summary>
    /// Sends an authentication bootstrap request without an access/profile token and
    /// without invoking the automatic 401 refresh callback. Refresh, login, signup,
    /// setup, and device bootstrap endpoints must use this path: retrying any of them
    /// through the refresh callback can recurse into the refresh operation itself or
    /// accidentally revive a previous user's session.
    /// </summary>
    public async Task<T> PostUnauthenticatedAsync<T>(string path, object body, CancellationToken ct = default)
        => await PostUnauthenticatedAsync<T>(BaseUrl, path, body, ct);

    public async Task<T> PostUnauthenticatedAsync<T>(
        string baseUrl,
        string path,
        object body,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + path);
        AddDeviceHeaders(request);
        request.Content = CreateJsonContent(body);
        return await SendAsync<T>(request, ct, allowTokenRefresh: false);
    }

    internal async Task<T> PostDeviceBootstrapAsync<T>(string baseUrl, string path, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + path);
        AddDeviceHeaders(request);
        request.Options.Set(DeviceBootstrapOption, true);
        request.Content = CreateJsonContent(body);
        return await SendAsync<T>(request, ct, allowTokenRefresh: false);
    }

    public async Task<T> PostMultipartAsync<T>(
        string path,
        IReadOnlyDictionary<string, string?> fields,
        string fileFieldName,
        string fileName,
        byte[] fileBytes,
        string contentType,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl(path));
        AddHeaders(request);

        var form = new MultipartFormDataContent();
        foreach (var (key, value) in fields)
        {
            if (!string.IsNullOrWhiteSpace(value))
                form.Add(new StringContent(value), key);
        }

        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(fileContent, fileFieldName, fileName);
        request.Content = form;

        return await SendAsync<T>(request, ct);
    }

    public async Task PostNoContentAsync(string path, object body, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl(path));
        AddHeaders(request);
        request.Content = CreateJsonContent(body);
        await SendNoContentAsync(request, ct);
    }

    public async Task PostNoContentWithoutRefreshAsync(string path, object body, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl(path));
        AddHeaders(request);
        request.Content = CreateJsonContent(body);
        await SendNoContentAsync(request, ct, allowTokenRefresh: false);
    }

    public async Task PostUnauthenticatedNoContentAsync(string baseUrl, string path, object body, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + path);
        AddDeviceHeaders(request);
        request.Content = CreateJsonContent(body);
        await SendNoContentAsync(request, ct, allowTokenRefresh: false);
    }

    public async Task PostNoContentWithBearerAsync(
        string baseUrl,
        string path,
        string accessToken,
        object body,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            baseUrl.TrimEnd('/') + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        AddDeviceHeaders(request);
        request.Content = CreateJsonContent(body);
        await SendNoContentAsync(request, ct, allowTokenRefresh: false);
    }

    public async Task<T> PutAsync<T>(string path, object body, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, BuildUrl(path));
        AddHeaders(request);
        request.Content = CreateJsonContent(body);
        return await SendAsync<T>(request, ct);
    }

    public async Task PutNoContentAsync(string path, object? body = null, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, BuildUrl(path));
        AddHeaders(request);
        if (body != null) request.Content = CreateJsonContent(body);
        await SendNoContentAsync(request, ct);
    }

    public async Task DeleteAsync(string path, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, BuildUrl(path));
        AddHeaders(request);
        await SendNoContentAsync(request, ct);
    }

    public async Task<T> DeleteReturningAsync<T>(string path, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, BuildUrl(path));
        AddHeaders(request);
        return await SendAsync<T>(request, ct);
    }

    public async Task<byte[]> SendRawBytesRequestAsync(ApiRequestContext context, HttpMethod method, string path, CancellationToken ct = default)
    {
        using var request = CreateContextBoundRequest(context, method, path, null);
        using var response = await SendWithRetryAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await WithBodyDeadlineAsync(ct, async bodyToken =>
            {
                await ThrowApiException(response, request, bodyToken).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }
        return await ReadDownloadAsync(response.Content, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a file download (a book, a profile export). A large file on a slow connection can
    /// take longer than the request timeout, so the body is not given one deadline for the whole
    /// read. Each read gets the budget instead, so the download only times out if it stalls.
    /// The buffer grows as bytes arrive, up to a client-side limit for in-memory downloads.
    /// </summary>
    private async Task<byte[]> ReadDownloadAsync(HttpContent content, CancellationToken ct)
    {
        const int initialBufferSize = 81920;
        const int maxDownloadBytes = 512 * 1024 * 1024;
        var budget = _http.Timeout;
        var declared = content.Headers.ContentLength.GetValueOrDefault();
        if (declared > maxDownloadBytes) throw DownloadTooLarge();
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            if (budget != Timeout.InfiniteTimeSpan) stall.CancelAfter(budget);
            await using var stream = await content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            var buffer = GC.AllocateUninitializedArray<byte>(declared > 0 ? (int)Math.Min(declared, initialBufferSize) : initialBufferSize);
            var probe = new byte[1];
            var length = 0;
            while (true)
            {
                if (budget != Timeout.InfiniteTimeSpan) stall.CancelAfter(budget);
                if (length < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(length), stall.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    length += read;
                    continue;
                }
                // Grow only when another byte arrives. Use the stated length to avoid overshooting
                // it, but always enforce the client limit, even when the length is missing or wrong.
                if (await stream.ReadAsync(probe, stall.Token).ConfigureAwait(false) == 0) break;
                if (length == maxDownloadBytes) throw DownloadTooLarge();
                var growthLimit = declared > length ? declared : maxDownloadBytes;
                Array.Resize(ref buffer, (int)Math.Min(Math.Max(length * 2L, initialBufferSize), growthLimit));
                buffer[length++] = probe[0];
            }
            return length == buffer.Length ? buffer : buffer.AsSpan(0, length).ToArray();
        }
        catch (OperationCanceledException error) when (stall.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TaskCanceledException(
                $"The download stopped arriving for {budget.TotalSeconds:0} seconds.", new TimeoutException(error.Message, error));
        }

        static HttpRequestException DownloadTooLarge()
            => new($"The download exceeds this client's {maxDownloadBytes:N0}-byte limit for in-memory downloads.");
    }

    /// <summary>Sends an already-serialized JSON document unchanged instead of re-materializing it.</summary>
    public async Task<T> SendRawJsonRequestAsync<T>(ApiRequestContext context, HttpMethod method, string path, byte[] json, CancellationToken ct = default)
    {
        using var request = CreateContextBoundRequest(context, method, path, null);
        request.Content = new ByteArrayContent(json);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return await SendAsync<T>(request, ct).ConfigureAwait(false);
    }

    public async Task<ApiResponse<T>> GetWithETagAsync<T>(string path, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl(path));
        AddHeaders(request);
        using var localizedRead = LocalizedReads.Begin(request, ct);
        ct = localizedRead?.Token ?? ct;
        using var response = await SendWithRetryAsync(request, ct).ConfigureAwait(false);
        var body = (await ReadJsonResponseAsync<T>(response, request, ct).ConfigureAwait(false))!;
        localizedRead?.EnsureCurrent();
        return new(body, response.Headers.ETag?.ToString());
    }

    public async Task<T> PutMultipartFieldsAsync<T>(string path, IReadOnlyDictionary<string, string> fields, CancellationToken ct = default)
    {
        using var request = CreateRequest(HttpMethod.Put, path, null, null);
        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields) form.Add(new StringContent(value), name);
        request.Content = form;
        return await SendAsync<T>(request, ct).ConfigureAwait(false);
    }

    public Task<T> PutWithETagAsync<T>(string path, object body, string etag, CancellationToken ct = default)
        => SendConditionalAsync<T>(HttpMethod.Put, path, body, etag, ct);

    public Task<ApiResponse<T>> PutWithETagResponseAsync<T>(string path, object body, string etag, CancellationToken ct = default)
        => SendConditionalResponseAsync<T>(HttpMethod.Put, path, body, etag, ct);

    public Task<ApiResponse<T>> PatchWithETagResponseAsync<T>(string path, object body, string etag, CancellationToken ct = default)
        => SendConditionalResponseAsync<T>(HttpMethod.Patch, path, body, etag, ct);

    private async Task<ApiResponse<T>> SendConditionalResponseAsync<T>(HttpMethod method, string path, object body, string etag, CancellationToken ct)
    {
        using var request = CreateRequest(method, path, body, new Dictionary<string, string> { ["If-Match"] = etag });
        using var response = await SendWithRetryAsync(request, ct).ConfigureAwait(false);
        var value = await ReadJsonResponseAsync<T>(response, request, ct).ConfigureAwait(false);
        return new(value ?? throw new InvalidDataException("Empty API response."), response.Headers.ETag?.ToString());
    }

    private async Task<T> SendConditionalAsync<T>(HttpMethod method, string path, object body, string etag, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, BuildUrl(path));
        AddHeaders(request);
        request.Headers.IfMatch.ParseAdd(etag);
        request.Content = CreateJsonContent(body);
        return await SendAsync<T>(request, ct).ConfigureAwait(false);
    }

    public async Task DeleteWithETagAsync(string path, string etag, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, BuildUrl(path));
        AddHeaders(request);
        request.Headers.IfMatch.ParseAdd(etag);
        await SendNoContentAsync(request, ct).ConfigureAwait(false);
    }

    public async Task<T> PatchAsync<T>(string path, object body, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, BuildUrl(path));
        AddHeaders(request);
        request.Content = CreateJsonContent(body);
        return await SendAsync<T>(request, ct);
    }

    /// <summary>
    /// PUT a multipart/form-data request with a single file field and deserialize
    /// the JSON response. Profile-avatar uploads return the updated profile.
    /// </summary>
    public Task<T> PutMultipartAsync<T>(
        string path,
        string fieldName,
        string fileName,
        byte[] fileBytes,
        string contentType,
        CancellationToken ct = default)
        => PutMultipartAsync<T>(CaptureContext(), path, fieldName, fileName, fileBytes, contentType, ct);

    public async Task<T> PutMultipartAsync<T>(ApiRequestContext context, string path, string fieldName,
        string fileName, byte[] fileBytes, string contentType, CancellationToken ct = default)
    {
        using var request = CreateContextBoundRequest(context, HttpMethod.Put, path, null);
        var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(
            string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);
        form.Add(fileContent, fieldName, fileName);
        request.Content = form;
        return await SendAsync<T>(request, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Serialize using property reflection that works in all build modes.
    /// .NET 8 self-contained publish disables System.Text.Json reflection by default,
    /// so we build a dictionary manually from the object's properties.
    /// </summary>
    private static StringContent CreateJsonContent(object body)
    {
        if (body is JsonElement element)
            return new StringContent(element.GetRawText(), System.Text.Encoding.UTF8, "application/json");
        // Callers can pass an IDictionary<string, object?> directly when they
        // want to bypass the reflection path entirely. This is REQUIRED for
        // mutation bodies containing fields whose names must be preserved
        // exactly (e.g. admin section updates, settings PUTs), because
        // .NET 8 Release publish + trimming strips anonymous type property
        // names and silently serializes them as {}. When a dictionary is
        // passed, we forward its entries verbatim — no snake_case rewrite,
        // no reflection.
        Dictionary<string, object?> dict;
        if (body is IDictionary<string, object?> nullableDict)
        {
            dict = new Dictionary<string, object?>(nullableDict);
        }
        else if (body is IDictionary<string, object> nonNullableDict)
        {
            dict = new Dictionary<string, object?>(nonNullableDict.Count);
            foreach (var kvp in nonNullableDict)
                dict[kvp.Key] = kvp.Value;
        }
        else
        {
            // Fallback: reflect on the body's public properties and apply
            // snake_case naming manually. Works when trimming is off OR when
            // the type is trim-rooted; unreliable for anonymous types under
            // publish trimming (hence the dictionary path above).
            dict = new Dictionary<string, object?>();
            var props = body.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            foreach (var prop in props)
            {
                if (!prop.CanRead) continue;
                try
                {
                    var value = prop.GetValue(body);
                    if (value == null) continue;
                    var name = ToSnakeCase(prop.Name);
                    dict[name] = value;
                }
                catch { /* skip properties whose getter was trimmed */ }
            }
        }

        var json = JsonSerializer.Serialize(dict, JsonOptions);
        return new StringContent(json, System.Text.Encoding.UTF8, "application/json");
    }

    private static string ToSnakeCase(string name)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0) sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private void AddHeaders(HttpRequestMessage request)
    {
        lock (_authStateGate)
        {
            request.Options.Set(AuthenticationGenerationOption, _authenticationGeneration);
            request.Options.Set(RequestContextGenerationOption, _requestContextGeneration);
            if (_accessToken != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
            if (_profileId != null) request.Headers.Add("X-Profile-Id", _profileId);
            if (_profileToken != null) request.Headers.Add("X-Profile-Token", _profileToken);
            AddDeviceHeadersUnsafe(request);
        }
    }

    private void AddDeviceHeaders(HttpRequestMessage request)
    {
        lock (_authStateGate)
            AddDeviceHeadersUnsafe(request);
    }

    private void AddDeviceHeadersUnsafe(HttpRequestMessage request)
    {
        request.Headers.AcceptLanguage.Clear();
        request.Headers.AcceptLanguage.ParseAdd(SiloPlayer.Core.Localization.AppStrings.Language);
        request.Headers.TryAddWithoutValidation("X-Silo-Client", _clientName);
        // Silo's typed settings contract never infers the like-client family
        // from the free-form platform string.  Native Windows belongs to the
        // desktop family, so advertise that identity on every request.  This
        // lets effective settings resolve profile_client values and makes
        // writes such as nav.primary_menu unambiguous.
        request.Headers.TryAddWithoutValidation("X-Silo-Client-Family", ClientFamily);
        if (!string.IsNullOrWhiteSpace(_clientVersion))
            request.Headers.TryAddWithoutValidation("X-Silo-Client-Version", _clientVersion);
        if (!string.IsNullOrWhiteSpace(_deviceId)) request.Headers.Add("X-Silo-Device-Id", _deviceId);
        if (!string.IsNullOrWhiteSpace(_deviceName)) request.Headers.Add("X-Silo-Device-Name", _deviceName);
        if (!string.IsNullOrWhiteSpace(_devicePlatform)) request.Headers.Add("X-Silo-Device-Platform", _devicePlatform);
    }

    // Buffer content before sending so we can replay on 401 retry
    private async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpRequestMessage request,
        CancellationToken ct,
        bool allowTokenRefresh = true,
        HttpClient? transport = null,
        Action? onUnauthorized = null)
    {
        transport ??= _http;
        // HttpClient defaults apply to its convenience methods, not to the
        // explicit messages constructed by this API client. Carry the policy
        // onto each message so HTTP/2 is actually offered to the server.
        request.Version = transport.DefaultRequestVersion;
        request.VersionPolicy = transport.DefaultVersionPolicy;
        // Pre-buffer content — after SendAsync the content stream is consumed
        byte[]? contentBytes = null;
        System.Net.Http.Headers.MediaTypeHeaderValue? contentType = null;
        if (request.Content != null)
        {
            contentBytes = await request.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            contentType = request.Content.Headers.ContentType;
        }

        var sentAccessToken = request.Headers.Authorization?.Parameter;
        var sentAuthenticationGeneration = request.Options.TryGetValue(
            AuthenticationGenerationOption,
            out var requestAuthenticationGeneration)
                ? requestAuthenticationGeneration
                : GetRequestContextSnapshot().AuthenticationGeneration;
        var sentRequestContextGeneration = request.Options.TryGetValue(
            RequestContextGenerationOption,
            out var requestContextGeneration)
                ? requestContextGeneration
                : GetRequestContextSnapshot().RequestContextGeneration;
        var diagnosticId = Services.LocalLog.CurrentOperationId ?? Guid.NewGuid().ToString("N");
        var response = await SendHttpAttemptAsync(request, diagnosticId, 1, ct, transport).ConfigureAwait(false);

        // On 401, try refreshing the token and retry once
        if (allowTokenRefresh &&
            response.StatusCode == System.Net.HttpStatusCode.Unauthorized &&
            _tokenRefresher != null)
        {
            bool refreshed = false;
            var refusedRefreshesSeen = Volatile.Read(ref _refusedRefreshes);
            try
            {
                onUnauthorized?.Invoke();
                await BufferProblemBodyAsync(response, transport.Timeout, ct).ConfigureAwait(false);
                await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // Disposing returns the pooled connection instead of pinning it until finalization.
                response.Dispose();
                throw;
            }
            try
            {
                // Never replay an old request in a replacement user's session. Token
                // changes within the same generation are refreshes; a generation
        // change represents logout, login, or OAuth completion.
                var currentContext = GetRequestContextSnapshot();
                if (currentContext.AuthenticationGeneration == sentAuthenticationGeneration &&
                    currentContext.RequestContextGeneration == sentRequestContextGeneration)
                {
                    refreshed = !string.Equals(currentContext.AccessToken, sentAccessToken, StringComparison.Ordinal);
                    // A refresh of this same token was refused while this request waited in the
                    // queue. The answer is the same for everyone who was waiting: asking again for
                    // each of them sent one refresh after another to a server that had just failed
                    // one, and kept the last caller waiting for all of them.
                    var refusedWhileWaiting = !refreshed &&
                        _refusedRefreshes != refusedRefreshesSeen &&
                        string.Equals(_refusedRefresh.Token, sentAccessToken, StringComparison.Ordinal) &&
                        _refusedRefresh.AuthenticationGeneration == sentAuthenticationGeneration &&
                        _refusedRefresh.RequestContextGeneration == sentRequestContextGeneration;
                    if (!refreshed && !refusedWhileWaiting)
                    {
                        try
                        {
                            refreshed = await _tokenRefresher(ct).ConfigureAwait(false);
                        }
                        catch
                        {
                            response.Dispose();
                            throw;
                        }
                        currentContext = GetRequestContextSnapshot();
                        if (!refreshed &&
                            currentContext.AuthenticationGeneration == sentAuthenticationGeneration &&
                            currentContext.RequestContextGeneration == sentRequestContextGeneration &&
                            string.Equals(currentContext.AccessToken, sentAccessToken, StringComparison.Ordinal))
                        {
                            _refusedRefresh = (sentAccessToken, sentAuthenticationGeneration, sentRequestContextGeneration);
                            Volatile.Write(ref _refusedRefreshes, _refusedRefreshes + 1);
                        }
                        refreshed = refreshed &&
                            currentContext.AuthenticationGeneration == sentAuthenticationGeneration &&
                            currentContext.RequestContextGeneration == sentRequestContextGeneration;
                    }
                }
            }
            finally { _refreshLock.Release(); }

            if (refreshed)
            {
                using var retry = new HttpRequestMessage(request.Method, request.RequestUri)
                {
                    Version = request.Version,
                    VersionPolicy = request.VersionPolicy,
                };
                AddHeaders(retry);
                if (request.Options.TryGetValue(AdminRequestsSensitiveOption, out var sensitiveRequests)) retry.Options.Set(AdminRequestsSensitiveOption, sensitiveRequests);
                if (request.Options.TryGetValue(AdminAutoscanSensitiveOption, out var sensitiveAutoscanRetry)) retry.Options.Set(AdminAutoscanSensitiveOption, sensitiveAutoscanRetry);
                if (request.Options.TryGetValue(AdminResourceSensitiveOption, out var sensitiveResource)) retry.Options.Set(AdminResourceSensitiveOption, sensitiveResource);
                // A token refresh must replay the same conditional mutation.
                foreach (var validator in request.Headers.IfMatch) retry.Headers.IfMatch.Add(validator);
                foreach (var validator in request.Headers.IfNoneMatch) retry.Headers.IfNoneMatch.Add(validator);
                if (request.Headers.TryGetValues("X-Room-Token", out var roomTokens))
                    retry.Headers.Add("X-Room-Token", roomTokens);
                retry.Options.TryGetValue(AuthenticationGenerationOption, out var retryAuthenticationGeneration);
                retry.Options.TryGetValue(RequestContextGenerationOption, out var retryRequestContextGeneration);
                if (retryAuthenticationGeneration != sentAuthenticationGeneration ||
                    retryRequestContextGeneration != sentRequestContextGeneration)
                {
                    return response;
                }

                if (contentBytes != null)
                {
                    retry.Content = new ByteArrayContent(contentBytes);
                    retry.Content.Headers.ContentType = contentType;
                }
                response.Dispose();
                response = await SendHttpAttemptAsync(retry, diagnosticId, 2, ct, transport).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized &&
                    GetRequestContextSnapshot() == (retryAuthenticationGeneration, retryRequestContextGeneration, retry.Headers.Authorization?.Parameter))
                    request.Options.Set(RefreshReplayRejectedOption, true);
            }
        }

        // A saved capability can outlive a server rollback. Only replay reads, never writes or
        // unauthenticated requests. Removing all slot widths makes this fallback single-shot.
        if (allowTokenRefresh && response.StatusCode == System.Net.HttpStatusCode.BadRequest &&
            request.Options.TryGetValue(RequestContextGenerationOption, out _) && request.RequestUri is { } uri &&
            uri.Query.Contains("_width=", StringComparison.Ordinal))
        {
            var owner = CaptureContext();
            if (owner.AuthenticationGeneration != sentAuthenticationGeneration || owner.RequestContextGeneration != sentRequestContextGeneration ||
                !uri.OriginalString.StartsWith(owner.BaseUrl + "/api/v2/", StringComparison.Ordinal)) return response;
            var path = uri.OriginalString[owner.BaseUrl.Length..];
            // TV's logo_width belongs to the lineup API, not the images capability.
            if (path.StartsWith("/api/v2/tv/", StringComparison.Ordinal)) return response;
            if (request.Method != HttpMethod.Get &&
                !(request.Method == HttpMethod.Post && path.StartsWith("/api/v2/catalog/query?", StringComparison.Ordinal))) return response;
            var plain = Services.ArtworkWidths.WithoutWidths(path);
            if (plain == path) return response;

            try
            {
                await BufferProblemBodyAsync(response, transport.Timeout, ct).ConfigureAwait(false);
                if (!MayBeWidthRejection(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false), uri.Query))
                    return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
            response.Dispose();
            using var retry = CreateContextBoundRequest(owner, request.Method, plain, null);
            if (contentBytes != null)
            {
                retry.Content = new ByteArrayContent(contentBytes);
                retry.Content.Headers.ContentType = contentType;
            }
            response = await SendWithRetryAsync(retry, ct, allowTokenRefresh, transport).ConfigureAwait(false);
            response.RequestMessage = retry;
            // Only a successful read without widths establishes that the capability was stale.
            if (response.IsSuccessStatusCode && IsCurrentContext(owner) && Artwork.Reject(owner.BaseUrl))
                _ = new ImagesApi(this).RefreshAfterRejectionAsync(owner);
        }

        return response;
    }

    private static bool MayBeWidthRejection(byte[] body, string query)
    {
        try
        {
            using var problem = JsonDocument.Parse(body);
            var root = problem.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            string? Text(string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var type = Text("type")?.Split(['?', '#'])[0].TrimEnd('/').Split('/')[^1];
            var code = Text("error") ?? Text("code") ?? type;
            if (code == "invalid_cursor" || type == "invalid_cursor") return false;

            // Older servers may give only a generic bad request. When a field is named,
            // only retry if it is one of the widths actually sent on this read.
            var generic = code is null or "bad_request";
            if (!root.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array) return generic;
            foreach (var error in errors.EnumerateArray())
            {
                if (error.ValueKind != JsonValueKind.Object || !error.TryGetProperty("location", out var location) ||
                    location.ValueKind != JsonValueKind.String || location.GetString() is not { Length: > 0 } field) continue;
                generic = false;
                var parameter = field[(field.LastIndexOfAny(['.', '/']) + 1)..];
                if (parameter.EndsWith("_width", StringComparison.Ordinal) &&
                    query.TrimStart('?').Split('&').Any(pair => pair.StartsWith(parameter + "=", StringComparison.Ordinal))) return true;
            }
            return generic;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static async Task BufferProblemBodyAsync(HttpResponseMessage response, TimeSpan transportTimeout, CancellationToken ct)
    {
        // Leave the HTTP/1.1 connection available for refresh, but don't let an optional problem
        // body consume an entire request timeout (or wait forever on an infinite-timeout transport).
        var budget = TimeSpan.FromSeconds(5);
        if (transportTimeout != Timeout.InfiniteTimeSpan && transportTimeout < budget) budget = transportTimeout;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget);
        try
        {
            await response.Content.LoadIntoBufferAsync(64 * 1024, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            (error is IOException or HttpRequestException or OperationCanceledException))
        {
            // Release the unread transport body; keep the status and headers if refresh is refused.
            response.Content.Dispose();
            response.Content = new ByteArrayContent([]);
        }
    }

    private async Task<HttpResponseMessage> SendHttpAttemptAsync(
        HttpRequestMessage request, string actionId, int attempt, CancellationToken ct, HttpClient transport)
    {
        // Only fixed route categories are persisted: never hosts, item/profile
        // identifiers, query strings, headers or request/response bodies.
        var path = request.RequestUri?.AbsolutePath ?? "";
        var route = path.StartsWith("/api/v2/home/dismissals/next_up/", StringComparison.Ordinal)
            ? "home.dismissals.next_up"
            : path.StartsWith("/api/v2/home/dismissals/continue_watching/", StringComparison.Ordinal)
                ? "home.dismissals.continue_watching" : "api.request";
        var isDismissal = route != "api.request";
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var context = GetRequestContextSnapshot();
        var summary = $"utc={DateTime.UtcNow:O} action={actionId} route={route} method={request.Method} attempt={attempt} authGeneration={context.AuthenticationGeneration} contextGeneration={context.RequestContextGeneration}";
        if (isDismissal) Services.LocalLog.AppendLine("api_diagnostics.txt", summary + " stage=request");
        try
        {
            var response = await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (isDismissal || !response.IsSuccessStatusCode)
                Services.LocalLog.AppendLine("api_diagnostics.txt", summary + $" stage=response status={(int)response.StatusCode} elapsedMs={elapsed.ElapsedMilliseconds}");
            return response;
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested || isDismissal)
            {
                // Prepared-file administration (titles, device and account names, revoke reasons, and the directory a node's save carries) records only a fixed category.
                if (path.StartsWith("/api/v2/admin/downloads/", StringComparison.Ordinal) || path == "/api/v2/admin/nodes" || path.StartsWith("/api/v2/admin/nodes/", StringComparison.Ordinal))
                {
                    Services.LocalLog.AppendLine("api_diagnostics.txt", summary + $" stage=transport elapsedMs={elapsed.ElapsedMilliseconds} error=admin_downloads_nodes_transport_failed");
                    throw;
                }
                // A bootstrap transport can echo request values in its exception.
                // Keep the diagnostic boundary, but never record a binding secret.
                if (request.Options.TryGetValue(DeviceBootstrapOption, out var bootstrap) && bootstrap)
                    Services.LocalLog.AppendLine("api_diagnostics.txt", summary + $" stage=transport elapsedMs={elapsed.ElapsedMilliseconds} error=device_bootstrap_transport_failed");
                else if (path.StartsWith("/api/v2/admin/autoscan", StringComparison.Ordinal))
                    Services.LocalLog.AppendLine("api_diagnostics.txt", summary + $" stage=transport elapsedMs={elapsed.ElapsedMilliseconds} error=autoscan_transport_failed");
                else if (path.StartsWith("/api/v2/admin/issue", StringComparison.Ordinal))
                    Services.LocalLog.AppendLine("api_diagnostics.txt", summary + $" stage=transport elapsedMs={elapsed.ElapsedMilliseconds} error=admin_issues_transport_failed");
                else if (path.StartsWith("/api/v2/admin/storage-transitions", StringComparison.Ordinal))
                    Services.LocalLog.AppendLine("api_diagnostics.txt", summary + $" stage=transport elapsedMs={elapsed.ElapsedMilliseconds} error=storage_transition_transport_failed");
                else if (path.StartsWith("/api/v2/admin/settings", StringComparison.Ordinal) ||
                    path.StartsWith("/api/v2/admin/notifications", StringComparison.Ordinal))
                    Services.LocalLog.AppendLine("api_diagnostics.txt", summary + $" stage=transport elapsedMs={elapsed.ElapsedMilliseconds} error=settings_transport_failed");
                // Destination settings carry secrets the person typed: record only a fixed category.
                else if (path.StartsWith("/api/v2/notifications/plugin-destinations", StringComparison.Ordinal))
                    Services.LocalLog.AppendLine("api_diagnostics.txt", summary + $" stage=transport elapsedMs={elapsed.ElapsedMilliseconds} error=notification_destination_transport_failed");
                // A question, its answer and recap text belong to the viewer: record only a fixed category.
                else if (path.StartsWith("/api/v2/watch/", StringComparison.Ordinal) &&
                    (path.Contains("/companion", StringComparison.Ordinal) || path.EndsWith("/dialogue/lines", StringComparison.Ordinal)))
                    Services.LocalLog.AppendLine("api_diagnostics.txt", summary + $" stage=transport elapsedMs={elapsed.ElapsedMilliseconds} error=watch_companion_transport_failed");
                else if (path.StartsWith("/api/v2/admin/plugins/", StringComparison.Ordinal))
                    Services.LocalLog.AppendLine("api_diagnostics.txt", summary + $" stage=transport elapsedMs={elapsed.ElapsedMilliseconds} error=plugin_management_transport_failed");
                else if (request.Options.TryGetValue(AdminAutoscanSensitiveOption, out var sensitiveAutoscan) && sensitiveAutoscan)
                    Services.LocalLog.AppendLine("api_diagnostics.txt", summary + $" stage=transport elapsedMs={elapsed.ElapsedMilliseconds} error=autoscan_transport_failed");
                else if (request.Options.TryGetValue(AdminAccessSensitiveOption, out var adminAccess) && adminAccess)
                    Services.LocalLog.AppendLine("api_diagnostics.txt", summary + $" stage=transport elapsedMs={elapsed.ElapsedMilliseconds} error=admin_access_transport_failed");
                else if (request.Options.TryGetValue(AdminResourceSensitiveOption, out var sensitiveAdminResource) && sensitiveAdminResource)
                    Services.LocalLog.AppendLine("api_diagnostics.txt", summary + $" stage=transport elapsedMs={elapsed.ElapsedMilliseconds} error=admin_resource_transport_failed");
                else if (request.Options.TryGetValue(AdminRequestsSensitiveOption, out var requestsSensitive) && requestsSensitive)
                    Services.LocalLog.AppendLine("api_diagnostics.txt", summary + $" stage=transport elapsedMs={elapsed.ElapsedMilliseconds} error=request_administration_transport_failed");
                else
                    Services.LocalLog.AppendException("api_diagnostics.txt", ex,
                        summary + $" stage=transport elapsedMs={elapsed.ElapsedMilliseconds}", actionId);
            }
            throw;
        }
    }

    private (long AuthenticationGeneration, long RequestContextGeneration, string? AccessToken)
        GetRequestContextSnapshot()
    {
        lock (_authStateGate)
            return (_authenticationGeneration, _requestContextGeneration, _accessToken);
    }

    private async Task<T> SendAsync<T>(
        HttpRequestMessage request,
        CancellationToken ct,
        bool allowTokenRefresh = true,
        bool allowNoContent = false)
    {
        using var localizedRead = LocalizedReads.Begin(request, ct);
        ct = localizedRead?.Token ?? ct;
        // ConfigureAwait(false) on both awaits so the HTTP and JSON work
        // doesn't capture the calling SynchronizationContext — on WinUI 3
        // the UI thread was the one doing deserialization, which caused
        // multi-second freezes on larger catalog/home-section responses.
        var browseResponse = typeof(T).Name switch
        {
            "CatalogResponse" or "CatalogFiltersResponse" or "HomeLayoutResponse"
                or "HomeSectionItemsResponse" or "HomeSectionsResponse" => typeof(T).Name,
            _ => null,
        };
        HttpResponseMessage response;
        using (Services.LibraryPerformanceTrace.Measure(
            browseResponse == null ? null : $"{browseResponse}-response-headers"))
        {
            response = await SendWithRetryAsync(request, ct, allowTokenRefresh).ConfigureAwait(false);
        }
        using (response)
        using (Services.LibraryPerformanceTrace.Measure(
            browseResponse == null ? null : $"{browseResponse}-body-and-json"))
        {
            if (allowNoContent && response.StatusCode == System.Net.HttpStatusCode.NoContent) return default!;
            try
            {
                var value = await ReadJsonResponseAsync<T>(response, request, ct).ConfigureAwait(false);
                localizedRead?.EnsureCurrent();
                var sentUri = response.RequestMessage?.RequestUri ?? request.RequestUri!;
                if (value is Models.Catalog.CatalogResponse page)
                    Artwork.RememberPage(sentUri, page.Page?.NextCursor, page.Snapshot);
                else if (value is RecommendationsApi.TasteSeedLineup lineup)
                    Artwork.RememberPage(sentUri, lineup.Page?.NextCursor);
                return value!;
            }
            catch (Exception ex) when (!response.IsSuccessStatusCode &&
                ex is IOException or HttpRequestException or TimeoutException or OperationCanceledException)
            {
                // Problem details are optional. Losing them does not undo a definitive response or Retry-After.
                var status = new ApiException("unknown", $"HTTP {(int)response.StatusCode}", (int)response.StatusCode,
                    retryAfterSeconds: ReadRetryAfterSeconds(response))
                {
                    RefreshReplayRejected = request.Options.TryGetValue(RefreshReplayRejectedOption, out _),
                };
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ex.Message, status, ct);
                throw status;
            }
        }
    }

    private Task<T?> ReadJsonResponseAsync<T>(HttpResponseMessage response, HttpRequestMessage request, CancellationToken ct)
        => WithBodyDeadlineAsync<T?>(ct, async bodyToken =>
        {
            if (!response.IsSuccessStatusCode) await ThrowApiException(response, request, bodyToken).ConfigureAwait(false);
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, bodyToken).ConfigureAwait(false);
        });

    /// <summary>
    /// Requests are sent with <see cref="HttpCompletionOption.ResponseHeadersRead"/>, so
    /// <see cref="HttpClient.Timeout"/> stops counting when the headers arrive. A response that
    /// stalls after them would otherwise be read for as long as the caller's own token allows,
    /// which for a caller without one is forever. The body gets the same budget again, and running
    /// out is reported the way the client reports its own timeout: a
    /// <see cref="TaskCanceledException"/> carrying a <see cref="TimeoutException"/>.
    /// </summary>
    private async Task<TResult> WithBodyDeadlineAsync<TResult>(CancellationToken ct, Func<CancellationToken, Task<TResult>> read)
    {
        var budget = _http.Timeout;
        if (budget == Timeout.InfiniteTimeSpan) return await read(ct).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget);
        try { return await read(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TaskCanceledException(
                $"The response body did not arrive within {budget.TotalSeconds:0} seconds.", new TimeoutException(error.Message, error));
        }
    }

    private async Task SendNoContentAsync(
        HttpRequestMessage request,
        CancellationToken ct,
        bool allowTokenRefresh = true)
    {
        using var response = await SendWithRetryAsync(request, ct, allowTokenRefresh).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return;
        await WithBodyDeadlineAsync(ct, async bodyToken =>
        {
            await ThrowApiException(response, request, bodyToken).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }

    private async Task ThrowApiException(
        HttpResponseMessage response,
        HttpRequestMessage request,
        CancellationToken ct)
    {
        string? code = null, detail = null, location = null, problemType = null, problemTitle = null, problemDetail = null;
        string? problemReason = null;
        var fieldErrors = new List<ApiFieldError>();
        try
        {
            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
            var root = body.RootElement;
            // Error bodies are best-effort: a non-object must not hide the HTTP status.
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a problem object.");
            string? Text(string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            code = Text("error") ?? Text("code");
            detail = Text("detail") ?? Text("message") ?? Text("title");
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
                && errors[0].ValueKind == JsonValueKind.Object && errors[0].TryGetProperty("location", out var rejectedField)
                && rejectedField.ValueKind == JsonValueKind.String)
                location = rejectedField.GetString();
            problemTitle = Text("title");
            problemDetail = Text("detail");
            if (Text("type") is { Length: > 0 } typeText)
            {
                var typePath = typeText.Split('?', '#')[0];
                problemType = typePath[(typePath.LastIndexOf('/') + 1)..];
                if (problemType.Length == 0) problemType = null;
            }
            if (root.TryGetProperty("errors", out var allErrors) && allErrors.ValueKind == JsonValueKind.Array)
                foreach (var error in allErrors.EnumerateArray())
                {
                    if (error.ValueKind != JsonValueKind.Object || !error.TryGetProperty("code", out var errorCode)
                        || errorCode.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(errorCode.GetString())) continue;
                    string? Field(string key) => error.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    fieldErrors.Add(new ApiFieldError(Field("location"), errorCode.GetString()!, Field("detail")));
                }
            if (code == null && Uri.TryCreate(Text("type"), UriKind.Absolute, out var type) &&
                type.AbsolutePath.StartsWith("/docs/api/v2/problems/", StringComparison.Ordinal))
                code = type.Segments.LastOrDefault()?.TrimEnd('/');
            if (response.StatusCode == System.Net.HttpStatusCode.Gone &&
                (problemType == "playback_session_ended" || code == "playback_session_ended") &&
                Text("reason") is { } reason && reason is "admin" or "no_progress")
                problemReason = reason;
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { } // GetString can reject an unpaired surrogate after parsing succeeds.
        catch (NotSupportedException) { }
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden &&
            !request.Options.TryGetValue(DetachedProfileOption, out _) &&
            string.Equals(code, "profile_unverified", StringComparison.Ordinal))
        {
            var context = CreateProfileVerificationContext(request);
            try { _profileVerificationRequired?.Invoke(context); }
            catch { }
        }
        throw new ApiException(code ?? "unknown", detail ?? $"HTTP {(int)response.StatusCode}", (int)response.StatusCode, location,
            ReadRetryAfterSeconds(response))
        {
            RefreshReplayRejected = request.Options.TryGetValue(RefreshReplayRejectedOption, out _),
            ProblemType = problemType,
            ProblemReason = problemReason,
            ProblemTitle = problemTitle,
            ProblemDetail = problemDetail,
            CurrentETag = response.StatusCode == System.Net.HttpStatusCode.PreconditionFailed ? response.Headers.ETag?.ToString() : null,
            FieldErrors = fieldErrors,
        };
    }

    private static ProfileVerificationContext CreateProfileVerificationContext(HttpRequestMessage request)
    {
        request.Options.TryGetValue(AuthenticationGenerationOption, out var authenticationGeneration);
        request.Options.TryGetValue(RequestContextGenerationOption, out var requestContextGeneration);
        string? profileId = null;
        if (request.Headers.TryGetValues("X-Profile-Id", out var values))
            profileId = values.FirstOrDefault();
        return new ProfileVerificationContext(authenticationGeneration, requestContextGeneration, profileId);
    }
}
