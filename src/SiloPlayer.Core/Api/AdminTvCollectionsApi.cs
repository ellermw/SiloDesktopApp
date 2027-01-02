using System.Globalization;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Api;

/// <summary>What narrows a read of channels here: the list's filter, and what only a collection asks for.</summary>
/// <param name="Listed">Without the live channels their source no longer lists.</param>
/// <param name="Mostly">Only channels that mostly show this kind of program.</param>
public sealed record AdminTvCollectionQuery(AdminTvChannelFilter Filter, bool Listed = false, string? Mostly = null)
{
    internal IEnumerable<KeyValuePair<string, string>> ToQuery()
    {
        foreach (var pair in Filter.ToQuery()) yield return pair;
        if (Listed) yield return new("listed", "true");
        if (Mostly != null) yield return new("mostly", Mostly);
    }
}

/// <summary>
/// The operations of the administrator's channel collections (official Silo Server cd3a4e46d, <c>web/src/api/v2/adminTv.ts</c>,
/// <c>adminTvLive.ts</c>, <c>adminTvAccess.ts</c>). Every call runs under a captured lease; writes are sent once. The requests travel as those of the
/// Channels page do, whose reads of channels, ids and sources are used as they are.
/// </summary>
public sealed class AdminTvCollectionsApi(SiloApiClient client)
{
    private const string Root = "/api/v2/admin/tv";
    /// <summary>The most channels of its own a collection holds.</summary>
    public const int ChannelLimit = AdminTvChannelsApi.IdsLimit;
    /// <summary>The most profiles one collection can be granted to in one write.</summary>
    public const int ProfileLimit = 500;
    /// <summary>The most ids one read of channels takes.</summary>
    public const int IdsPerRead = 200;
    public const int PageSize = 50;
    public const int NameLength = 200;
    private const int MaxPages = 100;
    private readonly AdminUserResourcesApi _users = new(client);

    /// <summary>The Channels page's reads, which the group filter needs.</summary>
    internal AdminTvChannelsApi Lineup { get; } = new(client);

    // --- Collections --------------------------------------------------------------

