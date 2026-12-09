using System.Text.Json;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

/// <summary>Run check may have started a check on the server, but no usable answer arrived. It is never sent again; the state is re-read.</summary>
public sealed class AdminDirectConnectionsOutcomeUnknownException() : Exception("The direct connection check outcome is unknown.");

/// <summary>
/// Configure › Network access › Direct connections wire operations (official <c>internal/apiv2/direct_connections.go</c>).
/// Requests are bound to a captured admin lease, have a finite deadline and a response-size bound, and are sent once:
/// there is no authentication replay and no automatic retry. Responses are validated before any of their data is used and an
/// over-long list is reported, never silently trimmed. Server text is bounded and shown as plain text only.
/// </summary>
public sealed class AdminDirectConnectionsApi(SiloApiClient client)
{
    public const string StatusPath = "/api/v2/admin/direct-connections/status";
    public const string PeersPath = "/api/v2/admin/direct-connections/peers";
    public const int MaxHosts = 16, MaxFeatures = 64, MaxListeners = 16, MaxKnobs = 32, MaxAllowed = 32;
    public const int MaxResponseBytes = 1024 * 1024;
    private const int MaxIdLength = 256, MaxLabelLength = 200, MaxDetailLength = 1000;
    // The server's settings read and its check each take up to 15 s; a refresh may take about 30 s.
    private static readonly TimeSpan ReadDeadline = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan RefreshDeadline = TimeSpan.FromSeconds(45);

    /// <summary>Reads the last completed check. Polling uses this; it starts no probe.</summary>
    public async Task<AdminDirectConnectionsStatus> GetStatusAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        lease.ThrowIfRetired();
        using var timeout = Timeout(lease, ct, ReadDeadline);
        StatusWire body;
        try { body = (await client.MonitorLogsSendAsync<StatusWire>(lease, HttpMethod.Get, StatusPath, null, ct: timeout.Token, maxBytes: MaxResponseBytes).ConfigureAwait(false)).Body; }
        catch (ApiException error) { throw Sanitize(error, keepDetail: false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !lease.IsCurrent) { throw; }
        // Out of time while the owner is still current: a transport failure, not a user cancellation.
        catch (OperationCanceledException) { throw new OperationCanceledException("The direct connection status read timed out.", new TimeoutException()); }
        return Validate(body);
    }

    /// <summary>The peers page size (official <c>PEERS_PAGE_SIZE</c>); the server's own default, so a first read of the live list sends no query.</summary>
    public const int PeersPageSize = 50;
    /// <summary>The server's largest page, and the most rows a paged answer may carry.</summary>
    public const int MaxPeersPage = 200;
    public const int MaxCursorLength = 8192;
    /// <summary>The server refuses a longer search.</summary>
    public const int MaxSearchLength = 200;
    public const int MaxEndpointCandidates = 64;

