namespace SiloPlayer.Core.Models.DirectConnections;

/// <summary>Wire values of the direct-connection contract (official <c>docs/direct-connections-api.md</c>).</summary>
public static class DirectConnectionValues
{
    public const string StateAvailable = "available";
    public const string StateDisabled = "disabled";
    public const string StateNotConfigured = "not_configured";
    public const string HostStateAvailable = "available";
    /// <summary>The host is going away: a running session keeps it, no new direct session starts.</summary>
    public const string HostStateDraining = "draining";
    public const string ApiHostId = "api";
    public const string PathAutomatic = "automatic";
    public const string PathDirectOnly = "direct_only";

    /// <summary>The client-local <c>playback.connection_path</c>: <c>direct_only</c> when saved so, otherwise <c>automatic</c>.</summary>
    public static string NormalizeConnectionPath(string? value)
        => string.Equals(value, PathDirectOnly, StringComparison.Ordinal) ? PathDirectOnly : PathAutomatic;

    /// <summary><c>nodekey:</c> followed by 64 lowercase hex digits, not all zero.</summary>
    public static bool IsNodeKey(string? value)
    {
        const string prefix = "nodekey:";
        if (value is not { Length: 72 } || !value.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var allZero = true;
        for (var i = prefix.Length; i < value.Length; i++)
        {
            var c = value[i];
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
            if (c != '0') allZero = false;
        }
        return !allZero;
    }
}

/// <summary>One engine host the capability document lists. Only <c>api</c> exists today.</summary>
public sealed record DirectConnectionHost(string HostId, string NodeKey, string State);

/// <summary>
/// <c>GET /api/v2/capabilities/direct-connections</c>. Fields the server may omit are nullable. Nothing here is a secret:
/// <see cref="TlsPin"/> and node keys are public values.
/// </summary>
public sealed record DirectConnectionsCapability(
    string? Revision,
    string State,
    bool Allowed,
    string ProtocolRevision,
    string CoordinationUrl,
    string TlsPin,
    IReadOnlyList<string> StunServers,
    bool? AckDecimation,
    int? ReceiveWindowMib,
    IReadOnlyList<DirectConnectionHost> Hosts)
{
    /// <summary>The <c>api</c> host, or null when the document lists none.</summary>
    public DirectConnectionHost? ApiHost => Hosts.FirstOrDefault(host => host.HostId == DirectConnectionValues.ApiHostId);
}

/// <summary>
/// The answer to an enrollment: the ticket the engine presents on every coordination request. The ticket is a secret: it
/// never appears in <see cref="ToString"/>, a log line or an exception.
/// </summary>
public sealed class DirectConnectionEnrollment(string ticket, DateTimeOffset expiresAt, string coordinationUrl)
{
    public string Ticket { get; } = ticket;
    public DateTimeOffset ExpiresAt { get; } = expiresAt;
    public string CoordinationUrl { get; } = coordinationUrl;
    public override string ToString() => $"DirectConnectionEnrollment {{ Ticket = <redacted>, ExpiresAt = {ExpiresAt:O} }}";
}
