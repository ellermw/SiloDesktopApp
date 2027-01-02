using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace SiloPlayer.Core.Models.Playback;

public class WatchDetailResponse
{
    [JsonIgnore] public int? PreparedLibraryId { get; set; }
    [JsonIgnore] public int? PreparedFileId { get; set; }
    public string ContentId { get; set; } = "";
    public string Type { get; set; } = "";
    public string Title { get; set; } = "";
    public int Year { get; set; }
    public List<FileVersion> Versions { get; set; } = [];
    public List<PlaybackVariant> PlaybackVariants { get; set; } = [];
    public List<SubtitleInfo> Subtitles { get; set; } = [];
    public WatchUserData? UserData { get; set; }
    public TimeRange? Intro { get; set; }
    public TimeRange? Credits { get; set; }
    public TimeRange? Recap { get; set; }
    public TimeRange? Preview { get; set; }
    public string? SeriesId { get; set; }
    public string? SeriesTitle { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    [JsonPropertyName("episode_labels")]
    public string? EpisodeLabels { get; set; }
    [JsonPropertyName("air_date")]
    public string? AirDate { get; set; }
    public string? EffectiveSubtitleLanguage { get; set; }
    public string? EffectiveSubtitleFallbackLanguage { get; set; }
    public string? EffectiveSubtitleMode { get; set; }
    public bool? EffectiveShowForcedSubtitles { get; set; }
    public SubtitleTrackSignature? EffectiveSubtitleTrackSignature { get; set; }
    // Only the separate subtitle-prefs response carries the saved track index.
    [JsonIgnore] public int? SavedSubtitleTrackIndex { get; set; }
    public string? EffectiveVersionResolution { get; set; }
    public bool? EffectiveVersionHdr { get; set; }
    public string? EffectiveVersionCodecVideo { get; set; }
    public string? EffectiveVersionEditionKey { get; set; }
    /// <summary>The item's backdrop (an episode's series backdrop), for the loading cover.</summary>
    public string? BackdropUrl { get; set; }
    public string? BackdropThumbhash { get; set; }
}

public class FileVersion : IJsonOnDeserialized
{
    public List<PlaybackMarkerSegment>? MarkerSegments { get; set; }
    public int FileId { get; set; }
    public string? FileName { get; set; }
    public string? FilePath { get; set; }
    public string Resolution { get; set; } = "";
    public string CodecVideo { get; set; } = "";
    public string CodecAudio { get; set; } = "";
    public bool Hdr { get; set; }
    public string Container { get; set; } = "";
    public long FileSize { get; set; }
    public double Duration { get; set; }
    public int Bitrate { get; set; }
    public int? AudioChannels { get; set; }
    public string? AddedAt { get; set; }
    public string? EditionRaw { get; set; }
    public string? EditionKey { get; set; }
    public string? PresentationKind { get; set; }
    public string? PresentationGroupKey { get; set; }
    public int? PresentationPartIndex { get; set; }
    public int? PresentationPartTotal { get; set; }
    public int? MultiEpisodeStart { get; set; }
    public int? MultiEpisodeEnd { get; set; }
    /// <summary>Server-computed "auto" audio track index (from user prefs + defaults).</summary>
    public int? EffectiveAudioTrackIndex { get; set; }
    /// <summary>Server-resolved effective audio language for the effective track (commit c16467c).</summary>
    public string? EffectiveAudioLanguage { get; set; }
    public List<VersionVideoTrack>? VideoTracks { get; set; }
    public List<AudioTrackInfo>? AudioTracks { get; set; }
    public List<VersionSubtitleTrack>? SubtitleTracks { get; set; }
    public List<VersionChapter>? Chapters { get; set; }
    public TimeRange? Intro { get; set; }
    public TimeRange? Credits { get; set; }
    public TimeRange? Recap { get; set; }
    public TimeRange? Preview { get; set; }
    /// <summary>Seek-bar previews are published for this file (read them with getWatchTrickplay).</summary>
    public bool TrickplayAvailable { get; set; }

