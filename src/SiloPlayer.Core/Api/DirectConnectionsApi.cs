using System.Globalization;
using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Models.DirectConnections;

namespace SiloPlayer.Core.Api;

/// <summary>
/// The signed-in account a direct-connection operation acts for: the saved server address, the account and the login
/// session generation. Operations require a current session, except a one-shot withdrawal captured before that session ended.
/// </summary>
public sealed record DirectConnectionSession(string ServerUrl, string AccountId, long AuthenticationGeneration);

public enum DirectConnectionsCapabilityOutcome
{
    /// <summary><see cref="DirectConnectionsCapabilityRead.Capability"/> holds a validated document.</summary>
    Document,
    /// <summary>304 to the sent validator: the caller keeps its copy.</summary>
    NotModified,
    /// <summary>404, 405 or 501: the server has no direct connections.</summary>
    Unsupported,
    /// <summary>The answer was not a usable capability document. Treated as unavailable.</summary>
    Invalid,
    /// <summary>503 <c>dependency_unavailable</c>: read again after <see cref="DirectConnectionsCapabilityRead.RetryAfter"/>.</summary>
    DependencyUnavailable,
    SessionExpired,
    /// <summary>The login session or server changed before or while the read ran; nothing was used.</summary>
    SessionChanged,
    Failed,
}

public sealed record DirectConnectionsCapabilityRead(
    DirectConnectionsCapabilityOutcome Outcome,
    DirectConnectionsCapability? Capability = null,
    string? ETag = null,
    TimeSpan? RetryAfter = null,
    int? Status = null);

public enum DirectConnectionEnrollOutcome
{
    Enrolled,
    /// <summary>409 <c>direct_device_limit</c>: the account holds 32 enrollments. Show the limit.</summary>
    DeviceLimit,
    /// <summary>409 <c>direct_node_key_conflict</c>: make a new node key and enroll again.</summary>
    NodeKeyConflict,
    /// <summary>422 at <c>body.node_key</c>: the key was refused as malformed or zero.</summary>
    InvalidNodeKey,
    /// <summary>409 <c>capability_disabled</c>: use the regular path.</summary>
    CapabilityDisabled,
    /// <summary>401 <c>session_expired</c>: the login session ended.</summary>
    SessionExpired,
    /// <summary>403 <c>permission_denied</c>: an API key or a View as user session.</summary>
    PermissionDenied,
    /// <summary>503 <c>dependency_unavailable</c>: wait <see cref="DirectConnectionEnrollResult.RetryAfter"/>.</summary>
    DependencyUnavailable,
    /// <summary>404 <c>not_found</c>: the profile was deleted while the request ran.</summary>
    NotFound,
    SessionChanged,
    Failed,
}

/// <summary>An enrollment answer. <see cref="Enrollment"/> holds the ticket and prints it redacted.</summary>
public sealed record DirectConnectionEnrollResult(
    DirectConnectionEnrollOutcome Outcome,
    DirectConnectionEnrollment? Enrollment = null,
    TimeSpan? RetryAfter = null,
    int? Status = null,
    string? Code = null);

public enum DirectConnectionWithdrawOutcome { Withdrawn, SessionChanged, Failed }

public enum DirectConnectionServerIdentityOutcome { Identity, SessionChanged, Failed }

/// <summary>The server's <c>server_id</c> from <c>/api/v2/system/identity</c>, which scopes the node key.</summary>
public sealed record DirectConnectionServerIdentityRead(DirectConnectionServerIdentityOutcome Outcome, string? ServerId = null, int? Status = null);

