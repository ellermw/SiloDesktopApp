using System.Globalization;
using SiloPlayer.Core.Models.Admin;
using T = SiloPlayer.Core.Services.Admin.AdminDirectConnectionsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>One row of a host's lists: the label (and, for a tuning variable, the variable name under it), the value on the label line and the detail lines under it.</summary>
public sealed record AdminDirectConnectionsRowView(string Key, string Label, string? Variable, string Value, IReadOnlyList<string> Details);

/// <summary>The dot beside a tile's state: green when it works, amber when it works in part, grey otherwise.</summary>
public enum AdminDirectConnectionsDot { Green, Amber, Muted }

/// <summary>One tile of the summary: a small label over a value (with a dot when it is a state) and detail lines under it.</summary>
public sealed record AdminDirectConnectionsTileView(string Label, string Value, AdminDirectConnectionsDot? Dot, IReadOnlyList<string> Details);

/// <summary>One address the server offers and the badge of the source that found it. <c>Tone</c> is "", "info" or "warning".</summary>
public sealed record AdminDirectConnectionsAddressView(string Endpoint, string Source, string Tone);

/// <summary>One of the three groups of addresses (announced, derived, detected) with its heading.</summary>
public sealed record AdminDirectConnectionsAddressGroupView(string Group, string Heading, IReadOnlyList<AdminDirectConnectionsAddressView> Rows);

/// <summary>
/// A host as the section shows it: the line under Run check, the feature rows under Network and This server, and the host tuning and listeners
/// fold. Every string is plain text.
/// </summary>
public sealed record AdminDirectConnectionsHostView(string Id, string Heading, string LastChecked, string CheckLine,
    string NetworkTitle, IReadOnlyList<AdminDirectConnectionsRowView> NetworkFeatures, string ThisServerTitle, IReadOnlyList<AdminDirectConnectionsRowView> LocalFeatures,
    string? ListenersHeading, IReadOnlyList<AdminDirectConnectionsRowView> Listeners, string TuningHeading, IReadOnlyList<AdminDirectConnectionsRowView> Knobs,
    string FoldTitle, int FoldCount);

/// <summary>
/// State, reason, size and tuning wording of the Direct connections section (official <c>DirectConnectionsSection.tsx</c>):
/// a value this build does not know is shown as the server sent it, with underscores read as spaces.
/// </summary>
public static class AdminDirectConnectionsPresentation
{
    private const string Prefix = "web.admin.settings.network.direct.";
    private const string EnvTcpCongestion = "SILO_NET_TCP_CONGESTION";
    private const string EnvTcpSendBuffer = "SILO_NET_TCP_SEND_BUFFER";
    private const string EnvDirectUdpPort = "SILO_NET_DIRECT_UDP_PORT";
    private const string EnvDirectGso = "SILO_NET_DIRECT_GSO";
    private const string EnvDirectBbrLoss = "SILO_NET_DIRECT_BBR_LOSS";
    private const string EnvDirectReceiveWindow = "SILO_NET_DIRECT_RECEIVE_WINDOW";
    private const string EnvDirectAckDecimation = "SILO_NET_DIRECT_ACK_DECIMATION";
    /// <summary>Decorative separator between the host's name and its last check; not text, so not translated.</summary>
    private const string Separator = " · ";
    private const string NotNeededReason = "not_needed";
    /// <summary>The probe rows that show the public IP address the probe saw, without its port.</summary>
    private static readonly string[] PublicIpFeatures = ["nat_mapping", "ipv4", "ipv6"];
    /// <summary>The list a row belongs to when an older server sent no kind (the server's own assignment).</summary>
    private static readonly string[] NetworkFeaturesWithoutKind = ["nat_mapping", "nat_hairpin", "ipv4", "ipv6", "port_mapping", "reachability"];
    private const string ListenerNetAdminReason = "no_net_admin";
    private static readonly string[] NetAdminReasons = ["no_cap_net_admin", "net_admin_dropped"];

