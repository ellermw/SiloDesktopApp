using System.Globalization;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Api;

/// <summary>
/// The operations of the administrator's Sources pages (official Silo Server cd3a4e46d, <c>web/src/api/v2/adminTvLive.ts</c>). Every call runs
/// under a captured lease; writes are sent once. An address is only ever sent: no answer carries one.
/// </summary>
public sealed class AdminTvSourcesApi(SiloApiClient client)
{
    private const string Root = "/api/v2/admin/tv";
    private const string Sources = Root + "/sources";
    private const string Guides = Root + "/guide-sources";
    /// <summary>What one page of a source's groups holds.</summary>
    public const int GroupPageSize = 50;
    public const int GuideChannelPageSize = 100;
    private const int ReachPageSize = 50;
    /// <summary>The WebUI waits for a write as long as it takes. The server may take a minute to read a list, so this is well past that.</summary>
    private const int WriteSeconds = 120;
    private const int MaxPages = 100;

    public async Task<AdminTvSourcesSettings> SettingsAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        Parse<AdminTvSourcesSettings>(await Get(lease, AdminTvAvailability.SettingsPath, ct).ConfigureAwait(false));

    // --- Sources ----------------------------------------------------------------

    /// <summary>Every channel source. A server without live channels answers 501.</summary>
    public async Task<IReadOnlyList<AdminTvSourceRecord>> SourcesAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        Items(await Get(lease, Sources, ct).ConfigureAwait(false), Source);

    public async Task<AdminTvSourceRecord> SourceAsync(MonitorAuthorityLease lease, string id, CancellationToken ct = default) =>
        Source(await Get(lease, Of(Sources, id), ct).ConfigureAwait(false));

    public async Task<AdminTvSourceRecord> CreateSourceAsync(MonitorAuthorityLease lease, JsonObject body, CancellationToken ct = default) =>
        Source(await Post(lease, Sources, body, ct).ConfigureAwait(false));

    public async Task<AdminTvSourceRecord> UpdateSourceAsync(MonitorAuthorityLease lease, AdminTvSourceRecord source, JsonObject patch, CancellationToken ct = default) =>
        Source(await client.AdminTvSourcesSendAsync(lease, HttpMethod.Patch, Of(Sources, source.Id), patch, Validator(source), seconds: WriteSeconds, ct: ct).ConfigureAwait(false));

    public Task DeleteSourceAsync(MonitorAuthorityLease lease, AdminTvSourceRecord source, CancellationToken ct = default) =>
        client.AdminTvSourcesSendAsync(lease, HttpMethod.Delete, Of(Sources, source.Id), ifMatch: Validator(source), seconds: WriteSeconds, ct: ct);

    /// <summary>Tries a source that is not stored yet.</summary>
    public async Task<AdminTvSourcesTestResult> TestDraftAsync(MonitorAuthorityLease lease, JsonObject body, CancellationToken ct = default) =>
        Parse<AdminTvSourcesTestResult>(await Post(lease, Sources + "/test", body, ct).ConfigureAwait(false));

    /// <summary>Tries a stored source with the address the server holds for it.</summary>
    public async Task<AdminTvSourcesTestResult> TestSourceAsync(MonitorAuthorityLease lease, string id, CancellationToken ct = default) =>
        Parse<AdminTvSourcesTestResult>(await Post(lease, Of(Sources, id) + "/test", null, ct).ConfigureAwait(false));

    /// <summary>
    /// Queues a read of the source and answers its job at once. With <paramref name="force"/>, what it reads is applied even when it would mark most
    /// of the channels unlisted.
    /// </summary>
    public async Task<AdminTvSourcesJob> RefreshSourceAsync(MonitorAuthorityLease lease, string id, bool force, CancellationToken ct = default) =>
        Parse<AdminTvSourcesJob>(await Post(lease, Of(Sources, id) + "/refresh" + (force ? "?force=true" : ""), null, ct).ConfigureAwait(false));

