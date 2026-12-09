using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using SiloPlayer.Core.Models.DirectConnections;

namespace SiloPlayer.Core.Services.DirectConnections;

/// <summary>The official client contract's feature-detection, trust and coordination URL rules.</summary>
public static class DirectConnectionRules
{
    public const int MaxUrlLength = 2048;

    /// <summary>
    /// Rule 8: the saved base URL is absolute <c>https</c> with a host and no user information, query or fragment. The certificate
    /// half of the rule holds because every API call goes through <see cref="Api.SiloHttpClientFactory"/>, whose handler has no
    /// certificate callback: Windows' own trust decides, and an untrusted server answers no capability read at all.
    /// </summary>
    public static bool IsSecureBaseUrl(string? savedBaseUrl)
        => Uri.TryCreate(savedBaseUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    /// <summary>
    /// The coordination base URL: a value starting with <c>/</c> is appended to the saved base URL, keeping its path; an absolute
    /// <c>https</c> URL is used as is; anything else is refused (null). The result has no user information, query, fragment or
    /// trailing slash.
    /// </summary>
    public static Uri? ResolveCoordinationUrl(string savedBaseUrl, string? value)
    {
        if (!IsSecureBaseUrl(savedBaseUrl) || string.IsNullOrEmpty(value) || value.Length > MaxUrlLength ||
            value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\')) return null;
        string candidate;
        if (value[0] == '/')
        {
            if (value.StartsWith("//", StringComparison.Ordinal) || value.Contains('?') || value.Contains('#') ||
                value.Split('/').Any(segment => segment is "." or ".." || segment.Equals("%2e", StringComparison.OrdinalIgnoreCase) ||
                    segment.Equals("%2e%2e", StringComparison.OrdinalIgnoreCase))) return null;
            candidate = new Uri(savedBaseUrl).GetLeftPart(UriPartial.Path).TrimEnd('/') + value;
        }
        else if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) candidate = value;
        else return null;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host.Length == 0 ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0) return null;
        return new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/'));
    }

    /// <summary>
    /// The <c>authority</c> of <c>start</c>: the saved base URL's host (IDNA form, IPv6 in brackets), and its port when it is not
    /// 443, as a <c>Host</c> header carries it. Null for an address that is not a secure base URL.
    /// </summary>
    public static string? Authority(string savedBaseUrl)
    {
        if (!IsSecureBaseUrl(savedBaseUrl)) return null;
        var uri = new Uri(savedBaseUrl);
        var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
        host = host.ToLowerInvariant();
        return uri.IsDefaultPort ? host : host + ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Rule 1: why direct may not be used, or null when it may. <paramref name="helperRevisions"/> is what the helper listed in
    /// <c>started</c>, or null before it has run; the revision is compared for exact equality only. A host that is <c>draining</c>
    /// is refused only when <paramref name="helperRunning"/> is false: a running helper and its sessions stay, but
    /// <see cref="IsDraining"/> tells the caller to start no new direct session.
    /// </summary>
    public static string? Refusal(DirectConnectionsCapability capability, string savedBaseUrl, IReadOnlyCollection<string>? helperRevisions,
        bool helperRunning = false)
    {
        if (!IsSecureBaseUrl(savedBaseUrl)) return "insecure_server";
        if (capability.State != DirectConnectionValues.StateAvailable)
            return capability.State is DirectConnectionValues.StateDisabled or DirectConnectionValues.StateNotConfigured ? capability.State : "unavailable";
        if (!capability.Allowed) return "not_allowed";
        if (IsDraining(capability) && !helperRunning) return "host_draining";
        if (capability.ApiHost is not { State: DirectConnectionValues.HostStateAvailable or DirectConnectionValues.HostStateDraining } host)
            return "host_unavailable";
        if (!DirectConnectionValues.IsNodeKey(host.NodeKey) || !IsTlsPin(capability.TlsPin)) return "invalid_document";
        if (!capability.StunServers.All(IsStunServer)) return "invalid_document";
        if (capability.ProtocolRevision.Length == 0) return "protocol_revision";
        if (helperRevisions != null && !helperRevisions.Contains(capability.ProtocolRevision, StringComparer.Ordinal)) return "protocol_revision";
        if (ResolveCoordinationUrl(savedBaseUrl, capability.CoordinationUrl) == null) return "coordination_url";
        return null;
    }

    /// <summary><c>host:port</c> (IPv6 in brackets), at most 261 characters, port 1 to 65535: what the helper accepts in <c>stun_servers</c>.</summary>
    public static bool IsStunServer(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 261 || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '/' or '\\' or '@'))
            return false;
        string host, port;
        if (value[0] == '[')
        {
            var close = value.IndexOf("]:", StringComparison.Ordinal);
            if (close < 2) return false;
            host = value[1..close];
            port = value[(close + 2)..];
        }
        else
        {
            var colon = value.LastIndexOf(':');
            if (colon < 1) return false;
            host = value[..colon];
            port = value[(colon + 1)..];
            if (host.Contains(':')) return false;
        }
        return host.Length > 0 && port.Length is > 0 and <= 5 && port.All(char.IsAsciiDigit) && int.Parse(port) is >= 1 and <= 65535;
    }

    /// <summary>The API host is <c>draining</c>: keep what runs, start no new direct session.</summary>
    public static bool IsDraining(DirectConnectionsCapability capability)
        => capability.ApiHost is { State: DirectConnectionValues.HostStateDraining };

    /// <summary>Base64 of a 32-byte SHA-256.</summary>
    public static bool IsTlsPin(string? value)
    {
        if (value is not { Length: 44 }) return false;
        var bytes = new byte[33];
        return Convert.TryFromBase64String(value, bytes, out var written) && written == 32;
    }
}

