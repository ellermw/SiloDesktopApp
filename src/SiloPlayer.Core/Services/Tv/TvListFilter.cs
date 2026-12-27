using System.Text;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>
/// Which channels a list holds: a collection, the favorites, a group, the kind of program on now, a search, or
/// the channels in no collection (On Now's "Other channels"). They narrow one another. No member set is the
/// whole lineup. Two filters that read the same list have one <see cref="Key"/>.
/// </summary>
public sealed record TvListFilter
{
    /// <summary>The longest search the server takes.</summary>
    public const int SearchMaxLength = 200;

    public static readonly TvListFilter Everything = new();

    public string? CollectionId { get; init; }
    public bool FavoritesOnly { get; init; }
    /// <summary>A group by the name the server lists it under.</summary>
    public string? Group { get; init; }
    /// <summary>One of <see cref="LiveProgramText.Kinds"/>.</summary>
    public string? Kind { get; init; }
    public string? Search { get; init; }
    /// <summary>On Now only, and never with a collection.</summary>
    public bool Uncollected { get; init; }

    /// <summary>A search of no words is no search, as the server reads it.</summary>
    public bool HasSearch => !string.IsNullOrWhiteSpace(Search);

    /// <summary>The channels come and go with what is on, so the list is read again on a clock.</summary>
    public bool FollowsPrograms => HasSearch || Kind != null;

    public string Key => string.Join('\n', CollectionId, FavoritesOnly ? "1" : "", TvGroups.Key(Group ?? ""),
        TvGroups.Key(Search ?? "").ToLowerInvariant(), Kind, Uncollected ? "1" : "");

    internal void AddTo(List<string> query)
    {
        if (!string.IsNullOrEmpty(CollectionId)) query.Add("collection_id=" + Uri.EscapeDataString(CollectionId));
        if (FavoritesOnly) query.Add("favorites_only=true");
        if (!string.IsNullOrEmpty(Group)) query.Add("group=" + Uri.EscapeDataString(Group));
        if (!string.IsNullOrEmpty(Kind)) query.Add("program_kind=" + Uri.EscapeDataString(Kind));
        if (HasSearch) query.Add("q=" + Uri.EscapeDataString(CapSearch(Search!)));
        if (Uncollected) query.Add("uncollected=true");
    }

    /// <summary>The search as a box takes it, without cutting a character in two.</summary>
    public static string CapSearch(string text)
    {
        if (text.Length <= SearchMaxLength) return text;
        var end = SearchMaxLength;
        if (char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end];
    }
}

/// <summary>
/// Where a page opens in its list: at the start, at a place, around a channel, at a number, or where another page left off.
/// The server refuses two of them together, and this can only be one.
/// </summary>
public readonly record struct TvPageAt
{
    private readonly string? _name;
    private readonly string? _value;

    private TvPageAt(string name, string value) { _name = name; _value = value; }

    public static TvPageAt Start => default;
    public static TvPageAt Offset(int offset) => offset <= 0 ? default : new("offset", offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
    public static TvPageAt Around(string channelId) => new("around", channelId);
    /// <summary>At the first channel numbered this or after. The lineup's own order only: no collection and no search.</summary>
    public static TvPageAt FromNumber(string number) => new("from_number", number);
    public static TvPageAt Cursor(string cursor) => new("cursor", cursor);

    internal bool IsOffset => _name == "offset";
    internal bool IsAround => _name == "around";
    internal bool IsCursor => _name == "cursor";

    internal void AddTo(List<string> query)
    {
        if (_name != null) query.Add(_name + "=" + Uri.EscapeDataString(_value!));
    }
}

/// <summary>How wide the page draws the artwork of program summaries, in device pixels. Null leaves a size to the server.</summary>
public readonly record struct TvArtworkWidths(int? Backdrop = null, int? Poster = null, int? Logo = null)
{
    internal void AddTo(List<string> query)
    {
        if (Backdrop is > 0) query.Add($"backdrop_width={Backdrop}");
        if (Poster is > 0) query.Add($"poster_width={Poster}");
        if (Logo is > 0) query.Add($"logo_width={Logo}");
    }
}

/// <summary>The lineup's groups by name (WebUI <c>lib/tv/groups.ts</c>).</summary>
public static class TvGroups
{
    /// <summary>The most groups the server gives a page.</summary>
    public const int PageLimit = 1000;

    private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant);

    /// <summary>
    /// What makes two names one group, as the server reads a name: composed one way, its ends trimmed and each run
    /// of spaces as one. Case counts: "News" and "news" are two groups.
    /// </summary>
    public static string Key(string name)
    {
        // An unpaired surrogate cannot be normalized; it is compared as it came.
        string composed;
        try { composed = name.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { composed = name; }
        return Spaces.Replace(composed.Trim(), " ");
    }

    public static bool Same(string? a, string? b) => a != null && b != null && Key(a) == Key(b);

    /// <summary>The entries whose names hold every word typed, in their order, without regard to case.</summary>
    public static IReadOnlyList<T> Matching<T>(IReadOnlyList<T> entries, Func<T, string> name, string typed)
    {
        var words = Key(typed).ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return entries;
        return entries.Where(entry =>
        {
            var folded = Key(name(entry)).ToLowerInvariant();
            return words.All(word => folded.Contains(word, StringComparison.Ordinal));
        }).ToList();
    }

    /// <summary>Reads every group of the lineup. A cursor that expires is the caller's to restart.</summary>
    public static async Task<TvGroupList> LoadAsync(
        Func<string?, CancellationToken, Task<TvGroupList>> readPage, CancellationToken ct)
    {
        var items = new TvList<TvGroup>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var before = items.Count;
            var page = await readPage(cursor, ct).ConfigureAwait(false);
            foreach (var group in page.Items)
                if (seen.Add(Key(group.Name))) items.Add(group);
            if (page.Page?.HasMore != true) return new() { Items = items, LineupRevision = page.LineupRevision };
            cursor = page.Page.NextCursor;
            if (string.IsNullOrEmpty(cursor) || !cursors.Add(cursor) || items.Count == before)
                throw new InvalidDataException("Group pagination did not advance.");
        }
    }
}