    /// <summary>How many channels that are no longer listed a removal window of <paramref name="days"/> would make due.</summary>
    public async Task<long> RemovalDueAsync(MonitorAuthorityLease lease, string id, long days, CancellationToken ct = default) =>
        Number(await Get(lease, Of(Sources, id) + "/removal-due?remove_unlisted_after_days=" + Text(days), ct).ConfigureAwait(false), "removal_due_count");

    /// <summary>One page of a source's groups. A cursor belongs to the search that made it.</summary>
    public async Task<(IReadOnlyList<AdminTvSourcesGroup> Items, string? NextCursor)> GroupsAsync(MonitorAuthorityLease lease, string id, string search,
        string? cursor, CancellationToken ct = default)
    {
        var body = await Get(lease, Of(Sources, id) + "/groups" + Page(GroupPageSize, search, cursor), ct).ConfigureAwait(false);
        var (next, more) = Next(body);
        if (more && (next == null || next == cursor)) throw new InvalidDataException("Invalid source group continuation.");
        return (Items(body, Parse<AdminTvSourcesGroup>), next);
    }

    /// <summary>Counts for the groups named, and only those. A group that has gone is not in the answer.</summary>
    public async Task<IReadOnlyList<AdminTvSourcesGroup>> GroupCountsAsync(MonitorAuthorityLease lease, string id, IReadOnlyList<string> groups, CancellationToken ct = default) =>
        Items(await client.AdminTvSourcesSendAsync(lease, HttpMethod.Post, Of(Sources, id) + "/groups/lookup", new JsonObject { ["groups"] = Strings(groups) },
            mayRefresh: true, ct: ct).ConfigureAwait(false), Parse<AdminTvSourcesGroup>, "groups");

    /// <summary>The tuners that answer on the server's network.</summary>
    public async Task<IReadOnlyList<AdminTvSourcesTuner>> DiscoverTunersAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        Items(await Post(lease, Sources + "/tuner/discover", null, ct).ConfigureAwait(false), Parse<AdminTvSourcesTuner>);

    /// <summary>The id of the source, or guide source, that is read from this very address already; null when none is.</summary>
    public async Task<string?> LookupAsync(MonitorAuthorityLease lease, bool guide, string url, CancellationToken ct = default)
    {
        var body = await client.AdminTvSourcesSendAsync(lease, HttpMethod.Post, (guide ? Guides : Sources) + "/lookup", new JsonObject { ["url"] = url }, ct: ct).ConfigureAwait(false);
        return NullIfEmpty(body["id"]?.GetValue<string>());
    }

    // --- Guide sources ------------------------------------------------------------

    public async Task<IReadOnlyList<AdminTvGuideSourceRecord>> GuideSourcesAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        Items(await Get(lease, Guides, ct).ConfigureAwait(false), Guide);

    public async Task<AdminTvGuideSourceRecord> GuideSourceAsync(MonitorAuthorityLease lease, string id, CancellationToken ct = default) =>
        Guide(await Get(lease, Of(Guides, id), ct).ConfigureAwait(false));

    public async Task<AdminTvGuideSourceRecord> CreateGuideSourceAsync(MonitorAuthorityLease lease, JsonObject body, CancellationToken ct = default) =>
        Guide(await Post(lease, Guides, body, ct).ConfigureAwait(false));

    public async Task<AdminTvGuideSourceRecord> UpdateGuideSourceAsync(MonitorAuthorityLease lease, AdminTvGuideSourceRecord source, JsonObject patch, CancellationToken ct = default) =>
        Guide(await client.AdminTvSourcesSendAsync(lease, HttpMethod.Patch, Of(Guides, source.Id), patch, Validator(source), seconds: WriteSeconds, ct: ct).ConfigureAwait(false));

    public Task DeleteGuideSourceAsync(MonitorAuthorityLease lease, AdminTvGuideSourceRecord source, CancellationToken ct = default) =>
        client.AdminTvSourcesSendAsync(lease, HttpMethod.Delete, Of(Guides, source.Id), ifMatch: Validator(source), seconds: WriteSeconds, ct: ct);

