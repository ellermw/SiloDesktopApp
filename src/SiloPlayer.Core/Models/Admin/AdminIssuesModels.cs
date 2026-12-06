using System.Text.Json;
using System.Text.Json.Serialization;

namespace SiloPlayer.Core.Models.Admin;

// Official v2 issue administration contracts at bc17dc056d587d20a1387c4c00b782c1e77a8e36.
public record AdminIssue
{
    public string Id { get; init; } = "";
    public string Category { get; init; } = "";
    public string Status { get; init; } = "";
    public AdminIssueTarget Target { get; init; } = new();
    public AdminIssueVersion? Version { get; init; }
    public long ReportCount { get; init; }
    public string? ResolutionNote { get; init; }
    public DateTimeOffset? ResolvedAt { get; init; }
    public string? ResolvedByUserId { get; init; }
    public string? Numbering { get; init; }
    public AdminIssueTracker Tracker { get; init; } = new();
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    [JsonPropertyName("etag")]
    public string? ETag { get; init; }
}

public sealed record AdminIssueDetail : AdminIssue
{
    public IReadOnlyList<AdminIssueReport> Reports { get; init; } = [];
    public IReadOnlyList<AdminIssueActivity> Activity { get; init; } = [];
}

public sealed record AdminIssueTarget
{
    public string Kind { get; init; } = "";
    public string ContentId { get; init; } = "";
    public string? SeriesId { get; init; }
    public long? SeasonNumber { get; init; }
    public long? EpisodeNumber { get; init; }
    public string? Title { get; init; }
    public string? EpisodeTitle { get; init; }
    public long? Year { get; init; }
}

public sealed record AdminIssueVersion
{
    public string FileId { get; init; } = "";
    public string Label { get; init; } = "";
    public bool Hdr { get; init; }
    public string? Resolution { get; init; }
    public string? VideoCodec { get; init; }
    public string? Edition { get; init; }
    public string? EditionKey { get; init; }
    public long? PartIndex { get; init; }
    public long? PartTotal { get; init; }
}

