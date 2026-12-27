using System.Globalization;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Api;

/// <summary>
/// The operations on the channels of one live source and on their guides (official Silo Server cd3a4e46d, <c>web/src/api/v2/adminTvLive.ts</c>).
/// Every call runs under a captured lease; writes are sent once. What the section shares with the Channels page is <see cref="Lineup"/>.
/// </summary>
public sealed class AdminTvSourceChannelsApi(SiloApiClient client)
{
    private const string Root = "/api/v2/admin/tv";
    /// <summary>The most channel ids one switch names.</summary>
    public const int SwitchLimit = 10_000;
    /// <summary>The most guide channels one page carries.</summary>
    public const int GuidePageSize = 100;
    /// <summary>How many guide channels a channel is offered at once.</summary>
    public const int SuggestionLimit = 8;
    /// <summary>The WebUI gives a write no deadline; a switch of a whole source is the longest.</summary>
    private const int WriteSeconds = 120;

    /// <summary>Settings, streams, source groups, collections and shared numbers: the same requests as on the Channels page.</summary>
    public AdminTvChannelsApi Lineup { get; } = new(client);

    /// <summary>Keep the source counts, refresh times and guide status needed by the channel section.</summary>
    public async Task<IReadOnlyList<JsonObject>> SourcesAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        (await client.AdminTvChannelsSendAsync<ApiCollectionPage<JsonObject>>(lease, HttpMethod.Get, Root + "/sources", ct: ct).ConfigureAwait(false)).Items;

    public async Task<IReadOnlyList<JsonObject>> GuideSourcesAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        (await client.AdminTvChannelsSendAsync<ApiCollectionPage<JsonObject>>(lease, HttpMethod.Get, Root + "/guide-sources", ct: ct).ConfigureAwait(false)).Items;

    /// <summary>One page of the source's channels, the ones it no longer lists included. A cursor belongs to the filter that made it.</summary>
    /// <param name="channelId">Only this channel, if the filter keeps it.</param>
    public async Task<AdminTvSourceChannelPage> PageAsync(MonitorAuthorityLease lease, string sourceId, AdminTvSourceChannelFilter filter, int limit,
        string? cursor = null, string? channelId = null, CancellationToken ct = default)
    {
        var query = new List<KeyValuePair<string, string>> { new("limit", Text(limit)) };
        if (channelId != null) query.Add(new("channel_id", channelId));
        query.AddRange(filter.ToQuery());
        if (cursor != null) query.Add(new("cursor", cursor));
        var body = await client.AdminTvChannelsSendAsync<ChannelList>(lease, HttpMethod.Get, Source(sourceId) + "/channels" + Query(query), ct: ct).ConfigureAwait(false);
        return new(body.Items ?? [], Next(body.Page), body.Matching);
    }

    /// <summary>Turns some channels on or off by id.</summary>
    public Task<AdminTvSourceChannelsSwitched> SwitchAsync(MonitorAuthorityLease lease, string sourceId, bool enabled, IReadOnlyList<string> channelIds,
        CancellationToken ct = default)
    {
        if (channelIds.Count is 0 or > SwitchLimit) throw new ArgumentOutOfRangeException(nameof(channelIds));
        var ids = new JsonArray();
        foreach (var id in channelIds) ids.Add((JsonNode?)JsonValue.Create(id));
        return SwitchAsync(lease, sourceId, new() { ["enabled"] = enabled, ["channel_ids"] = ids }, ct);
    }

    /// <summary>
    /// Turns everything the filter keeps on or off, on the server. No id is sent, and nothing is switched (409 <c>count_changed</c>) when the
    /// filter keeps another number of channels than <paramref name="expected"/>. A filter that narrows nothing is sent as <c>all</c>.
    /// </summary>
    public Task<AdminTvSourceChannelsSwitched> SwitchWholeAsync(MonitorAuthorityLease lease, string sourceId, bool enabled, AdminTvSourceChannelFilter filter,
        long expected, CancellationToken ct = default)
    {
        var body = new JsonObject { ["enabled"] = enabled };
        if (filter.ToJson() is { Count: > 0 } narrowed) body["filter"] = narrowed;
        else body["all"] = true;
        body["expected_matched"] = expected;
        return SwitchAsync(lease, sourceId, body, ct);
    }

