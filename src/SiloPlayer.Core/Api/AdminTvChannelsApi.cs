using System.Globalization;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Api;

/// <summary>
/// The operations of the administrator's Channels page (official Silo Server cd3a4e46d, <c>web/src/api/v2/adminTv.ts</c>,
/// <c>adminTvNumbers.ts</c>, <c>adminTvLive.ts</c>). Every call runs under a captured lease; writes are sent once.
/// </summary>
public sealed class AdminTvChannelsApi(SiloApiClient client)
{
    private const string Root = "/api/v2/admin/tv";
    /// <summary>What one read of ids carries at most: as many channels as a collection holds.</summary>
    public const int IdsLimit = 10_000;
    /// <summary>What one page of source groups holds.</summary>
    public const int GroupPageSize = 50;
    /// <summary>A switch or a delete of everything a filter keeps runs at most 90 seconds on the server.</summary>
    private const int WholeSeconds = 120;
    private const int MaxPages = 100;

    public Task<AdminTvListSettings> SettingsAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        client.AdminTvChannelsSendAsync<AdminTvListSettings>(lease, HttpMethod.Get, AdminTvAvailability.SettingsPath, ct: ct);

    /// <summary>One page of the list. A cursor belongs to the filter and the order that made it.</summary>
    public async Task<AdminTvListPage> ChannelsAsync(MonitorAuthorityLease lease, AdminTvChannelFilter filter, AdminTvChannelSort? sort, int limit,
        string? cursor = null, IReadOnlyList<string>? ids = null, CancellationToken ct = default)
    {
        var query = new List<KeyValuePair<string, string>> { new("limit", Text(limit)) };
        if (sort is { } order) query.Add(new("sort", AdminTvChannelFilter.SortName(order)));
        query.AddRange(filter.ToQuery());
        // One parameter an id. An empty list is never sent: it would read as no filter.
        if (ids != null)
        {
            if (ids.Count is 0 or > AdminTvChannelSelection.Limit) throw new ArgumentOutOfRangeException(nameof(ids));
            query.AddRange(ids.Select(id => new KeyValuePair<string, string>("ids", id)));
        }
        if (cursor != null) query.Add(new("cursor", cursor));
        var body = await client.AdminTvChannelsSendAsync<ChannelList>(lease, HttpMethod.Get, Root + "/channels" + Query(query), ct: ct).ConfigureAwait(false);
        if (body.Counts == null) throw new InvalidDataException("The channel list came without its counts.");
        if (body.Items == null) throw new InvalidDataException("The channel list came without its items.");
        var next = body.Page?.NextCursor;
        if (string.IsNullOrWhiteSpace(next)) next = null;
        if ((body.Page is { HasMore: true }) != (next != null)) throw new InvalidDataException("Invalid channel list continuation.");
        return new(body.Items, next, body.Counts);
    }

    /// <summary>The ids of the channels a filter keeps, in the lineup's order.</summary>
    public Task<AdminTvListIds> IdsAsync(MonitorAuthorityLease lease, AdminTvChannelFilter filter, CancellationToken ct = default) =>
        client.AdminTvChannelsSendAsync<AdminTvListIds>(lease, HttpMethod.Get,
            Root + "/channel-ids" + Query([.. filter.ToQuery(), new("limit", Text(IdsLimit))]), ct: ct);

    public Task<AdminTvListNumbers> NextNumberAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        client.AdminTvChannelsSendAsync<AdminTvListNumbers>(lease, HttpMethod.Get, Root + "/channel-numbers", ct: ct);

