using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

/// <summary>What the season panel plays: the first playable episode, the first unwatched playable one, and Shuffle.</summary>
public sealed record SeasonPlaybackTargets(string? First, string? FirstUnwatched, bool CanShuffle);

/// <summary>
/// Which episodes play. A list read under a library can hold only that library's files, while playback uses every
/// version, so a second list read without the library (the inventory) decides (WebUI <c>useEpisodePlaybackList</c>).
/// </summary>
public static class EpisodePlaybackInventory
{
    public static bool IsPlayable(Episode row) => row.Files?.Any(file => file.Unreadable != true) == true;

    /// <summary>The row playback uses: the inventory's when it names the episode, otherwise the list's own.</summary>
    public static Episode RowFor(Episode row, IReadOnlyDictionary<string, Episode>? inventory)
        => inventory?.GetValueOrDefault(row.ContentId) ?? row;

    /// <summary>
    /// Brings a kept inventory up to date with a newer library list, until the inventory itself is read again. The newer
    /// list decides about its own library's files: one it reports unreadable, new or gone is exactly that. Files the
    /// earlier library list never named belong to other libraries, and what is known about them stands.
    /// </summary>
    public static Dictionary<string, Episode>? Reconcile(IReadOnlyDictionary<string, Episode>? inventory,
        IReadOnlyList<Episode> earlier, IReadOnlyList<Episode> newer)
    {
        if (inventory == null) return null;
        var own = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var row in earlier) own.TryAdd(row.ContentId, (row.Files ?? []).Select(file => file.FileId).ToHashSet());
        var result = new Dictionary<string, Episode>(inventory, StringComparer.Ordinal);
        foreach (var row in newer)
        {
            if (!inventory.TryGetValue(row.ContentId, out var known)) continue;
            var files = row.Files ?? [];
            var settled = own.GetValueOrDefault(row.ContentId) ?? [];
            settled.UnionWith(files.Select(file => file.FileId));
            result[row.ContentId] = new Episode
            {
                ContentId = row.ContentId,
                Files = [.. files, .. (known.Files ?? []).Where(file => !settled.Contains(file.FileId))],
            };
        }
        return result;
    }

    /// <summary>
    /// The season panel's targets (WebUI <c>SeasonDetails</c>). While the inventory is <paramref name="pending"/>, which
    /// includes a failed read, the library list cannot name the first playable episode, so there is no target; Shuffle
    /// then goes by the number of episodes. Null when nothing carries file information: an older server decides itself.
    /// </summary>
    public static SeasonPlaybackTargets? Targets(IReadOnlyList<Episode> rows, IReadOnlyDictionary<string, Episode>? inventory, bool pending)
    {
        if (!rows.Any(row => row.Files is { Count: > 0 } || RowFor(row, inventory).Files is { Count: > 0 })) return null;
        var playable = rows.Where(row => IsPlayable(RowFor(row, inventory))).ToArray();
        return pending
            ? new(null, null, playable.Length > 1 || rows.Count > 1)
            : new(playable.FirstOrDefault()?.ContentId,
                (playable.FirstOrDefault(row => row.UserData?.Played != true) ?? playable.FirstOrDefault())?.ContentId,
                playable.Length > 1);
    }
}
