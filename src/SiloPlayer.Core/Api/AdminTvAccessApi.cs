using System.Text.Json;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Core.Api;

/// <summary>
/// The operations of the Live access cards (official Silo Server cd3a4e46d, <c>web/src/api/v2/adminTvAccess.ts</c>). Every call runs under a
/// captured lease over the bounded acting-admin transport: a write is sent once and only with the strong validator of its read.
/// </summary>
public sealed class AdminTvAccessApi(SiloApiClient client)
{
    private const string Root = "/api/v2/admin/tv";
    public const int SourceGroupPageSize = 50;
    public const int ChannelPageSize = 20;
    private const int MaxPages = 100;

    public async Task<AdminTvAccessSettings> SettingsAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        Read<AdminTvAccessSettings>((await client.AdminResourceSendAsync(lease, HttpMethod.Get, AdminTvAvailability.SettingsPath, ct: ct).ConfigureAwait(false)).Body);

    public async Task<AdminTvAccessRead> AccessAsync(MonitorAuthorityLease lease, AdminTvAccessSubjectRef subject, CancellationToken ct = default) =>
        Allowances(await client.AdminResourceSendAsync(lease, HttpMethod.Get, subject.Path, ct: ct).ConfigureAwait(false));

    /// <summary>Replaces the subject's whole set of allowances, guarded by the validator its read handed back.</summary>
    public async Task<AdminTvAccessRead> ReplaceAsync(MonitorAuthorityLease lease, AdminTvAccessSubjectRef subject, string? etag,
        IReadOnlyList<AdminTvAccessTarget> targets, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?> { ["allowances"] = targets.Select(target => target.ToBody()).ToArray() };
        return Allowances(await client.AdminResourceSendAsync(lease, HttpMethod.Put, subject.Path, body, AdminValidators.RequireStrong(etag), ct).ConfigureAwait(false));
    }

    public async Task<AdminTvAccessExplanation> ExplainAsync(MonitorAuthorityLease lease, string userId, string profileId, string? channelId,
        CancellationToken ct = default)
    {
        var path = Root + "/access/explain?user_id=" + Uri.EscapeDataString(userId) + "&profile_id=" + Uri.EscapeDataString(profileId) +
            (string.IsNullOrEmpty(channelId) ? "" : "&channel_id=" + Uri.EscapeDataString(channelId));
        return Read<AdminTvAccessExplanation>((await client.AdminResourceSendAsync(lease, HttpMethod.Get, path, ct: ct).ConfigureAwait(false)).Body);
    }

    /// <summary>Every live source by name. The list is bounded and read whole.</summary>
    public Task<IReadOnlyList<AdminTvAccessOption>> SourcesAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        WholeAsync(lease, Root + "/sources", ct);

    /// <summary>Every channel collection by name, without the channels it holds.</summary>
    public Task<IReadOnlyList<AdminTvAccessOption>> CollectionsAsync(MonitorAuthorityLease lease, CancellationToken ct = default) =>
        WholeAsync(lease, Root + "/collections?summary=true", ct);

    /// <summary>A live source's groups whose name holds <paramref name="search"/>. The channels in no group are not a group an allowance can name.</summary>
    public async Task<AdminTvAccessOptionPage> SourceGroupsAsync(MonitorAuthorityLease lease, string sourceId, string search, string? cursor,
        CancellationToken ct = default)
    {
        var path = Root + "/sources/" + Uri.EscapeDataString(sourceId) + "/groups?limit=" + SourceGroupPageSize +
            (search.Length == 0 ? "" : "&q=" + Uri.EscapeDataString(search)) + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
        var body = (await client.AdminResourceSendAsync(lease, HttpMethod.Get, path, ct: ct).ConfigureAwait(false)).Body;
        var items = Items(body).Select(row => row.Text("name")).Where(name => name.Length > 0)
            .Select(name => new AdminTvAccessOption(name, name)).ToArray();
        return new(items, Next(body));
    }

    /// <summary>The channels whose name or number holds <paramref name="search"/>, twenty at a time, in lineup order.</summary>
    public async Task<AdminTvAccessOptionPage> ChannelsAsync(MonitorAuthorityLease lease, string search, string? cursor, CancellationToken ct = default)
    {
        var path = Root + "/channels?sort=number&limit=" + ChannelPageSize + (search.Length == 0 ? "" : "&q=" + Uri.EscapeDataString(search)) +
            (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
        var body = (await client.AdminResourceSendAsync(lease, HttpMethod.Get, path, ct: ct).ConfigureAwait(false)).Body;
        var items = Items(body).Select(row => new AdminTvAccessOption(row.Text("id"), row.Text("name"),
            row.Text("number") is { Length: > 0 } number ? number : null)).ToArray();
        return new(items, Next(body));
    }

    private async Task<IReadOnlyList<AdminTvAccessOption>> WholeAsync(MonitorAuthorityLease lease, string path, CancellationToken ct)
    {
        var all = new List<AdminTvAccessOption>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var count = 0; count < MaxPages; count++)
        {
            var page = cursor == null ? path : path + (path.Contains('?') ? "&" : "?") + "cursor=" + Uri.EscapeDataString(cursor);
            var body = (await client.AdminResourceSendAsync(lease, HttpMethod.Get, page, ct: ct).ConfigureAwait(false)).Body;
            all.AddRange(Items(body).Select(row => new AdminTvAccessOption(row.Text("id"), row.Text("name"))));
            cursor = Next(body);
            if (cursor == null) return all;
            if (!seen.Add(cursor)) throw new InvalidDataException("Repeated collection continuation.");
        }
        throw new InvalidDataException("The list exceeds the desktop bound.");
    }

    private static IEnumerable<JsonElement> Items(JsonElement body) => body.Member("items") is { ValueKind: JsonValueKind.Array } items
        ? items.EnumerateArray() : throw new InvalidDataException("Invalid Live list.");

    private static string? Next(JsonElement body) =>
        body.Member("page") is { } page && page.Flag("has_more") && page.Text("next_cursor") is { Length: > 0 } next ? next : null;

    private static T Read<T>(JsonElement body) where T : class =>
        body.Deserialize<T>() ?? throw new InvalidDataException("Empty Live access response.");

    private static AdminTvAccessRead Allowances(AdminResourceResponse response)
    {
        if (response.Body.Member("allowances") is not { ValueKind: JsonValueKind.Array }) throw new InvalidDataException("Invalid Live permissions.");
        return new(Read<AdminTvAccessAllowances>(response.Body), response.ETag);
    }
}
