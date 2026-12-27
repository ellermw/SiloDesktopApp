using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

/// <summary>
/// The operations of "One channel per genre" (official Silo Server cd3a4e46d, <c>web/src/pages/admin-tv/BulkGenreDialog.tsx</c>,
/// <c>web/src/api/v2/adminTv.ts</c>). Every call runs under a captured lease on the transport of Live TV administration, which sends a write once.
/// </summary>
public sealed class AdminTvGenreApi(SiloApiClient client)
{
    /// <summary>What one bulk creation, or its dry run, carries at most.</summary>
    public const int BatchSize = 50;
    public const int ChannelLimit = 500;
    private const string Channels = "/api/v2/admin/tv/channels";
    private const int MaxPages = 100;

    /// <summary>The genres of the movies and shows in the libraries.</summary>
    public async Task<IReadOnlyList<string>> GenresAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        var filters = await client.AdminTvChannelsSendAsync<Filters>(lease, HttpMethod.Get, "/api/v2/catalog/filters?type=video&skip_technical=true", ct: ct)
            .ConfigureAwait(false);
        if (filters.Genres?.Any(string.IsNullOrWhiteSpace) == true) throw new InvalidDataException("Invalid genre name.");
        return filters.Genres ?? [];
    }

    /// <summary>Every virtual channel. A server holds at most 500 of them.</summary>
    public async Task<IReadOnlyList<AdminTvGenreChannel>> ScheduledChannelsAsync(MonitorAuthorityLease lease, CancellationToken ct = default)
    {
        var all = new List<AdminTvGenreChannel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var read = 0; read < MaxPages; read++)
        {
            var path = Channels + "?limit=200&kind=scheduled" + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var page = await client.AdminTvChannelsSendAsync<ChannelList>(lease, HttpMethod.Get, path, ct: ct)
                .ConfigureAwait(false);
            if (page.Items is not { } items || items.Any(channel => string.IsNullOrWhiteSpace(channel?.Name))
                || page.Page is not { HasMore: bool more } info)
                throw new InvalidDataException("Incomplete channel list.");
            all.AddRange(items);
            cursor = info.NextCursor;
            if (!more && string.IsNullOrEmpty(cursor)) return all;
            // A cursor that repeats would loop for ever, and part of the lineup cannot say that a genre has no channel.
            if (!more || string.IsNullOrWhiteSpace(cursor) || !seen.Add(cursor)) break;
        }
        throw new InvalidDataException("Invalid channel list continuation.");
    }

    /// <summary>
    /// Creates up to <see cref="BatchSize"/> channels, all or none. A dry run writes nothing and says what each draft would get.
    /// Drafts that name no number count on from <paramref name="startNumber"/>, or from the server's next free one.
    /// </summary>
    public async Task<IReadOnlyList<AdminTvGenreBulkItem>> BulkCreateAsync(MonitorAuthorityLease lease, IReadOnlyList<JsonObject> drafts,
        bool dryRun, long? startNumber, CancellationToken ct = default)
    {
        if (drafts.Count is 0 or > BatchSize) throw new ArgumentOutOfRangeException(nameof(drafts));
        var items = new JsonArray();
        foreach (var draft in drafts) items.Add((JsonNode)draft.DeepClone());
        var body = new JsonObject { ["dry_run"] = dryRun, ["items"] = items };
        if (startNumber is { } start) body["start_number"] = start;
        // The server gives a dry run and the builds of a write about 45 seconds.
        var answer = await client.AdminTvChannelsSendAsync<BulkResult>(lease, HttpMethod.Post, Channels + "/bulk-create", body,
            mayRefresh: dryRun, seconds: 60, ct: ct).ConfigureAwait(false);
        if (answer.Items is not { } made || made.Count != drafts.Count || made.Any(item => item == null))
            throw new InvalidDataException("The server did not answer for every channel.");
        return made;
    }

    private sealed record Filters
    {
        public List<string>? Genres { get; init; }
    }

    // Unlike the general collection model, an omitted list or has_more must not look like a complete lineup.
    private sealed record ChannelList(List<AdminTvGenreChannel>? Items, ChannelPage? Page);
    private sealed record ChannelPage(bool? HasMore, string? NextCursor = null);

    private sealed record BulkResult
    {
        public List<AdminTvGenreBulkItem>? Items { get; init; }
    }
}