    private Task<AdminTvSourceChannelsSwitched> SwitchAsync(MonitorAuthorityLease lease, string sourceId, JsonObject body, CancellationToken ct) =>
        client.AdminTvChannelsSendAsync<AdminTvSourceChannelsSwitched>(lease, HttpMethod.Post, Source(sourceId) + "/channels/switch", body, seconds: WriteSeconds, ct: ct);

    /// <summary>Whether the source still has a group of exactly this name.</summary>
    public async Task<bool> HasGroupAsync(MonitorAuthorityLease lease, string sourceId, string group, CancellationToken ct = default)
    {
        var body = await client.AdminTvChannelsSendAsync<GroupLookup>(lease, HttpMethod.Post, Source(sourceId) + "/groups/lookup",
            new JsonObject { ["groups"] = new JsonArray(group) }, mayRefresh: true, ct: ct).ConfigureAwait(false);
        return body.Groups is { Count: > 0 };
    }

    /// <summary>The guide channels that could be a channel's own, best first.</summary>
    public Task<AdminTvGuideSuggestions> SuggestionsAsync(MonitorAuthorityLease lease, string channelId, CancellationToken ct = default) =>
        client.AdminTvChannelsSendAsync<AdminTvGuideSuggestions>(lease, HttpMethod.Get, Channel(channelId) + "/guide-suggestions?limit=" + Text(SuggestionLimit), ct: ct);

    /// <summary>One page of the channels a guide source's document names, kept to those holding <paramref name="search"/>.</summary>
    public async Task<(IReadOnlyList<AdminTvGuideChannel> Items, string? NextCursor)> GuideChannelsAsync(MonitorAuthorityLease lease, string guideSourceId,
        string search, string? cursor, CancellationToken ct = default)
    {
        var query = new List<KeyValuePair<string, string>> { new("limit", Text(GuidePageSize)) };
        if (search.Length > 0) query.Add(new("q", search));
        if (cursor != null) query.Add(new("cursor", cursor));
        var page = await client.AdminTvChannelsSendAsync<ApiCollectionPage<AdminTvGuideChannel>>(lease, HttpMethod.Get, Guide(guideSourceId) + "/channels" + Query(query), ct: ct)
            .ConfigureAwait(false);
        return (page.Items, Next(page.Page));
    }

    /// <summary>
    /// Sets where one channel's guide comes from, under the channel's own validator. The answer is the channel as written, without its logo address.
    /// </summary>
    /// <param name="placeholderSeconds">Left out, the length of the empty slots stays as it is.</param>
    public Task<AdminTvSourceChannel> SetGuideAsync(MonitorAuthorityLease lease, string channelId, string etag, AdminTvGuideChoice choice,
        long? placeholderSeconds = null, CancellationToken ct = default)
    {
        var body = new JsonObject { ["match"] = choice.Match };
        if (choice.GuideSourceId != null) body["guide_source_id"] = choice.GuideSourceId;
        if (choice.ChannelKey != null) body["channel_key"] = choice.ChannelKey;
        if (placeholderSeconds is { } seconds) body["placeholder_seconds"] = seconds;
        return client.AdminTvChannelsSendAsync<AdminTvSourceChannel>(lease, HttpMethod.Put, Channel(channelId) + "/guide", body, Validator(etag), seconds: WriteSeconds, ct: ct);
    }

