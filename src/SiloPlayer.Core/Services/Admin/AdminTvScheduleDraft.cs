using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Models.Collections;
using Text = SiloPlayer.Core.Services.Admin.AdminTvScheduleText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// What a channel plays, as its page holds it, and its translation to and from the wire (WebUI <c>channelRule.ts</c>). A rule is the titles of its
/// sources (library collections and series), or of the whole catalog when it names none, that its filter keeps, and an order to play them in. The
/// filter is the catalog's rule language, the one Smart collections are written in; a channel has no use for its sort and its limit.
/// </summary>
public sealed record AdminTvScheduleDraft
{
    public const string Shuffle = "shuffle", ShuffleShows = "shuffle_shows", OldestFirst = "oldest_first", NewestFirst = "newest_first",
        RecentlyAdded = "added", CollectionOrder = "collection_order";
    /// <summary>What the server lets one rule name.</summary>
    public const int MaxCollections = 20, MaxSeries = 50;
    /// <summary>The most episodes of a show in a row.</summary>
    public const int MaxEpisodesPerTurn = 10;

    /// <summary>Library collections of any kind (manual, Smart, synced from a list) whose titles play.</summary>
    public IReadOnlyList<string> CollectionIds { get; init; } = [];
    /// <summary>Series whose episodes play.</summary>
    public IReadOnlyList<string> SeriesIds { get; init; } = [];
    /// <summary>With several sources: only titles all of them hold, and not those any of them holds.</summary>
    public bool MatchesAll { get; init; }
    /// <summary>Which of the sources' titles play, or of the whole catalog without a source. It is never changed in place: <see cref="Copy"/> it.</summary>
    public QueryDefinition Filter { get; init; } = new() { MediaScope = "video" };
    public string Ordering { get; init; } = ShuffleShows;
    /// <summary>A shuffle order the administrator asked for; null keeps the stored rule's own.</summary>
    public long? Seed { get; init; }
    /// <summary>The seasons that play of a picked series, by its id; one that is not here plays them all.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<int>> Seasons { get; init; } = new Dictionary<string, IReadOnlyList<int>>();
    public bool SkipsSpecials { get; init; }
    /// <summary>Words and phrases, separated by commas as typed: only episodes with one of them play.</summary>
    public string Mentions { get; init; } = "";
    /// <summary>The words as the rule was stored: a stored phrase can hold a comma, which typing cannot say.</summary>
    public IReadOnlyList<string> StoredMentions { get; init; } = [];
    /// <summary>How "Shuffle shows" takes turns: a show comes up as often as it has episodes, and not once a round. Kept while another order is chosen.</summary>
    public bool ByLength { get; init; }
    public int EpisodesPerTurn { get; init; } = 1;
    /// <summary>A show that has not aired here starts at any of its episodes.</summary>
    public bool StartsRandom { get; init; }
    /// <summary>Which movies and episodes play by the versions they have (official #7156). It alone selects nothing.</summary>
    public string Versions { get; init; } = AnyVersion;

    public const string AnyVersion = "any", Skip4KOnly = "skip_4k_only", Has4K = "has_4k";
    /// <summary>In the order the builder offers them.</summary>
    public static readonly IReadOnlyList<string> VersionChoices = [AnyVersion, Skip4KOnly, Has4K];

    public static bool IsShuffled(string ordering) => ordering is Shuffle or ShuffleShows;
    public static bool IsByDate(string ordering) => ordering is OldestFirst or NewestFirst;

    public string Scope => ScopeOf(Filter.MediaScope);
    public bool HasSources => CollectionIds.Count + SeriesIds.Count > 0;