    /// <summary>As <see cref="RefreshSourceAsync"/>: forced, a guide is published even when it would drop most of what there is.</summary>
    public async Task<AdminTvSourcesJob> RefreshGuideSourceAsync(MonitorAuthorityLease lease, string id, bool force, CancellationToken ct = default) =>
        Parse<AdminTvSourcesJob>(await Post(lease, Of(Guides, id) + "/refresh" + (force ? "?force=true" : ""), null, ct).ConfigureAwait(false));

    /// <summary>One page of the channels a guide names, kept to those holding <paramref name="search"/>.</summary>
    public async Task<(IReadOnlyList<AdminTvSourcesGuideChannel> Items, string? NextCursor)> GuideChannelsAsync(MonitorAuthorityLease lease, string id, string search,
        string? cursor, CancellationToken ct = default)
    {
        var body = await Get(lease, Of(Guides, id) + "/channels" + Page(GuideChannelPageSize, search, cursor), ct).ConfigureAwait(false);
        return (Items(body, Parse<AdminTvSourcesGuideChannel>), Next(body).Cursor);
    }

    // --- Jobs and streams ---------------------------------------------------------

    /// <summary>
    /// A refresh job, or null when the server does not know it. Unknown is not failed: a finished job is kept for an hour, and another server may
    /// hold it.
    /// </summary>
    public async Task<AdminTvSourcesJob?> JobAsync(MonitorAuthorityLease lease, string id, CancellationToken ct = default)
    {
        try { return Parse<AdminTvSourcesJob>(await Get(lease, Of(Root + "/jobs", id), ct).ConfigureAwait(false)); }
        catch (ApiException error) when (error.StatusCode == 404) { return null; }
    }

    public async Task<AdminTvSourcesStreams> StreamsAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        Parse<AdminTvSourcesStreams>(await Get(lease, Root + "/streams", ct).ConfigureAwait(false));

    /// <summary>Stops a stream, and every viewer's session on it. It ends once the stream's place is free.</summary>
    public Task StopStreamAsync(MonitorAuthorityLease lease, string ingestId, CancellationToken ct = default) =>
        Post(lease, Of(Root + "/streams", ingestId) + "/stop", null, ct);

    /// <summary>How live channels have arrived and played in the last days, the worst first.</summary>
    public async Task<AdminTvSourcesPerformance> PerformanceAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        Parse<AdminTvSourcesPerformance>(await Get(lease, Root + "/live/performance", ct).ConfigureAwait(false));

    /// <summary>Sets how far behind live a channel's viewers start; null leaves it to the server.</summary>
    public Task SetDelayAsync(MonitorAuthorityLease lease, string channelId, long? seconds, CancellationToken ct = default) =>
        client.AdminTvSourcesSendAsync(lease, HttpMethod.Put, Of(Root + "/channels", channelId) + "/delay", new JsonObject { ["fixed_delay_seconds"] = seconds },
            mayRefresh: true, seconds: WriteSeconds, ct: ct);

    // --- Names and counts of other pages ------------------------------------------

    /// <summary>A channel's name. A channel that is gone answers 404.</summary>
    public async Task<string> ChannelNameAsync(MonitorAuthorityLease lease, string id, CancellationToken ct = default) =>
        (await Get(lease, Of(Root + "/channels", id), ct).ConfigureAwait(false))["name"]?.GetValue<string>() ?? "";

    /// <summary>How many enabled channels of a source share their number with another enabled one.</summary>
    public async Task<long> SharedNumbersAsync(MonitorAuthorityLease lease, string sourceId, CancellationToken ct = default) =>
        Number((await Get(lease, Root + "/channels?limit=1&source_id=" + Uri.EscapeDataString(sourceId) + "&shares_number=true", ct).ConfigureAwait(false))["counts"] as JsonObject, "matching");

