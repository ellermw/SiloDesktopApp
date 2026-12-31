using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Api;

/// <summary>A channel's images: its logo, and one that shows over the picture in place of it.</summary>
public enum AdminTvChannelImage { Logo, OnScreenLogo }

/// <summary>
/// The operations of one channel's page (official Silo Server cd3a4e46d, <c>web/src/api/v2/adminTv.ts</c>, <c>adminTvLive.ts</c>). Every call runs
/// under a captured lease; a guarded write carries the validator its record was last answered with.
/// </summary>
public sealed class AdminTvChannelPageApi(SiloApiClient client)
{
    private const string Root = "/api/v2/admin/tv";
    private const int MaxPages = 100;
    /// <summary>What the server takes as a channel image.</summary>
    public const int ImageMaxBytes = 10 * 1024 * 1024;
    /// <summary>How long the ratings the library uses are good for.</summary>
    private static readonly TimeSpan RatingsFresh = TimeSpan.FromMinutes(5);

    private readonly object _ratingsGate = new();
    private (long Epoch, long At, IReadOnlyList<string> Ratings)? _ratings;

    public async Task<AdminTvHeldChannel> ReadAsync(MonitorAuthorityLease lease, string id, CancellationToken ct = default) =>
        Held(id, await client.AdminTvChannelPageSendAsync<AdminTvChannelRecord>(lease, HttpMethod.Get, Channel(id), ct: ct).ConfigureAwait(false));

    public async Task<AdminTvChannelOnAir> OnAirAsync(MonitorAuthorityLease lease, string id, CancellationToken ct) =>
        (await client.AdminTvChannelPageSendAsync<AdminTvChannelOnAir>(lease, HttpMethod.Get, Channel(id) + "/on-air", seconds: 5, ct: ct).ConfigureAwait(false)).Body;

    // Include disabled channels. A name is not an identity: show candidates, never adopt one automatically.
    internal async Task<AdminTvListPage> FindCreatedAsync(MonitorAuthorityLease lease, string name)
    {
        const int limit = 5;
        var page = await new AdminTvChannelsApi(client).ChannelsAsync(lease, new() { Q = name }, AdminTvChannelSort.Newest, limit, ct: lease.Token).ConfigureAwait(false);
        if (page.Counts.ReportedMatching is not { } matching || page.Items.Count != Math.Min(limit, matching) || (page.NextCursor != null) != (matching > limit))
            throw new InvalidDataException("The channel search returned inconsistent results.");
        return page;
    }

    /// <summary>Creates a channel. Its rule and its collections, when the body has them, are stored with it or not at all.</summary>
    public async Task<AdminTvWrittenChannel> CreateAsync(MonitorAuthorityLease lease, JsonObject body, CancellationToken ct = default)
    {
        // A channel created on with a rule is built before the answer.
        var (channel, _) = await client.AdminTvChannelPageSendAsync<AdminTvChannelRecord>(lease, HttpMethod.Post, Root + "/channels", body, seconds: 60, ct: ct).ConfigureAwait(false);
        if (channel.Id == "new" || !AdminRouteCatalog.IsValid(new AdminRouteRequest(AdminRoute.TvChannelEditor) { Segments = [channel.Id] }))
            throw new InvalidDataException("The created channel came without a usable id.");
        return new(new(channel, Validator(channel.Etag)), channel.Warnings ?? []);
    }

    public async Task<AdminTvWrittenChannel> UpdateAsync(MonitorAuthorityLease lease, AdminTvHeldChannel channel, JsonObject patch, CancellationToken ct = default)
    {
        var (written, etag) = await client.AdminTvChannelPageSendAsync<AdminTvChannelRecord>(lease, HttpMethod.Patch, Channel(channel.Value.Id), patch, Validator(channel.Etag), ct: ct).ConfigureAwait(false);
        return new(Held(channel.Value.Id, new(written, etag)), written.Warnings ?? []);
    }

    public async Task<AdminTvWrittenChannel> PutRuleAsync(MonitorAuthorityLease lease, AdminTvHeldChannel channel, JsonObject rule, CancellationToken ct = default)
    {
        var (written, etag) = await client.AdminTvChannelPageSendAsync<RuleWritten>(lease, HttpMethod.Put, Channel(channel.Value.Id) + "/schedule-rule", rule, Validator(channel.Etag), ct: ct).ConfigureAwait(false);
        if (written.Channel is not { } record) throw new InvalidDataException("The schedule was answered without its channel.");
        return new(Held(channel.Value.Id, new(record, etag)), written.Warnings ?? []);
    }