    private static readonly string[] StateNames = ["on", "off", "capped", "fallback", "degraded", "unknown"];
    private static readonly string[] ReasonNames =
    [
        "disabled", "admin_off", "kernel_unsupported", "limit", "force_failed", "no_cap_net_admin", "net_admin_dropped", "unsupported_platform",
        "probe_failed", "not_available", "no_gateway", "gateway_unsupported", "mapping_varies", "not_measured", "module_missing", "module_not_loaded",
        "overridden", "no_outside_peer", "kernel_error", "not_allowed", "limits_unknown", "no_net_admin", "helper_unavailable", "granted_below_request", "not_needed", "invalid",
        "invalid_default", "clamped", "multiple_api_replicas", "replica_census_unavailable", "replica_lease_pending", "replica_lease_held",
        "udp_port_invalid", "udp_port_bind_failed", "engine_start_failed", "state_store_unavailable",
    ];
    // A catalog key, or a name that stays as written (a protocol or product name).
    private static readonly Dictionary<string, string> FeatureLabels = new(StringComparer.Ordinal)
    {
        ["direct"] = Prefix + "title", ["engine"] = Prefix + "feature.engine", ["nat_mapping"] = Prefix + "feature.nat_mapping", ["nat_hairpin"] = Prefix + "feature.nat_hairpin",
        ["port_mapping"] = Prefix + "portMapping.label", ["reachability"] = Prefix + "feature.reachability",
        ["socket_receive_buffer"] = Prefix + "feature.socket_receive_buffer", ["socket_send_buffer"] = Prefix + "feature.socket_send_buffer",
        ["pmtu_fallback"] = Prefix + "feature.pmtu_fallback", ["cap_net_admin"] = Prefix + "feature.cap_net_admin",
    };
    private static readonly Dictionary<string, string> FeatureNames = new(StringComparer.Ordinal) { ["ipv4"] = "IPv4", ["ipv6"] = "IPv6", ["gso"] = "GSO", ["gro"] = "GRO" };
    private static readonly Dictionary<string, string> PortMappingLabels = new(StringComparer.Ordinal) { ["upnp"] = "UPnP", ["pmp"] = "NAT-PMP", ["pcp"] = "PCP" };
    private static readonly Dictionary<string, string> ListenerNames = new(StringComparer.Ordinal) { ["api"] = "API", ["jellyfin"] = "Jellyfin", ["abs"] = "Audiobookshelf" };
    private static readonly Dictionary<string, string> KnobLabels = new(StringComparer.Ordinal)
    {
        [EnvTcpCongestion] = Prefix + "knob.tcpCongestion", [EnvTcpSendBuffer] = Prefix + "knob.tcpSendBuffer",
        [EnvDirectUdpPort] = Prefix + "knob.directUdpPort", [EnvDirectGso] = Prefix + "knob.directGso",
        [EnvDirectBbrLoss] = Prefix + "knob.directBbrLoss", [EnvDirectReceiveWindow] = Prefix + "knob.directReceiveWindow",
        [EnvDirectAckDecimation] = Prefix + "knob.directAckDecimation",
    };

    /// <summary>The host heading. The WebUI always says "API server" for the one host the server sends.</summary>
    public static string HostHeading() => AdminText.T("web.admin.settings.network.host.apiServer");

    public static string FeatureLabel(string feature) =>
        FeatureNames.TryGetValue(feature, out var name) ? name : FeatureLabels.TryGetValue(feature, out var key) ? T.T(key) : feature;

    public static string ListenerLabel(string listener) =>
        ListenerNames.TryGetValue(listener, out var name) ? name : listener == "proxy" ? T.T(Prefix + "listener.proxy") : listener;

    /// <summary>The label for a state; a state this build does not know shows as sent with underscores read as spaces.</summary>
    public static string StateLabel(string state) => Array.IndexOf(StateNames, state) >= 0 ? T.T(Prefix + "state." + state) : Readable(state);

    public static string ReasonLabel(string reason) => Array.IndexOf(ReasonNames, reason) >= 0 ? T.T(Prefix + "reason." + reason) : Readable(reason);