    /// <summary>
    /// Reads one page of the connected devices. A first read of the live list (no search, no cursor) sends no query at all: a server from before
    /// paging refuses a query parameter it does not know with 422, and only an answer that shows the paged shape (<c>page</c>, <c>total</c> or
    /// <c>engine_running</c>) licenses <c>limit</c>, <c>cursor</c> and <c>q</c>. An answer without them is the whole list of an older server.
    /// </summary>
    public async Task<AdminDirectConnectionPeerPage> GetPeerPageAsync(MonitorAuthorityLease lease, string? search = null, string? cursor = null, CancellationToken ct = default)
    {
        lease.ThrowIfRetired();
        using var timeout = Timeout(lease, ct, ReadDeadline);
        PeersWire body;
        try
        {
            body = (await client.MonitorLogsSendAsync<PeersWire>(lease, HttpMethod.Get, PeersPath + PeersQuery(search, cursor), null, ct: timeout.Token,
                maxBytes: MaxResponseBytes).ConfigureAwait(false)).Body;
        }
        catch (ApiException error) { throw Sanitize(error, keepDetail: true); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !lease.IsCurrent) { throw; }
        // Out of time while the owner is still current: a transport failure, not a user cancellation.
        catch (OperationCanceledException) { throw new OperationCanceledException("The direct connection peer list read timed out.", new TimeoutException()); }
        if (body.Items is not { } items) throw new InvalidDataException("Invalid direct connections peer list.");
        var paged = body.Page != null || body.Total != null || body.EngineRunning != null;
        if (paged && items.Length > MaxPeersPage) throw new InvalidDataException("Invalid direct connections peer page.");
        var peers = new List<AdminDirectConnectionPeer>(items.Length);
        var seen = new HashSet<(string UserId, string DeviceId)>();
        foreach (var peer in items)
        {
            if (peer?.DeviceId is not { Length: > 0 and <= MaxIdLength } deviceId ||
                peer.UserId is not { Length: > 0 and <= MaxIdLength } userId ||
                peer.PeerEndpoint is not { Length: > 0 and <= MaxLabelLength } endpoint ||
                peer.LocalPort is < 1 or > 65535 || peer.ConnectedAt == default ||
                peer.AddressFamily is not ("ipv4" or "ipv6") ||
                peer.Host?.Id is not { Length: > 0 and <= MaxIdLength } hostId ||
                !seen.Add((userId, deviceId)))
                throw new InvalidDataException("Invalid direct connections peer.");
            peers.Add(peer with
            {
                DeviceName = Bound(peer.DeviceName, MaxLabelLength),
                Username = Bound(peer.Username, MaxLabelLength) ?? "",
                Class = "direct",
                Host = new(hostId, Bound(peer.Host.Role, MaxLabelLength) ?? "", Bound(peer.Host.Name, MaxLabelLength) ?? ""),
            });
        }
        if (!paged) return new(peers.AsReadOnly(), null, peers.Count, EngineRunning: true, Paged: false);
        if (body.Total is < 0) throw new InvalidDataException("Invalid direct connections peer count.");
        var next = body.Page?.NextCursor;
        if (next is { Length: > MaxCursorLength }) throw new InvalidDataException("Invalid direct connections peer cursor.");
        return new(peers.AsReadOnly(), string.IsNullOrEmpty(next) ? null : next, body.Total ?? peers.Count, body.EngineRunning == true);
    }