    /// <summary>Replaces the set of collections that list the channel. It takes no validator: the channel's does not cover it.</summary>
    public async Task<AdminTvChannelRecord> PutCollectionsAsync(MonitorAuthorityLease lease, string id, IReadOnlyCollection<string> collectionIds, CancellationToken ct = default) =>
        Checked(id, (await client.AdminTvChannelPageSendAsync<AdminTvChannelRecord>(lease, HttpMethod.Put, Channel(id) + "/collections",
            new JsonObject { ["collection_ids"] = AdminTvChannelDraft.Ids(collectionIds) }, ct: ct).ConfigureAwait(false)).Body);

    /// <summary>Change just this membership. On a stale collection, rebuild once from the latest order.</summary>
    internal async Task SetMembershipAsync(MonitorAuthorityLease lease, AdminTvChannelRecord channel, string id, bool add, CancellationToken ct)
    {
        PathId(id);
        var collections = new AdminTvChannelsApi(client);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var collection = await collections.CollectionAsync(lease, id, ct).ConfigureAwait(false);
                if (collection.Id != id || collection.ChannelIds is not { } ids)
                    throw new InvalidDataException("The collection came without its full channel list.");
                if (ids.Contains(channel.Id) == add) return;
                if (!add && channel.Live != null)
                {
                    // The collection validator doesn't cover source refreshes. Check again on each attempt,
                    // without adopting this channel's validator for the rest of the save.
                    var live = (await ReadAsync(lease, channel.Id, ct).ConfigureAwait(false)).Value.Live;
                    if (live == null || string.IsNullOrWhiteSpace(live.Source.Id) || live.SourceGroup is { } group &&
                        collection.Groups?.Any(item => item.SourceId == live.Source.Id && item.Group == group) == true)
                        throw new ApiException("precondition_failed", "The channel’s source or synced group changed.", 412);
                }
                if (!System.Net.Http.Headers.EntityTagHeaderValue.TryParse(collection.Etag, out var tag) || tag.IsWeak || tag.Tag == "*")
                    throw new InvalidDataException("The collection came without a strong validator.");
                var next = add ? ids.Append(channel.Id) : ids.Where(item => item != channel.Id);
                AdminTvListCollection written;
                try { written = await collections.ReplaceCollectionChannelsAsync(lease, collection, next.ToArray(), ct).ConfigureAwait(false); }
                catch (ApiException error) when (error.StatusCode == 412 && attempt == 0) { continue; }
                if (written.Id != id) throw new InvalidDataException("The server answered for a different collection.");
                return;
            }
            catch (ApiException error) when (!add && error.StatusCode == 404)
            {
                // The collection can disappear before either its read or its guarded replacement.
                var latest = (await ReadAsync(lease, channel.Id, ct).ConfigureAwait(false)).Value;
                if (latest.CollectionIds is { } memberships && !memberships.Contains(id)) return;
                throw new ApiException("precondition_failed", "The collection membership could not be confirmed.", 412);
            }
        }
    }

    /// <summary>Uploads an image, replacing the one the channel has. A file the server cannot read is refused at <c>body.image</c>.</summary>
    public async Task<AdminTvHeldChannel> PutImageAsync(MonitorAuthorityLease lease, AdminTvHeldChannel channel, AdminTvChannelImage which, AdminTvImageFile image, CancellationToken ct = default) =>
        Held(channel.Value.Id, await client.AdminTvChannelPageSendImageAsync<AdminTvChannelRecord>(lease, Image(channel.Value.Id, which), image, Validator(channel.Etag), ct).ConfigureAwait(false));

    /// <summary>Removes an image. The answer has no validator, though the channel's moved: read the channel again before its next guarded write.</summary>
    public Task DeleteImageAsync(MonitorAuthorityLease lease, AdminTvHeldChannel channel, AdminTvChannelImage which, CancellationToken ct = default) =>
        client.AdminTvChannelsSendNoContentAsync(lease, HttpMethod.Delete, Image(channel.Value.Id, which), Validator(channel.Etag), ct);

    public Task DeleteAsync(MonitorAuthorityLease lease, AdminTvHeldChannel channel, CancellationToken ct = default) =>
        client.AdminTvChannelsSendNoContentAsync(lease, HttpMethod.Delete, Channel(channel.Value.Id), Validator(channel.Etag), ct);

    /// <summary>The next free number and, with <paramref name="number"/>, which channels have that one.</summary>
    public async Task<AdminTvChannelNumberUse> NumbersAsync(MonitorAuthorityLease lease, string number, CancellationToken ct = default) =>
        (await client.AdminTvChannelPageSendAsync<AdminTvChannelNumberUse>(lease, HttpMethod.Get,
            Root + "/channel-numbers" + (number.Length > 0 ? "?number=" + Uri.EscapeDataString(number) : ""), ct: ct).ConfigureAwait(false)).Body;

    /// <summary>Every collection, without the channels it holds.</summary>
    public async Task<IReadOnlyList<AdminTvOfferedCollection>> CollectionsAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        var all = new List<AdminTvOfferedCollection>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var read = 0; read < MaxPages; read++)
        {
            var (page, _) = await client.AdminTvChannelPageSendAsync<ApiCollectionPage<AdminTvOfferedCollection>>(lease, HttpMethod.Get,
                Root + "/collections?limit=200&summary=true" + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), ct: ct).ConfigureAwait(false);
            all.AddRange(page.Items);
            if (page.Page is not { HasMore: true }) return all;
            // A cursor that repeats would loop for ever, and the list read so far is not the whole list.
            cursor = page.Page.NextCursor;
            if (string.IsNullOrEmpty(cursor) || !seen.Add(cursor)) break;
        }
        throw new InvalidDataException("Invalid collection list continuation.");
    }

    /// <summary>The ratings the library uses, for the rating menu. They are read once every five minutes at most.</summary>
    public async Task<IReadOnlyList<string>> RatingsAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        lock (_ratingsGate)
            if (_ratings is { } held && held.Epoch == lease.Epoch && Environment.TickCount64 - held.At < RatingsFresh.TotalMilliseconds) return held.Ratings;
        var (filters, _) = await client.AdminTvChannelPageSendAsync<Filters>(lease, HttpMethod.Get, "/api/v2/catalog/filters?type=video&skip_technical=true", ct: ct).ConfigureAwait(false);
        var ratings = filters.ContentRatings ?? [];
        lock (_ratingsGate) _ratings = (lease.Epoch, Environment.TickCount64, ratings);
        return ratings;
    }

    // Only a complete answer can establish that Live is off and the viewer check can be skipped.
    private sealed record ViewerSettings
    {
        public required bool Enabled { get; init; }
        public required bool LiveEnabled { get; init; }
    }

    public async Task<AdminTvListSettings> SettingsAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        var (settings, _) = await client.AdminTvChannelPageSendAsync<ViewerSettings>(lease, HttpMethod.Get, AdminTvAvailability.SettingsPath, ct: ct).ConfigureAwait(false);
        return new() { Enabled = settings.Enabled, LiveEnabled = settings.LiveEnabled };
    }

    /// <summary>Who is watching a live channel now.</summary>
    public async Task<AdminTvListStreams> StreamsAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        (await client.AdminTvChannelPageSendAsync<AdminTvListStreams>(lease, HttpMethod.Get, Root + "/streams", ct: ct).ConfigureAwait(false)).Body;

    /// <summary>The live channel as its source's list has it, or null when it is not there.</summary>
    public async Task<AdminTvStation?> StationAsync(MonitorAuthorityLease lease, string sourceId, string channelId, CancellationToken ct = default) =>
        (await client.AdminTvChannelPageSendAsync<ApiCollectionPage<AdminTvStation>>(lease, HttpMethod.Get,
            Root + "/sources/" + PathId(sourceId) + "/channels?limit=1&channel_id=" + Uri.EscapeDataString(channelId), ct: ct).ConfigureAwait(false))
        .Body.Items.FirstOrDefault(station => station.ChannelId == channelId);

    private static string Channel(string id) => Root + "/channels/" + PathId(id);
    private static string Image(string id, AdminTvChannelImage which) => Channel(id) + (which == AdminTvChannelImage.Logo ? "/logo" : "/on-screen-logo");
    private static string PathId(string id) => string.IsNullOrWhiteSpace(id) || id is "." or ".." ? throw new ArgumentException("A valid id is required.", nameof(id)) : Uri.EscapeDataString(id);
    private static AdminTvChannelRecord Checked(string id, AdminTvChannelRecord record) => record.Id == id ? record
        : throw new InvalidDataException("The server answered for a different channel.");
    private static AdminTvHeldChannel Held(string id, ApiResponse<AdminTvChannelRecord> answer) =>
        new(Checked(id, answer.Body), Validator(answer.ETag, answer.Body.Etag));

    /// <summary>The strong validator of an answer: of its header, or of its body where something on the way weakened the header or left it out.</summary>
    private static string Validator(params ReadOnlySpan<string?> etags)
    {
        foreach (var etag in etags)
            if (!string.IsNullOrWhiteSpace(etag) && etag != "*" && !etag.StartsWith("W/", StringComparison.Ordinal)) return etag;
        throw new InvalidDataException("The channel came without the validator its write needs.");
    }

    private sealed record RuleWritten
    {
        public AdminTvChannelRecord? Channel { get; init; }
        public IReadOnlyList<string>? Warnings { get; init; }
    }

    private sealed record Filters
    {
        public IReadOnlyList<string>? ContentRatings { get; init; }
    }
}
