using System.Collections.Concurrent;
using SiloPlayer.Core.Models.DirectConnections;

namespace SiloPlayer.Core.Services.DirectConnections;

/// <summary>What a start, replan or probe sends as <c>media_transport</c>: null omits the field.</summary>
public readonly record struct DirectMediaRequest(string? Field, bool RefusedDirectOnly)
{
    public static readonly DirectMediaRequest Omitted = new(null, false);
}

/// <summary>A <c>direct_only</c> session stopped because the direct path is unavailable. Holds no secret.</summary>
public sealed record DirectOnlyStop(string Reason);

/// <summary>
/// The playback side of direct connections. It decides <c>media_transport</c> for start, replan and the bandwidth probe (app rule 4),
/// binds a session to the gateway when its plan answers <c>direct</c>, owns one pooled gateway client per helper generation, holds
/// the client-local <c>playback.connection_path</c>, and turns every "unavailable" signal for a gateway into the sessions on it.
/// Without an attached <see cref="DirectConnectionService"/> (no helper, or a server without the feature) every decision is the
/// regular path and no field is sent. Nothing here logs or exposes the gateway token.
/// </summary>
public sealed class DirectMediaRouting : IDisposable
{
    /// <summary>The reason of the terminal a <c>direct_only</c> session ends with.</summary>
    public const string DirectOnlyUnavailableReason = "direct_connection_unavailable";
    public const string DirectOnlyUnavailableText = "Direct connection unavailable";

    private readonly object _gate = new();
    private readonly Action<string>? _persistConnectionPath;
    private readonly ConcurrentDictionary<DirectMediaSessionTransport, byte> _transports = new();
    private DirectConnectionService? _service;
    private DirectConnectionGatewayClient? _client;
    private string _connectionPath;
    private bool _disposed;

    public DirectMediaRouting(string? connectionPath = null, Action<string>? persistConnectionPath = null)
    {
        _connectionPath = DirectConnectionValues.NormalizeConnectionPath(connectionPath);
        _persistConnectionPath = persistConnectionPath;
    }

    /// <summary>Raised after the service's state changed (path class, enrollment, gateway). Handlers must not block.</summary>
    public event Action? Changed;

    /// <summary>Raised when a <c>direct_only</c> session stopped because the direct path was unavailable.</summary>
    public event Action<DirectOnlyStop>? DirectOnlyStopped;

    public DirectConnectionService? Service { get { lock (_gate) return _service; } }

    /// <summary>The helper's current path class (rule 9). <see cref="DirectConnectionPathClass.None"/> without a service.</summary>
    public DirectConnectionPathClass PathClass => Service?.PathClass ?? DirectConnectionPathClass.None;

    /// <summary>The client-local <c>playback.connection_path</c>: <c>automatic</c> or <c>direct_only</c>.</summary>
    public string ConnectionPath { get { lock (_gate) return _connectionPath; } }

    public bool IsDirectOnly => ConnectionPath == DirectConnectionValues.PathDirectOnly;

    /// <summary>
    /// Changes <c>playback.connection_path</c>: persists it, then tells the service, which enrolls again with it. A value other than
    /// <c>direct_only</c> is <c>automatic</c>.
    /// </summary>
    public void SetConnectionPath(string? value)
    {
        var path = DirectConnectionValues.NormalizeConnectionPath(value);
        DirectConnectionService? service;
        lock (_gate)
        {
            if (_connectionPath == path) return;
            _connectionPath = path;
            service = _service;
        }
        _persistConnectionPath?.Invoke(path);
        service?.SetConnectionPath(path);
        RaiseChanged();
    }

    /// <summary>Starts using <paramref name="service"/>. Called once, off the UI thread, after the helper was located.</summary>
    public void Attach(DirectConnectionService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        lock (_gate)
        {
            if (_disposed || _service != null) return;
            _service = service;
        }
        service.Changed += OnServiceChanged;
        service.PathUnavailable += OnPathUnavailable;
        service.SetConnectionPath(ConnectionPath);
        OnServiceChanged();
    }

    // ---- Decisions ----

    /// <summary>
    /// True when the server behind <paramref name="savedBaseUrl"/> is the one the service follows and answered a capability
    /// document, so it accepts <c>media_transport</c>. Upstream request schemas are closed: any other server never sees the field.
    /// </summary>
    public bool ServerAcceptsMediaTransport(string? savedBaseUrl)
        => Service?.Status is { ServerSupport: true } status && SameServer(status.ServerUrl, savedBaseUrl);

    /// <summary>
    /// A <c>direct_only</c> device must not play a regular plan on this server: the setting is <c>direct_only</c>, and the server is
    /// the service's and has not been shown to lack direct connections (unknown counts as having them, so a playback that starts
    /// before the first capability answer does not slip onto the regular path).
    /// </summary>
    public bool RequiresDirect(string? savedBaseUrl)
        => IsDirectOnly && Service?.Status is { } status && status.ServerSupport != false && SameServer(status.ServerUrl, savedBaseUrl);

