using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

public static class EpisodeRange
{
    public static long? End(Episode episode) => End(episode.EpisodeNumber, episode.EpisodeNumberEnd);

    public static long? End(long start, long? end) => end > start ? end : null;

    public static int Count(Episode episode) => 1 + (episode.SpannedEpisodes?.Count ?? 0);

    public static string Number(Episode episode) => Number(episode.EpisodeNumber, episode.EpisodeNumberEnd);

    public static string Number(long start, long? end) => End(start, end) is { } last
        ? AppStrings.Get("web.detail.episodes.numberRange", new Dictionary<string, object?>
        {
            ["start"] = start.ToString(CultureInfo.InvariantCulture),
            ["end"] = last.ToString(CultureInfo.InvariantCulture),
        }, $"{start}–{last}")
        : start.ToString(CultureInfo.InvariantCulture);

    public static string Code(Episode episode) => End(episode) is { } end
        ? AppStrings.Get("web.detail.episodeRangeCode", new Dictionary<string, object?>
        {
            ["season"] = episode.SeasonNumber.ToString("D2", CultureInfo.InvariantCulture),
            ["start"] = episode.EpisodeNumber.ToString("D2", CultureInfo.InvariantCulture),
            ["end"] = end.ToString("D2", CultureInfo.InvariantCulture),
        }, $"S{episode.SeasonNumber:D2}E{episode.EpisodeNumber:D2}–E{end:D2}")
        : EpisodeLabels.Code(episode.SeasonNumber, episode.EpisodeNumber);

    public static string Badge(int count) => AppStrings.Get("web.detail.episodes.rangeBadge",
        new Dictionary<string, object?> { ["count"] = count, ["count_text"] = count }, $"{count} episodes");

    public static string SpokenTitle(Episode episode, long end, string? title)
    {
        var label = $"Season {episode.SeasonNumber}, Episodes {episode.EpisodeNumber} to {end}";
        var arguments = new Dictionary<string, object?>
        {
            ["season"] = episode.SeasonNumber, ["start"] = episode.EpisodeNumber, ["end"] = end,
        };
        if (string.IsNullOrEmpty(title))
            return AppStrings.Get("web.detail.episodes.spokenRange", arguments, label);

        arguments["title"] = title;
        return AppStrings.Get("web.detail.episodes.spokenRangeTitled", arguments, $"{label}, {title}");
    }

    public static int IndexOfRow(IReadOnlyList<Episode> rows, string? contentId,
        int? season = null, int? episode = null)
    {
        if (!string.IsNullOrWhiteSpace(contentId))
        {
            for (var index = 0; index < rows.Count; index++)
                if (rows[index].ContentId == contentId)
                    return index;

            for (var index = 0; index < rows.Count; index++)
                if (rows[index].SpannedEpisodes?.Any(part => part.ContentId == contentId) == true)
                    return index;
        }

        if (season.HasValue && episode.HasValue)
        {
            for (var index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                if (row.SeasonNumber == season && row.EpisodeNumber <= episode.Value &&
                    episode.Value <= (End(row) ?? row.EpisodeNumber))
                    return index;
            }
        }

        return -1;
    }

    public static bool PartsDiffer(Episode episode) =>
        episode.SpannedEpisodes?.Any(part =>
            (part.Overview?.Trim() ?? "") != (episode.Overview?.Trim() ?? "")) == true;
}