    // Drop malformed watch ranges before the player projects them into numeric
    // OSC fields. An omitted start is not an explicit start at zero.
    void IJsonOnDeserialized.OnDeserialized()
    {
        if (Intro is { HasValidBounds: false }) Intro = null;
        if (Credits is { HasValidBounds: false }) Credits = null;
        if (Recap is { HasValidBounds: false }) Recap = null;
        if (Preview is { HasValidBounds: false }) Preview = null;
        MarkerSegments?.RemoveAll(segment => segment is null || !segment.HasValidBounds);
    }
}

public sealed class PlaybackMarkerSegment
{
    private double? _start, _end;
    internal bool HasValidBounds => TimeRange.ValidBounds(_start, _end);
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("start_seconds")] public double StartSeconds { get => _start ?? 0; set => _start = value; }
    [JsonPropertyName("end_seconds")] public double EndSeconds { get => _end ?? 0; set => _end = value; }
}

public class PlaybackVariant
{
    public string VariantId { get; set; } = "";
    public string? EditionRaw { get; set; }
    public string? EditionKey { get; set; }
    public string? PresentationKind { get; set; }
    public string? PresentationGroupKey { get; set; }
    public int PartCount { get; set; }
    public double? TotalDuration { get; set; }
    public int? DefaultFileId { get; set; }
    public List<PlaybackVariantPart> Parts { get; set; } = [];
}

public class PlaybackVariantPart
{
    public int PartIndex { get; set; }
    public int? DefaultFileId { get; set; }
    public double? TotalDuration { get; set; }
    public List<FileVersion> Versions { get; set; } = [];
}