    /// <summary>A start (and a replay replacement's start): <c>direct</c> only while a new direct session may start.</summary>
    public DirectMediaRequest ForStart(string? savedBaseUrl)
    {
        var direct = CanUseGateway(savedBaseUrl, newSession: true);
        if (RequiresDirect(savedBaseUrl) && !direct) return new(null, true);
        if (!ServerAcceptsMediaTransport(savedBaseUrl)) return DirectMediaRequest.Omitted;
        return new(direct ? DirectMediaTransportValues.Direct : DirectMediaTransportValues.Regular, false);
    }

    /// <summary>
    /// A replan keeps the session's transport: <c>direct</c> only while the session is bound to the current gateway and it still
    /// carries direct media. A regular session stays regular unless <paramref name="mayMoveToDirect"/>: then it asks for
    /// <c>direct</c> as a new session would, once the helper has a path of its own. <paramref name="forceRegular"/> is the
    /// fallback replan.
    /// </summary>
    public DirectMediaRequest ForReplan(string? savedBaseUrl, DirectMediaSessionTransport? current, bool forceRegular = false,
        bool mayMoveToDirect = false)
    {
        var direct = !forceRegular && (current == null
            ? mayMoveToDirect && PathClass != DirectConnectionPathClass.None && CanUseGateway(savedBaseUrl, newSession: true)
            : !current.IsUnavailable && CanUseGateway(savedBaseUrl, newSession: false) &&
                current.GatewayGeneration == Service?.Status.GatewayGeneration);
        if (RequiresDirect(savedBaseUrl) && !direct) return new(null, true);
        if (!ServerAcceptsMediaTransport(savedBaseUrl)) return DirectMediaRequest.Omitted;
        return new(direct ? DirectMediaTransportValues.Direct : DirectMediaTransportValues.Regular, false);
    }

    /// <summary>How long a <c>direct_only</c> start waits for a helper that is still starting, enrolling or finding its first path.</summary>
    internal TimeSpan FirstPathWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A <c>direct_only</c> start has no other path to fall back to, so one made while the helper is still coming up waits, bounded,
    /// for its first direct path. The server waits only for a path the device already has (dc-api.md "Media Transport"). Returns at
    /// once for <c>automatic</c>, when the path is up, and when nothing is on its way. The caller decides afterwards as usual.
    /// </summary>
    public async Task WaitForFirstPathAsync(string? savedBaseUrl, CancellationToken ct = default)
    {
        if (!AwaitsFirstPath(savedBaseUrl)) return;
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bound.CancelAfter(FirstPathWait);
        while (true)
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged() => changed.TrySetResult();
            Changed += OnChanged;
            try
            {
                if (!AwaitsFirstPath(savedBaseUrl)) return;
                await changed.Task.WaitAsync(bound.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return; }
            finally { Changed -= OnChanged; }
        }
    }

    private bool AwaitsFirstPath(string? savedBaseUrl)
        => RequiresDirect(savedBaseUrl) && Service?.Status is { HostDraining: false } status &&
            (status.State is DirectConnectionState.Starting or DirectConnectionState.Enrolling ||
             status.State == DirectConnectionState.Enrolled && status.Path == DirectConnectionPathClass.None ||
             status is { State: DirectConnectionState.Off, ServerSupport: null });

    /// <summary>
    /// The media of a session on <paramref name="transport"/> cannot arrive now: the transport is lost, or the helper reports no
    /// path (it counts as lost only after a grace). Playback that waits meanwhile waits for the path, not for bandwidth.
    /// </summary>
    public bool IsPathDown(DirectMediaSessionTransport? transport)
        => transport != null && (transport.IsUnavailable || PathClass == DirectConnectionPathClass.None);

    /// <summary>The bandwidth probe's direct leg may run.</summary>
    public bool CanProbeDirect(string? savedBaseUrl) => ServerAcceptsMediaTransport(savedBaseUrl) && CanUseGateway(savedBaseUrl, newSession: true);

    /// <summary>The device is enrolled for this server, so every probe result it posts must carry a receipt (app rule 8).</summary>
    public bool IsEnrolledFor(string? savedBaseUrl)
        => Service?.Status is { State: DirectConnectionState.Enrolled } status && SameServer(status.ServerUrl, savedBaseUrl);

