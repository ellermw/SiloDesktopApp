using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

public sealed record ArrangedSeason(
    string Id, string Title, string Overview, CustomSeasonPosterUploaded? Poster, IReadOnlyList<string> EpisodeKeys);

public static class ArrangeSeasons
{
    public const string Specials = "specials";

    public static string NewId() => $"season-{Guid.NewGuid():N}";

    public static string[] WithoutKeys(IEnumerable<string> keys, IReadOnlySet<string> removed)
        => keys.Where(key => !removed.Contains(key)).ToArray();

    public static (IReadOnlyList<ArrangedSeason> Seasons, IReadOnlyList<string> Specials) ArrangedOf(AdminCustomSeasons data)
    {
        var seasons = new List<ArrangedSeason>();
        string[] specials = [];
        foreach (var season in data.Seasons)
        {
            var keys = season.Episodes.Select(episode => episode.Key).ToArray();
            if (season.Number == 0) specials = keys;
            else seasons.Add(new(NewId(), season.Title, season.Overview,
                season.Poster is { } poster ? new(poster, season.PosterUrl) : null, keys));
        }
        return (seasons, specials);
    }

    public static string SeasonLabel(long number, string? title = null)
    {
        if (number == 0) return AppStrings.Get("web.detail.seasons.specials");
        var localizedNumber = number.ToString(AppStrings.FormatCulture);
        var plain = AppStrings.Get("web.detail.seasons.numbered", new Dictionary<string, object?> { ["season"] = localizedNumber });
        if (string.IsNullOrEmpty(title) || title == plain || title == "Season " + number.ToString(CultureInfo.InvariantCulture))
            return plain;
        return AppStrings.Get("web.item.arrangeSeasons.seasonTitled",
            new Dictionary<string, object?> { ["number"] = localizedNumber, ["title"] = title });
    }
}