/// <summary>The direct-connection operations the service uses; a seam for tests.</summary>
public interface IDirectConnectionsApi
{
    /// <summary>The client's current session for <paramref name="accountId"/>, or null when no server is configured.</summary>
    DirectConnectionSession? CaptureSession(string accountId);
    /// <summary>True while <paramref name="session"/> is still the client's login session on the same server.</summary>
    bool IsCurrentSession(DirectConnectionSession session);
    Task<DirectConnectionsCapabilityRead> GetCapabilityAsync(DirectConnectionSession session, string? etag, CancellationToken ct);
    /// <summary>Reads <c>server_id</c> with the session's identity. A server whose identity cannot be read does not enroll.</summary>
    Task<DirectConnectionServerIdentityRead> GetServerIdentityAsync(DirectConnectionSession session, CancellationToken ct);
    Task<DirectConnectionEnrollResult> EnrollAsync(DirectConnectionSession session, string nodeKey, string connectionPath, CancellationToken ct);
    Task<DirectConnectionWithdrawOutcome> WithdrawAsync(DirectConnectionSession session, CancellationToken ct);
}

/// <summary>
/// The account-level direct-connection operations (official <c>getDirectConnectionsCapability</c>,
/// <c>enrollDirectConnectionDevice</c>, <c>withdrawDirectConnectionDevice</c>). Each request carries the client's login session
/// and <c>X-Silo-Device-Id</c>, is bound to the session it was asked for, and reads a bounded answer that is validated before use.
/// Problem documents map to typed outcomes; nothing here logs or throws a ticket.
/// </summary>
public sealed class DirectConnectionsApi(SiloApiClient client) : IDirectConnectionsApi
{
    public const string CapabilityPath = "/api/v2/capabilities/direct-connections";
    public const string EnrollmentPath = "/api/v2/direct-connections/enrollment";
    public const string ServerIdentityPath = "/api/v2/system/identity";
    public const int MaxResponseBytes = 64 * 1024;
    public const int MaxHosts = 16, MaxStunServers = 16, MaxStunServerLength = 261, MaxTicketLength = 8192, MaxUrlLength = 2048, MaxServerIdLength = 128;
    private const int MaxShortText = 256;
    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(30);

    public DirectConnectionSession? CaptureSession(string accountId)
    {
        var context = client.CaptureContext();
        return string.IsNullOrWhiteSpace(context.BaseUrl) || string.IsNullOrWhiteSpace(accountId) ? null
            : new(context.BaseUrl, accountId, context.AuthenticationGeneration);
    }

    public bool IsCurrentSession(DirectConnectionSession session)
    {
        var context = client.CaptureContext();
        return context.AuthenticationGeneration == session.AuthenticationGeneration &&
            string.Equals(context.BaseUrl, session.ServerUrl, StringComparison.OrdinalIgnoreCase);
    }

    private ApiIdentityContext? Owner(DirectConnectionSession session)
    {
        var owner = client.CaptureIdentityContext();
        return owner.AuthenticationGeneration == session.AuthenticationGeneration &&
            string.Equals(owner.BaseUrl, session.ServerUrl, StringComparison.OrdinalIgnoreCase) ? owner : null;
    }

    public async Task<DirectConnectionsCapabilityRead> GetCapabilityAsync(DirectConnectionSession session, string? etag, CancellationToken ct)
    {
        if (Owner(session) is not { } owner) return new(DirectConnectionsCapabilityOutcome.SessionChanged);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RequestDeadline);
        DirectConnectionsWireResponse response;
        try
        {
            response = await client.SendDirectConnectionsAsync(owner, HttpMethod.Get, CapabilityPath, null, etag, MaxResponseBytes,
                allowTokenRefresh: true, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ApiException error)
        {
            var status = error.StatusCode;
            if (status is 404 or 405 or 501) return new(DirectConnectionsCapabilityOutcome.Unsupported, Status: status);
            if (status == 401) return new(DirectConnectionsCapabilityOutcome.SessionExpired, Status: status);
            if (status == 503 || Has(error, "dependency_unavailable"))
                return new(DirectConnectionsCapabilityOutcome.DependencyUnavailable, RetryAfter: RetryAfter(error), Status: status);
            return new(DirectConnectionsCapabilityOutcome.Failed, RetryAfter: Optional(error), Status: status);
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or InvalidDataException or IOException)
        {
            return new(IsCurrentSession(session) ? DirectConnectionsCapabilityOutcome.Failed : DirectConnectionsCapabilityOutcome.SessionChanged);
        }
        if (response.Status == HttpStatusCode.NotModified) return new(DirectConnectionsCapabilityOutcome.NotModified, ETag: response.ETag);
        var capability = ParseCapability(response.Body);
        return capability == null ? new(DirectConnectionsCapabilityOutcome.Invalid)
            : new(DirectConnectionsCapabilityOutcome.Document, capability, response.ETag);
    }

