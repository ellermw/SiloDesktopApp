using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

public enum SeriesEpisodeKind { Playable, Upcoming, Missing, MissingStack }

public sealed record SeriesEpisodeCard(Episode Episode, SeriesEpisodeKind Kind = SeriesEpisodeKind.Playable,
    IReadOnlyList<Episode>? Run = null)
{
    public Episode? EarliestAiring { get; init; }
    public Episode? LatestAiring { get; init; }
    public string Key => Kind == SeriesEpisodeKind.MissingStack ? $"stack:{Episode.ContentId}" : Episode.ContentId;
    public Episode Last => Kind == SeriesEpisodeKind.MissingStack && Run is { Count: > 0 } ? Run[^1] : Episode;
}

public sealed record SeriesEpisodeMatch(Episode Row, string ContentId, long Number, string Title);

public enum SeasonRequestOffer { None, Request, Requested, Follow, Unfollow }

public sealed class SeriesEpisodeRail
{
    private readonly Dictionary<string, int> _episodeIndices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _cardIndices = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unavailableIds = new(StringComparer.Ordinal);
    private readonly bool[] _watchedRanges;

    public static SeriesEpisodeRail Empty { get; } = new([], [], []);

    public SeriesEpisodeRail(IReadOnlyList<Episode> episodes, IReadOnlyList<Episode> unavailable,
        IReadOnlyList<SeriesEpisodeCard> cards)
    {
        Episodes = episodes;
        Cards = cards;
        _watchedRanges = new bool[SeriesEpisodeNavigation.PageCount(cards.Count)];
        Array.Fill(_watchedRanges, true);

        for (var index = 0; index < episodes.Count; index++)
        {
            var row = episodes[index];
            if (!string.IsNullOrWhiteSpace(row.ContentId)) _episodeIndices.TryAdd(row.ContentId, index);
            if (PendingTranslationLanguage == null && !string.IsNullOrWhiteSpace(row.PendingTranslationLanguage))
                PendingTranslationLanguage = row.PendingTranslationLanguage;
        }
        for (var index = 0; index < episodes.Count; index++)
            foreach (var part in episodes[index].SpannedEpisodes ?? [])
                if (!string.IsNullOrWhiteSpace(part.ContentId)) _episodeIndices.TryAdd(part.ContentId, index);

        foreach (var row in unavailable) _unavailableIds.Add(row.ContentId);
        for (var index = 0; index < cards.Count; index++)
        {
            var card = cards[index];
            if (!string.IsNullOrWhiteSpace(card.Key)) _cardIndices.TryAdd(card.Key, index);
            if (card.Kind == SeriesEpisodeKind.Playable)
                foreach (var part in card.Episode.SpannedEpisodes ?? [])
                    if (!string.IsNullOrWhiteSpace(part.ContentId)) _cardIndices.TryAdd(part.ContentId, index);
            if (card.Kind != SeriesEpisodeKind.Playable || card.Episode.UserData?.Played != true)
                _watchedRanges[index / SeriesEpisodeNavigation.PageSize] = false;
            HasMissingEpisodes |= card.Kind is SeriesEpisodeKind.Missing or SeriesEpisodeKind.MissingStack;
        }
    }

    public IReadOnlyList<Episode> Episodes { get; }
    public IReadOnlyList<SeriesEpisodeCard> Cards { get; }
    public bool HasMissingEpisodes { get; }
    public string? PendingTranslationLanguage { get; }

