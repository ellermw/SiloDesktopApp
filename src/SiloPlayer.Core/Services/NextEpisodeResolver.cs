using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

public static class NextEpisodeResolver
{
    public static Episode? FindNextEpisode(
        IEnumerable<Episode> episodes,
        int currentSeason,
        int currentEpisode,
        string? currentContentId = null)
    {
        var ordered = episodes
            .Where(ep => ep.SeasonNumber >= 0 && ep.EpisodeNumber >= 0)
            .OrderBy(ep => ep.SeasonNumber)
            .ThenBy(ep => ep.EpisodeNumber)
            .ToList();

        var currentIndex = EpisodeRange.IndexOfRow(ordered, currentContentId, currentSeason, currentEpisode);

        if (currentIndex < 0 || currentIndex >= ordered.Count - 1)
            return null;

        return ordered[currentIndex + 1];
    }
}