    public async Task<DirectConnectionServerIdentityRead> GetServerIdentityAsync(DirectConnectionSession session, CancellationToken ct)
    {
        if (Owner(session) is not { } owner) return new(DirectConnectionServerIdentityOutcome.SessionChanged);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RequestDeadline);
        DirectConnectionsWireResponse response;
        try
        {
            response = await client.SendDirectConnectionsAsync(owner, HttpMethod.Get, ServerIdentityPath, null, null, MaxResponseBytes,
                allowTokenRefresh: true, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ApiException error) { return new(DirectConnectionServerIdentityOutcome.Failed, Status: error.StatusCode); }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or InvalidDataException or IOException)
        {
            return new(IsCurrentSession(session) ? DirectConnectionServerIdentityOutcome.Failed : DirectConnectionServerIdentityOutcome.SessionChanged);
        }
        var serverId = ParseServerId(response.Body);
        return serverId == null ? new(DirectConnectionServerIdentityOutcome.Failed, Status: (int)response.Status)
            : new(DirectConnectionServerIdentityOutcome.Identity, serverId, (int)response.Status);
    }

    /// <summary><c>server_id</c>: 1 to 128 printable ASCII characters. Anything else is no identity.</summary>
    internal static string? ParseServerId(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("server_id", out var value) || value.ValueKind != JsonValueKind.String)
                return null;
            return value.GetString() is { Length: > 0 and <= MaxServerIdLength } id && id.All(c => c is > ' ' and < '\u007f') ? id : null;
        }
        catch (JsonException) { return null; }
    }

    public async Task<DirectConnectionEnrollResult> EnrollAsync(DirectConnectionSession session, string nodeKey, string connectionPath, CancellationToken ct)
    {
        if (!DirectConnectionValues.IsNodeKey(nodeKey)) throw new ArgumentException("A public node key is required.", nameof(nodeKey));
        if (connectionPath is not (DirectConnectionValues.PathAutomatic or DirectConnectionValues.PathDirectOnly))
            throw new ArgumentException("Unknown connection path.", nameof(connectionPath));
        if (Owner(session) is not { } owner) return new(DirectConnectionEnrollOutcome.SessionChanged);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RequestDeadline);
        DirectConnectionsWireResponse response;
        try
        {
            // An IDictionary<string, object?> is sent verbatim; any other dictionary type would be reflected on as an object.
            var body = new Dictionary<string, object?> { ["node_key"] = nodeKey, ["connection_path"] = connectionPath };
            response = await client.SendDirectConnectionsAsync(owner, HttpMethod.Post, EnrollmentPath, body, null, MaxResponseBytes,
                allowTokenRefresh: true, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ApiException error) { return MapEnrollProblem(error); }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or InvalidDataException or IOException)
        {
            return new(IsCurrentSession(session) ? DirectConnectionEnrollOutcome.Failed : DirectConnectionEnrollOutcome.SessionChanged);
        }
        var enrollment = ParseEnrollment(response.Body);
        return enrollment == null ? new(DirectConnectionEnrollOutcome.Failed, Status: (int)response.Status, Code: "invalid_response")
            : new(DirectConnectionEnrollOutcome.Enrolled, enrollment, Status: (int)response.Status);
    }

    internal Func<CancellationToken, Task<DirectConnectionWithdrawOutcome>>? CaptureWithdrawal(DirectConnectionSession session)
        => client.CaptureDirectConnectionWithdrawal(session);

    public async Task<DirectConnectionWithdrawOutcome> WithdrawAsync(DirectConnectionSession session, CancellationToken ct)
    {
        if (Owner(session) is not { } owner) return DirectConnectionWithdrawOutcome.SessionChanged;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RequestDeadline);
        try
        {
            // Sign-out withdraws with the session that is ending: never refresh it to replay the call.
            await client.SendDirectConnectionsAsync(owner, HttpMethod.Delete, EnrollmentPath, null, null, MaxResponseBytes,
                allowTokenRefresh: false, deadline.Token).ConfigureAwait(false);
            return DirectConnectionWithdrawOutcome.Withdrawn;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ApiException) { return DirectConnectionWithdrawOutcome.Failed; }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or InvalidDataException or IOException)
        {
            return IsCurrentSession(session) ? DirectConnectionWithdrawOutcome.Failed : DirectConnectionWithdrawOutcome.SessionChanged;
        }
    }

    internal static DirectConnectionEnrollResult MapEnrollProblem(ApiException error)
    {
        var status = error.StatusCode;
        DirectConnectionEnrollOutcome outcome;
        if (Has(error, "direct_device_limit")) outcome = DirectConnectionEnrollOutcome.DeviceLimit;
        else if (Has(error, "direct_node_key_conflict")) outcome = DirectConnectionEnrollOutcome.NodeKeyConflict;
        else if (Has(error, "capability_disabled")) outcome = DirectConnectionEnrollOutcome.CapabilityDisabled;
        else if (Has(error, "session_expired") || status == 401) outcome = DirectConnectionEnrollOutcome.SessionExpired;
        else if (Has(error, "permission_denied") || status == 403) outcome = DirectConnectionEnrollOutcome.PermissionDenied;
        else if (Has(error, "dependency_unavailable") || status == 503) outcome = DirectConnectionEnrollOutcome.DependencyUnavailable;
        else if (status == 404) outcome = DirectConnectionEnrollOutcome.NotFound;
        else if (status == 422 && (error.FieldErrors.Any(field => field.Location == "body.node_key") || error.ErrorLocation == "body.node_key"))
            outcome = DirectConnectionEnrollOutcome.InvalidNodeKey;
        else outcome = DirectConnectionEnrollOutcome.Failed;
        var retryAfter = outcome == DirectConnectionEnrollOutcome.DependencyUnavailable ? RetryAfter(error) : Optional(error);
        return new(outcome, RetryAfter: retryAfter, Status: status, Code: Code(error));
    }

    private static string? Code(ApiException error)
    {
        var code = error.ProblemType ?? error.ErrorCode;
        return code is { Length: > 0 and <= 64 } && code.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_') ? code : null;
    }

    private static bool Has(ApiException error, string code)
        => string.Equals(error.ProblemType, code, StringComparison.Ordinal) || string.Equals(error.ErrorCode, code, StringComparison.Ordinal);

    private static TimeSpan RetryAfter(ApiException error) => Optional(error) ?? DefaultRetryAfter;

    private static TimeSpan? Optional(ApiException error)
    {
        if (error.RetryAfterSeconds is not { } seconds || !double.IsFinite(seconds) || seconds < 0) return null;
        var value = TimeSpan.FromSeconds(Math.Max(1, seconds));
        return value > MaxRetryAfter ? MaxRetryAfter : value;
    }

    /// <summary>Validates a capability document. Returns null for anything that is not one; an unknown <c>state</c> is kept as is.</summary>
    internal static DirectConnectionsCapability? ParseCapability(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!TryText(root, "state", MaxShortText, required: true, out var state) || state!.Length == 0) return null;
            if (!root.TryGetProperty("allowed", out var allowedValue) || allowedValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
            string? revision = null;
            if (root.TryGetProperty("revision", out var revisionValue))
            {
                if (revisionValue.ValueKind == JsonValueKind.String) revision = revisionValue.GetString();
                else if (revisionValue.ValueKind == JsonValueKind.Number) revision = revisionValue.GetRawText();
                else if (revisionValue.ValueKind != JsonValueKind.Null) return null;
                if (revision is { Length: > MaxShortText }) return null;
            }
            if (!TryText(root, "protocol_revision", MaxShortText, required: false, out var protocol) ||
                !TryText(root, "coordination_url", MaxUrlLength, required: false, out var coordination) ||
                !TryText(root, "tls_pin", MaxShortText, required: false, out var pin)) return null;
            var stun = new List<string>();
            if (root.TryGetProperty("stun_servers", out var stunValue) && stunValue.ValueKind != JsonValueKind.Null)
            {
                if (stunValue.ValueKind != JsonValueKind.Array || stunValue.GetArrayLength() > MaxStunServers) return null;
                foreach (var entry in stunValue.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { Length: > 0 and <= MaxStunServerLength } server ||
                        !IsPlainText(server)) return null;
                    stun.Add(server);
                }
            }
            bool? ack = null;
            if (root.TryGetProperty("ack_decimation", out var ackValue))
            {
                if (ackValue.ValueKind is JsonValueKind.True or JsonValueKind.False) ack = ackValue.GetBoolean();
                else if (ackValue.ValueKind != JsonValueKind.Null) return null;
            }
            int? window = null;
            if (root.TryGetProperty("receive_window_mib", out var windowValue))
            {
                if (windowValue.ValueKind == JsonValueKind.Number && windowValue.TryGetInt32(out var mib))
                    window = mib is >= 4 and <= 128 ? mib : null; // Outside the server's clamp: keep the client default.
                else if (windowValue.ValueKind != JsonValueKind.Null) return null;
            }
            var hosts = new List<DirectConnectionHost>();
            if (root.TryGetProperty("hosts", out var hostsValue) && hostsValue.ValueKind != JsonValueKind.Null)
            {
                if (hostsValue.ValueKind != JsonValueKind.Array || hostsValue.GetArrayLength() > MaxHosts) return null;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var host in hostsValue.EnumerateArray())
                {
                    if (host.ValueKind != JsonValueKind.Object ||
                        !TryText(host, "host_id", MaxShortText, required: true, out var id) || id!.Length == 0 || !seen.Add(id) ||
                        !TryText(host, "node_key", MaxShortText, required: false, out var key) ||
                        !TryText(host, "state", MaxShortText, required: true, out var hostState)) return null;
                    hosts.Add(new(id, key ?? "", hostState!));
                }
            }
            return new(revision, state, allowedValue.GetBoolean(), protocol ?? "", coordination ?? "", pin ?? "",
                stun.AsReadOnly(), ack, window, hosts.AsReadOnly());
        }
        catch (JsonException) { return null; }
    }

    internal static DirectConnectionEnrollment? ParseEnrollment(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("ticket", out var ticketValue) || ticketValue.ValueKind != JsonValueKind.String ||
                ticketValue.GetString() is not { Length: > 0 and <= MaxTicketLength } ticket || !ticket.All(c => c is > ' ' and < '\u007f')) return null;
            if (!root.TryGetProperty("expires_at", out var expiresValue) || expiresValue.ValueKind != JsonValueKind.String ||
                !DateTimeOffset.TryParse(expiresValue.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires)) return null;
            if (!TryText(root, "coordination_url", MaxUrlLength, required: false, out var coordination)) return null;
            return new(ticket, expires.ToUniversalTime(), coordination ?? "");
        }
        catch (JsonException) { return null; }
    }

    private static bool TryText(JsonElement owner, string name, int maxLength, bool required, out string? value)
    {
        value = null;
        if (!owner.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null) return !required;
        if (element.ValueKind != JsonValueKind.String) return false;
        value = element.GetString() ?? "";
        return value.Length <= maxLength && IsPlainText(value);
    }

    private static bool IsPlainText(string value) => !value.Any(char.IsControl);
}