    public int EpisodeIndex(string? id) => id != null && _episodeIndices.TryGetValue(id, out var index) ? index : -1;
    public Episode? EpisodeById(string? id)
    {
        var index = EpisodeIndex(id);
        return index >= 0 ? Episodes[index] : null;
    }
    public int CardIndex(string? id) => id != null && _cardIndices.TryGetValue(id, out var index) ? index : -1;
    public int PageFor(string? id) => Math.Max(0, CardIndex(id)) / SeriesEpisodeNavigation.PageSize;
    public bool ContainsEpisode(string id) => _episodeIndices.ContainsKey(id) || _unavailableIds.Contains(id);
    public bool IsRangeWatched(int page) => _watchedRanges[page];
    public string? PlayTarget(string? seriesTarget, string? seasonTarget) => EpisodeIndex(seriesTarget) >= 0 ? seriesTarget
        : EpisodeIndex(seasonTarget) >= 0 ? seasonTarget : null;

    public SeriesEpisodeCard[] Slice(int page)
    {
        var start = page * SeriesEpisodeNavigation.PageSize;
        var slice = new SeriesEpisodeCard[Math.Min(Cards.Count - start, SeriesEpisodeNavigation.PageSize)];
        for (var index = 0; index < slice.Length; index++) slice[index] = Cards[start + index];
        return slice;
    }
}

public static partial class SeriesEpisodeNavigation
{
    public const int PageSize = 50;

    public static Season? SelectSeason(IReadOnlyList<Season> seasons, MediaItemDetail series, int? explicitNumber)
    {
        if (explicitNumber is int number) return seasons.FirstOrDefault(season => season.SeasonNumber == number);
        return seasons.FirstOrDefault(season => season.SeasonNumber == series.PlaySeasonNumber)
            ?? seasons.FirstOrDefault(season => !string.IsNullOrEmpty(series.PlayContentId) && season.PlayContentId == series.PlayContentId)
            ?? seasons.FirstOrDefault(season => season.UserData?.InProgressCount > 0)
            ?? seasons.FirstOrDefault(season => season.UserData is { WatchedCount: > 0, Played: false })
            ?? seasons.FirstOrDefault(season => season.SeasonNumber > 0 && !season.IsSpecials)
            ?? seasons.FirstOrDefault();
    }

    public static int PageCount(int cardCount) => (cardCount + PageSize - 1) / PageSize;