    /// <summary>
    /// The draft of a stored rule. Every rule's read carries <c>sources</c> and <c>filter</c>, also one stored in the earlier shape, so a rule read
    /// and written back becomes the new shape without changing what the channel plays.
    /// </summary>
    public static AdminTvScheduleDraft Of(AdminTvStoredRule? rule) => rule == null ? new() : new()
    {
        CollectionIds = rule.CollectionIds,
        SeriesIds = rule.SeriesIds,
        MatchesAll = rule.MatchesAll,
        Filter = Copy(rule.Filter),
        Ordering = rule.Ordering,
        Seasons = rule.Seasons,
        SkipsSpecials = rule.SkipsSpecials,
        Mentions = Join(rule.Mentions),
        StoredMentions = rule.Mentions,
        // A rule from before turns could be set plays longer shows more often.
        ByLength = rule.HasRotation ? rule.ByLength : rule.RepeatsOneOrder,
        EpisodesPerTurn = rule.EpisodesPerTurn,
        StartsRandom = rule.StartsRandom,
        Versions = rule.Versions,
    };

    /// <summary>The words that count: the stored ones, whole, until the box is edited.</summary>
    public IReadOnlyList<string> Words => Mentions == Join(StoredMentions) ? StoredMentions : WordList(Mentions);

