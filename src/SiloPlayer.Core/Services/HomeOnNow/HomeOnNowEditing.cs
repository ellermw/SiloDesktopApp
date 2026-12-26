namespace SiloPlayer.Core.Services.HomeOnNow;

/// <summary>
/// One On Now row as the Home rows editor holds it. The rows are not sections: they are read and written through their
/// own route and listed among the sections, each right after the section it stands after.
/// </summary>
public sealed record HomeOnNowEditRow(
    string? Id, string Key, string Title, HomeOnNowSource Source, int ItemLimit, string? After,
    bool Own, bool Shown, bool Available)
{
    /// <summary>The section type the editor lists the rows under; the server never sends it.</summary>
    public const string Kind = "tv_on_now";
    private const string Prefix = "on-now:";

    /// <summary>The editor's id for the row, apart from every section id.</summary>
    public string EditorId => Prefix + Key;

    public static bool IsEditorId(string id) => id.StartsWith(Prefix, StringComparison.Ordinal);

    public static HomeOnNowEditRow From(HomeOnNowRowInfo row) => new(row.Id, row.Id, row.Title,
        HomeOnNowSource.From(row.Source, row.CollectionId, row.Group), row.ItemLimit, row.After, row.Own, !row.Hidden, row.Available);

    /// <summary>A row just added: the profile's own, at the bottom of the page, without an id yet.</summary>
    public static HomeOnNowEditRow New(string title, HomeOnNowSource source, int itemLimit, string? lastSectionId) => new(
        null, "new-" + Guid.NewGuid().ToString("N"), title.Trim(), source, Math.Clamp(itemLimit, 1, HomeOnNowSource.MostShown),
        lastSectionId, Own: true, Shown: true, Available: true);

    /// <summary>A profile's write: its own rows whole, and where it put the administrator's and whether it hid them.</summary>
    public Dictionary<string, object?> ToWrite()
    {
        if (!Own) return new() { ["id"] = Id, ["own"] = false, ["after"] = After, ["hidden"] = !Shown };
        var write = new Dictionary<string, object?>();
        if (Id != null) write["id"] = Id;
        write["own"] = true;
        write["title"] = Title;
        write["source"] = Source.Kind;
        if (Source.CollectionId != null) write["collection_id"] = Source.CollectionId;
        if (Source.Group != null) write["group"] = Source.Group;
        write["item_limit"] = Math.Clamp(ItemLimit, 1, HomeOnNowSource.MostShown);
        write["after"] = After;
        write["hidden"] = !Shown;
        return write;
    }
}

public static class HomeOnNowEditing
{
    /// <summary>The target's index after removing the dragged row, not its original index.</summary>
    public static int BeforeIndex(IEnumerable<string> order, string source, string target)
    {
        var remaining = order.ToList();
        return remaining.Remove(source) ? remaining.IndexOf(target) : -1;
    }

    /// <summary>
    /// The rows as the list now orders them: in that order, each after the nearest section above it (the top when none
    /// is). Null when that changes nothing.
    /// </summary>
    public static List<HomeOnNowEditRow>? Place(IEnumerable<string> orderedIds, IReadOnlyList<HomeOnNowEditRow> rows)
    {
        var byId = rows.ToDictionary(row => row.EditorId, StringComparer.Ordinal);
        var placed = new List<HomeOnNowEditRow>();
        string? section = null;
        foreach (var id in orderedIds)
        {
            if (!byId.Remove(id, out var row))
            {
                if (!HomeOnNowEditRow.IsEditorId(id)) section = id;
                continue;
            }
            placed.Add(row.After == section ? row : row with { After = section });
        }
        // A row the order left out keeps its place at the end.
        placed.AddRange(rows.Where(row => byId.ContainsKey(row.EditorId)));
        return Places(placed) == Places(rows) ? null : placed;
    }

    // Each section's rows in their order: rows after different sections stand in the sections' order whatever their own.
    private static string Places(IEnumerable<HomeOnNowEditRow> rows) => string.Join(";", rows
        .GroupBy(row => row.After ?? "", StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
        .Select(group => group.Key + "=" + string.Join(",", group.Select(row => row.Key))));

    /// <summary>The profile's own row is deleted; the administrator's is hidden.</summary>
    public static List<HomeOnNowEditRow> Remove(IEnumerable<HomeOnNowEditRow> rows, string editorId) => rows
        .Where(row => row.EditorId != editorId || !row.Own)
        .Select(row => row.EditorId == editorId ? row with { Shown = false } : row).ToList();
}