    /// <summary>
    /// Turns the channels on or off, all or none: one item for each that is not already so, with the validator it was read with.
    /// </summary>
    public async Task<IReadOnlyList<AdminTvListWritten>> SetEnabledAsync(MonitorAuthorityLease lease, IReadOnlyList<AdminTvListChannel> channels,
        bool enabled, CancellationToken ct = default)
    {
        if (channels.Count is 0 or > AdminTvChannelSelection.Limit) throw new ArgumentOutOfRangeException(nameof(channels));
        var items = new JsonArray();
        foreach (var channel in channels)
            items.Add((JsonNode)new JsonObject { ["id"] = channel.Id, ["etag"] = Validator(channel.Etag), ["enabled"] = enabled });
        // After committing the edits the server can spend another 45 seconds rebuilding schedules.
        var body = await client.AdminTvChannelsSendAsync<ApiCollectionPage<AdminTvListWritten>>(lease, HttpMethod.Patch, Root + "/channels/bulk",
            new JsonObject { ["items"] = items }, seconds: 90, ct: ct).ConfigureAwait(false);
        return body.Items;
    }

    /// <summary>
    /// Turns everything the filter keeps on or off, on the server. No id is sent. The server switches nothing (409) when the filter keeps another
    /// number of channels than <paramref name="expected"/>, which is the number on screen.
    /// </summary>
    public Task<AdminTvListSwitched> SwitchAsync(MonitorAuthorityLease lease, bool enabled, AdminTvChannelFilter filter, long expected,
        CancellationToken ct = default)
    {
        var body = filter.ToWhole();
        body["enabled"] = enabled;
        body["expected_matched"] = expected;
        return client.AdminTvChannelsSendAsync<AdminTvListSwitched>(lease, HttpMethod.Post, Root + "/channels/switch", body, seconds: WholeSeconds, ct: ct);
    }

    /// <summary>Deletes everything the filter keeps, only while that is <paramref name="expected"/> channels.</summary>
    public Task<AdminTvListDeleted> DeleteWholeAsync(MonitorAuthorityLease lease, AdminTvChannelFilter filter, long expected, CancellationToken ct = default)
    {
        var body = filter.ToWhole();
        body["expected_matched"] = expected;
        return client.AdminTvChannelsSendAsync<AdminTvListDeleted>(lease, HttpMethod.Post, Root + "/channels/delete", body, seconds: WholeSeconds, ct: ct);
    }

    /// <summary>Deletes one channel at the version it was chosen at.</summary>
    public Task DeleteAsync(MonitorAuthorityLease lease, AdminTvListChannel channel, CancellationToken ct = default) =>
        client.AdminTvChannelsSendNoContentAsync(lease, HttpMethod.Delete, Channel(channel.Id), Validator(channel.Etag), ct);

    /// <summary>Creates an enabled, automatically numbered virtual channel with one genre rule.</summary>
    public Task<AdminTvListWritten> CreateGenreChannelAsync(MonitorAuthorityLease lease, string name, string genre, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(genre);
        var rule = new JsonObject { ["field"] = "genre", ["op"] = "is", ["value"] = genre.Trim() };
        var group = new JsonObject { ["match"] = "all", ["rules"] = new JsonArray(rule) };
        var filter = new JsonObject { ["media_scope"] = "video", ["groups"] = new JsonArray(group) };
        var body = new JsonObject
        {
            ["name"] = name.Trim(), ["enabled"] = true, ["auto_number"] = true,
            ["schedule_rule"] = new JsonObject
            {
                ["ordering"] = "shuffle_shows", ["filter"] = filter,
                ["rotation"] = new JsonObject { ["balance"] = "equal", ["episodes_per_turn"] = 1, ["start"] = "first" },
            },
        };
        return client.AdminTvChannelsSendAsync<AdminTvListWritten>(lease, HttpMethod.Post, Root + "/channels", body, seconds: 60, ct: ct);
    }

    /// <summary>A copy of a virtual channel, turned off, under the next free number.</summary>
    public Task<AdminTvListWritten> DuplicateAsync(MonitorAuthorityLease lease, string channelId, CancellationToken ct = default) =>
        client.AdminTvChannelsSendAsync<AdminTvListWritten>(lease, HttpMethod.Post, Channel(channelId) + "/duplicate", new JsonObject(), ct: ct);