public sealed record AdminIssueReport
{
    public string Id { get; init; } = "";
    public string UserId { get; init; } = "";
    public string ProfileId { get; init; } = "";
    public string ReporterName { get; init; } = "";
    public string Description { get; init; } = "";
    public long? PositionMs { get; init; }
    /// <summary>Official #5828: for a report that joined an issue already filed, whether its words reached the tracker; absent when never shared.</summary>
    public string? RelayState { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public AdminIssueClientObservations? ClientObservations { get; init; }
    public AdminIssuePlayback? PlaybackContext { get; init; }
}

public sealed record AdminIssueClientObservations(long? SubtitleDelayMs, long? DroppedFrames, string? DecodeEngine);

public sealed record AdminIssuePlayback
{
    public string SessionId { get; init; } = "";
    public bool Ended { get; init; }
    public string? PlayMethod { get; init; }
    public string? ClientName { get; init; }
    public string? ClientVersion { get; init; }
    public string? DevicePlatform { get; init; }
    public string? VideoDecision { get; init; }
    public string? AudioDecision { get; init; }
    public string? TargetVideoCodec { get; init; }
    public string? TargetAudioCodec { get; init; }
    public string? TargetResolution { get; init; }
    public long? TargetBitrateKbps { get; init; }
    public string? OutputContainer { get; init; }
    public string? OutputProtocol { get; init; }
    public string? HardwareAccel { get; init; }
    public string? ToneMapMode { get; init; }
    public long? AudioTrackIndex { get; init; }
    public IReadOnlyList<string> AdaptationReasons { get; init; } = [];
    public string? EndReason { get; init; }
    public string? PlanId { get; init; }
    public AdminIssuePlaybackSubtitle? Subtitle { get; init; }
}

public sealed record AdminIssuePlaybackSubtitle(string TrackId, string? Language, string? Codec, string? Format,
    string Source, string Delivery, bool Forced, bool HearingImpaired);

public sealed record AdminIssueActivity
{
    public string Id { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Audience { get; init; } = "";
    public string Author { get; init; } = "";
    public string? AuthorName { get; init; }
    public string Body { get; init; } = "";
    public string? ReportId { get; init; }
    public string? StatusFrom { get; init; }
    public string? StatusTo { get; init; }
    /// <summary>Official #5828: for a comment shared with the tracker, <c>pending</c>, <c>sent</c>, <c>failed</c> or <c>canceled</c>; absent when never shared or on an older server.</summary>
    public string? RelayState { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed record AdminIssueTracker
{
    public string State { get; init; } = "";
    public string? ConnectionId { get; init; }
    public string? ExternalId { get; init; }
    public string? ExternalUrl { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? SyncedAt { get; init; }
}

public sealed record AdminIssueFilter(string Status = "open", string? Category = null, string? ContentId = null,
    string? Search = null, string? UserId = null, string? TrackerState = null);

public sealed record AdminIssueCounts(
    [property: JsonRequired] long Open,
    [property: JsonRequired] long Resolved,
    [property: JsonRequired] long Dismissed,
    [property: JsonRequired] bool Enabled);

public sealed record AdminIssueUpdate(string Status, string? Note = null);
public sealed record AdminIssueReply(string Body, string? ReportId = null);

public sealed record AdminIssueSettings(bool Enabled, string? ActiveTrackerConnectionId, [property: JsonPropertyName("etag")] string? ETag);
public sealed record AdminIssueSettingsUpdate(bool? Enabled = null, string? ActiveTrackerConnectionId = null);

public sealed record AdminIssueTrackerKind(string PluginId, string CapabilityId, string DisplayName, string Description,
    bool ApiKeyOptional, bool BaseUrlOptional, bool MatchesReportersByEmail, AdminPluginConfigSchema? ConnectionSchema,
    bool RelaysMessages = false, IReadOnlyList<string>? Categories = null)
{
    /// <summary>Official #5828: the issue categories the tracker takes; empty (or an older server) takes every one.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> TrackerCategories => Categories ?? [];
}

public sealed record AdminIssueTrackerConnection
{
    public string Id { get; init; } = "";
    public string PluginId { get; init; } = "";
    public string CapabilityId { get; init; } = "";
    public string Name { get; init; } = "";
    public string BaseUrl { get; init; } = "";
    public bool ApiKeySet { get; init; }
    public IReadOnlyDictionary<string, JsonElement> Config { get; init; } = new Dictionary<string, JsonElement>();
    public IReadOnlyList<string> SecretConfigSet { get; init; } = [];
    public bool Enabled { get; init; }
    public bool MatchByEmail { get; init; }
    /// <summary>Official #5828: comments are shared with the tracker. False on an older server.</summary>
    public bool RelayComments { get; init; }
    /// <summary>Official #5828: reporters see the tracker's messages written for them. False on an older server.</summary>
    public bool ShowTrackerMessages { get; init; }
    /// <summary>Official #5828: the tracker's plugin exchanges messages, as it last declared.</summary>
    public bool RelaysMessages { get; init; }
    public IReadOnlyList<string> Categories { get; init; } = [];
    public string Namespace { get; init; } = "";
    public string? RequestIntegrationId { get; init; }
    public DateTimeOffset? LastCheckAt { get; init; }
    public bool? LastCheckOk { get; init; }
    public string? LastCheckMessage { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    [JsonPropertyName("etag")]
    public string? ETag { get; init; }
}

public class AdminIssueTrackerConnectionWrite
{
    public string? Name { get; init; }
    public string? BaseUrl { get; init; }
    public string? ApiKey { get; init; }
    public IReadOnlyDictionary<string, JsonElement>? Config { get; init; }
    public IReadOnlyList<string>? ClearSecrets { get; init; }
    public bool? Enabled { get; init; }
    public bool? MatchByEmail { get; init; }
    /// <summary>Official #5828: sent only for a kind that relays messages; an older server refuses the member.</summary>
    public bool? RelayComments { get; init; }
    /// <summary>Official #5828: sent only for a kind that relays messages.</summary>
    public bool? ShowTrackerMessages { get; init; }
    public string? RequestIntegrationId { get; init; }
}

public sealed class AdminIssueTrackerConnectionCreate : AdminIssueTrackerConnectionWrite
{
    public required string PluginId { get; init; }
    public required string CapabilityId { get; init; }
}

public sealed record AdminIssueTrackerTestResult(bool Ok, string? Message);