public class VersionVideoTrack
{
    public string? Title { get; set; }
    public string? Codec { get; set; }
    public string? DolbyVision { get; set; }
    public int? DvProfile { get; set; }
    public int? DvBlCompatId { get; set; }
    public bool? DvElPresent { get; set; }
    public bool? Hdr10Plus { get; set; }
    public string? Profile { get; set; }
    public int? Level { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? AspectRatio { get; set; }
    public bool? Interlaced { get; set; }
    public string? FrameRate { get; set; }
    public int? Bitrate { get; set; }
    public string? VideoRange { get; set; }
    public string? VideoRangeType { get; set; }
    public string? ColorRange { get; set; }
    public string? ColorPrimaries { get; set; }
    public string? ColorSpace { get; set; }
    public string? ColorTransfer { get; set; }
    public int? BitDepth { get; set; }
    public string? PixelFormat { get; set; }
    public int? ReferenceFrames { get; set; }
}

public class AudioTrackInfo
{
    public string? Title { get; set; }
    public string? EmbeddedTitle { get; set; }
    public string? Language { get; set; }
    public string? Codec { get; set; }
    public string? Profile { get; set; }
    public string? Layout { get; set; }
    public int? Channels { get; set; }
    public int? Bitrate { get; set; }
    public int? SampleRate { get; set; }
    public int? BitDepth { get; set; }
    public bool Default { get; set; }
}

/// <summary>Subtitle track attached to a file version (embedded or external .srt/.ass sidecar).
/// Distinct from <see cref="SubtitleInfo"/> which is the top-level WatchDetail list covering
/// downloaded provider subtitles as well.</summary>
public class VersionSubtitleTrack
{
    public int? Index { get; set; }
    public string? Language { get; set; }
    public string? Codec { get; set; }
    public string? Title { get; set; }
    public string? EmbeddedTitle { get; set; }
    public string? Resolution { get; set; }
    public bool? Forced { get; set; }
    public bool? Default { get; set; }
    public bool? HearingImpaired { get; set; }
    public bool? External { get; set; }
    public string? FileName { get; set; }
}

public class VersionChapter
{
    public int Index { get; set; }
    public string Title { get; set; } = "";
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    public string Source { get; set; } = "";
    public string? ThumbnailUrl { get; set; }
    public string? ThumbnailThumbhash { get; set; }
}

public class SubtitleInfo
{
    public string Language { get; set; } = "";
    public string? Codec { get; set; }
    public string? Title { get; set; }
    public string Source { get; set; } = "";
    public bool Forced { get; set; }
    public bool? HearingImpaired { get; set; }
}

public class WatchUserData
{
    public double? PositionSeconds { get; set; }
    public double? DurationSeconds { get; set; }
    public bool Played { get; set; }
    public int? LastFileId { get; set; }
    public string? LastResolution { get; set; }
    public bool? LastHdr { get; set; }
    public string? LastCodecVideo { get; set; }
    public string? LastEditionKey { get; set; }
}

public class TimeRange
{
    private double? _start, _end;
    internal static bool ValidBounds(double? start, double? end) => start >= 0 && end > start && end < double.PositiveInfinity;
    internal bool HasValidBounds => ValidBounds(_start, _end);
    public double Start { get => _start ?? 0; set => _start = value; }
    public double End { get => _end ?? 0; set => _end = value; }
    // Current watch responses use *_seconds; realtime/older payloads use
    // start/end. Set-only aliases retain compatibility without duplicate writes.
    [JsonPropertyName("start_seconds")] public double WireStart { set => Start = value; }
    [JsonPropertyName("end_seconds")] public double WireEnd { set => End = value; }
    public string? Source { get; set; }
    public string? Provider { get; set; }
    public double? Confidence { get; set; }
    public string? Algorithm { get; set; }
}

// ===== Watch Together (Watch Party) =====
// DTOs for the current Silo /api/v2/watch-together/* contract. Kept in this file
// so playback-related models stay colocated; there is no separate WatchTogether
// model folder yet.

public class WatchTogetherRoomSnapshot
{
    public string RoomId { get; set; } = "";
    public string Phase { get; set; } = ""; // "lobby" | "playing" | "ended"
    public string PlaybackState { get; set; } = ""; // "idle" | "waiting" | "paused" | "playing"
    public string SelectionMode { get; set; } = "host_pick"; // "host_pick" | "vote"
    public int SelectionRevision { get; set; }
    public string? SelectedContentId { get; set; }
    public int? SelectedFileId { get; set; }
    public int? SelectedLibraryId { get; set; }
    public string Code { get; set; } = "";
    public string GuestControlPolicy { get; set; } = "host_only"; // "host_only" | "guest_play_pause"
    public bool IsPaused { get; set; }
    public double AnchorPositionSeconds { get; set; }
    public string? AnchorUpdatedAt { get; set; }
    public int Generation { get; set; }
    public int MemberCount { get; set; }
    public bool HostConnected { get; set; }
    public string SelfRole { get; set; } = ""; // "host" | "guest"
    public bool SelfCanControlTransport { get; set; }
    public bool SelfCanManageRoom { get; set; }
    public bool? SelfCanSeek { get; set; }
    public bool GuestsCanSeek { get; set; }
    public bool AutoAdvance { get; set; } = true;
    public double? ResumePositionSeconds { get; set; }
    public WatchTogetherTransition? UpNext { get; set; }
    public bool PreparationPending { get; set; }
    [JsonIgnore]
    public bool CanSeek => Phase == "playing" && UpNext == null && !PreparationPending &&
        (SelfCanSeek ?? (SelfCanManageRoom || SelfRole == "host"));
    public bool SelfIgnoreWait { get; set; }
    public string? AttachedSessionId { get; set; }
    public string? InvitePath { get; set; }
    public List<WatchTogetherRoomMember> Members { get; set; } = [];
}

public sealed record WatchTogetherTransition(string TransitionId, DateTimeOffset StartsAt, int ReadyCount, int ParticipantCount);

public sealed record WatchPartyPreparation(
    [property: JsonPropertyName("room_id")] string RoomId,
    [property: JsonPropertyName("transition_id")] string TransitionId);

public sealed record WatchTogetherActivity(string EventId, string ActorName, string Action, double? PositionSeconds);

public class WatchTogetherRoomMember
{
    public int UserId { get; set; }
    public string ProfileId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool IsHost { get; set; }
    public bool IsSelf { get; set; }
    public bool Connected { get; set; }
    public bool LobbyReady { get; set; }
    public bool IsReady { get; set; }
    public bool IsBuffering { get; set; }
    public bool IsSyncing { get; set; }
    public string DisplayLabel => DisplayName + (IsSelf ? " (you)" : "");
    public string HostLabel => IsHost ? "HOST" : "";
}

public class WatchTogetherRoomResponse
{
    public WatchTogetherRoomSnapshot Room { get; set; } = new();
    public string? RoomAccessToken { get; set; }
}

public class WatchTogetherSuggestion : INotifyPropertyChanged
{
    private bool _canDelete;
    private bool _canPromote;
    private bool _canVote;
    private int _voteCount;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; set; } = "";
    public string RoomId { get; set; } = "";
    public int SuggesterUserId { get; set; }
    public string SuggesterProfileId { get; set; } = "";
    public string ContentId { get; set; } = "";
    public string ContentType { get; set; } = ""; // "movie" | "episode"
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string PosterUrl { get; set; } = "";
    public string Note { get; set; } = "";
    public int VoteCount
    {
        get => _voteCount;
        set => SetField(ref _voteCount, value);
    }
    public bool VotedByMe { get; set; }
    public string? CreatedAt { get; set; }