    /// <summary>The words and phrases of a typed list.</summary>
    public static IReadOnlyList<string> WordList(string typed) =>
        [.. typed.Split([',', '\u060C', '\u3001', '\uFF0C'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal)];

    private static string Join(IReadOnlyList<string> words) => string.Join(", ", words);

    /// <summary>
    /// The filter's groups without its unfinished lines, and without a group that leaves empty: a line that is not filled in yet is not part of the rule,
    /// in the preview or in the save.
    /// </summary>
    public static IReadOnlyList<QueryGroup> FinishedGroups(QueryDefinition filter) =>
        [.. filter.Groups.Select(group => new QueryGroup { Match = group.Match, Rules = [.. group.Rules.Where(IsFinished)] }).Where(group => group.Rules.Count > 0)];

    public int UnfinishedRules => Filter.Groups.Sum(group => group.Rules.Count(rule => !IsFinished(rule)));

    private static bool IsFinished(QueryRule rule) => rule.Field.Length > 0 && rule.Op.Length > 0 && QueryRuleValues.HasValue(rule.Value);

    /// <summary>
    /// The draft names nothing to play: no source, no library and no finished rule. The server refuses it: nothing means nothing, never the whole catalog.
    /// </summary>
    public bool SelectsNothing => !HasSources && Filter.LibraryIds.Count == 0 && FinishedGroups(Filter).Count == 0;

    /// <summary>
    /// "The collection's own order" can be chosen: the only source is one manual or list-synced collection. Null while the collections are not known; a
    /// collection that is not among them is gone.
    /// </summary>
    public bool? AllowsCollectionOrder(IReadOnlyList<AdminTvSourceCollection>? collections) => CollectionIds.Count != 1 || SeriesIds.Count != 0 ? false
        : collections == null ? null : collections.FirstOrDefault(collection => collection.Id == CollectionIds[0]) is { IsSmart: false };

    // --- To the wire ---------------------------------------------------------------------------------------------

    private JsonObject? WireEpisodes()
    {
        if (Scope == "movie") return null;
        var words = Words;
        var seasons = new JsonArray();
        foreach (var id in SeriesIds)
            if (Seasons.TryGetValue(id, out var chosen) && chosen.Count > 0) seasons.Add((JsonNode)new JsonObject { ["series_id"] = id, ["seasons"] = List(chosen) });
        if (!SkipsSpecials && words.Count == 0 && seasons.Count == 0) return null;
        var episodes = new JsonObject();
        if (SkipsSpecials) episodes["skip_specials"] = true;
        if (words.Count > 0) episodes["mentions"] = List(words);
        if (seasons.Count > 0) episodes["seasons"] = seasons;
        return episodes;
    }

    /// <summary>The rule without what says which of its shuffles is meant.</summary>
    private JsonObject Wire()
    {
        var rule = new JsonObject();
        if (HasSources)
        {
            var sources = new JsonObject();
            if (CollectionIds.Count > 0) sources["library_collection_ids"] = List(CollectionIds);
            if (SeriesIds.Count > 0) sources["series_ids"] = List(SeriesIds);
            // How sources combine says something only with more than one.
            if (CollectionIds.Count + SeriesIds.Count > 1) sources["match"] = MatchesAll ? "all" : "any";
            rule["sources"] = sources;
        }
        var filter = new JsonObject { ["media_scope"] = Scope };
        if (Filter.LibraryIds.Count > 0) filter["library_ids"] = List(Filter.LibraryIds.Select(id => id.ToString(CultureInfo.InvariantCulture)));
        if (FinishedGroups(Filter) is { Count: > 0 } groups)
        {
            filter["match"] = Filter.Match == "any" ? "any" : "all";
            filter["groups"] = Groups(groups);
        }
        rule["filter"] = filter;
        if (WireEpisodes() is { } episodes) rule["episodes"] = episodes;
        // A server without the choice refuses the member, and a read leaves out "any": so does a write.
        if (Versions != AnyVersion) rule["versions"] = Versions;
        rule["ordering"] = Ordering;
        if (Ordering == ShuffleShows)
            rule["rotation"] = new JsonObject
            {
                ["balance"] = ByLength ? "by_length" : "equal", ["episodes_per_turn"] = EpisodesPerTurn, ["start"] = StartsRandom ? "random" : "first",
            };
        else if (Ordering == Shuffle) rule["rotation"] = new JsonObject();
        return rule;
    }

    /// <summary>
    /// The seed the draft plays with: the one asked for, else the stored rule's, else the one the page drew for a channel without a rule. The preview and
    /// the save both use it, so the order previewed is the order saved.
    /// </summary>
    private long SeedFor(AdminTvStoredRule? stored, long firstSeed) => Seed ?? stored?.Seed ?? firstSeed;

    /// <summary>
    /// The body that stores the draft. The seed goes when a new order was asked for, and with a channel's first rule, so that the server does not draw
    /// another than the one just previewed. Otherwise it is left out: the server keeps the rule's own.
    /// </summary>
    public JsonObject WriteBody(AdminTvStoredRule? stored, long firstSeed)
    {
        var body = Wire();
        if (Seed != null || stored == null) body["seed"] = SeedFor(stored, firstSeed);
        return body;
    }

    /// <summary>
    /// The body that previews the draft as the channel's guide row. It always carries the seed the save would leave the rule with (the preview reads an
    /// omitted one as 0), a stored rule's own anchor, and the channel's minimum guide duration, so that short programs merge as they do in its guide.
    /// </summary>
    /// <param name="resaving">The page offers to store the rule again as it stands.</param>
    public JsonObject PreviewBody(AdminTvStoredRule? stored, long firstSeed, int guideMinSeconds, bool resaving, string? channelId)
    {
        var body = Wire();
        // A stored rule that repeats one order is shown so until it is changed, or offered to be stored again.
        if (!resaving && stored is { RepeatsOneOrder: true } && !Changes(stored)) body.Remove("rotation");
        body["seed"] = SeedFor(stored, firstSeed);
        if (stored?.AnchorAt is { } anchor) body["anchor_at"] = anchor;
        body["guide_min_duration_seconds"] = guideMinSeconds;
        if (channelId != null) body["channel_id"] = channelId;
        return body;
    }

    /// <summary>The cheap count shown while the rule is being edited: titles only, no schedule.</summary>
    public JsonObject CountBody()
    {
        var body = Wire();
        body["count_only"] = true;
        return body;
    }

    // --- What changed --------------------------------------------------------------------------------------------

    /// <summary>What a save would store, in a form two drafts can be compared by: the order of ids says nothing.</summary>
    private string Fingerprint()
    {
        var wire = Wire();
        if (wire["sources"] is JsonObject sources)
        {
            Sort(sources, "library_collection_ids");
            Sort(sources, "series_ids");
            // Any is what a single source means too.
            if (sources["match"]?.GetValue<string>() == "any") sources.Remove("match");
        }
        var filter = wire["filter"]!.AsObject();
        Sort(filter, "library_ids");
        // An unfinished second group does not change how the first one plays.
        if (filter["groups"] is not JsonArray { Count: > 1 }) filter.Remove("match");
        if (wire["episodes"]?["seasons"] is JsonArray shows)
        {
            foreach (var show in shows) show!["seasons"] = List(show["seasons"]!.AsArray().Select(number => number!.GetValue<int>()).Order());
            Sort((JsonObject)wire["episodes"]!, "seasons");
        }
        return Stable(wire);

        static void Sort(JsonObject owner, string member)
        {
            if (owner[member] is not JsonArray items) return;
            var sorted = new JsonArray();
            foreach (var item in items.OrderBy(Stable, StringComparer.Ordinal)) sorted.Add(item?.DeepClone());
            owner[member] = sorted;
        }
    }

    /// <summary>Whether saving the draft would change the stored rule.</summary>
    public bool Changes(AdminTvStoredRule? stored) =>
        // Without one, also a choice that plays nothing by itself yet: an order, the episodes, a rule half filled in.
        stored == null ? !SameAs(new()) : Seed != null || Fingerprint() != Of(stored).Fingerprint();

    /// <summary>Whether two drafts hold the same in every field, whether a save would send it or not.</summary>
    public bool SameAs(AdminTvScheduleDraft other) => Mentions == other.Mentions && StoredMentions.SequenceEqual(other.StoredMentions)
        && Fields.All(field => field.Same(this, other));

    public bool SameFilter(AdminTvScheduleDraft other) => Stable(Whole(Filter)) == Stable(Whole(other.Filter));

    private sealed record Field(string Label, Func<AdminTvScheduleDraft, JsonNode?> Value, Func<AdminTvScheduleDraft, AdminTvScheduleDraft, AdminTvScheduleDraft> Take)
    {
        public bool Same(AdminTvScheduleDraft left, AdminTvScheduleDraft right) => Stable(Value(left)) == Stable(Value(right));
    }

    // In the order a notice names them. Several fields can have one name.
    private static readonly Field[] Fields =
    [
        new("builder.sources.collections", draft => List(draft.CollectionIds), (to, from) => to with { CollectionIds = from.CollectionIds }),
        new("builder.sources.series", draft => List(draft.SeriesIds), (to, from) => to with { SeriesIds = from.SeriesIds }),
        new("builder.sources.title", draft => draft.MatchesAll, (to, from) => to with { MatchesAll = from.MatchesAll }),
        new("builder.plays.rules", draft => Whole(draft.Filter), (to, from) => to with { Filter = Copy(from.Filter) }),
        new("builder.versions.title", draft => draft.Versions, (to, from) => to with { Versions = from.Versions }),
        new("rule.ordering.label", draft => draft.Ordering, (to, from) => to with { Ordering = from.Ordering }),
        new("rule.ordering.seedLabel", draft => draft.Seed, (to, from) => to with { Seed = from.Seed }),
        new("builder.episodes.title", draft => ByShow(draft.Seasons), (to, from) => to with { Seasons = from.Seasons }),
        new("builder.episodes.title", draft => draft.SkipsSpecials, (to, from) => to with { SkipsSpecials = from.SkipsSpecials }),
        new("builder.episodes.title", draft => List(draft.Words), (to, from) => to with { Mentions = from.Mentions, StoredMentions = from.StoredMentions }),
        new("builder.how.balance", draft => draft.ByLength, (to, from) => to with { ByLength = from.ByLength }),
        new("builder.how.perTurn", draft => draft.EpisodesPerTurn, (to, from) => to with { EpisodesPerTurn = from.EpisodesPerTurn }),
        new("builder.how.start", draft => draft.StartsRandom, (to, from) => to with { StartsRandom = from.StartsRandom }),
    ];

    /// <summary>
    /// The draft after a reload, field by field: a field the administrator changed keeps what was chosen, and one left alone takes the reloaded rule's
    /// value, so saving does not undo another administrator's edit of it.
    /// </summary>
    /// <param name="previous">The rule this draft was made from.</param>
    public AdminTvScheduleCarried CarryOver(AdminTvStoredRule? previous, AdminTvStoredRule? latest)
    {
        // Compare effective shuffle orders. Only a difference from the new baseline needs an override on the wire.
        var before = Of(previous) with { Seed = previous?.Seed };
        var after = Of(latest) with { Seed = latest?.Seed };
        var local = this with { Seed = Seed ?? previous?.Seed };
        var next = local;
        List<string> updated = [], kept = [], overwrites = [];
        foreach (var field in Fields)
        {
            var moved = !field.Same(before, after);
            if (field.Same(local, before))
            {
                next = field.Take(next, after);
                if (moved) updated.Add(field.Label);
            }
            else if (!field.Same(local, after))
            {
                kept.Add(field.Label);
                if (moved) overwrites.Add(field.Label);
            }
        }
        if (next.Seed == latest?.Seed) next = next with { Seed = null };
        return new(next, Names(updated), Names(kept), Names(overwrites));

        static IReadOnlyList<string> Names(List<string> labels) => [.. labels.Distinct().Select(label => Text.T(label))];
    }

    // --- Small things ---------------------------------------------------------------------------------------------

    /// <summary>A new shuffle order: a seed within what the server takes (0 to 2^53 - 1).</summary>
    public static long RandomSeed() => (long)(BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)) >> 11);

    /// <summary>Season numbers as they are said: "1–3, 5".</summary>
    public static string SeasonRanges(IEnumerable<int> seasons)
    {
        var sorted = seasons.Distinct().Order().ToArray();
        var parts = new List<string>();
        for (var start = 0; start < sorted.Length;)
        {
            var end = start;
            while (end + 1 < sorted.Length && sorted[end + 1] == sorted[end] + 1) end++;
            var (from, to) = (Text.Plain(sorted[start]), Text.Plain(sorted[end]));
            parts.Add(end == start ? from : end == start + 1 ? $"{from}, {to}" : $"{from}\u2013{to}");
            start = end + 1;
        }
        return string.Join(", ", parts);
    }

    /// <summary>A filter of its own, which the rule editor may change in place.</summary>
    public static QueryDefinition Copy(QueryDefinition filter) => new()
    {
        LibraryIds = [.. filter.LibraryIds],
        MediaScope = ScopeOf(filter.MediaScope),
        Match = filter.Match == "any" ? "any" : "all",
        Groups = [.. filter.Groups.Select(group => new QueryGroup
        {
            Match = group.Match,
            Rules = [.. group.Rules.Select(rule => new QueryRule
            {
                Field = rule.Field, Op = rule.Op, Value = rule.Value, AdditionalProperties = rule.AdditionalProperties == null ? null : new(rule.AdditionalProperties),
            })],
        })],
    };

    internal static string ScopeOf(string? scope) => scope is "movie" or "series" ? scope : "video";

    private static JsonObject Whole(QueryDefinition filter) => new()
    {
        ["media_scope"] = ScopeOf(filter.MediaScope), ["library_ids"] = List(filter.LibraryIds), ["match"] = filter.Match, ["groups"] = Groups(filter.Groups),
    };

    private static JsonArray Groups(IEnumerable<QueryGroup> groups)
    {
        var array = new JsonArray();
        foreach (var group in groups)
        {
            var rules = new JsonArray();
            foreach (var rule in group.Rules)
            {
                var line = new JsonObject { ["field"] = rule.Field, ["op"] = rule.Op, ["value"] = JsonSerializer.SerializeToNode(rule.Value) };
                // A member this build does not know stays with its line.
                foreach (var (name, value) in rule.AdditionalProperties ?? []) line[name] = JsonSerializer.SerializeToNode(value);
                rules.Add((JsonNode)line);
            }
            array.Add((JsonNode)new JsonObject { ["match"] = group.Match, ["rules"] = rules });
        }
        return array;
    }

    private static JsonObject ByShow(IReadOnlyDictionary<string, IReadOnlyList<int>> seasons)
    {
        var shows = new JsonObject();
        foreach (var (id, numbers) in seasons) shows[id] = List(numbers);
        return shows;
    }

    private static JsonArray List<T>(IEnumerable<T> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add((JsonNode?)JsonValue.Create(value));
        return array;
    }

    /// <summary>JSON with sorted member names, so that their order never reads as a change.</summary>
    private static string Stable(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject members => "{" + string.Join(',', members.OrderBy(member => member.Key, StringComparer.Ordinal).Select(member => JsonSerializer.Serialize(member.Key) + ":" + Stable(member.Value))) + "}",
        JsonArray items => "[" + string.Join(',', items.Select(Stable)) + "]",
        _ => node.ToJsonString(),
    };
}

