using System.Text.Json;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Services;

/// <summary>Profile Home row copy and preset inference from the current WebUI contract.</summary>
public static class HomeRecipePresentation
{
    public static GalleryPreset? FindMatchingPreset(RecipeDefinition definition, Dictionary<string, object>? config)
        => definition.Presets.Where(preset => preset.DefaultParams.All(pair => config != null && config.TryGetValue(pair.Key, out var value)
            && HomeSectionWritePolicy.EqualConfig(new() { [pair.Key] = value }, new() { [pair.Key] = pair.Value })))
            .OrderByDescending(preset => preset.DefaultParams.Count).FirstOrDefault();

    /// <summary>"12 titles", in the interface language.</summary>
    public static string TitleCount(int count) => AdminHomeSectionsDescription.TitleCount(count);

    /// <summary>Personalized rows as a profile reads them about itself (web/src/lib/homeRows/describe.ts PROFILE_SENTENCES).</summary>
    private static readonly Dictionary<string, string> ProfileSentences = new(StringComparer.Ordinal)
    {
        ["continue_watching"] = "ownCwWatching", ["next_up"] = "ownNextUp", ["next_in_series"] = "ownNextInSeries", ["watchlist"] = "ownWatchlist",
        ["favorites"] = "ownFavorites", ["requested_by_you"] = "ownRequestedByYou", ["returning_shows"] = "ownReturningShows",
        ["recommended_for_you"] = "ownRecommended", ["because_you_watched"] = "ownBecauseYouWatched", ["taste_match"] = "ownTasteMatch"
    };

    /// <summary>The line under a row in Settings > Home Screen: the renamed-from note, the profile's own sentence, else the sentence every surface shares.</summary>
    public static string Describe(SettingsSectionEntry row, bool onLibrary = false)
    {
        if (!string.IsNullOrEmpty(row.DefaultTitle) && row.Title != row.DefaultTitle)
            return AdminHomeSectionsText.T("web.home.rows.describe.renamedFrom", new { name = row.DisplayDefaultTitle });
        var config = JsonSerializer.SerializeToElement(row.Config ?? []);
        if (ProfileSentences.TryGetValue(row.SectionType, out var own))
        {
            if (row.SectionType == "continue_watching" && config.TryGetProperty("continue_type", out var type) && type.ValueKind == JsonValueKind.String)
                own = type.GetString() switch { "listening" => "ownCwListening", "reading" => "ownCwReading", _ => own };
            return AdminHomeSectionsText.T("web.home.rows.describe." + own);
        }
        if (HomeRowCollections.Holds(row.SectionType)) return HomeRowCollections.Describe(row.Config);
        var shared = AdminHomeSectionsDescription.Describe(new AdminHomeSection { SectionType = row.SectionType, Config = config }, !onLibrary);
        return string.Concat(shared.Select(part => part.Text));
    }
}
