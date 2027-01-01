using System.Text.Json.Serialization;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Models.Catalog;

public class MediaItemDetail
{
    public string ContentId { get; set; } = "";
    private string? _playContentId;
    public string? PlayContentId
    {
        get => _playContentId;
        set { _playContentId = value; HasAuthoritativePlayTarget = true; }
    }
    public int? PlaySeasonNumber { get; set; }
    [JsonIgnore]
    public bool HasAuthoritativePlayTarget { get; private set; }

    // A target from a previous parent is neither a current target nor an
    // authoritative null. Allow legacy resolution to establish a new action.
    public void ResetPlayTarget()
    {
        _playContentId = null;
        PlaySeasonNumber = null;
        HasAuthoritativePlayTarget = false;
    }

    public string Type { get; set; } = "";
    public string Status { get; set; } = "";
    public string Title { get; set; } = "";
    public List<string>? MachineTranslatedFields { get; set; }
    public string? SortTitle { get; set; }
    public string? OriginalTitle { get; set; }
    public int Year { get; set; }
    public string Overview { get; set; } = "";
    public string? Tagline { get; set; }
    public string? PendingTranslationLanguage { get; set; }
    public int Runtime { get; set; }
    public string? ContentRating { get; set; }
    public int? AdvisoryAge { get; set; }
    public SiloPlayer.Core.Services.ThemeSongSet? Themes { get; set; }
    public List<string> Genres { get; set; } = [];
    [JsonPropertyName("ratings")]
    public List<DisplayRating> Ratings { get; set; } = [];
    public double? RatingTmdb { get; set; }
    public double? RatingImdb { get; set; }
    public int? RatingRtCritic { get; set; }
    public int? RatingRtAudience { get; set; }
    public string? ImdbId { get; set; }
    public string? TmdbId { get; set; }
    public string? TvdbId { get; set; }
    public bool? PosterIsEpisodeStill { get; set; }
    public bool? BackdropIsEpisodeStill { get; set; }
    public string? PosterUrl { get; set; }
    public string? PosterThumbhash { get; set; }
    public string? BackdropUrl { get; set; }
    public string? BackdropThumbhash { get; set; }
    public string? LogoUrl { get; set; }
    public List<CastMember> Cast { get; set; } = [];
    public List<CrewMember> Crew { get; set; } = [];
    public List<string> Studios { get; set; } = [];
    public List<string> Networks { get; set; } = [];
    public List<string> Countries { get; set; } = [];
    public List<int> LockedFields { get; set; } = [];

    // A reconciliation detail can be shared by several open editors.
    public MediaItemDetail WithLockedFields(IEnumerable<int> locks)
    {
        var copy = (MediaItemDetail)MemberwiseClone();
        copy.LockedFields = [.. locks];
        return copy;
    }