    private static string PeersQuery(string? search, string? cursor)
    {
        var text = search?.Trim() ?? "";
        if (text.Length == 0 && string.IsNullOrEmpty(cursor)) return "";
        var query = new List<string> { "limit=" + PeersPageSize };
        if (text.Length > 0) query.Add("q=" + Uri.EscapeDataString(text));
        if (!string.IsNullOrEmpty(cursor)) query.Add("cursor=" + Uri.EscapeDataString(cursor));
        return "?" + string.Join('&', query);
    }
    /// <summary>
    /// Runs one check (<c>?refresh=true</c>). A 4xx answer other than 408 is a refusal and keeps the server's problem detail
    /// (bounded and redacted). A timeout, 408, 5xx, transport failure or unusable answer is an unknown outcome.
    /// </summary>
    public async Task<AdminDirectConnectionsStatus> RefreshAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        lease.ThrowIfRetired();
        using var timeout = Timeout(lease, ct, RefreshDeadline);
        StatusWire body;
        try { body = (await client.MonitorLogsSendAsync<StatusWire>(lease, HttpMethod.Get, StatusPath + "?refresh=true", null, ct: timeout.Token, maxBytes: MaxResponseBytes).ConfigureAwait(false)).Body; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !lease.IsCurrent) { throw; }
        catch (ApiException error) when (error.StatusCode is 408 or >= 500) { throw new AdminDirectConnectionsOutcomeUnknownException(); }
        catch (ApiException error) { throw Sanitize(error, keepDetail: true); }
        catch (Exception) { throw new AdminDirectConnectionsOutcomeUnknownException(); }
        try { return Validate(body); }
        catch (Exception error) when (error is InvalidDataException or AdminNetworkAccessLimitException) { throw new AdminDirectConnectionsOutcomeUnknownException(); }
    }

    private static AdminDirectConnectionsStatus Validate(StatusWire body)
    {
        if (body.Enabled == null || body.Hosts == null) throw new InvalidDataException("Invalid direct connection status.");
        if (body.Hosts.Length > MaxHosts) throw new AdminNetworkAccessLimitException(MaxHosts);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hosts = new List<AdminDirectConnectionsHost>(body.Hosts.Length);
        foreach (var host in body.Hosts)
        {
            if (host?.Host?.Id is not { Length: > 0 and <= MaxIdLength } id || string.IsNullOrWhiteSpace(id) || !seen.Add(id) ||
                host.CheckedAt is not { } checkedAt || host.Features == null || host.Knobs == null)
                throw new InvalidDataException("Invalid direct connection host.");
            var listeners = host.Listeners ?? [];
            if (host.Features.Length > MaxFeatures) throw new AdminNetworkAccessLimitException(MaxFeatures);
            if (listeners.Length > MaxListeners) throw new AdminNetworkAccessLimitException(MaxListeners);
            if (host.Knobs.Length > MaxKnobs) throw new AdminNetworkAccessLimitException(MaxKnobs);
            if (host.EndpointCandidates is { Items.Length: > MaxEndpointCandidates }) throw new AdminNetworkAccessLimitException(MaxEndpointCandidates);
            hosts.Add(new(id, host.Host.Role ?? "", Bound(host.Host.Name, MaxLabelLength) ?? "", checkedAt,
                Array.AsReadOnly(host.Features.Select(Feature).ToArray()),
                Array.AsReadOnly(listeners.Select(Listener).ToArray()),
                Array.AsReadOnly(host.Knobs.Select(Knob).ToArray()),
                host.EndpointCandidates is { Items: { } candidates } ? Array.AsReadOnly(candidates.Select(Candidate).ToArray()) : null));
        }
        return new(body.Enabled.Value, hosts.AsReadOnly());
    }

    private static AdminDirectConnectionsFeature Feature(FeatureWire? wire)
    {
        if (wire?.Feature is not { Length: > 0 } feature || wire.State is not { Length: > 0 }) throw new InvalidDataException("Invalid direct connection feature.");
        return new(Bound(feature, MaxLabelLength)!, Bound(wire.State, MaxLabelLength)!, Bound(wire.Reason, MaxLabelLength), Bound(Text(wire.Requested), MaxLabelLength),
            Bound(Text(wire.Granted), MaxLabelLength), Bound(wire.Detail, MaxDetailLength), wire.ObservedAt, Bound(wire.Kind, MaxLabelLength));
    }

    private static AdminDirectConnectionsEndpointCandidate Candidate(CandidateWire? wire)
    {
        if (wire?.Endpoint is not { Length: > 0 } endpoint || wire.Source is not { Length: > 0 } source) throw new InvalidDataException("Invalid direct connection address.");
        return new(Bound(endpoint, MaxLabelLength)!, Bound(source, MaxLabelLength)!);
    }

    private static AdminDirectConnectionsListener Listener(ListenerWire? wire)
    {
        if (wire?.Listener is not { Length: > 0 } name || wire.SendBuffer is not { } buffer || wire.State == null) throw new InvalidDataException("Invalid direct connection listener.");
        return new(Bound(name, MaxLabelLength)!, Bound(wire.Requested, MaxLabelLength) ?? "", Bound(wire.Granted, MaxLabelLength) ?? "", Bound(wire.State, MaxLabelLength)!,
            Bound(wire.Reason, MaxLabelLength) ?? "", Bound(wire.Errno, MaxLabelLength),
            new(Bound(buffer.State, MaxLabelLength) ?? "", Bound(buffer.Reason, MaxLabelLength) ?? "", buffer.Requested ?? 0, buffer.Granted ?? 0, Bound(buffer.Errno, MaxLabelLength)));
    }

    private static AdminDirectConnectionsKnob Knob(KnobWire? wire)
    {
        if (wire?.Env is not { Length: > 0 } env || wire.Default == null || wire.Effective == null) throw new InvalidDataException("Invalid direct connection knob.");
        var allowed = wire.Allowed ?? [];
        if (allowed.Length > MaxAllowed) throw new AdminNetworkAccessLimitException(MaxAllowed);
        return new(Bound(env, MaxLabelLength)!, Bound(wire.Default, MaxLabelLength)!, Bound(wire.Effective, MaxLabelLength)!, Bound(wire.Requested, MaxLabelLength), Bound(wire.Reason, MaxLabelLength),
            Array.AsReadOnly(allowed.Where(value => value != null).Select(value => Bound(value, MaxLabelLength)!).ToArray()),
            Bound(wire.Min, MaxLabelLength), Bound(wire.Max, MaxLabelLength));
    }

    /// <summary>A byte count the server sends as a string (a number is accepted); anything else is absent.</summary>
    private static string? Text(JsonElement? value) => value?.ValueKind switch
    {
        JsonValueKind.String => value.Value.GetString(),
        JsonValueKind.Number => value.Value.GetRawText(),
        _ => null,
    };

    /// <summary>Bounded display text: an over-long diagnostic string ends with a visible ellipsis.</summary>
    private static string? Bound(string? value, int max)
    {
        if (value == null) return null;
        return value.Length <= max ? value : value[..max] + "…";
    }

    private static CancellationTokenSource Timeout(MonitorAuthorityLease lease, CancellationToken ct, TimeSpan deadline)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(lease.Token, ct);
        linked.CancelAfter(deadline);
        return linked;
    }

    private static string SafeCode(string? code) => AdminServerSettingsApi.SafeCode(code);

    /// <summary>A refusal keeps the server's one-line problem detail (bounded, redacted), as the official section shows the error's message.</summary>
    private static ApiException Sanitize(ApiException error, bool keepDetail)
    {
        var safe = new ApiException(SafeCode(error.ErrorCode), "Direct connection request failed.", error.StatusCode)
        {
            ProblemType = SafeCode(error.ProblemType) is var code && code != "unknown" ? code : null,
        };
        if (!keepDetail || string.IsNullOrWhiteSpace(error.ProblemDetail)) return safe;
        var detail = LocalLog.RedactDiagnosticText(error.ProblemDetail.ReplaceLineEndings(" ").Trim());
        if (detail.Length > MaxDetailLength) detail = detail[..MaxDetailLength].TrimEnd() + "…";
        return new(safe.ErrorCode, safe.Message, safe.StatusCode) { ProblemType = safe.ProblemType, ProblemDetail = detail };
    }

    private sealed record StatusWire { public bool? Enabled { get; init; } public HostWire?[]? Hosts { get; init; } }
    private sealed record PageWire { public string? NextCursor { get; init; } }
    private sealed record PeersWire { public AdminDirectConnectionPeer?[]? Items { get; init; } public PageWire? Page { get; init; } public long? Total { get; init; } public bool? EngineRunning { get; init; } }
    private sealed record CandidateWire { public string? Endpoint { get; init; } public string? Source { get; init; } }
    private sealed record CandidatesWire { public CandidateWire?[]? Items { get; init; } }
    private sealed record HostRefWire { public string? Id { get; init; } public string? Role { get; init; } public string? Name { get; init; } }
    private sealed record HostWire
    {
        public HostRefWire? Host { get; init; }
        public DateTimeOffset? CheckedAt { get; init; }
        public FeatureWire?[]? Features { get; init; }
        public ListenerWire?[]? Listeners { get; init; }
        public KnobWire?[]? Knobs { get; init; }
        public CandidatesWire? EndpointCandidates { get; init; }
    }
    private sealed record FeatureWire
    {
        public string? Feature { get; init; }
        public string? State { get; init; }
        public string? Reason { get; init; }
        public JsonElement? Requested { get; init; }
        public JsonElement? Granted { get; init; }
        public string? Detail { get; init; }
        public DateTimeOffset? ObservedAt { get; init; }
        public string? Kind { get; init; }
    }
    private sealed record SendBufferWire { public string? State { get; init; } public string? Reason { get; init; } public long? Requested { get; init; } public long? Granted { get; init; } public string? Errno { get; init; } }
    private sealed record ListenerWire
    {
        public string? Listener { get; init; }
        public string? Requested { get; init; }
        public string? Granted { get; init; }
        public string? State { get; init; }
        public string? Reason { get; init; }
        public string? Errno { get; init; }
        public SendBufferWire? SendBuffer { get; init; }
    }
    private sealed record KnobWire { public string? Env { get; init; } public string? Default { get; init; } public string? Effective { get; init; } public string? Requested { get; init; } public string? Reason { get; init; } public string?[]? Allowed { get; init; } public string? Min { get; init; } public string? Max { get; init; } }
}