    /// <summary>
    /// Puts channels somewhere. Without <paramref name="plan"/> nothing is written: the answer is what would change, and the plan that names it.
    /// With it exactly that is written, or nothing (409 <c>numbers_changed</c>).
    /// </summary>
    public Task<AdminTvNumbering> NumberAsync(MonitorAuthorityLease lease, IReadOnlyList<string> channelIds, AdminTvNumberPlace place, string? plan = null,
        CancellationToken ct = default)
    {
        var body = new JsonObject { ["channel_ids"] = Ids(channelIds), ["place"] = place.ToJson() };
        if (plan != null) body["plan"] = plan;
        return client.AdminTvChannelsSendAsync<AdminTvNumbering>(lease, HttpMethod.Post, Root + "/channels/numbers", body, mayRefresh: plan == null, ct: ct);
    }

    /// <summary>Undoes a numbering: each channel gets back the number it had, and whether it follows its source.</summary>
    public Task<AdminTvNumbering> RestoreNumbersAsync(MonitorAuthorityLease lease, IReadOnlyList<AdminTvNumberChange> written, CancellationToken ct = default) =>
        client.AdminTvChannelsSendAsync<AdminTvNumbering>(lease, HttpMethod.Post, Root + "/channels/numbers",
            new JsonObject { ["restore"] = AdminTvChannelNumbers.Restore(written) }, ct: ct);

