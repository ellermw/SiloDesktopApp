using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

public sealed record EpisodeOrderPreviewSeason(long Number, string Title, string Overview, string? PosterUrl,
    IReadOnlyList<CustomSeasonEpisode> Episodes)
{
    public int Linked => Episodes.Count(episode => !string.IsNullOrEmpty(episode.File));
}

public sealed record EpisodeOrderPreviewRow(CustomSeasonEpisode Episode, long Season, long Number);

public sealed class EpisodeOrderPreview
{
    public EpisodeOrderPreview(AdminCustomSeasons data, bool absolute, string structure, string files)
    {
        var seasons = data.Seasons.OrderBy(season => season.Number == 0 ? long.MaxValue : season.Number)
            .Select(s => new EpisodeOrderPreviewSeason(s.Number, s.ProviderTitle, s.ProviderOverview,
                s.ProviderPosterUrl, s.Episodes)).ToArray();
        var regular = seasons.Where(s => s.Number != 0).ToArray();
        Specials = seasons.FirstOrDefault(s => s.Number == 0);
        Regular = absolute
            ? [new(1, "", "", regular.FirstOrDefault()?.PosterUrl, regular.SelectMany(s => s.Episodes).ToArray())]
            : regular;
        Seasons = Specials is { } specials ? [.. Regular, specials] : Regular;
        Absolute = absolute;
        HasProvider = data.StructureProvider.Length > 0;
        Provider = HasProvider ? EpisodeOrderText.AsProvider(data.StructureProvider) : structure;
        FellBack = HasProvider && Provider != structure;
        Missing = Math.Max(0, data.FileCount - data.MatchedFiles);
        Unmatched = data.UnmatchedFiles.Take(50).ToArray();
        Mismatched = EpisodeOrderText.TitleMismatches(EpisodeOrderText.FitOf(data, files, structure));
        var betterTitles = Mismatched > 0 ? EpisodeOrderText.BestTitledFiles(data, files, structure) : null;
        TitleSuggestion = betterTitles == files ? null : betterTitles;
        var betterPlacement = EpisodeOrderText.SuggestedFiles(data, files, structure);
        PlacementSuggestion = betterPlacement == TitleSuggestion ? null : betterPlacement;
    }

    public bool Absolute { get; }
    public bool HasProvider { get; }
    public bool FellBack { get; }
    public string Provider { get; }
    public long Missing { get; }
    public long Mismatched { get; }
    public string? TitleSuggestion { get; }
    public string? PlacementSuggestion { get; }
    public IReadOnlyList<string> Unmatched { get; }
    public IReadOnlyList<EpisodeOrderPreviewSeason> Seasons { get; }
    public IReadOnlyList<EpisodeOrderPreviewSeason> Regular { get; }
    public EpisodeOrderPreviewSeason? Specials { get; }
    public int RegularCount => Regular.Sum(season => season.Episodes.Count);
    public int RegularLinked => Regular.Sum(season => season.Linked);

    public EpisodeOrderPreviewSeason? SelectSeason(long? number) =>
        Seasons.FirstOrDefault(s => s.Number == number) ?? Seasons.FirstOrDefault(s => s.Linked > 0) ?? Seasons.FirstOrDefault();

    public EpisodeOrderPreviewRow Row(EpisodeOrderPreviewSeason season, int index)
    {
        var episode = season.Episodes[index];
        var number = Absolute && season.Number != 0 || episode.ProviderEpisode == 0 ? index + 1 : episode.ProviderEpisode;
        return new(episode, season.Number, number);
    }
}