    /// <summary>
    /// Binds a session to what its plan answered. <c>direct</c> keeps <paramref name="current"/> when it is still on the current
    /// gateway, or binds a new transport to it; with no usable gateway the new transport is unavailable at once, so the caller falls
    /// back or stops. <c>regular</c> (or a missing value) returns null, after <see cref="RequiresDirect"/> refused it with a
    /// <c>direct_only</c> terminal.
    /// </summary>
    public DirectMediaSessionTransport? Bind(string? savedBaseUrl, string? answered, DirectMediaSessionTransport? current)
    {
        if (DirectMediaTransportValues.Normalize(answered) != DirectMediaTransportValues.Direct)
        {
            if (RequiresDirect(savedBaseUrl)) throw DirectOnlyTerminal("regular_plan");
            return null;
        }
        if (!Uri.TryCreate(savedBaseUrl, UriKind.Absolute, out var baseUri))
            throw DirectOnlyTerminal("invalid_base_url");
        var client = CurrentClient(savedBaseUrl);
        if (current is { IsUnavailable: false } && client != null && current.GatewayGeneration == client.Generation &&
            SameServer(current.SavedBaseUrl.OriginalString, savedBaseUrl)) return current;
        var transport = new DirectMediaSessionTransport(this, client, baseUri, client?.Generation ?? 0);
        if (!transport.IsUnavailable) _transports[transport] = 0;
        return transport;
    }

    /// <summary>The terminal a <c>direct_only</c> session stops with; also raises <see cref="DirectOnlyStopped"/>.</summary>
    public PlaybackPlanTerminalException DirectOnlyTerminal(string reason)
    {
        try { DirectOnlyStopped?.Invoke(new DirectOnlyStop(reason)); } catch { }
        return new PlaybackPlanTerminalException(DirectOnlyUnavailableReason, DirectOnlyUnavailableText, retryable: true);
    }

    /// <summary>A handler for the probe's direct leg; null when the gateway cannot be used now.</summary>
    public DirectMediaSessionTransport? CreateProbeTransport(string? savedBaseUrl)
    {
        if (!CanProbeDirect(savedBaseUrl) || !Uri.TryCreate(savedBaseUrl, UriKind.Absolute, out var baseUri)) return null;
        var client = CurrentClient(savedBaseUrl);
        // Not registered with the sessions: its loss changes no playback, but a pin_mismatch is still reported.
        return client == null ? null : new DirectMediaSessionTransport(this, client, baseUri, client.Generation);
    }

    private bool CanUseGateway(string? savedBaseUrl, bool newSession)
    {
        var service = Service;
        if (service == null || !(newSession ? service.CanStartDirectSession : service.CanRequestDirect)) return false;
        return service.TryGetGateway(out var gateway) && SameServer(gateway.SavedBaseUrl, savedBaseUrl);
    }

    private DirectConnectionGatewayClient? CurrentClient(string? savedBaseUrl)
    {
        DirectConnectionGatewayClient? retired, current;
        lock (_gate)
        {
            // Read the publication under the same lock as the swap: a delayed caller must never retire a newer client.
            if (_disposed || _service == null || !_service.TryGetGateway(out var gateway) ||
                !SameServer(gateway.SavedBaseUrl, savedBaseUrl)) return null;
            if (_client?.Generation == gateway.Generation) return _client;
            retired = _client;
            current = _client = new DirectConnectionGatewayClient(gateway);
        }
        if (retired != null) RetireClient(retired);
        return current;
    }

    internal static bool SameServer(string? left, string? right)
        => left != null && right != null &&
            string.Equals(left.TrimEnd('/'), right.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    // ---- Unavailability ----

    private void OnPathUnavailable(DirectPathUnavailable lost)
    {
        foreach (var transport in _transports.Keys)
            if (transport.GatewayGeneration == lost.GatewayGeneration) transport.MarkUnavailable(lost.Reason);
    }

    internal void OnTransportUnavailable(DirectMediaSessionTransport transport, string reason)
    {
        _transports.TryRemove(transport, out _);
        if (reason == DirectMediaPathClassifier.PinMismatch) Service?.ReportPinMismatch(transport.GatewayGeneration);
    }

    internal void Forget(DirectMediaSessionTransport transport) => _transports.TryRemove(transport, out _);

    private void OnServiceChanged()
    {
        DirectConnectionGatewayClient? retired = null;
        lock (_gate)
        {
            // A helper that stopped or restarted takes its pipe with it: close the pooled connections of the old generation.
            if (_client != null && _service?.Status.GatewayGeneration != _client.Generation)
            {
                retired = _client;
                _client = null;
            }
        }
        if (retired != null) RetireClient(retired);
        RaiseChanged();
    }

    private void RetireClient(DirectConnectionGatewayClient client)
    {
        foreach (var transport in _transports.Keys)
            if (transport.GatewayGeneration == client.Generation) transport.MarkUnavailable(DirectMediaPathClassifier.GatewayRetired);
        client.Dispose();
    }

    private void RaiseChanged()
    {
        var handlers = Changed;
        if (handlers == null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); } catch { }
        }
    }

    public void Dispose()
    {
        DirectConnectionService? service;
        DirectConnectionGatewayClient? client;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            service = _service;
            client = _client;
            _client = null;
        }
        if (service != null)
        {
            service.Changed -= OnServiceChanged;
            service.PathUnavailable -= OnPathUnavailable;
        }
        if (client != null) RetireClient(client);
    }
}
