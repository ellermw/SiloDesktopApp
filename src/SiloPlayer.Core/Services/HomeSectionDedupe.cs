using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Core.Services;

public static class HomeSectionDedupe
{
    public static Dictionary<string, HomeSectionWithItems> Project(
        IReadOnlyList<HomeSection> layout,
        IReadOnlyDictionary<string, HomeSectionWithItems> raw,
        IReadOnlySet<string> avoidTypes)
    {
        var result = new Dictionary<string, HomeSectionWithItems>(raw);
        if (avoidTypes.Count == 0) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // Most rows lose nothing. Track only the positions that must be
        // removed, then copy those rows once. A segment competes with earlier
        // segments, never with another card in that same segment.
        var dropped = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        void Visit(string rowId, HomeSectionWithItems section, int start, int end)
        {
            if (avoidTypes.Contains(section.SectionType) && seen.Count != 0)
            {
                for (var i = start; i < end; i++)
                {
                    if (!seen.Contains(section.Items[i].ContentId)) continue;
                    if (!dropped.TryGetValue(rowId, out var indices))
                        dropped[rowId] = indices = [];
                    indices.Add(i);
                }
            }
            for (var i = start; i < end; i++)
                if (section.Items[i].ContentId is { Length: > 0 } id) seen.Add(id);
        }
        var visited = new HashSet<string>(StringComparer.Ordinal);
        List<(string Id, HomeSectionWithItems Row, int Prefix)>? tails = null;
        foreach (var entry in layout)
        {
            if (!raw.TryGetValue(entry.Id, out var section) || !visited.Add(entry.Id)) continue;
            var prefix = Math.Clamp(section.ShownCount ?? section.Items.Count, 0, section.Items.Count);
            Visit(entry.Id, section, 0, prefix);
            if (prefix < section.Items.Count) (tails ??= []).Add((entry.Id, section, prefix));
        }
        // Every initial prefix has priority over later cards. Completed rows
        // then contribute their tails in completion order, including on refresh.
        if (tails != null)
            foreach (var tail in tails.OrderBy(t => t.Row.CompletedOrder))
                Visit(tail.Id, tail.Row, tail.Prefix, tail.Row.Items.Count);
        foreach (var (id, indices) in dropped)
        {
            var section = raw[id];
            var kept = new List<MediaItem>(section.Items.Count - indices.Count);
            var next = 0;
            for (var i = 0; i < section.Items.Count; i++)
            {
                if (next < indices.Count && indices[next] == i) next++;
                else kept.Add(section.Items[i]);
            }
            var visible = Snapshot(section, kept);
            if (section.ShownCount is int prefix)
                visible.ShownCount = Math.Clamp(prefix, 0, section.Items.Count) - indices.Count(index => index < prefix);
            visible.TotalCount = Math.Max(kept.Count, section.TotalCount - indices.Count);
            result[id] = visible;
        }
        return result;
    }

    public static HashSet<string> AvoidTypes(RecipeCatalogResponse catalog) => catalog.Categories.Values
        .SelectMany(recipes => recipes).Where(recipe => recipe.AvoidDuplicates)
        .Select(recipe => recipe.Type).ToHashSet(StringComparer.Ordinal);

    // Mounted rows own their collections. Reconciliation must never mutate the
    // retained raw response, including when it initially had nothing to drop.
    public static HomeSectionWithItems Snapshot(HomeSectionWithItems source) => Snapshot(source, source.Items);

    private static HomeSectionWithItems Snapshot(HomeSectionWithItems source, IEnumerable<MediaItem> items) => new()
    {
        Id = source.Id, SectionType = source.SectionType, Title = source.Title,
        LibraryId = source.LibraryId,
        TitleKey = source.TitleKey, TitleArgs = Localization.SectionTitles.CopyArguments(source.TitleArgs), KeyedTitle = source.KeyedTitle,
        Featured = source.Featured, ItemLimit = source.ItemLimit, TotalCount = source.TotalCount,
        IsCustom = source.IsCustom, Customized = source.Customized,
        LoadFailed = source.LoadFailed, LoadCompleted = source.LoadCompleted,
        HasMore = source.HasMore, ShownCount = source.ShownCount, CompletedOrder = source.CompletedOrder,
        HasReadWhole = source.HasReadWhole,
        ReadLanguageGeneration = source.ReadLanguageGeneration,
        Items = new(items),
        Collections = [.. source.Collections],
    };
}
