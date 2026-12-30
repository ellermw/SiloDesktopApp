using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

/// <summary>
/// How viewers identify a season (official <c>lib/seasonLabels</c>, #6350): by its number. A season's stored
/// title is editable metadata and is not shown; only the episode-order arranger still names seasons by title.
/// </summary>
public static class SeasonLabels
{
    /// <summary>How many seasons a show has as viewers count them (official #7199): Specials is not one.</summary>
    public static int RegularCount(IEnumerable<Season> seasons) => seasons.Count(season => season.SeasonNumber > 0 && !season.IsSpecials);

    public static string DisplayName(long seasonNumber) => seasonNumber == 0
        ? AppStrings.Get("web.detail.seasons.specials", fallback: "Specials")
        : AppStrings.Get("web.detail.seasons.numbered",
            new Dictionary<string, object?> { ["season"] = seasonNumber.ToString(AppStrings.FormatCulture) },
            fallback: "Season " + seasonNumber.ToString(AppStrings.FormatCulture));
}