    /// <summary>A movie or series only, and only for a viewer who curates metadata (official #5820): absent means there is nothing to edit.</summary>
    public List<string>? CustomTags { get; set; }
    public List<ItemVideo> Videos { get; set; } = [];
    public List<ItemExtra> Extras { get; set; } = [];
    public string? ReleaseDate { get; set; }
    public string? FirstAirDate { get; set; }
    public string? LastAirDate { get; set; }
    public string? AirTime { get; set; }
    public string? AirTimezone { get; set; }
    [JsonPropertyName("air_date")]
    public string? AirDate { get; set; }
    [JsonPropertyName("episode_labels")]
    public string? EpisodeLabels { get; set; }
    public string? ShowStatus { get; set; }
    public int? SeasonCount { get; set; }
    public int? EpisodeCount { get; set; }
    private string? _seriesId;
    public string? SeriesId
    {
        get => _seriesId;
        set { _seriesId = value; HasAuthoritativeSeriesId = true; }
    }
    // Preserve a known parent when a legacy state response omits the field;
    // an explicit null can still authoritatively remove it.
    [JsonIgnore]
    public bool HasAuthoritativeSeriesId { get; private set; }
    public string? SeriesTitle { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public bool? IsSpecials { get; set; }
    public OverlaySummary? OverlaySummary { get; set; }
    /// <summary>Server-defined badges this title carries. Null from an older server.</summary>
    public List<SiloPlayer.Core.Models.Settings.CustomOverlayCardEntry>? CustomOverlays { get; set; }
    public AudiobookDetailExtension? Audiobook { get; set; }
    public EbookDetailExtension? Ebook { get; set; }
    public MangaDetailExtension? Manga { get; set; }
    public List<FileVersion> Versions { get; set; } = [];
    public List<PlaybackVariant> PlaybackVariants { get; set; } = [];
    public List<SubtitleInfo> Subtitles { get; set; } = [];
    public TimeRange? Intro { get; set; }
    public TimeRange? Credits { get; set; }
    public TimeRange? Recap { get; set; }
    public TimeRange? Preview { get; set; }
    public string? EffectiveSubtitleLanguage { get; set; }
    public string? EffectiveSubtitleFallbackLanguage { get; set; }
    public string? EffectiveSubtitleMode { get; set; }
    public bool? EffectiveShowForcedSubtitles { get; set; }
    public SubtitleTrackSignature? EffectiveSubtitleTrackSignature { get; set; }
    public string? EffectiveVersionResolution { get; set; }
    public bool? EffectiveVersionHdr { get; set; }
    public string? EffectiveVersionCodecVideo { get; set; }
    public string? EffectiveVersionEditionKey { get; set; }
    [JsonPropertyName("user_data")]
    public ItemDetailUserData? UserData { get; set; }

    // Library root paths for series items — admin-only. Populated when the
    // requester has admin privileges so MatchItemDialog / metadata tools can
    // show where on disk a series lives.
    [JsonPropertyName("folder_paths")]
    public List<string>? FolderPaths { get; set; }

    // Viewer state inlined on the item detail response
    // (server commit 4172a16 — "Include viewer state in item details").
    // Lets the client skip separate /favorites/{id}, /watchlist/{id}, /ratings/{id}
    // round trips on each page load.
    [JsonPropertyName("user_state")]
    public MediaItemUserState? UserState { get; set; }

    private int? _userRating;
    [JsonPropertyName("user_rating")]
    public int? UserRating
    {
        get => _userRating;
        set { _userRating = value; HasAuthoritativeUserRating = true; }
    }
    // An omitted legacy field is not an authoritative rating removal.
    [JsonIgnore]
    public bool HasAuthoritativeUserRating { get; private set; }
}

public sealed class MangaDetailExtension
{
    public List<MangaChapter> Chapters { get; set; } = [];
}

public sealed class MangaChapter
{
    public string ContentId { get; set; } = "";
    public string Title { get; set; } = "";
    public double? ChapterIndex { get; set; }
    public string? Volume { get; set; }
    public bool? Read { get; set; }
    public double? Progress { get; set; }
    public string? PosterUrl { get; set; }
}

public sealed class MangaSeriesFiles
{
    public List<string>? FolderPaths { get; set; }
    [JsonPropertyName("items")]
    public List<MangaChapterFile> Files { get; set; } = [];
}

public sealed class MangaChapterFile
{
    public string ContentId { get; set; } = "";
    public string Title { get; set; } = "";
    public double? ChapterIndex { get; set; }
    public string? Volume { get; set; }
    public string? FilePath { get; set; }
    public string FileName { get; set; } = "";
    public long FileSize { get; set; }
    public string? Container { get; set; }
}

public class ItemVideo
{
    public string Kind { get; set; } = "";
    public string Site { get; set; } = "";
    [JsonPropertyName("site_key")]
    public string SiteKey { get; set; } = "";
    public string? Name { get; set; }
    public string? Language { get; set; }
    [JsonPropertyName("is_official")]
    public bool IsOfficial { get; set; }
}

public class ItemExtra
{
    [JsonPropertyName("content_id")]
    public string ContentId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? Title { get; set; }
    [JsonPropertyName("duration_seconds")]
    public double? DurationSeconds { get; set; }
    [JsonPropertyName("file_id")]
    public int? FileId { get; set; }
    [JsonPropertyName("still_url")]
    public string? StillUrl { get; set; }
    [JsonPropertyName("still_thumbhash")]
    public string? StillThumbhash { get; set; }
}

public sealed class MetadataAiStatus
{
    public bool Enabled { get; set; }
    public string OnView { get; set; } = "off";
}

public class MediaItemUserState
{
    public bool Played { get; set; }
    [JsonPropertyName("is_favorite")]
    public bool IsFavorite { get; set; }
    [JsonPropertyName("in_watchlist")]
    public bool InWatchlist { get; set; }
    public bool NotInterested { get; set; }
}

public class ItemDetailUserData
{
    public double PositionSeconds { get; set; }
    public double DurationSeconds { get; set; }
    public bool IsInProgress { get; set; }
    public int WatchedCount { get; set; }
    public int UnplayedCount { get; set; }
    public int InProgressCount { get; set; }
    public bool Played { get; set; }
    public int? LastFileId { get; set; }
    public string? LastResolution { get; set; }
    public bool? LastHdr { get; set; }
    public string? LastCodecVideo { get; set; }
    public string? LastEditionKey { get; set; }
}

public class CastMember
{
    public string? PersonId { get; set; }
    public string Name { get; set; } = "";
    public string? Character { get; set; }
    public int Order { get; set; }
    public string? PhotoUrl { get; set; }
    public string? PhotoThumbhash { get; set; }
    public string? TmdbId { get; set; }
    public string? TvdbId { get; set; }
    public string? ImdbId { get; set; }
    public string? PlexGuid { get; set; }
}

public class CrewMember
{
    public string Name { get; set; } = "";
    public string Job { get; set; } = "";
    public string? PersonId { get; set; }
    public string? PhotoUrl { get; set; }
    public string? PhotoThumbhash { get; set; }
    public string? TmdbId { get; set; }
}
