namespace SiloPlayer.Core.Models.Playback;

public class PlaybackStartResponse
{
    internal PlaybackPlanV3? ProtocolPlan { get; init; }
    public int ProtocolVersion { get; set; }
    public string? PlaybackAttemptId { get; set; }
    public string? PlanId { get; set; }
    public string? PlanAttemptKey { get; set; }
    public string? Delivery { get; set; }
    public string SessionId { get; set; } = "";
    public int MediaFileId { get; set; }
    public string PlayMethod { get; set; } = "";
    public double Position { get; set; }
    public bool IsPaused { get; set; }
    public string StreamUrl { get; set; } = "";
    public int AudioTrackIndex { get; set; }
    public double? DurationSeconds { get; set; }
    public List<SubtitleTrackInfo> SubtitleUrls { get; set; } = [];
    public PlaybackInfo? PlaybackInfo { get; set; }
    public double StreamOriginSeconds { get; set; }
    public double PlayerStartSeconds { get; set; }
    public double TimelineOffsetSeconds { get; set; }
    public bool CanSeekAnywhere { get; set; } = true;
    public string? SelectedSubtitleTrackId { get; set; }
    public int? SelectedSubtitleTrackIndex { get; set; }
    public string SubtitleMode { get; set; } = "off";

    /// <summary>The <c>media_transport</c> the plan answered: <c>regular</c> or <c>direct</c>.</summary>
    public string MediaTransport { get; set; } = "regular";

    /// <summary>
    /// The direct transport of a plan that answered <c>direct</c>, which every media fetcher of this session uses. Null on the
    /// regular path. Kept across seek, re-anchor and track changes while the gateway stays the same.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SiloPlayer.Core.Services.DirectConnections.DirectMediaSessionTransport? DirectTransport { get; set; }

    /// <summary>A replacement start survived a rejected subtitle refinement; show local feedback.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SubtitleReconciliationFailed { get; set; }

    /// <summary>
    /// The server composites the selected subtitle into the video (plan
    /// subtitle mode <c>burn_in</c>). Turning subtitles off or choosing another
    /// track then needs a replan; a local mpv track switch leaves it on screen.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSubtitleBurnedIn => string.Equals(SubtitleMode, "burn_in", StringComparison.Ordinal);
    public string? SelectedSubtitleArtifactUrl { get; set; }
    public double SubtitleTimingOriginSeconds { get; set; }
    public string ActiveQuality { get; set; } = "original";
    public List<PlaybackQualityV3> AvailableQualities { get; set; } = [];
}

public class SubtitleTrackInfo
{
    public int? StreamIndex { get; set; }
    public string? ContainerTrackId { get; set; }
    public bool? NativeSelectable { get; set; }
    public bool Unplayable { get; set; }
    public string? SyncKey { get; set; }
    public string? TrackId { get; set; }
    public long? Id { get; set; }
    public int Index { get; set; }
    public int MediaFileId { get; set; }
    public string Language { get; set; } = "";
    public string? Codec { get; set; }
    public string Label { get; set; } = "";
    // The unsynthesized server label, used only as a native-title hint.
    public string? NativeTitle { get; set; }
    public string? Source { get; set; }
    public string Url { get; set; } = "";
    public string? Delivery { get; set; }
    public string? FontBundleUrl { get; set; }
    public bool Forced { get; set; }
    public bool HearingImpaired { get; set; }
}

/// <summary>
/// Body for <c>PUT /api/v2/subtitle-prefs/{series_id}</c>. Mirrors upstream
/// <c>setSubtitlePrefRequest</c> in <c>internal/api/handlers/subtitle_prefs.go</c>.
/// </summary>
public class SubtitlePreferenceRequest
{
    public string SubtitleLanguage { get; set; } = "";
    public int SubtitleTrackIndex { get; set; } = -1;
    public string? ExternalSubtitlePath { get; set; }
    public string SubtitleMode { get; set; } = "auto"; // "off" | "auto" | "always"
    public SubtitleTrackSignature? TrackSignature { get; set; }
    public bool? ShowForcedSubtitles { get; set; }
}

/// <summary>
/// Identifies a specific subtitle track for cross-version matching on the
/// server side (e.g. when a user's preferred track needs to be reapplied
/// after a remux or transcode swap).
/// </summary>
public class SubtitleTrackSignature
{
    // Local click identity: embedded stream or external index, scoped by Source and file.
    // Never persist it in the portable signature.
    [System.Text.Json.Serialization.JsonIgnore]
    public (int FileId, int StreamIndex)? ExplicitStream { get; set; }

    // A sidecar ordinal is meaningful only in the inventory that supplied it.
    internal sealed record ExternalRow(int? Index, string Language, string Codec, string Title,
        string FileName, bool Forced, bool HearingImpaired, bool Default);
    [System.Text.Json.Serialization.JsonIgnore]
    internal (int Ordinal, ExternalRow[] Order)? InferredExternal { get; set; }

    public string Source { get; set; } = ""; // "embedded" | "external" | "downloaded"
    public string? Language { get; set; }
    public string? Codec { get; set; }
    public string? Label { get; set; }
    public bool Forced { get; set; }
    public bool HearingImpaired { get; set; }
}

public class PlaybackInfo
{
    // Server encoder target, in kbps; not a measurement or source-file bitrate.
    public int? TargetVideoBitrateKbps { get; set; }
    public string StreamType { get; set; } = "";
    public bool TranscodeAudio { get; set; }
    public string VideoCodec { get; set; } = "";
    public string AudioCodec { get; set; } = "";
}