/// <summary>A gateway pipe could not be used: <c>gateway_unreachable</c> or <c>gateway_process_mismatch</c>. Holds no secret.</summary>
public sealed class DirectConnectionGatewayException(string reason, Exception? inner = null)
    : IOException("The direct connection gateway could not be used: " + reason, inner)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// The named-pipe gateway of one started helper. <see cref="Token"/> goes in <see cref="TokenHeader"/> on every gateway request and
/// is a secret: it is never printed, logged or sent anywhere else. <see cref="Generation"/> changes on every helper start, so a
/// session can tell that the helper it used is gone. <see cref="ConnectAsync"/> is meant for a later
/// <c>SocketsHttpHandler.ConnectCallback</c>.
/// </summary>
public sealed class DirectConnectionGateway
{
    public const string TokenHeader = "Silo-Gateway-Token";
    public const string ErrorHeader = "Silo-Gateway-Error";
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    public DirectConnectionGateway(string pipeName, string token, int processId, long generation, string savedBaseUrl)
    {
        if (!pipeName.StartsWith(DirectEngineHost.PipeNamePrefix, StringComparison.Ordinal) || pipeName.Length > 256 ||
            pipeName.Any(c => c is '\\' or '/' || char.IsControl(c)))
            throw new ArgumentException("Not a gateway pipe name.", nameof(pipeName));
        if (processId <= 0) throw new ArgumentOutOfRangeException(nameof(processId));
        PipeName = pipeName;
        Token = token;
        ProcessId = processId;
        Generation = generation;
        SavedBaseUrl = savedBaseUrl;
    }

    /// <summary>The pipe's name without <c>\\.\pipe\</c>.</summary>
    public string PipeName { get; }
    public string Token { get; }
    /// <summary>The helper process the host started; only a pipe served by it is used.</summary>
    public int ProcessId { get; }
    public long Generation { get; }
    /// <summary>The saved base URL whose media requests the gateway carries; its path is removed before a request goes in.</summary>
    public string SavedBaseUrl { get; }

    /// <summary>
    /// Opens a connected stream to the gateway: local pipe only, owned by the current user (<see cref="PipeOptions.CurrentUserOnly"/>),
    /// identification-level impersonation at most, and served by <see cref="ProcessId"/>. Anything else is closed and refused.
    /// </summary>
    public async ValueTask<Stream> ConnectAsync(CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync((int)ConnectTimeout.TotalMilliseconds, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { pipe.Dispose(); throw; }
        catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException)
        {
            pipe.Dispose();
            throw new DirectConnectionGatewayException("gateway_unreachable", error);
        }
        catch { pipe.Dispose(); throw; }
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server != (uint)ProcessId)
        {
            pipe.Dispose();
            throw new DirectConnectionGatewayException("gateway_process_mismatch");
        }
        return pipe;
    }

    public override string ToString() => $"DirectConnectionGateway {{ PipeName = {PipeName}, Generation = {Generation}, Token = <redacted> }}";

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
