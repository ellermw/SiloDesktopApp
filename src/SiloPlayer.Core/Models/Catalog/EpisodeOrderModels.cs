using System.Text.Json.Serialization;
using SiloPlayer.Core.Models.MediaMaintenance;

namespace SiloPlayer.Core.Models.Catalog;

/// <summary>Empty provider follows the library. Empty file order uses the structure provider's default.</summary>
public sealed record EpisodeOrderChoice(string Provider = "", string OrderId = "", string FileOrder = "", string Layout = "seasons");

public sealed record AdminEpisodeOrder(
    EpisodeOrderChoice Choice, bool Inherited, string LibraryProvider, string OrderName,
    IReadOnlyList<EpisodeOrderProvider> Providers);

public sealed record EpisodeOrderProvider(
    string Provider, bool Supported, bool Failed, IReadOnlyList<EpisodeOrderOption> Orders);

public sealed record EpisodeOrderOption(
    string Id, string Name, string Kind, string? Description, long SeasonCount, long EpisodeCount, bool IsDefault);

public sealed record AdminCustomSeasons(
    bool Saved, EpisodeOrderChoice Choice, string StructureProvider, IReadOnlyList<CustomSeason> Seasons,
    long FileCount, long MatchedFiles, IReadOnlyList<string> UnmatchedFiles, IReadOnlyList<EpisodeOrderFileFit> FileOrderFits);

public sealed record EpisodeOrderFileFit(string FileOrder, long MatchedFiles, long TitledFiles, long TitleMatches);

public sealed record CustomSeason(
    long Number, string Title, string Overview, string ProviderTitle, string ProviderOverview,
    CustomSeasonPoster? Poster, string? PosterUrl, string? ProviderPosterUrl, IReadOnlyList<CustomSeasonEpisode> Episodes);

public sealed record CustomSeasonEpisode(
    string Key, string Title, long ProviderSeason, long ProviderEpisode, DateOnly? AirDate, string? File,
    bool PlacedAutomatically, string? StillUrl);

public sealed record CustomSeasonPoster(string Source);
public sealed record CustomSeasonPosterUploaded(CustomSeasonPoster Poster, string? PosterUrl);

public sealed record CustomSeasonsSave(string Provider, string OrderId, string FileOrder, IReadOnlyList<CustomSeasonSave> Seasons);

public sealed record CustomSeasonSave(
    long Number, string Title, string Overview, IReadOnlyList<string> Episodes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CustomSeasonPoster? Poster = null);

public sealed record EpisodeOrderJobReceipt(MaintenanceJobStatus Job, Uri? Location, double? RetryAfterSeconds);

public enum EpisodeOrderSaveOutcome
{
    NotSupported,
    Conflict,
    Refused,
    SaveFailed,
    SavedNotApplied,
    Applied,
    RenumberFailed,
    RenumberUnconfirmed,
}

public sealed record EpisodeOrderSaveResult(
    EpisodeOrderSaveOutcome Outcome, string? CurrentETag = null, MaintenanceJobStatus? Job = null, Exception? Error = null);