    /// <summary>
    /// Changes a channel's name, number or program type: only the members of <paramref name="changes"/>, where null clears one. Answers the
    /// channel's new validator, or null when the server gave none.
    /// </summary>
    public async Task<string?> EditAsync(MonitorAuthorityLease lease, string channelId, string etag, JsonObject changes, CancellationToken ct = default)
    {
        var item = new JsonObject { ["id"] = channelId, ["etag"] = Validator(etag) };
        foreach (var (name, value) in changes) item[name] = value?.DeepClone();
        var body = await client.AdminTvChannelsSendAsync<ApiCollectionPage<Written>>(lease, HttpMethod.Patch, Root + "/channels/bulk",
            new JsonObject { ["items"] = new JsonArray(item) }, seconds: WriteSeconds, ct: ct).ConfigureAwait(false);
        return NullIfEmpty(body.Items.FirstOrDefault()?.Etag);
    }

    /// <summary>
    /// Makes a collection of one group of the source: one that follows the group, whose channels come by number after any added by hand, or one that
    /// starts with the group's channels as channels of its own.
    /// </summary>
    public Task<AdminTvListCollection> CreateCollectionAsync(MonitorAuthorityLease lease, string name, string sourceId, string group, bool follows,
        CancellationToken ct = default) =>
        client.AdminTvChannelsSendAsync<AdminTvListCollection>(lease, HttpMethod.Post, Root + "/collections", new JsonObject
        {
            ["name"] = name,
            ["channel_order"] = follows ? "manual" : "number",
            [follows ? "follows" : "from_group"] = new JsonObject { ["source_id"] = sourceId, ["group"] = group },
        }, seconds: WriteSeconds, ct: ct);

    /// <summary>Queues a read of a guide source and answers its job at once.</summary>
    public Task<AdminTvGuideRefreshJob> RefreshGuideAsync(MonitorAuthorityLease lease, string guideSourceId, CancellationToken ct = default) =>
        client.AdminTvChannelsSendAsync<AdminTvGuideRefreshJob>(lease, HttpMethod.Post, Guide(guideSourceId) + "/refresh", seconds: WriteSeconds, ct: ct);

    /// <summary>A refresh job, or null when the server does not know it. Unknown is not failed: another server of the deployment may hold it.</summary>
    public async Task<AdminTvGuideRefreshJob?> JobAsync(MonitorAuthorityLease lease, string jobId, CancellationToken ct = default)
    {
        try { return await client.AdminTvChannelsSendAsync<AdminTvGuideRefreshJob>(lease, HttpMethod.Get, Root + "/jobs/" + PathId(jobId), ct: ct).ConfigureAwait(false); }
        catch (ApiException error) when (error.StatusCode == 404) { return null; }
    }

    private static string Source(string id) => Root + "/sources/" + PathId(id);
    private static string Guide(string id) => Root + "/guide-sources/" + PathId(id);
    private static string Channel(string id) => Root + "/channels/" + PathId(id);
    private static string PathId(string id) => string.IsNullOrWhiteSpace(id) ? throw new ArgumentException("An id is required.", nameof(id)) : Uri.EscapeDataString(id);
    private static string Validator(string etag) => string.IsNullOrWhiteSpace(etag) || etag.StartsWith("W/", StringComparison.Ordinal)
        ? throw new InvalidDataException("The channel came without the validator its write needs.") : etag;
    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
    private static string? Next(ApiPageInfo? page) => page is { HasMore: true } ? NullIfEmpty(page.NextCursor) : null;
    private static string Query(IEnumerable<KeyValuePair<string, string>> values) =>
        "?" + string.Join('&', values.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value)));

    private sealed record ChannelList
    {
        public List<AdminTvSourceChannel>? Items { get; init; }
        public ApiPageInfo? Page { get; init; }
        public long? Matching { get; init; }
    }

    private sealed record GroupLookup
    {
        public List<AdminTvListGroup>? Groups { get; init; }
    }

    private sealed record Written
    {
        public string? Etag { get; init; }
    }
}