    [GeneratedRegex(@"^(?:s(\d+)\s*)?(?:e(?:p(?:isode)?)?\.?|#)?\s*(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EpisodeCode();

    public static IReadOnlyList<SeriesEpisodeMatch> Search(IReadOnlyList<Episode> episodes, string query,
        Func<string?, string?>? formatDate = null, CancellationToken cancellationToken = default)
    {
        var term = query.Trim();
        var code = EpisodeCode().Match(term);
        var hasSeason = long.TryParse(code.Groups[1].Value, out var season);
        var hasEpisode = long.TryParse(code.Groups[2].Value, out var episode);
        var searchText = !code.Success || term.All(char.IsAsciiDigit);
        var exact = new List<SeriesEpisodeMatch>();
        var matches = new List<SeriesEpisodeMatch>();
        foreach (var row in episodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (hasSeason && row.SeasonNumber != season) continue;
            var dateMatches = searchText && (row.AirDate?.Contains(term, StringComparison.OrdinalIgnoreCase) == true
                || formatDate?.Invoke(row.AirDate)?.Contains(term, StringComparison.CurrentCultureIgnoreCase) == true);
            Add(row.ContentId, row.EpisodeNumber, row.Title);
            foreach (var part in row.SpannedEpisodes ?? []) Add(part.ContentId, part.EpisodeNumber, part.Title);

            void Add(string id, long number, string? title)
            {
                var byNumber = hasEpisode && number == episode;
                if (byNumber || dateMatches || searchText && title?.Contains(term, StringComparison.CurrentCultureIgnoreCase) == true)
                    (byNumber ? exact : matches).Add(new(row, id, number, title ?? ""));
            }
        }
        exact.AddRange(matches);
        return exact;
    }

    public static DateOnly? AirDay(string? value)
        => value is { Length: >= 10 } && DateOnly.TryParseExact(value[..10], "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    public static IReadOnlyList<SeriesEpisodeCard> Merge(IReadOnlyList<Episode> playable, IReadOnlyList<Episode> unavailable,
        DateOnly today, IReadOnlySet<string>? unfolded = null)
    {
        var listedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in playable)
        {
            listedIds.Add(row.ContentId);
            foreach (var part in row.SpannedEpisodes ?? []) listedIds.Add(part.ContentId);
        }

        var cards = playable.Select(row => new SeriesEpisodeCard(row)).ToList();
        var missing = new List<Episode>();
        foreach (var episode in unavailable)
        {
            if (AirDay(episode.AirDate) is not { } air || !listedIds.Add(episode.ContentId)) continue;
            if (air >= today) cards.Add(new(episode, SeriesEpisodeKind.Upcoming));
            else missing.Add(episode);
        }

        var shown = cards.Select(card => card.Episode.EpisodeNumber).Distinct().Order().ToArray();
        var run = new List<Episode>();
        var shownIndex = 0;
        foreach (var episode in missing.OrderBy(row => row.EpisodeNumber))
        {
            if (run.Count > 0)
            {
                while (shownIndex < shown.Length && shown[shownIndex] <= run[^1].EpisodeNumber) shownIndex++;
                if (shownIndex < shown.Length && shown[shownIndex] < episode.EpisodeNumber) Flush();
            }
            run.Add(episode);
        }
        Flush();
        return cards.OrderBy(card => card.Episode.EpisodeNumber).ToArray();

        void Flush()
        {
            if (run.Count == 0) return;
            var members = run.Count > 3 ? run.ToArray() : null;
            if (members != null && unfolded?.Contains($"stack:{run[0].ContentId}") != true)
                cards.Add(new(run[0], SeriesEpisodeKind.MissingStack, members)
                {
                    EarliestAiring = members.MinBy(row => row.AirDate, StringComparer.Ordinal),
                    LatestAiring = members.MaxBy(row => row.AirDate, StringComparer.Ordinal),
                });
            else
                foreach (var row in run) cards.Add(new(row, SeriesEpisodeKind.Missing, members));
            run.Clear();
        }
    }

    public static IEnumerable<(string Url, bool Poster)> Artwork(Episode episode, string? seasonPoster,
        string? seriesPoster, bool hideStills)
    {
        if (!hideStills && episode.StillIsEpisodeStill != false && !string.IsNullOrWhiteSpace(episode.StillUrl))
            yield return (episode.StillUrl, false);
        if (!string.IsNullOrWhiteSpace(seasonPoster)) yield return (seasonPoster, true);
        if (!string.IsNullOrWhiteSpace(seriesPoster) && seriesPoster != seasonPoster) yield return (seriesPoster, true);
    }

    public static SeasonRequestOffer RequestOffer(CatalogSeasonRequestState? state, string seasonId, int seasonNumber,
        IReadOnlySet<string> refusedBodies)
    {
        if (state?.SeasonNumber != seasonNumber) return SeasonRequestOffer.None;
        if (state.State == "requested")
            return state.RequestedByViewer != false || state.TmdbId is not > 0 ? SeasonRequestOffer.Requested
                : state.Following ? SeasonRequestOffer.Unfollow : SeasonRequestOffer.Follow;
        if (state.State == "requestable" && state.Request.ValueKind == JsonValueKind.Object
            && state.Request.TryGetProperty("catalog_season_id", out var id) && id.ValueKind == JsonValueKind.String
            && id.GetString() == seasonId && !refusedBodies.Contains(RequestKey(seasonId, state.Request)))
            return SeasonRequestOffer.Request;
        return SeasonRequestOffer.None;
    }

    public static string RequestKey(string seasonId, JsonElement body)
        => $"{seasonId} {JsonSerializer.Serialize(body)}";

    public static bool IsRequestRefusal(int status) => status is >= 400 and < 500 and not (401 or 403 or 408 or 409 or 429);
}
