using System.Text.Json;

namespace SiloPlayer.Core.Models.Admin;

/// <summary>
/// One live playback observation from <c>GET /api/v2/admin/sessions</c>
/// (contract schema <c>AdminActivitySession</c>). Identifiers stay opaque
/// strings exactly as the v2 contract sends them.
/// </summary>
public sealed class AdminActivitySession
{
    public string SessionId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Username { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public string? ProfileName { get; set; }
    public string MediaFileId { get; set; } = "";
    public string RequestedMediaFileId { get; set; } = "";
    public string MediaTitle { get; set; } = "";
    public string MediaType { get; set; } = "";
    /// <summary>The playing item's content id; for an episode the episode's own (as history's <c>media_item_id</c>). e130f262d: replaces <c>content_id</c>.</summary>
    public string? MediaItemId { get; set; }
    /// <summary>The show of an episode (<c>series_title</c>); an episode's own title is <see cref="MediaTitle"/>. e130f262d: replaces <c>series_name</c>/<c>episode_name</c>.</summary>
    public string? SeriesTitle { get; set; }
    /// <summary>Pre-e130f262d servers only; folded into the current fields by <see cref="NormalizeLegacyNaming"/>.</summary>
    public string? ContentId { get; set; }
    /// <summary>Pre-e130f262d servers only; see <see cref="NormalizeLegacyNaming"/>.</summary>
    public string? SeriesName { get; set; }
    /// <summary>Pre-e130f262d servers only; see <see cref="NormalizeLegacyNaming"/>.</summary>
    public string? EpisodeName { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public string? PosterUrl { get; set; }
    public string PlayMethod { get; set; } = "";
    public string? EffectivePlayMethod { get; set; }
    public string? VideoDecision { get; set; }
    public string? AudioDecision { get; set; }
    public List<string>? AdaptationReasons { get; set; }
    public string ReportingNode { get; set; } = "";
    public string? NodeDisplayName { get; set; }
    public long? FileDuration { get; set; }
    public string StartedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public double PositionSeconds { get; set; }
    public string? PositionUpdatedAt { get; set; }
    public bool IsPaused { get; set; }
    public bool HasPlaybackControl { get; set; } = true;
    public string? StreamLocation { get; set; }
    public string? ClientIp { get; set; }
    public string? ClientName { get; set; }
    public string? ClientVersion { get; set; }
    public string? ClientBuild { get; set; }
    public string? ClientChannel { get; set; }
    public string? ClientLabel { get; set; }
    public string? ClientLabelFull { get; set; }
    public string? ClientUserAgent { get; set; }
    /// <summary><c>direct</c> when the media travels over a direct connection (official #6856); absent on older servers.</summary>
    public string? MediaTransport { get; set; }
    public string? DeviceId { get; set; }
    public string? DevicePlatform { get; set; }
    public bool? IsJellyfinClient { get; set; }
    /// <summary><c>tv</c> for a play started from a Live channel, else <c>library</c> (official #7062); absent on older servers.</summary>
    public string? Origin { get; set; }
    public long? LifecycleSeq { get; set; }

    // A pause or resume can keep an event's position while clearing its observation time.
    internal bool HasEventPosition { get; private set; }

    internal AdminActivitySession WithPauseState(bool paused, long sequence, double position, string? observedAt, bool hasEventPosition)
    {
        var copy = (AdminActivitySession)MemberwiseClone();
        copy.IsPaused = paused;
        copy.LifecycleSeq = sequence;
        copy.PositionSeconds = position;
        copy.PositionUpdatedAt = observedAt;
        copy.HasEventPosition = hasEventPosition;
        return copy;
    }

    public int AudioTrackIndex { get; set; }
    public bool TranscodeAudio { get; set; }
    public string? TranscodeHwAccel { get; set; }
    public string? ToneMapMode { get; set; }
    public long? StreamBitrateKbps { get; set; }
    public long? TargetBitrateKbps { get; set; }
    public long? SourceBitrateKbps { get; set; }
    public string? SourceContainer { get; set; }
    public string? SourceVideoCodec { get; set; }
    public string? SourceVideoResolution { get; set; }
    public int? SourceVideoHeight { get; set; }
    public string? SourceAudioCodec { get; set; }
    public int? SourceAudioChannels { get; set; }
    public string? SourceAudioLayout { get; set; }
    public string? SourceAudioLanguage { get; set; }
    public string? SourceAudioTitle { get; set; }
    public string? OutputContainer { get; set; }
    public string? OutputProtocol { get; set; }
    public string? TargetVideoCodec { get; set; }
    public string? TargetResolution { get; set; }
    public string? TargetAudioCodec { get; set; }
    public int? TargetAudioChannels { get; set; }
    public string? RequestedVideoCodec { get; set; }
    public string? RequestedVideoResolution { get; set; }
    public string? RoutingWorkload { get; set; }
    public string? RoutingExecution { get; set; }
    public string? RoutingExecutionNodeId { get; set; }
    public string? RoutingExecutionNodeName { get; set; }
    public string? RoutingEgress { get; set; }
    public string? RoutingEgressNodeId { get; set; }
    public string? RoutingEgressNodeName { get; set; }
    /// <summary>Empty means the default network; null means the server did not report it.</summary>
    public string? RoutingNetworkProvider { get; set; }

    /// <summary>
    /// Official e130f262d (#4561) names an episode on a live row as history does:
    /// <c>media_type</c> "episode", <c>media_title</c> the episode, <c>series_title</c> the show,
    /// <c>media_item_id</c> the episode's content id; <c>series_name</c>, <c>episode_name</c> and
    /// <c>content_id</c> are gone. An older server still sends the old shape (the show as
    /// <c>media_title</c>, the episode in <c>episode_name</c>), which the official client no longer
    /// reads. This native client is not served by the same build as its server, so a row that carries
    /// <c>series_name</c> and no <c>series_title</c> is read into the current shape and everything
    /// downstream sees one shape. A current server never sends the old fields, so it is unaffected.
    /// </summary>
    public void NormalizeLegacyNaming()
    {
        if (string.IsNullOrEmpty(MediaItemId) && !string.IsNullOrEmpty(ContentId)) MediaItemId = ContentId;
        if (!string.IsNullOrEmpty(SeriesTitle) || string.IsNullOrEmpty(SeriesName)) return;
        SeriesTitle = SeriesName;
        if (SeasonNumber != null && EpisodeNumber != null)
        {
            MediaTitle = EpisodeName ?? "";
            MediaType = "episode";
        }
    }
}

/// <summary>One account seen from an IP (<c>AdminIPUser</c>).</summary>
public sealed class AdminActivityIpUser
{
    public string UserId { get; set; } = "";
    public string Username { get; set; } = "";
    public string FirstSeen { get; set; } = "";
    public string LastSeen { get; set; } = "";
    public long RequestCount { get; set; }
}

/// <summary>An operational log row (<c>AdminOperationalLog</c>); the FFmpeg console reads these.</summary>
public sealed class AdminActivityLogRow
{
    public string Id { get; set; } = "";
    public string Timestamp { get; set; } = "";
    public string Level { get; set; } = "";
    public string Component { get; set; } = "";
    public string Message { get; set; } = "";
    public string? NodeId { get; set; }
    public string? PlaybackSessionId { get; set; }
    public Dictionary<string, JsonElement>? Attrs { get; set; }
}

/// <summary>The ordered identity of one sequenced administrator playback command.</summary>
public readonly record struct AdminActivityCommandIdentity(string CommandId, long Sequence);

/// <summary><c>AdminActivityCommandReceipt</c>.</summary>
public sealed class AdminActivityCommandReceipt
{
    public string CommandId { get; set; } = "";
    public long Sequence { get; set; }
    /// <summary>applied | replayed</summary>
    public string Outcome { get; set; } = "";
    /// <summary>dispatched | fallback_scheduled</summary>
    public string Delivery { get; set; } = "";
}

/// <summary><c>AdminActivityTerminateReceipt</c>.</summary>
public sealed class AdminActivityTerminateReceipt
{
    public string SessionId { get; set; } = "";
    public bool AuthorityRevoked { get; set; }
    public bool AlreadyRevoked { get; set; }
    public string DurableState { get; set; } = "";
    public bool ClientNotified { get; set; }
    public string Delivery { get; set; } = "";
    public string? CommandId { get; set; }
}

/// <summary>One page of an IP lookup, already validated.</summary>
public sealed record AdminActivityIpUserPage(IReadOnlyList<AdminActivityIpUser> Items, string? NextCursor);