    public async Task<AdminTvSourcesReach> ReachAsync(MonitorAuthorityLease lease, string sourceId, string? cursor, CancellationToken ct = default) =>
        Parse<AdminTvSourcesReach>(await Get(lease, Root + "/access/reach?source_id=" + Uri.EscapeDataString(sourceId)
            + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)) + "&limit=" + Text(ReachPageSize), ct).ConfigureAwait(false));

    /// <summary>The names of the channel collections, by id.</summary>
    public Task<IReadOnlyDictionary<string, string>> CollectionNamesAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        NamesAsync(lease, Root + "/collections?limit=200&summary=true", "name", ct);

    /// <summary>The names of the accounts, by id.</summary>
    public Task<IReadOnlyDictionary<string, string>> UserNamesAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        NamesAsync(lease, "/api/v2/admin/users?limit=200", "username", ct);

    private async Task<IReadOnlyDictionary<string, string>> NamesAsync(MonitorAuthorityLease lease, string path, string member, CancellationToken ct)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var read = 0; read < MaxPages; read++)
        {
            var body = await Get(lease, path + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), ct).ConfigureAwait(false);
            foreach (var item in (body["items"] as JsonArray ?? []).OfType<JsonObject>())
                if (item["id"]?.ToString() is { Length: > 0 } id) names[id] = item[member]?.ToString() ?? "";
            (cursor, var more) = Next(body);
            if (!more) return names;
            // A cursor that repeats would loop for ever.
            if (cursor == null || !seen.Add(cursor)) break;
        }
        throw new InvalidDataException("Invalid name list continuation.");
    }

    // --- Requests -----------------------------------------------------------------

    private Task<JsonObject> Get(MonitorAuthorityLease lease, string path, CancellationToken ct) => client.AdminTvSourcesSendAsync(lease, HttpMethod.Get, path, ct: ct);
    private Task<JsonObject> Post(MonitorAuthorityLease lease, string path, JsonObject? body, CancellationToken ct) =>
        client.AdminTvSourcesSendAsync(lease, HttpMethod.Post, path, body, seconds: WriteSeconds, ct: ct);

    private static AdminTvSourceRecord Source(JsonNode? node) => Parse<AdminTvSourceRecord>(node) with { Raw = (JsonObject)node! };
    private static AdminTvGuideSourceRecord Guide(JsonNode? node) => Parse<AdminTvGuideSourceRecord>(node) with { Raw = (JsonObject)node! };
    private static T Parse<T>(JsonNode? node) => SiloApiClient.AdminTvSourcesParse<T>(node);

    private static IReadOnlyList<T> Items<T>(JsonObject body, Func<JsonNode?, T> parse, string member = "items")
    {
        var nodes = (body[member] as JsonArray)?.ToArray() ?? [];
        // A record keeps its own object, so each is taken out of the answer it came in.
        (body[member] as JsonArray)?.Clear();
        return [.. nodes.Select(parse)];
    }

    private static (string? Cursor, bool More) Next(JsonObject body) =>
        body["page"] is JsonObject page && page["has_more"]?.GetValue<bool>() == true ? (NullIfEmpty(page["next_cursor"]?.GetValue<string>()), true) : (null, false);

    private static long Number(JsonObject? body, string member) => body?[member]?.GetValue<long>() ?? 0;
    private static string Page(int limit, string search, string? cursor) => "?limit=" + Text(limit)
        + (search.Length > 0 ? "&q=" + Uri.EscapeDataString(search) : "") + (cursor != null ? "&cursor=" + Uri.EscapeDataString(cursor) : "");
    private static string Of(string root, string id) => string.IsNullOrWhiteSpace(id) ? throw new ArgumentException("An id is required.", nameof(id)) : root + "/" + Uri.EscapeDataString(id);
    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
    private static string Validator(AdminTvAnySource source) => string.IsNullOrWhiteSpace(source.Etag) || source.Etag.StartsWith("W/", StringComparison.Ordinal)
        ? throw new InvalidDataException("The source came without the validator its write needs.") : source.Etag;

    internal static JsonArray Strings(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add((JsonNode?)JsonValue.Create(value));
        return array;
    }
}