    public static (string Device, string Account, string RemoteAddress, string Since) PresentPeer(
        AdminDirectConnectionPeer peer, DateTimeOffset now, Func<DateTimeOffset, string> absoluteDate) =>
        (string.IsNullOrEmpty(peer.DeviceName) ? peer.DeviceId : peer.DeviceName,
         string.IsNullOrEmpty(peer.Username) ? peer.UserId : peer.Username,
         peer.PeerEndpoint + " " + T.T(Prefix + "connected.toPort", new { port = peer.LocalPort }),
         now - peer.ConnectedAt >= TimeSpan.FromDays(30) ? absoluteDate(peer.ConnectedAt) : DashboardFormat.RelativeTime(peer.ConnectedAt, now)!);

    private static string Readable(string value) => value.Replace('_', ' ');

    /// <summary>"Off" for off, else the algorithm in capitals ("BBR"); an empty name reads Unknown.</summary>
    public static string CongestionLabel(string value) => value == "off" ? T.T(Prefix + "state.off") : value.ToUpperInvariant() is { Length: > 0 } upper ? upper : T.T(Prefix + "state.unknown");

    /// <summary>The WebUI's formatFileSize with the "Unknown" fallback for a value that is absent, not a number or not positive.</summary>
    public static string Size(string? bytes, string fallback)
    {
        if (bytes != null && double.TryParse(bytes.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
            return DashboardFormat.FileSize(value, fallback);
        return fallback;
    }

    /// <summary>A reason text, "{reason} ({errno})" when the server sent an errno.</summary>
    private static string ReasonWithErrno(string reason, string? errno) =>
        string.IsNullOrEmpty(errno) ? ReasonLabel(reason) : T.T(Prefix + "reasonWithErrno", new { reason = ReasonLabel(reason), errno });

    /// <summary>The state and the reason a feature row shows. NET_ADMIN never repeats its own name as a reason.</summary>
    public static (string State, string? Reason) FeatureDisplay(AdminDirectConnectionsFeature feature, AdminDirectConnectionsHost host)
    {
        var reason = string.IsNullOrEmpty(feature.Reason) ? null : feature.Reason;
        if (feature.Feature == "cap_net_admin" && feature.State == "off" && reason != null && Array.IndexOf(NetAdminReasons, reason) >= 0)
        {
            var needed = host.Features.Any(other => other.Feature != "cap_net_admin" && other.Reason != null && Array.IndexOf(NetAdminReasons, other.Reason) >= 0)
                || host.Listeners.Any(listener => listener.SendBuffer.Reason == ListenerNetAdminReason);
            return (needed ? StateLabel(feature.State) : T.T(Prefix + "state.notNeeded"), null);
        }
        return (StateLabel(feature.State), reason);
    }

    /// <summary>A tuning value as people read it: an algorithm in capitals, a byte size with its unit, off as Off. Anything else shows as sent.</summary>
    public static string KnobValue(AdminDirectConnectionsKnob knob, string value)
    {
        if (knob.Env == EnvTcpCongestion) return value == "off" || knob.Allowed.Contains(value) ? CongestionLabel(value) : value;
        if (value == "off" && knob.Env is EnvTcpSendBuffer or EnvDirectGso or EnvDirectAckDecimation or EnvDirectBbrLoss) return StateLabel(value);
        if (value == "on" && knob.Env is EnvDirectGso or EnvDirectAckDecimation) return StateLabel(value);
        if (value.Length == 0 || !value.All(char.IsAsciiDigit)) return value;
        if (knob.Env == EnvTcpSendBuffer) return Size(value, value);
        return knob.Env == EnvDirectReceiveWindow && double.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var mib) && double.IsFinite(mib * 1048576)
            ? DashboardFormat.FileSize(mib * 1048576, value) : value;
    }

    /// <summary>A plain list in the interface language's separator ("A, B").</summary>
    public static string JoinList(IEnumerable<string> items) => string.Join(", ", items);

    private static string Unavailable => T.T(Prefix + "reason.not_available");

    /// <summary>The list a feature row belongs to: "network" or "local". An older server that sent no kind gets the server's own assignment.</summary>
    public static string FeatureKind(AdminDirectConnectionsFeature feature) =>
        feature.Kind is "network" or "local" ? feature.Kind : Array.IndexOf(NetworkFeaturesWithoutKind, feature.Feature) >= 0 ? "network" : "local";

    /// <summary>The IP address of a host:port entry, with no port and no brackets.</summary>
    public static string IpOnly(string entry)
    {
        if (entry.StartsWith('['))
        {
            var end = entry.IndexOf(']');
            return end == -1 ? entry : entry[1..end];
        }
        var colon = entry.IndexOf(':');
        return colon != -1 && colon == entry.LastIndexOf(':') ? entry[..colon] : entry;
    }

    public static AdminDirectConnectionsDot DotOf(string state) => state switch
    {
        "on" => AdminDirectConnectionsDot.Green,
        "degraded" or "fallback" or "capped" => AdminDirectConnectionsDot.Amber,
        _ => AdminDirectConnectionsDot.Muted,
    };

    // ── The summary tiles (official DirectConnectionsSummary) ─────────────────────

    /// <summary>The UDP port: the effective port, or the invalid-port wording with what was requested. Not available without a host or the variable.</summary>
    public static AdminDirectConnectionsTileView PortTile(AdminDirectConnectionsHost? host)
    {
        var label = T.T(Prefix + "knob.directUdpPort");
        var knob = host?.Knobs.FirstOrDefault(entry => entry.Env == EnvDirectUdpPort);
        if (knob == null) return new(label, Unavailable, null, []);
        if (knob.Reason == "invalid")
            return new(label, T.T(Prefix + "reason.udp_port_invalid"), null, knob.Requested != null ? [T.T(Prefix + "requested", new { value = knob.Requested })] : []);
        return new(label, knob.Effective, null, []);
    }

    private static AdminDirectConnectionsTileView StateTile(string label, AdminDirectConnectionsFeature? feature, AdminDirectConnectionsHost host, params string[] extra)
    {
        if (feature == null) return new(label, Unavailable, null, []);
        var (state, reason) = FeatureDisplay(feature, host);
        var details = new List<string>();
        if (reason != null) details.Add(ReasonLabel(reason));
        details.AddRange(extra);
        return new(label, state, DotOf(feature.State), details);
    }

    /// <summary>The direct connections state with its reason. Not available without a host or the row.</summary>
    public static AdminDirectConnectionsTileView DirectTile(AdminDirectConnectionsHost? host) =>
        host == null ? new(T.T(Prefix + "title"), Unavailable, null, [])
            : StateTile(T.T(Prefix + "title"), host.Features.FirstOrDefault(feature => feature.Feature == "direct"), host);

    /// <summary>Reachability: its state and reason, when the last outside direct connection was seen and the public address the STUN servers saw.</summary>
    public static AdminDirectConnectionsTileView ReachabilityTile(AdminDirectConnectionsHost? host, Func<DateTimeOffset, string> formatTime)
    {
        var label = T.T(Prefix + "feature.reachability");
        if (host == null) return new(label, Unavailable, null, []);
        var feature = host.Features.FirstOrDefault(row => row.Feature == "reachability");
        if (feature == null) return new(label, Unavailable, null, []);
        var extra = new List<string>();
        if (feature.ObservedAt is { } observedAt) extra.Add(T.T(Prefix + "outsideObservedAt", new { time = formatTime(observedAt) }));
        if (!string.IsNullOrEmpty(feature.Detail)) extra.Add(T.T(Prefix + "observedAddress", new { address = JoinList(feature.Detail.Split(',')) }));
        return StateTile(label, feature, host, [.. extra]);
    }

    // ── The addresses this server offers (official EndpointCandidateGroups) ───────

    private static (string Group, string Label, string Tone) SourceLook(string source) => source switch
    {
        "announced" => ("announced", T.T(Prefix + "addresses.source.announced"), ""),
        "port_mapping" => ("derived", T.T(Prefix + "addresses.source.portMapping"), "info"),
        "stun" => ("derived", T.T(Prefix + "addresses.source.stun"), "info"),
        "stun_local_port" => ("derived", T.T(Prefix + "addresses.source.stunLocalPort"), "warning"),
        "local" => ("detected", T.T(Prefix + "addresses.source.local"), ""),
        _ => ("detected", T.T(Prefix + "state.unknown"), ""),
    };

    /// <summary>
    /// The addresses in three groups: the administrator's announced endpoints, those derived from the UDP port, and those found on this server. Rows
    /// keep the engine's order inside a group, an empty group is left out, and an address that shows twice shows once per occurrence. No candidates,
    /// or none sent, gives no groups.
    /// </summary>
    public static IReadOnlyList<AdminDirectConnectionsAddressGroupView> AddressGroups(AdminDirectConnectionsHost? host)
    {
        var items = host?.EndpointCandidates ?? [];
        if (items.Count == 0) return [];
        var port = host!.Knobs.FirstOrDefault(knob => knob.Env == EnvDirectUdpPort)?.Effective ?? "";
        (string Group, string Heading)[] groups =
        [
            ("announced", T.T(Prefix + "addresses.group.announced")),
            ("derived", T.T(Prefix + "addresses.group.derived", new { port })),
            ("detected", T.T(Prefix + "addresses.group.detected")),
        ];
        return groups
            .Select(group => new AdminDirectConnectionsAddressGroupView(group.Group, group.Heading, items
                .Select(candidate => (candidate, look: SourceLook(candidate.Source)))
                .Where(pair => pair.look.Group == group.Group)
                .Select(pair => new AdminDirectConnectionsAddressView(pair.candidate.Endpoint, pair.look.Label, pair.look.Tone)).ToArray()))
            .Where(group => group.Rows.Count > 0).ToArray();
    }

    // ── Feature rows, host tuning and listeners (official HostDiagnostics) ────────

    private static AdminDirectConnectionsRowView FeatureRow(AdminDirectConnectionsFeature feature, AdminDirectConnectionsHost host, Func<DateTimeOffset, string> formatTime)
    {
        var unknown = T.T(Prefix + "state.unknown");
        var (state, reason) = FeatureDisplay(feature, host);
        var details = new List<string>();
        if (reason != null) details.Add(ReasonLabel(reason));
        if (feature.Requested != null || feature.Granted != null)
            details.Add(T.T(Prefix + "requestedGranted", new { requested = Size(feature.Requested, unknown), granted = Size(feature.Granted, unknown) }));
        if (!string.IsNullOrEmpty(feature.Detail))
        {
            var entries = feature.Detail.Split(',');
            details.Add(Array.IndexOf(PublicIpFeatures, feature.Feature) >= 0 ? T.T(Prefix + "publicIp", new { address = JoinList(entries.Select(IpOnly).Distinct(StringComparer.Ordinal)) })
                : feature.Feature == "port_mapping" ? JoinList(entries.Select(protocol => PortMappingLabels.TryGetValue(protocol, out var label) ? label : protocol.ToUpperInvariant()))
                : feature.Detail);
        }
        if (feature.ObservedAt is { } observedAt) details.Add(T.T(Prefix + "outsideObservedAt", new { time = formatTime(observedAt) }));
        return new AdminDirectConnectionsRowView(feature.Feature, FeatureLabel(feature.Feature), null, state, details);
    }

    /// <summary>The rows of one kind ("network" or "local"). <c>direct</c> and <c>reachability</c> are in the summary, so they leave both lists.</summary>
    private static AdminDirectConnectionsRowView[] FeatureRows(AdminDirectConnectionsHost host, string kind, Func<DateTimeOffset, string> formatTime) =>
        host.Features.Where(feature => FeatureKind(feature) == kind && feature.Feature is not ("direct" or "reachability"))
            .Select(feature => FeatureRow(feature, host, formatTime)).ToArray();

    public static AdminDirectConnectionsHostView Present(AdminDirectConnectionsHost host, Func<DateTimeOffset, string> formatTime)
    {
        var unknown = T.T(Prefix + "state.unknown");
        var listeners = host.Listeners.Select(listener =>
        {
            var details = new List<string>();
            if (listener.Requested != "off")
                details.Add(T.T(Prefix + "algorithm", new
                {
                    algorithm = listener.Requested == listener.Granted ? CongestionLabel(listener.Granted)
                        : T.T(Prefix + "algorithmRequestedActive", new { requested = CongestionLabel(listener.Requested), active = CongestionLabel(listener.Granted) }),
                }));
            if (!string.IsNullOrEmpty(listener.Reason)) details.Add(ReasonWithErrno(listener.Reason, listener.Errno));
            var buffer = listener.SendBuffer;
            details.Add(T.T(Prefix + "sendBuffer", new { state = buffer.Reason == NotNeededReason ? T.T(Prefix + "state.notNeeded") : StateLabel(buffer.State) }));
            if (buffer.Requested > 0)
                details.Add(T.T(Prefix + "requestedGranted", new { requested = DashboardFormat.FileSize(buffer.Requested), granted = DashboardFormat.FileSize(buffer.Granted, unknown) }));
            if (!string.IsNullOrEmpty(buffer.Reason) && buffer.Reason != NotNeededReason) details.Add(ReasonWithErrno(buffer.Reason, buffer.Errno));
            var state = listener.Requested == "off" ? T.T(Prefix + "state.off") : StateLabel(listener.State);
            return new AdminDirectConnectionsRowView(listener.Listener, ListenerLabel(listener.Listener), null, T.T(Prefix + "congestionControl", new { state }), details);
        }).ToArray();

        var knobs = host.Knobs.Select(knob =>
        {
            var details = new List<string> { T.T(Prefix + "defaultValue", new { value = KnobValue(knob, knob.Default) }) };
            if (knob.Requested != null) details.Add(T.T(Prefix + "requested", new { value = KnobValue(knob, knob.Requested) }));
            if (knob.Allowed.Count > 0) details.Add(T.T(Prefix + "allowed", new { values = JoinList(knob.Allowed.Select(value => KnobValue(knob, value))) }));
            if (knob.Min != null && knob.Max != null)
                details.Add(T.T(Prefix + "range", new { min = KnobValue(knob, knob.Min), max = KnobValue(knob, knob.Max) }));
            if (!string.IsNullOrEmpty(knob.Reason)) details.Add(ReasonLabel(knob.Reason));
            var label = KnobLabels.TryGetValue(knob.Env, out var key) ? T.T(key) : "";
            return new AdminDirectConnectionsRowView(knob.Env, label, knob.Env, T.T(Prefix + "effective", new { value = KnobValue(knob, knob.Effective) }), details);
        }).ToArray();

        var lastChecked = T.T(Prefix + "lastChecked", new { time = formatTime(host.CheckedAt) });
        return new(host.Id, HostHeading(), lastChecked, string.Join(Separator, new[] { HostHeading(), lastChecked }),
            T.T(Prefix + "group.network"), FeatureRows(host, "network", formatTime), T.T(Prefix + "group.thisServer"), FeatureRows(host, "local", formatTime),
            listeners.Length > 0 ? T.T(Prefix + "listeners") : null, listeners, T.T(Prefix + "hostTuning"), knobs,
            T.T(Prefix + "hostTuningAndListeners"), knobs.Length + listeners.Length);
    }

    // ── The connected devices (official ConnectedDevices, DirectConnectionsSummary) ─

    /// <summary>The count line of the summary: "{n} devices connected directly".</summary>
    public static string DevicesConnected(long count) => T.T(Prefix + "summary.devicesConnected", new { count, shown = count });

    /// <summary>The line left of Load more: "Showing {shown} of {total} devices".</summary>
    public static string Showing(long total, int shown) => T.T(Prefix + "connected.showing", new { count = total, shown, count_text = total });

    /// <summary>What an empty list says: no match for the search, or that no device is connected directly.</summary>
    public static string EmptyList(string search) => search.Length > 0 ? T.T(Prefix + "connected.noMatch", new { query = search }) : T.T(Prefix + "connected.emptyOnThisServer");
}