/// <summary>A draft carried over to a newer rule, and what of it moved or stayed, already named for display.</summary>
/// <param name="Updated">Left alone here, and different now.</param>
/// <param name="Kept">Still the administrator's own unsaved choice.</param>
/// <param name="Overwrites">Kept, and changed by the other administrator too: saving replaces their value.</param>
public sealed record AdminTvScheduleCarried(AdminTvScheduleDraft Draft, IReadOnlyList<string> Updated, IReadOnlyList<string> Kept, IReadOnlyList<string> Overwrites);

/// <summary>A channel's rule as the server reads it back (<c>AdminTVScheduleRule</c>), whatever shape it was stored in.</summary>
public sealed record AdminTvStoredRule
{
    public IReadOnlyList<string> CollectionIds { get; private init; } = [];
    public IReadOnlyList<string> SeriesIds { get; private init; } = [];
    public bool MatchesAll { get; private init; }
    public QueryDefinition Filter { get; private init; } = new() { MediaScope = "video" };
    public string Ordering { get; private init; } = AdminTvScheduleDraft.ShuffleShows;
    public long? Seed { get; private init; }
    /// <summary>As the server wrote it: it goes back unchanged.</summary>
    public string? AnchorAt { get; private init; }
    public IReadOnlyDictionary<string, IReadOnlyList<int>> Seasons { get; private init; } = new Dictionary<string, IReadOnlyList<int>>();
    public bool SkipsSpecials { get; private init; }
    public IReadOnlyList<string> Mentions { get; private init; } = [];
    public bool HasRotation { get; private init; }
    public bool ByLength { get; private init; }
    public int EpisodesPerTurn { get; private init; } = 1;
    public bool StartsRandom { get; private init; }
    public string Versions { get; private init; } = AdminTvScheduleDraft.AnyVersion;
    /// <summary>The library collection a rule kept in the earlier shape names. This is the only thing read of that shape; it goes when that does.</summary>
    public string? SelectorCollectionId { get; private init; }