    /// <summary>Every collection by name. The list leaves out which channels they hold.</summary>
    public async Task<IReadOnlyList<AdminTvListCollection>> CollectionsAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        var all = new List<AdminTvListCollection>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var read = 0; read < MaxPages; read++)
        {
            var query = new List<KeyValuePair<string, string>> { new("limit", "200"), new("summary", "true") };
            if (cursor != null) query.Add(new("cursor", cursor));
            var page = await client.AdminTvChannelsSendAsync<ApiCollectionPage<AdminTvListCollection>>(lease, HttpMethod.Get,
                Root + "/collections" + Query(query), ct: ct).ConfigureAwait(false);
            all.AddRange(page.Items);
            if (page.Page is not { HasMore: true }) return all;
            // A cursor that repeats would loop for ever, and the list read so far is not the whole list.
            cursor = NullIfEmpty(page.Page.NextCursor);
            if (cursor == null || !seen.Add(cursor)) break;
        }
        throw new InvalidDataException("Invalid collection list continuation.");
    }

    public Task<AdminTvListCollection> CollectionAsync(MonitorAuthorityLease lease, string id, CancellationToken ct = default) =>
        client.AdminTvChannelsSendAsync<AdminTvListCollection>(lease, HttpMethod.Get, Collection(id), ct: ct);

    /// <summary>Replaces a collection's whole channel list, in the order given.</summary>
    public Task<AdminTvListCollection> ReplaceCollectionChannelsAsync(MonitorAuthorityLease lease, AdminTvListCollection collection,
        IReadOnlyList<string> channelIds, CancellationToken ct = default) =>
        client.AdminTvChannelsSendAsync<AdminTvListCollection>(lease, HttpMethod.Put, Collection(collection.Id) + "/channels",
            new JsonObject { ["channel_ids"] = Ids(channelIds) }, Validator(collection.Etag), ct: ct);

    public Task<AdminTvListCollection> CreateCollectionAsync(MonitorAuthorityLease lease, string name, bool everyone, CancellationToken ct = default) =>
        client.AdminTvChannelsSendAsync<AdminTvListCollection>(lease, HttpMethod.Post, Root + "/collections",
            new JsonObject { ["name"] = name, ["default_visible"] = everyone }, seconds: 60, ct: ct);

    /// <summary>The live sources. A server without live channels answers 501.</summary>
    public async Task<IReadOnlyList<AdminTvListSource>> SourcesAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        (await client.AdminTvChannelsSendAsync<ApiCollectionPage<AdminTvListSource>>(lease, HttpMethod.Get, Root + "/sources", ct: ct).ConfigureAwait(false)).Items;

    /// <summary>One page of a source's groups. A cursor belongs to the search that made it.</summary>
    public async Task<(IReadOnlyList<string> Names, string? NextCursor)> GroupsAsync(MonitorAuthorityLease lease, string sourceId, string search,
        string? cursor, int limit = GroupPageSize, CancellationToken ct = default)
    {
        var query = new List<KeyValuePair<string, string>> { new("limit", Text(limit)) };
        if (search.Length > 0) query.Add(new("q", search));
        if (cursor != null) query.Add(new("cursor", cursor));
        var page = await client.AdminTvChannelsSendAsync<ApiCollectionPage<AdminTvListGroup>>(lease, HttpMethod.Get,
            Root + "/sources/" + Uri.EscapeDataString(sourceId) + "/groups" + Query(query), ct: ct).ConfigureAwait(false);
        var next = page.Page is { HasMore: true } more ? NullIfEmpty(more.NextCursor) : null;
        if (page.Page is { HasMore: true } && (next == null || next == cursor)) throw new InvalidDataException("Invalid source group continuation.");
        // The channels in no group are not a group a list is narrowed to.
        return (page.Items.Select(group => group.Name).Where(name => name.Length > 0).ToArray(), next);
    }

    /// <summary>Who is watching a live channel now.</summary>
    public Task<AdminTvListStreams> StreamsAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        client.AdminTvChannelsSendAsync<AdminTvListStreams>(lease, HttpMethod.Get, Root + "/streams", ct: ct);

    /// <summary>What is on now over a window of the lineup.</summary>
    public Task<AdminTvOnNow> OnNowAsync(MonitorAuthorityLease lease, AdminTvAiringQuery query, CancellationToken ct = default) =>
        client.AdminTvChannelsSendAsync<AdminTvOnNow>(lease, HttpMethod.Get, "/api/v2/tv/on-now" + Query([new("limit", "100"), .. query.ToQuery()]), ct: ct);

    /// <summary>The activity log's latest switch by filter, or null when there has been none.</summary>
    public async Task<AdminTvLastSwitch?> LastSwitchAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        var page = await client.AdminTvChannelsSendAsync<ApiCollectionPage<LogsAuditEntry>>(lease, HttpMethod.Get,
            "/api/v2/admin/logs/audit?action=tv_channel.switched&limit=1", ct: ct).ConfigureAwait(false);
        if (page.Items.FirstOrDefault() is not { } entry) return null;
        // Each count is a change of its own, its value as the log prints it.
        string Value(string field) => entry.Changes.FirstOrDefault(change => change.Field == field)?.After ?? "";
        long Number(string field) => long.TryParse(Value(field), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
        return new(entry.Timestamp, Value("enabled") == "true", Number("changed"), Number("failed"));
    }

    private static string Channel(string id) => Root + "/channels/" + PathId(id);
    private static string Collection(string id) => Root + "/collections/" + PathId(id);
    private static string PathId(string id) => string.IsNullOrWhiteSpace(id) ? throw new ArgumentException("An id is required.", nameof(id)) : Uri.EscapeDataString(id);
    private static string Validator(string etag) => string.IsNullOrWhiteSpace(etag) || etag.StartsWith("W/", StringComparison.Ordinal)
        ? throw new InvalidDataException("The record came without the validator its write needs.") : etag;
    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
    private static string Query(IEnumerable<KeyValuePair<string, string>> values) =>
        "?" + string.Join('&', values.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value)));

    private static JsonArray Ids(IReadOnlyList<string> ids)
    {
        var array = new JsonArray();
        foreach (var id in ids) array.Add((JsonNode?)JsonValue.Create(id));
        return array;
    }

    private sealed record ChannelList
    {
        public List<AdminTvListChannel>? Items { get; init; }
        public ApiPageInfo? Page { get; init; }
        public AdminTvListCounts? Counts { get; init; }
    }
}