    [JsonIgnore]
    public bool CanDelete
    {
        get => _canDelete;
        set => SetField(ref _canDelete, value);
    }

    [JsonIgnore]
    public bool CanVote { get => _canVote; set => SetField(ref _canVote, value); }

    [JsonIgnore]
    public bool CanPromote
    {
        get => _canPromote;
        set => SetField(ref _canPromote, value);
    }

    private void SetField(ref bool field, bool value, [CallerMemberName] string? propertyName = null)
    {
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private void SetField(ref int field, int value, [CallerMemberName] string? propertyName = null)
    {
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public class WatchTogetherSuggestionsResponse
{
    public List<WatchTogetherSuggestion> Suggestions { get; set; } = [];
}

public class WatchTogetherTransportCommand
{
    public string CommandId { get; set; } = "";
    public string? SessionId { get; set; }
    public int SelectionRevision { get; set; }
    public string Action { get; set; } = ""; // "play" | "pause" | "seek"
    public double PositionSeconds { get; set; }
    public string? ExecuteAt { get; set; }
    public string? IssuedAt { get; set; }
    public string PlaybackState { get; set; } = "";
}

public class WatchTogetherCapabilities
{
    public string State { get; set; } = "unsupported";
    public bool Allowed { get; set; }
    public bool StagedSelection { get; set; }
    public bool LobbyReady { get; set; }
    public bool SelectionModeSwitch { get; set; }
    public bool Picker { get; set; }
    public bool MemberState { get; set; }
    public bool PartyUpgrades { get; set; }
}
public class WatchTogetherPickerResponse
{
    public List<WatchTogetherRoomMember> Members { get; set; } = [];
    public List<WatchTogetherPickerEntry> ContinueTogether { get; set; } = [];
    public List<WatchTogetherPickerEntry>? SharedHistory { get; set; }
    public List<string> HiddenPersonal { get; set; } = [];
    [JsonIgnore]
    public IReadOnlyList<WatchTogetherPickerEntry> SharedPicks => SharedHistory ?? ContinueTogether;
    public List<WatchTogetherPickerEntry> WatchlistUnion { get; set; } = [];
}
public class WatchTogetherPickerEntry
{
    public SiloPlayer.Core.Models.Home.MediaItem Item { get; set; } = new();
    public List<WatchTogetherRoomMember> Members { get; set; } = [];
    public WatchTogetherPickerNextUp? NextUp { get; set; }
    public double? ResumePositionSeconds { get; set; }
}
public class WatchTogetherPickerNextUp
{
    public string ContentId { get; set; } = "";
    public int SeasonNumber { get; set; }
    public int EpisodeNumber { get; set; }
    public string Title { get; set; } = "";
    public int MemberCount { get; set; }
}
public class WatchTogetherMemberStateResponse
{
    public List<WatchTogetherRoomMember> Members { get; set; } = [];
    public List<WatchTogetherItemMemberState> Items { get; set; } = [];
}
public class WatchTogetherItemMemberState
{
    public string ContentId { get; set; } = "";
    public List<WatchTogetherMemberWatchState> Members { get; set; } = [];
}
public class WatchTogetherMemberWatchState
{
    public int UserId { get; set; }
    public string ProfileId { get; set; } = "";
    public string State { get; set; } = "unseen";
    public bool OnWatchlist { get; set; }
}