    /// <summary>It repeats one fixed shuffle, as rules did before turns could be set.</summary>
    public bool RepeatsOneOrder => AdminTvScheduleDraft.IsShuffled(Ordering) && !HasRotation;

    /// <summary>
    /// It plays nothing until it is saved again: a rule kept in the earlier shape that names a Smart library collection. That shape reads a collection's
    /// stored members, and a Smart collection stores none. False until the collections are known.
    /// </summary>
    public bool PlaysNothingUntilSaved(IReadOnlyList<AdminTvSourceCollection>? collections) =>
        SelectorCollectionId != null && collections?.FirstOrDefault(collection => collection.Id == SelectorCollectionId) is { IsSmart: true };

    public static AdminTvStoredRule? From(JsonObject? rule)
    {
        if (rule == null) return null;
        var body = rule.Deserialize<Body>(Options) ?? new();
        var (sources, filter, episodes, rotation) = (body.Sources ?? new(), body.Filter ?? new(), body.Episodes ?? new(), body.Rotation);
        return new()
        {
            CollectionIds = sources.LibraryCollectionIds ?? [],
            SeriesIds = sources.SeriesIds ?? [],
            MatchesAll = sources.Match == "all",
            Filter = new()
            {
                MediaScope = AdminTvScheduleDraft.ScopeOf(filter.MediaScope),
                LibraryIds = [.. (filter.LibraryIds ?? []).Select(id => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0).Where(number => number > 0)],
                Match = filter.Match == "any" ? "any" : "all",
                Groups = filter.Groups ?? [],
            },
            Ordering = string.IsNullOrEmpty(body.Ordering) ? AdminTvScheduleDraft.ShuffleShows : body.Ordering,
            Seed = body.Seed,
            AnchorAt = string.IsNullOrEmpty(body.AnchorAt) ? null : body.AnchorAt,
            Seasons = (episodes.Seasons ?? []).Where(show => !string.IsNullOrEmpty(show.SeriesId)).GroupBy(show => show.SeriesId!, StringComparer.Ordinal)
                .ToDictionary(show => show.Key, show => (IReadOnlyList<int>)(show.Last().Seasons ?? []), StringComparer.Ordinal),
            SkipsSpecials = episodes.SkipSpecials ?? false,
            Mentions = episodes.Mentions ?? [],
            HasRotation = rotation != null,
            ByLength = rotation?.Balance == "by_length",
            EpisodesPerTurn = Math.Clamp(rotation?.EpisodesPerTurn ?? 1, 1, AdminTvScheduleDraft.MaxEpisodesPerTurn),
            StartsRandom = rotation?.Start == "random",
            Versions = string.IsNullOrEmpty(body.Versions) ? AdminTvScheduleDraft.AnyVersion : body.Versions,
            SelectorCollectionId = string.IsNullOrEmpty(body.Selector?.LibraryCollectionId) ? null : body.Selector.LibraryCollectionId,
        };
    }

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private sealed record Body
    {
        public SourcesBody? Sources { get; init; }
        public FilterBody? Filter { get; init; }
        public string? Ordering { get; init; }
        public string? Versions { get; init; }
        public long? Seed { get; init; }
        public string? AnchorAt { get; init; }
        public EpisodesBody? Episodes { get; init; }
        public RotationBody? Rotation { get; init; }
        public SelectorBody? Selector { get; init; }
    }

