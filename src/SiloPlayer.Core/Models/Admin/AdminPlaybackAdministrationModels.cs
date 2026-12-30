using System.Text.Json.Serialization;

namespace SiloPlayer.Core.Models.Admin;

/// <summary>Configuration and observations are distinct: only ConfigETag guards edits (official 8ae4f4f5a; fields added since 217ff25 are absent on older servers).</summary>
public sealed class AdminPlaybackNode
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Url { get; set; } = "";
    public string? PublicUrl { get; set; }
    [JsonPropertyName("config_etag")] public string? ConfigETag { get; set; }
    public bool Enabled { get; set; }
    public bool Healthy { get; set; }
    public int ActiveJobs { get; set; }
    public string? Group { get; set; }
    public int? MaxJobs { get; set; }
    public int? MaxBandwidthKbps { get; set; }
    public int EgressKbps { get; set; }
    public string? LastHealthCheck { get; set; }
    public string? CreatedAt { get; set; }
    public bool? DrainRequested { get; set; }
    public string? DrainState { get; set; }
    public bool? KeyIssued { get; set; }
    internal AdminPlaybackNode WithKeyIssued()
    {
        var copy = (AdminPlaybackNode)MemberwiseClone();
        copy.KeyIssued = true;
        return copy;
    }
    /// <summary>The API servers' deployment configuration owns this transcode node and its key (official #4654). Absent on older servers: not managed.</summary>
    public bool? DeploymentManaged { get; set; }
    /// <summary>Update-body field names the node declares from its own environment (official #4499). Absent or empty: nothing is managed.</summary>
    public string[]? EnvManaged { get; set; }
    public bool IsDeploymentManaged => DeploymentManaged == true;
    public bool IsEnvManaged(string field) => EnvManaged?.Contains(field, StringComparer.Ordinal) == true;
    public string? SourceAccess { get; set; }
    /// <summary>Where this transcode node reads folders of the API servers' library paths (official #6078). Absent when it has none, on proxies and on older servers.</summary>
    public AdminPlaybackNodePathMapping[]? PathMappings { get; set; }
    public string? HwAccelOverride { get; set; }
    public string? HwDeviceOverride { get; set; }
    public string? CapabilityDrift { get; set; }
    public string? CapabilitiesHash { get; set; }
    public string? AdvertisedCapabilitiesHash { get; set; }
    public string? CapabilitiesRefreshedAt { get; set; }
    public string[] PhysicalGpuKeys { get; set; } = [];
    public AdminPlaybackHardware? Capabilities { get; set; }
    public AdminPlaybackNodeStats? LastStats { get; set; }
    public Dictionary<string, AdminPlaybackNetworkStatus>? NetworkAccess { get; set; }
    public override string ToString() => nameof(AdminPlaybackNode);
}
public sealed record AdminPlaybackNodeWindow(IReadOnlyList<AdminPlaybackNode> Items, bool HasMore);
public sealed class AdminPlaybackNodeCapabilities
{
    public bool Allowed { get; set; }
    public string State { get; set; } = "unsupported";
    public bool Drain { get; set; }
    public bool NodeKeys { get; set; }
    public bool SourceAccess { get; set; }
    public bool EnvDeclarations { get; set; }
    public bool DeploymentNodes { get; set; }
    public bool Summary { get; set; }
    /// <summary>A Mac can be added with one pasted command or the Silo Node app (official #6077). Absent on older servers: false.</summary>
    public bool MacPairing { get; set; }
    /// <summary>Transcode nodes take path_mappings in their rows and in the create and update bodies (official #6078). Absent on older servers: false.</summary>
    public bool PathMappings { get; set; }
    public string Revision { get; set; } = "";
    public bool Available => Allowed && State == "available";
}
public sealed class AdminPlaybackNetworkStatus
{
    public string State { get; set; } = "";
    public string? Hostname { get; set; }
    public string? Origin { get; set; }
    public string? UpdatedAt { get; set; }
}
public sealed class AdminPlaybackHardware
{
    public string Resolved { get; set; } = "";
    public string? Source { get; set; }
    public string[]? RenderDevices { get; set; }
    public AdminPlaybackDevice[]? RenderDeviceDetails { get; set; }
    public AdminPlaybackBackend[]? DetectedBackends { get; set; }
    public string[]? TransportFeatures { get; set; }
    public AdminPlaybackHardwareNode[]? Nodes { get; set; }
    public AdminPlaybackToneMap[]? ToneMapCapabilities { get; set; }
    /// <summary>The machine's own graphics cards, those Silo cannot reach too (official #7220); null from an older server, on a Mac, or when they are not told.</summary>
    public AdminPlaybackHostGpu[]? HostGpus { get; set; }
}
public sealed class AdminPlaybackHostGpu { public string Vendor { get; set; } = ""; public string? PciAddress { get; set; } public string Access { get; set; } = ""; }
public sealed class AdminPlaybackDevice { public string Path { get; set; } = ""; public string Description { get; set; } = ""; public string? PciAddress { get; set; } }
public sealed class AdminPlaybackBackend
{
    public string Backend { get; set; } = ""; public bool Verified { get; set; } public bool Skipped { get; set; }
    public string? Device { get; set; } public string[]? Devices { get; set; } public string? Reason { get; set; }
}
public sealed class AdminPlaybackToneMap { public string Mode { get; set; } = ""; public string? Backend { get; set; } }
public sealed class AdminPlaybackHardwareNode
{
    public string NodeName { get; set; } = ""; public string NodeUrl { get; set; } = "";
    public string? Error { get; set; } public string[]? RenderDevices { get; set; }
}
public sealed class AdminPlaybackNodeStats
{
    public string? SampledAt { get; set; }
    public DashboardSystemStats? System { get; set; }
    public DashboardGpuStats[]? Gpu { get; set; }
    public AdminPlaybackNodeBuild? Build { get; set; }
    public DashboardResourceAttribution? Attribution { get; set; }
    /// <summary>The node's last look at its path mappings (official #6078): positions into the node's path_mappings. Absent on older servers and nodes.</summary>
    public AdminPlaybackNodePathMappingCheck? PathMappings { get; set; }
}
/// <summary>One library folder as the API servers name it, and the same folder on the transcode node.</summary>
public sealed class AdminPlaybackNodePathMapping
{
    public string ServerPath { get; set; } = "";
    public string NodePath { get; set; } = "";
}
public sealed class AdminPlaybackNodePathMappingCheck
{
    public int? Count { get; set; }
    public int[]? Missing { get; set; }
    public int[]? Denied { get; set; }
    public string? Fingerprint { get; set; }
}
/// <summary>The server's addresses and LAN TLS pin, read for Add a Mac (GET /api/v2/system/connections). Every member is optional here.</summary>
public sealed class AdminNodePairingConnections
{
    public AdminNodePairingEndpoint?[]? Endpoints { get; set; }
    public AdminNodePairingLocalRoute? LocalRoute { get; set; }
}
public sealed class AdminNodePairingEndpoint { public string? Kind { get; set; } public string? Provider { get; set; } public string? Url { get; set; } }
public sealed class AdminNodePairingLocalRoute { public string? Url { get; set; } [JsonPropertyName("spki_sha256")] public string? SpkiSha256 { get; set; } }
/// <summary>A Mac pairing as GET /api/v2/admin/node-pairings/{id} reports it (official #6077). It carries no secret.</summary>
public class AdminNodePairing
{
    public string Id { get; set; } = "";
    public string State { get; set; } = "";
    public string Name { get; set; } = "";
    public string? CoreUrl { get; set; }
    public string? AddressMode { get; set; }
    public string? Failure { get; set; }
    public string? NodeId { get; set; }
    public string? ExpiresAt { get; set; }
    public string? ConfirmedAt { get; set; }
    /// <summary>States in which the Mac is still being set up, so the dialog keeps polling and offers Cancel pairing.</summary>
    public bool IsOpen => State is "pending" or "redeemed" or "failed";
    public override string ToString() => nameof(AdminNodePairing);
}
/// <summary>The create answer: its Terminal command and pairing text carry a one-time secret and live only in the open dialog's memory.</summary>
public sealed class AdminNodePairingCreated : AdminNodePairing
{
    public string Command { get; set; } = "";
    public string PairingText { get; set; } = "";
    public override string ToString() => nameof(AdminNodePairingCreated);
}
public sealed class AdminPlaybackNodeBuild { public string? Display { get; set; } public bool? Dirty { get; set; } }
public sealed class AdminPlaybackNodeCommand
{
    public string? NodeId { get; set; }
    public string? NodeName { get; set; }
    public string? Error { get; set; }
    public bool? Healthy { get; set; }
    public bool? HealthPersisted { get; set; }
    public int? ActiveJobs { get; set; }
    public int? EgressKbps { get; set; }
    public string? Status { get; set; }
    public string? Resolved { get; set; }
    public string? CapabilityHash { get; set; }
    public bool? CapabilitiesRefreshed { get; set; }
    public bool? DrainRequested { get; set; }
    public string? DrainState { get; set; }
    public override string ToString() => nameof(AdminPlaybackNodeCommand);
}
public sealed class AdminPlaybackTask
{
    public string Key { get; set; } = ""; public string Name { get; set; } = ""; public string? Description { get; set; }
    public string State { get; set; } = ""; public AdminPlaybackTaskExecution? LastExecution { get; set; }
}
public sealed class AdminPlaybackTaskExecution
{
    public string? CompletedAt { get; set; } public string? Status { get; set; } public string? TaskKey { get; set; } public string? ErrorMessage { get; set; }
    [JsonConverter(typeof(TaskStopReasonConverter))] public string? StopReason { get; set; }
    [JsonConverter(typeof(TaskExecutionLimitConverter))] public long? MaxRuntimeMs { get; set; }
    public Dictionary<string, System.Text.Json.JsonElement>? ResultData { get; set; }
}
public sealed record AdminPlaybackSupport(bool Trickplay, bool DetectionKindSettings, AdminPlaybackHardware? Hardware,
    AdminPlaybackNodeWindow? Nodes, long? PreviewsToRemake, IReadOnlyList<AdminPlaybackTask> Tasks)
{
    /// <summary>False when the task list could not be read: an empty <see cref="Tasks"/> is then unknown, not a reviewed state.</summary>
    public bool TasksRead { get; init; }
    /// <summary>False when the library-capabilities read failed: <see cref="Trickplay"/> is then unknown (false here only because the page treats unknown as hidden), not a statement by the server.</summary>
    public bool TrickplayRead { get; init; } = true;
    /// <summary>False when the marker-capabilities read failed: <see cref="DetectionKindSettings"/> is then unknown, not a statement by the server.</summary>
    public bool DetectionKindsRead { get; init; } = true;

    /// <summary>
    /// A capability whose read failed is unknown, not false: it keeps what the previous read established (official keeps the last good capabilities when a
    /// refetch fails). With no earlier answer it stays unknown. Everything else is this read's.
    /// </summary>
    public AdminPlaybackSupport KeepingLastKnown(AdminPlaybackSupport? previous)
    {
        var merged = this;
        if (previous == null) return merged;
        if (!TrickplayRead) merged = merged with { Trickplay = previous.Trickplay, TrickplayRead = previous.TrickplayRead };
        if (!DetectionKindsRead) merged = merged with { DetectionKindSettings = previous.DetectionKindSettings, DetectionKindsRead = previous.DetectionKindsRead };
        return merged;
    }
}
