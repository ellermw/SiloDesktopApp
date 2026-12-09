namespace SiloPlayer.Core.Models.Admin;

/// <summary>
/// One readiness row (official <c>DirectConnectionsFeature</c>). Every text is bounded server text, shown as plain text. <c>ObservedAt</c> is the
/// time of the latest outside direct reply (reachability only). <c>Kind</c> ("network" or "local") says which list the row belongs to; it is null
/// only when an older server did not send it.
/// </summary>
public sealed record AdminDirectConnectionsFeature(string Feature, string State, string? Reason, string? Requested, string? Granted, string? Detail,
    DateTimeOffset? ObservedAt = null, string? Kind = null);

/// <summary>A listener's send buffer (official <c>DirectConnectionsSendBuffer</c>); byte counts are whole numbers.</summary>
public sealed record AdminDirectConnectionsSendBuffer(string State, string Reason, long Requested, long Granted, string? Errno);

/// <summary>A bound TCP listener's congestion result (official <c>DirectConnectionsListener</c>).</summary>
public sealed record AdminDirectConnectionsListener(string Listener, string Requested, string Granted, string State, string Reason, string? Errno,
    AdminDirectConnectionsSendBuffer SendBuffer);

/// <summary>A host tuning variable (official <c>DirectConnectionsKnob</c>).</summary>
public sealed record AdminDirectConnectionsKnob(string Env, string Default, string Effective, string? Requested, string? Reason,
    IReadOnlyList<string> Allowed, string? Min = null, string? Max = null);

/// <summary>
/// One address the engine registers and the first source that found it (official <c>DirectConnectionsEndpointCandidate</c>). <c>Source</c> is
/// announced, stun, port_mapping, stun_local_port, local or unknown; a value this build does not know is treated as unknown.
/// </summary>
public sealed record AdminDirectConnectionsEndpointCandidate(string Endpoint, string Source);

/// <summary>
/// One host's last completed check. The server sends exactly one, the API host. <c>EndpointCandidates</c> is null when the server did not send the
/// list (an older server, direct connections off, or a replica that does not hold the engine); an empty list is a list the engine reported empty.
/// </summary>
public sealed record AdminDirectConnectionsHost(string Id, string Role, string Name, DateTimeOffset CheckedAt,
    IReadOnlyList<AdminDirectConnectionsFeature> Features, IReadOnlyList<AdminDirectConnectionsListener> Listeners, IReadOnlyList<AdminDirectConnectionsKnob> Knobs,
    IReadOnlyList<AdminDirectConnectionsEndpointCandidate>? EndpointCandidates = null);

/// <summary>The status document (official <c>DirectConnectionsStatus</c>).</summary>
public sealed record AdminDirectConnectionsStatus(bool Enabled, IReadOnlyList<AdminDirectConnectionsHost> Hosts)
{
    public override string ToString() => nameof(AdminDirectConnectionsStatus);
}

public sealed record AdminDirectConnectionPeerHost(string Id, string Role, string Name);

public sealed record AdminDirectConnectionPeer(string DeviceId, string? DeviceName, string UserId, string Username,
    string PeerEndpoint, int LocalPort, DateTimeOffset ConnectedAt, string AddressFamily, string Class, AdminDirectConnectionPeerHost Host)
{
    public override string ToString() => nameof(AdminDirectConnectionPeer);
}

/// <summary>
/// One answer of the peers list (official <c>DirectConnectionPeerCollection</c>). <c>Paged</c> is false for an older server that answers
/// <c>{items}</c> alone: that answer is the whole list, it has no cursor and no count, and the page sends it no query. For a paged answer
/// <c>EngineRunning</c> is false when the replica that answered does not run the engine (or the field is absent): the page is then empty and says
/// nothing about the devices.
/// </summary>
public sealed record AdminDirectConnectionPeerPage(IReadOnlyList<AdminDirectConnectionPeer> Items, string? NextCursor, long Total, bool EngineRunning, bool Paged = true)
{
    /// <summary>An answer that says nothing about the devices: no rows from a replica that does not run the engine.</summary>
    public bool SaysNothing => Paged && Items.Count == 0 && !EngineRunning;
    public override string ToString() => nameof(AdminDirectConnectionPeerPage);
}
