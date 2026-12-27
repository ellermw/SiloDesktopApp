using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Core.Services;

/// <summary>One refine round: its cards are frozen when it opens, so a pick never moves another button.</summary>
public sealed record TasteSeedRound(IReadOnlyList<string> Ids, IReadOnlyList<string> Genres);

/// <summary>
/// How the picker mixes titles by taste, ported from the WebUI's <c>pages/tasteSeedRound.ts</c> (official #6451):
/// a cosine-style genre score with an era and type tie break, two matches then one discovery, no third title of the
/// same genre in a row, and anime rationed to one in ten unless an anime is picked.
/// </summary>
public static class TasteSeedRanking
{
    public const int RoundSize = 12;
    public const int MaxRounds = 3;
    private const int DiscoveryInterval = 10;

    public static bool IsAnime(MediaItem item)
    {
        var japanese = string.Equals(item.OriginalLanguage, "ja", StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.OriginalLanguage, "jpn", StringComparison.OrdinalIgnoreCase);
        return item.Genres.Any(genre => string.Equals(genre.Trim(), "anime", StringComparison.OrdinalIgnoreCase)
            || japanese && string.Equals(genre.Trim(), "animation", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Sets excess anime aside before the ranking window is taken, so it cannot fill the window.</summary>
    public static List<MediaItem> Pool(IReadOnlyList<MediaItem> candidates, IReadOnlyList<MediaItem> picks, int size)
    {
        // Even after a pick, leave room for alternatives in the ranking window.
        var limit = picks.Any(IsAnime) ? size : Math.Max(1, size / DiscoveryInterval);
        var anime = 0;
        return candidates.Where(item => !IsAnime(item) || ++anime <= limit).ToList();
    }

    /// <summary>The next titles of the browse grid, mixed by the picks made so far.</summary>
    public static List<MediaItem> BrowseBatch(IReadOnlyList<MediaItem> candidates, IReadOnlyList<MediaItem> picks, int size)
        => Mix(candidates, picks, size, null).Batch;

    /// <summary>A refine round of twelve.</summary>
    public static TasteSeedRound Round(IReadOnlyList<MediaItem> candidates, IReadOnlyList<MediaItem> picks,
        IReadOnlyList<TasteSeedRound> previous)
    {
        var (batch, focus) = Mix(candidates, picks, RoundSize, previous);
        return new(batch.Select(item => item.ContentId).ToList(),
            focus.Where(genre => batch.Any(item => item.Genres.Contains(genre))).ToList());
    }

    private static (List<KeyValuePair<string, double>> Genres, List<(MediaItem Item, double Score, int Tie)> Ranked)
        Rank(IReadOnlyList<MediaItem> candidates, IReadOnlyList<MediaItem> picks)
    {
        // Kept in the order the genres were first met, which decides equal weights.
        var order = new List<string>();
        var weights = new Dictionary<string, double>(StringComparer.Ordinal);
        var eras = new HashSet<int>();
        var types = new HashSet<string>(StringComparer.Ordinal);
        // Sum cosine similarities: each pick is a unit vector, and each candidate is normalized too.
        foreach (var item in picks)
        {
            var tags = item.Genres.Distinct(StringComparer.Ordinal).ToList();
            foreach (var genre in tags)
            {
                if (!weights.ContainsKey(genre)) order.Add(genre);
                weights[genre] = weights.GetValueOrDefault(genre) + 1 / Math.Sqrt(tags.Count);
            }
            if (item.Year != 0) eras.Add(item.Year / 10);
            types.Add(item.Type);
        }
        var likesAnime = picks.Any(IsAnime);
        var ranked = candidates
            .Where(item => item.UserState?.NotInterested != true && (likesAnime || !IsAnime(item)))
            .Select(item =>
            {
                var tags = item.Genres.Distinct(StringComparer.Ordinal).ToList();
                var overlap = 0d;
                foreach (var genre in tags) overlap += weights.GetValueOrDefault(genre);
                var score = overlap / Math.Sqrt(tags.Count == 0 ? 1 : tags.Count);
                var tie = (eras.Contains(item.Year / 10) ? 1 : 0) + (types.Contains(item.Type) ? 1 : 0);
                return (Item: item, Score: score, Tie: tie);
            })
            .OrderByDescending(entry => entry.Score)
            .ThenByDescending(entry => entry.Tie)
            .ToList();
        return (order.Select(genre => KeyValuePair.Create(genre, weights[genre])).ToList(), ranked);
    }

    private static string? Group(MediaItem? item)
        => item == null ? null : IsAnime(item) ? "Anime" : item.Genres.FirstOrDefault();

    // Give a different interest the lead on each step. Prefer genres that have had less exposure,
    // using the current picks to break ties.
    private static List<string> RoundGenres(List<KeyValuePair<string, double>> weights, List<MediaItem> matches,
        IReadOnlyList<TasteSeedRound> previous)
    {
        var available = matches.SelectMany(item => item.Genres).ToHashSet(StringComparer.Ordinal);
        var leads = previous.Select(round => round.Genres.FirstOrDefault()).ToHashSet(StringComparer.Ordinal);
        var appearances = previous.SelectMany(round => round.Genres).ToList();
        return weights.Where(entry => available.Contains(entry.Key))
            .OrderBy(entry => leads.Contains(entry.Key) ? 1 : 0)
            .ThenBy(entry => appearances.Count(genre => genre == entry.Key))
            .ThenByDescending(entry => entry.Value)
            .Take(3)
            .Select(entry => entry.Key)
            .ToList();
    }

    // Alternate matches with discovery. Prefer a different primary genre after two in a row,
    // even when the same genre leads both lists.
    private static (List<MediaItem> Batch, List<string> Focus) Mix(IReadOnlyList<MediaItem> candidates,
        IReadOnlyList<MediaItem> picks, int size, IReadOnlyList<TasteSeedRound>? previousRounds)
    {
        var round = previousRounds != null;
        var eligible = Pool(candidates, picks, size);
        var pool = round ? eligible : eligible.Take(2 * size).ToList();
        var (genres, ranked) = Rank(pool, picks);
        var picked = picks.Select(item => item.ContentId).ToHashSet(StringComparer.Ordinal);
        var matches = ranked.Where(entry => (entry.Score != 0 || entry.Tie != 0) && !picked.Contains(entry.Item.ContentId))
            .Select(entry => entry.Item).ToList();
        var focus = previousRounds != null ? RoundGenres(genres, matches, previousRounds) : [];
        var liked = genres.Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        var discovery = round ? pool.Where(item => !item.Genres.Any(liked.Contains)).ToList() : pool;
        var batch = new List<MediaItem>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        bool Unused(MediaItem item) => !used.Contains(item.ContentId);
        var lastAnime = -DiscoveryInterval;
        var likesAnime = picks.Any(IsAnime);
        for (var i = 0; i < Math.Min(size, pool.Count); i++)
        {
            var previous = Group(batch.Count > 0 ? batch[^1] : null);
            var repeated = previous == Group(batch.Count > 1 ? batch[^2] : null) ? previous : null;
            bool Spaced(MediaItem item) => Unused(item)
                && (string.IsNullOrEmpty(repeated) || Group(item) != repeated)
                && (likesAnime || i - lastAnime >= DiscoveryInterval || !IsAnime(item));
            var personalize = round || picks.Count >= 3 ? i % 3 != 2 : picks.Count == 2 ? i % 2 == 0 : i % 3 == 0;
            var preferred = personalize ? matches : discovery;
            // Each trio starts with a featured genre, then a strong match across all picks,
            // then a discovery from a different genre.
            MediaItem? target = null;
            if (focus.Count > 0 && i % 3 == 0)
            {
                var genre = focus[i / 3 % focus.Count];
                target = matches.FirstOrDefault(item => Spaced(item) && item.Genres.Contains(genre));
            }
            else if (round && !personalize)
            {
                target = discovery.FirstOrDefault(item => Spaced(item) && !batch.Any(other => Group(other) == Group(item)));
            }
            var next = target
                ?? preferred.FirstOrDefault(Spaced)
                ?? pool.FirstOrDefault(Spaced)
                ?? preferred.FirstOrDefault(Unused)
                ?? pool.FirstOrDefault(Unused);
            if (next == null) break;
            batch.Add(next);
            used.Add(next.ContentId);
            if (IsAnime(next)) lastAnime = i;
        }
        // Small and specialized libraries can still offer every title.
        if (batch.Count < size)
        {
            foreach (var item in candidates)
            {
                if (!Unused(item)) continue;
                batch.Add(item);
                used.Add(item.ContentId);
                if (batch.Count == size) break;
            }
        }
        return (batch, focus);
    }
}