    /// <summary>Every collection, without which channels they hold.</summary>
    public async Task<IReadOnlyList<AdminTvCollectionRecord>> ListAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        var all = new List<AdminTvCollectionRecord>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var read = 0; read < MaxPages; read++)
        {
            var page = await PageAsync<AdminTvCollectionRecord>(lease, Root + "/collections", [new("limit", "200"), new("summary", "true")], cursor, ct).ConfigureAwait(false);
            all.AddRange(page.Items);
            if (page.NextCursor == null) return all;
            // A cursor that repeats would loop for ever, and the list read so far is not the whole list.
            if (!seen.Add(cursor = page.NextCursor)) break;
        }
        throw new InvalidDataException("Invalid collection list continuation.");
    }

    /// <summary>Only reorder the exact list shown at pickup. A concurrent move to the same position needs no write.</summary>
    public async Task<bool> ReorderAsync(MonitorAuthorityLease lease, IReadOnlyList<string> before, IReadOnlyList<string> after,
        CancellationToken ct = default)
    {
        const string path = Root + "/collection-order";
        var original = before.ToArray();
        var next = after.ToArray();
        if (original.Length == 0 || original.Length != next.Length || original.Any(string.IsNullOrWhiteSpace) ||
            original.Distinct().Count() != original.Length || !original.ToHashSet(StringComparer.Ordinal).SetEquals(next))
            throw new ArgumentException("Expected a permutation of the visible collections.", nameof(after));
        var (ids, validator) = await client.ReadTvCollectionOrderAsync(lease, path, ct).ConfigureAwait(false);
        if (ids.SequenceEqual(next)) return true;
        if (!ids.SequenceEqual(original)) return false;
        if (validator == null) throw new InvalidDataException("Expected a strong collection order validator.");
        await SendAsync<System.Text.Json.JsonElement>(lease, HttpMethod.Put, path,
            new JsonObject { ["collection_ids"] = new JsonArray(next.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()) },
            validator, ct: ct).ConfigureAwait(false);
        return true;
    }

    public Task<AdminTvCollectionRecord> GetAsync(MonitorAuthorityLease lease, string id, CancellationToken ct = default) =>
        SendAsync<AdminTvCollectionRecord>(lease, HttpMethod.Get, Collection(id), ct: ct);

    public Task<AdminTvCollectionRecord> CreateAsync(MonitorAuthorityLease lease, string name, bool everyone, CancellationToken ct = default) =>
        SendAsync<AdminTvCollectionRecord>(lease, HttpMethod.Post, Root + "/collections",
            new JsonObject { ["name"] = name, ["default_visible"] = everyone }, seconds: 60, ct: ct);

    /// <summary>A collection of one source group: kept in sync with it, or one that starts with the channels it has now as its own.</summary>
    public Task<AdminTvCollectionRecord> CreateFromGroupAsync(MonitorAuthorityLease lease, string name, AdminTvCollectionGroupKey group, bool sync, CancellationToken ct = default) =>
        SendAsync<AdminTvCollectionRecord>(lease, HttpMethod.Post, Root + "/collections", new JsonObject
        {
            ["name"] = name,
            // In sync, the group's channels follow by number after any added by hand.
            ["channel_order"] = sync ? "manual" : "number",
            [sync ? "follows" : "from_group"] = Group(group),
        }, seconds: 60, ct: ct);

    /// <summary>Writes the changed details at the version read.</summary>
    public Task<AdminTvCollectionRecord> UpdateAsync(MonitorAuthorityLease lease, AdminTvCollectionRecord collection, AdminTvCollectionDetails details, CancellationToken ct = default) =>
        SendAsync<AdminTvCollectionRecord>(lease, HttpMethod.Patch, Collection(collection.Id), details.PatchOf(collection), Validator(collection), ct: ct);

    /// <summary>Replaces everything it holds in one write: its own channels in order, its groups, and the channels left out of them.</summary>
    public Task<AdminTvCollectionRecord> ReplaceContentsAsync(MonitorAuthorityLease lease, AdminTvCollectionRecord collection, AdminTvCollectionContents contents, CancellationToken ct = default) =>
        SendAsync<AdminTvCollectionRecord>(lease, HttpMethod.Put, Collection(collection.Id) + "/contents", new JsonObject
        {
            ["channel_ids"] = Strings(contents.ChannelIds),
            ["groups"] = Objects(contents.Groups.Select(group => Group(group.Key))),
            ["left_out_channel_ids"] = Strings(contents.LeftOut),
        }, Validator(collection), ct: ct);

    public Task DeleteAsync(MonitorAuthorityLease lease, AdminTvCollectionRecord collection, CancellationToken ct = default) =>
        client.AdminTvChannelsSendNoContentAsync(lease, HttpMethod.Delete, Collection(collection.Id), Validator(collection), ct);

    // --- Grants ---------------------------------------------------------------------

    /// <summary>Every profile it is granted to.</summary>
    public async Task<IReadOnlyList<AdminTvCollectionProfile>> ProfilesAsync(MonitorAuthorityLease lease, string id, CancellationToken ct = default) =>
        (await SendAsync<AdminTvCollectionProfiles>(lease, HttpMethod.Get, Collection(id) + "/profiles", ct: ct).ConfigureAwait(false)).Profiles;

    /// <summary>Replaces the profiles it is granted to. The write has no validator: send what <see cref="AdminTvCollectionGrants.Merge"/> makes of a fresh read.</summary>
    public async Task<IReadOnlyList<AdminTvCollectionProfile>> ReplaceProfilesAsync(MonitorAuthorityLease lease, string id, IReadOnlyList<AdminTvCollectionProfile> profiles, CancellationToken ct = default)
    {
        if (profiles.Count > ProfileLimit) throw new ArgumentOutOfRangeException(nameof(profiles));
        var body = new JsonObject
        {
            ["profiles"] = Objects(profiles.Select(profile => new JsonObject { ["user_id"] = profile.UserId, ["profile_id"] = profile.ProfileId })),
        };
        return (await SendAsync<AdminTvCollectionProfiles>(lease, HttpMethod.Put, Collection(id) + "/profiles", body, ct: ct).ConfigureAwait(false)).Profiles;
    }

    /// <summary>Every account that can sign in here.</summary>
    public async Task<IReadOnlyList<AdminTvCollectionAccount>> AccountsAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        [.. (await _users.ConfigurationAsync(lease, cursor => _users.ListAccountsAsync(lease, cursor, ct), maxPages: MaxPages, maxRows: 10_000).ConfigureAwait(false))
            .Select(row => new AdminTvCollectionAccount(row.Text("id"), row.Text("username"), row.Text("email")))];

    public async Task<IReadOnlyList<AdminTvCollectionProfile>> AccountProfilesAsync(MonitorAuthorityLease lease, AdminTvCollectionAccount account, CancellationToken ct = default) =>
        [.. (await _users.ConfigurationAsync(lease, cursor => _users.ListProfilesAsync(lease, account.Id, cursor, ct)).ConfigureAwait(false))
            .Select(row => new AdminTvCollectionProfile
            {
                UserId = account.Id, UserName = account.Name, ProfileId = row.Text("id"), ProfileName = row.Text("name"), IsChild = row.Flag("is_child"),
            })];

    public Task<AdminTvCollectionReachPage> ReachAsync(MonitorAuthorityLease lease, string id, string? cursor, CancellationToken ct = default) =>
        SendAsync<AdminTvCollectionReachPage>(lease, HttpMethod.Get, Root + "/access/reach" + Query(
            [new("collection_id", id), new("limit", Text(PageSize)), .. Cursor(cursor)]), ct: ct);

    // --- Channels, sources and their groups -------------------------------------------

    /// <summary>One page of channels. A cursor belongs to the query and the order that made it.</summary>
    public async Task<AdminTvListPage> ChannelsAsync(MonitorAuthorityLease lease, AdminTvCollectionQuery query, string sort, int limit, string? cursor = null, CancellationToken ct = default)
    {
        var body = await SendAsync<ChannelList>(lease, HttpMethod.Get, Root + "/channels" + Query(
            [new("limit", Text(limit)), new("sort", sort), .. query.ToQuery(), .. Cursor(cursor)]), ct: ct).ConfigureAwait(false);
        return new(body.Items ?? [], NextOf(body.Page), body.Counts ?? throw new InvalidDataException("The channel list came without its counts."));
    }

    /// <summary>The channels named, as they are stored now. One that no longer exists is not in the answer.</summary>
    /// <param name="shownOnly">Only those viewers can be shown.</param>
    public async Task<IReadOnlyList<AdminTvListChannel>> ChannelsByIdAsync(MonitorAuthorityLease lease, IReadOnlyList<string> ids, bool shownOnly = false, string? sort = null, CancellationToken ct = default)
    {
        // An empty list is never sent: it would read as no filter.
        if (ids.Count is 0 or > IdsPerRead) throw new ArgumentOutOfRangeException(nameof(ids));
        var query = new List<KeyValuePair<string, string>> { new("limit", Text(IdsPerRead)) };
        if (sort != null) query.Add(new("sort", sort));
        if (shownOnly) query.AddRange(new AdminTvCollectionQuery(new() { Available = true }, Listed: true).ToQuery());
        query.AddRange(ids.Select(id => new KeyValuePair<string, string>("ids", id)));
        return (await SendAsync<ChannelList>(lease, HttpMethod.Get, Root + "/channels" + Query(query), ct: ct).ConfigureAwait(false)).Items ?? [];
    }

    /// <summary>The ids of the channels a query keeps, in the lineup's order; at most <see cref="ChannelLimit"/> of them.</summary>
    public Task<AdminTvListIds> IdsAsync(MonitorAuthorityLease lease, AdminTvCollectionQuery query, CancellationToken ct = default) =>
        SendAsync<AdminTvListIds>(lease, HttpMethod.Get, Root + "/channel-ids" + Query([.. query.ToQuery(), new("limit", Text(ChannelLimit))]), ct: ct);

    /// <summary>The live sources. A server without live channels answers 501.</summary>
    public Task<IReadOnlyList<AdminTvListSource>> SourcesAsync(MonitorAuthorityLease lease, CancellationToken ct = default) => Lineup.SourcesAsync(lease, ct);

    /// <summary>One page of a source's groups. The channels in no group are not one of them.</summary>
    public async Task<AdminTvCollectionPage<AdminTvCollectionSourceGroup>> GroupsAsync(MonitorAuthorityLease lease, string sourceId, string search, string? cursor, CancellationToken ct = default)
    {
        var page = await PageAsync<AdminTvCollectionSourceGroup>(lease, Source(sourceId) + "/groups",
            search.Length > 0 ? [new("limit", Text(PageSize)), new("q", search)] : [new("limit", Text(PageSize))], cursor, ct).ConfigureAwait(false);
        return page with { Items = [.. page.Items.Where(group => group.Name.Length > 0)] };
    }

    /// <summary>One page of the channels a source group gives: those switched on that the source lists.</summary>
    public Task<AdminTvCollectionPage<AdminTvCollectionSourceChannel>> GroupChannelsAsync(MonitorAuthorityLease lease, AdminTvCollectionGroupKey group, string? cursor, CancellationToken ct = default) =>
        PageAsync<AdminTvCollectionSourceChannel>(lease, Source(group.SourceId) + "/channels",
            [new("limit", Text(PageSize)), new("group", group.Group), new("enabled", "true"), new("present", "true")], cursor, ct);

    // ------------------------------------------------------------------------------------

    private Task<T> SendAsync<T>(MonitorAuthorityLease lease, HttpMethod method, string path, JsonObject? body = null, string? ifMatch = null, int seconds = 30, CancellationToken ct = default) =>
        client.AdminTvChannelsSendAsync<T>(lease, method, path, body, ifMatch, seconds: seconds, ct: ct);

    private async Task<AdminTvCollectionPage<T>> PageAsync<T>(MonitorAuthorityLease lease, string path, IEnumerable<KeyValuePair<string, string>> query, string? cursor, CancellationToken ct)
    {
        var page = await SendAsync<ApiCollectionPage<T>>(lease, HttpMethod.Get, path + Query([.. query, .. Cursor(cursor)]), ct: ct).ConfigureAwait(false);
        var next = NextOf(page.Page);
        if (page.Page is { HasMore: true } && (next == null || next == cursor)) throw new InvalidDataException("Invalid list continuation.");
        return new(page.Items, next);
    }

    private static string? NextOf(ApiPageInfo? page) => page is { HasMore: true, NextCursor: { Length: > 0 } next } ? next : null;
    private static IEnumerable<KeyValuePair<string, string>> Cursor(string? cursor) => cursor == null ? [] : [new("cursor", cursor)];
    private static string Collection(string id) => Root + "/collections/" + PathId(id);
    private static string Source(string id) => Root + "/sources/" + PathId(id);
    private static string PathId(string id) => string.IsNullOrWhiteSpace(id) ? throw new ArgumentException("An id is required.", nameof(id)) : Uri.EscapeDataString(id);
    private static string Validator(AdminTvCollectionRecord record) => string.IsNullOrWhiteSpace(record.Etag) || record.Etag.StartsWith("W/", StringComparison.Ordinal)
        ? throw new InvalidDataException("The collection came without the validator its write needs.") : record.Etag;
    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Query(IEnumerable<KeyValuePair<string, string>> values) =>
        "?" + string.Join('&', values.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value)));
    private static JsonObject Group(AdminTvCollectionGroupKey group) => new() { ["source_id"] = group.SourceId, ["group"] = group.Group };

    private static JsonArray Strings(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add((JsonNode?)JsonValue.Create(value));
        return array;
    }

    private static JsonArray Objects(IEnumerable<JsonObject> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add((JsonNode)value);
        return array;
    }

    private sealed record ChannelList
    {
        public List<AdminTvListChannel>? Items { get; init; }
        public ApiPageInfo? Page { get; init; }
        public AdminTvListCounts? Counts { get; init; }
    }
}
