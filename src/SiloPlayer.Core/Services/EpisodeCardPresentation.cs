using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

public sealed record EpisodeCaptionPresentation(string Title, string SpokenTitle, string Metadata,
    string Overview, bool ShowTranslation, bool ShowUnreadable)
{
    public int EpisodeCount { get; init; } = 1;
}

public readonly record struct EpisodeCardPresentationState(
    bool ShowWatchedIndicator,
    bool ShowProgress,
    double ProgressRatio,
    string WatchedActionLabel);

/// <summary>Derives the current WebUI episode-card state from user progress.</summary>
public static class EpisodeCardPresentation
{
    public static EpisodeCaptionPresentation Caption(Episode episode, string? formattedAirDate, bool hideOverview,
        string? episodeLabels = null, string? airDateLabel = null, Episode? playbackEpisode = null)
    {
        var files = (playbackEpisode ?? episode).Files;
        var overview = hideOverview ? "" : episode.Overview?.Trim() ?? "";
        var title = EpisodeLabels.OwnTitle(episode.EpisodeNumber, episode.Title);
        var end = EpisodeRange.End(episode);
        var code = end.HasValue ? EpisodeRange.Code(episode) : $"S{episode.SeasonNumber:D2}E{episode.EpisodeNumber:D2}";
        var season = episode.SeasonNumber == 0 ? "Specials" : $"Season {episode.SeasonNumber}";
        var spoken = $"{season}, Episode {episode.EpisodeNumber}";
        var runtime = episode.Runtime <= 0 ? "" : episode.Runtime >= 60
            ? $"{episode.Runtime / 60}h {episode.Runtime % 60}m" : $"{episode.Runtime}m";
        var dateMode = EpisodeLabels.UsesAirDate(episodeLabels);
        var heading = title is null ? airDateLabel ?? code : dateMode ? title : $"{code} · {title}";
        // An untitled episode of a date-labeled series is headed by its date: the line below does not repeat it.
        var date = title is null && airDateLabel != null ? "" : airDateLabel ?? formattedAirDate ?? "";
        var spokenTitle = dateMode ? heading : end is { } last ? EpisodeRange.SpokenTitle(episode, last, title)
            : title is null ? spoken : $"{spoken}, {title}";
        return new(heading, spokenTitle,
            string.Join("\u00a0\u00a0·\u00a0\u00a0", new[] { date, runtime }.Where(value => value.Length > 0)),
            overview, overview.Length > 0 && MachineTranslationPresentation.HasField(episode.MachineTranslatedFields),
            files is { Count: > 0 } && files.All(file => file.Unreadable == true))
        {
            EpisodeCount = EpisodeRange.Count(episode),
        };
    }

    public static EpisodeCardPresentationState Create(
        bool watched,
        double positionSeconds,
        double durationSeconds)
    {
        var showProgress = !watched && positionSeconds > 0 && durationSeconds > 0;
        return new EpisodeCardPresentationState(
            ShowWatchedIndicator: watched,
            ShowProgress: showProgress,
            ProgressRatio: showProgress
                ? Math.Clamp(positionSeconds / durationSeconds, 0, 1)
                : 0,
            WatchedActionLabel: watched
                ? "Mark Episode Unwatched"
                : "Mark Episode Watched");
    }
}