    private sealed record SourcesBody { public List<string>? LibraryCollectionIds { get; init; } public List<string>? SeriesIds { get; init; } public string? Match { get; init; } }
    private sealed record FilterBody
    {
        public string? MediaScope { get; init; }
        public List<string>? LibraryIds { get; init; }
        public string? Match { get; init; }
        public List<QueryGroup>? Groups { get; init; }
    }
    private sealed record EpisodesBody { public bool? SkipSpecials { get; init; } public List<string>? Mentions { get; init; } public List<SeasonsBody>? Seasons { get; init; } }
    private sealed record SeasonsBody { public string? SeriesId { get; init; } public List<int>? Seasons { get; init; } }
    private sealed record RotationBody { public string? Balance { get; init; } public int? EpisodesPerTurn { get; init; } public string? Start { get; init; } }
    private sealed record SelectorBody { public string? LibraryCollectionId { get; init; } }
}

/// <summary>The control a new channel's starting point sends focus to: the one value it leaves to choose.</summary>
public enum AdminTvPresetFocus { Name, Series, Collections, Libraries, Rule }

/// <summary>
/// A starting point of "Add channels" (WebUI <c>channelPresets.ts</c>): the page opens with the rule line or the picker that kind of channel needs, and
/// focus where the administrator chooses.
/// </summary>
/// <param name="ListsFirst">The picker lists the collections synced from a list first.</param>
public sealed record AdminTvSchedulePreset(AdminTvScheduleDraft Rule, AdminTvPresetFocus Focus, bool ListsFirst)
{
    /// <summary>What the page starts with; without a preset, or with one this build does not know, blank.</summary>
    public static AdminTvSchedulePreset Of(string? preset) => preset switch
    {
        // One show plays straight through; several take turns, each in order.
        "series" => new(new(), AdminTvPresetFocus.Series, false),
        "genre" => new(WithRule("genre"), AdminTvPresetFocus.Rule, false),
        "decade" => new(WithRule("decade"), AdminTvPresetFocus.Rule, false),
        "person" => new(WithRule("actor"), AdminTvPresetFocus.Rule, false),
        "studio" => new(WithRule("studio"), AdminTvPresetFocus.Rule, false),
        "collection" => new(new(), AdminTvPresetFocus.Collections, false),
        "list" => new(new(), AdminTvPresetFocus.Collections, true),
        "library" => new(new(), AdminTvPresetFocus.Libraries, false),
        _ => new(new(), AdminTvPresetFocus.Name, false),
    };

    private static AdminTvScheduleDraft WithRule(string field) => new()
    {
        Filter = new() { MediaScope = "video", Groups = [new() { Rules = [new() { Field = field, Op = "is", Value = "" }] }] },
    };
}
