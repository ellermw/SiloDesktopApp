using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Api;

/// <summary>
/// What the schedule section of a virtual channel's page asks for (official Silo Server cd3a4e46d, <c>web/src/pages/admin-tv</c>): the preview of a
/// draft rule, and the shows, seasons, library collections and libraries it is made from. Nothing here writes. What the WebUI keeps between two visits
/// is kept here for as long; make one of these for the app.
/// </summary>
public sealed partial class AdminTvScheduleApi(SiloApiClient client, TimeProvider? time = null)
{
    private static readonly TimeSpan ListFresh = TimeSpan.FromSeconds(30), SearchFresh = TimeSpan.FromSeconds(60), TitleFresh = TimeSpan.FromMinutes(5);
    private const int KeptAnswers = 200;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, (object Answer, DateTimeOffset At, TimeSpan Fresh)> _kept = new(StringComparer.Ordinal);
    private long _epoch;

    /// <summary>What a rule would play, or its counts alone. Nothing is stored. A busy server answers 503.</summary>
    public Task<AdminTvSchedulePreview> PreviewAsync(MonitorAuthorityLease lease, JsonObject rule, CancellationToken ct = default) =>
        // The server gives up after about 20 seconds and says so.
        client.AdminTvChannelsSendAsync<AdminTvSchedulePreview>(lease, HttpMethod.Post, "/api/v2/admin/tv/schedule-rule-preview", rule, mayRefresh: true, seconds: 30, ct: ct);

    /// <param name="again">The answer kept is not good enough: the administrator asked once more.</param>
    public Task<IReadOnlyList<AdminTvSourceCollection>> CollectionsAsync(MonitorAuthorityLease lease, bool again = false, CancellationToken ct = default) =>
        KeptAsync<IReadOnlyList<AdminTvSourceCollection>>(lease, "collections", ListFresh, again, async () =>
            [.. (await ListAsync<CollectionRow>(lease, "/api/v2/admin/collections", ct).ConfigureAwait(false)).Where(row => !string.IsNullOrEmpty(row.Id))
                .Select(row => new AdminTvSourceCollection(row.Id!, row.Title ?? "", row.CollectionType ?? "manual",
                    row.SourceConfig is { } source ? AdminTvSourceCollection.Text(source, "mode") : null,
                    AdminTvSourceCollection.IsUsable(row.CollectionType ?? "manual", row.QueryDefinition)))]);

    /// <summary>Every library. A rule names one by its number.</summary>
    public Task<IReadOnlyList<AdminTvScheduleLibrary>> LibrariesAsync(MonitorAuthorityLease lease, CancellationToken ct = default, bool again = false) =>
        KeptAsync<IReadOnlyList<AdminTvScheduleLibrary>>(lease, "libraries", ListFresh, again, async () =>
        {
            var page = await client.AdminTvChannelsSendAsync<LibraryList>(lease, HttpMethod.Get, "/api/v2/libraries", ct: ct).ConfigureAwait(false);
            if (page.Items is not { } items || page.Page is { HasMore: true } or { NextCursor.Length: > 0 })
                throw new InvalidDataException("The library list was not complete.");
            var libraries = new List<AdminTvScheduleLibrary>(items.Count);
            foreach (var row in items)
            {
                if (!int.TryParse(row?.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    throw new InvalidDataException("The library list came without a library id.");
                libraries.Add(new(id, row!.Name ?? "", row.Type ?? ""));
            }
            return libraries;
        });

    /// <summary>Shows by name. The server finds one by most of a word, not by its first letters.</summary>
    public Task<IReadOnlyList<AdminTvShowHit>> ShowsAsync(MonitorAuthorityLease lease, string search, CancellationToken ct = default) =>
        KeptAsync<IReadOnlyList<AdminTvShowHit>>(lease, "shows:" + search, SearchFresh, false, async () =>
        {
            var body = new JsonObject { ["source"] = "query", ["type"] = "series", ["q"] = search, ["limit"] = 8, ["skip_total"] = true };
            var page = await client.AdminTvChannelsSendAsync<ApiCollectionPage<TitleRow>>(lease, HttpMethod.Post, "/api/v2/catalog/query", body, mayRefresh: true, ct: ct).ConfigureAwait(false);
            return [.. page.Items.Where(row => !string.IsNullOrEmpty(row.ContentId)).Select(row => new AdminTvShowHit(row.ContentId!, row.Title ?? "", row.Year is > 0 ? row.Year : null))];
        });

    /// <summary>The name of a show a stored rule holds the id of.</summary>
    public Task<string> TitleAsync(MonitorAuthorityLease lease, string id, CancellationToken ct = default) =>
        KeptAsync(lease, "title:" + id, TitleFresh, false, async () =>
            (await client.AdminTvChannelsSendAsync<TitleRow>(lease, HttpMethod.Get, "/api/v2/catalog/items/" + Uri.EscapeDataString(id), ct: ct).ConfigureAwait(false)).Title ?? "");

    /// <summary>The numbers of a show's seasons; 0 is its specials.</summary>
    public Task<IReadOnlyList<int>> SeasonsAsync(MonitorAuthorityLease lease, string id, CancellationToken ct = default) =>
        KeptAsync<IReadOnlyList<int>>(lease, "seasons:" + id, TitleFresh, false, async () =>
            [.. (await ListAsync<SeasonRow>(lease, "/api/v2/catalog/series/" + Uri.EscapeDataString(id) + "/seasons", ct).ConfigureAwait(false)).Select(row => row.SeasonNumber)]);

    private async Task<IReadOnlyList<T>> ListAsync<T>(MonitorAuthorityLease lease, string path, CancellationToken ct)
    {
        var page = await client.AdminTvChannelsSendAsync<ApiCollectionPage<T>>(lease, HttpMethod.Get, path, ct: ct).ConfigureAwait(false);
        // These lists come whole. Part of one would say of the rest that it is gone.
        return page.Page is { HasMore: true } ? throw new InvalidDataException("The list came without its end.") : page.Items;
    }

    /// <summary>An answer that is still good, at once; else a new one. Answers belong to the administrator who asked.</summary>
    private async Task<T> KeptAsync<T>(MonitorAuthorityLease lease, string key, TimeSpan fresh, bool again, Func<Task<T>> read) where T : class
    {
        lease.ThrowIfRetired();
        lock (_kept)
        {
            if (_epoch != lease.Epoch) { _kept.Clear(); _epoch = lease.Epoch; }
            if (!again && _kept.TryGetValue(key, out var kept) && _time.GetUtcNow() - kept.At < kept.Fresh) return (T)kept.Answer;
        }
        var answer = await read().ConfigureAwait(false);
        lock (_kept)
        {
            if (_epoch != lease.Epoch) return answer;
            if (_kept.Count >= KeptAnswers)
                foreach (var old in _kept.Where(pair => _time.GetUtcNow() - pair.Value.At >= pair.Value.Fresh).Select(pair => pair.Key).ToArray()) _kept.Remove(old);
            if (_kept.Count < KeptAnswers || _kept.ContainsKey(key)) _kept[key] = (answer, _time.GetUtcNow(), fresh);
        }
        return answer;
    }

    private sealed record CollectionRow
    {
        public string? Id { get; init; }
        public string? Title { get; init; }
        public string? CollectionType { get; init; }
        public JsonElement? QueryDefinition { get; init; }
        public JsonElement? SourceConfig { get; init; }
    }

    private sealed record LibraryList(IReadOnlyList<LibraryRow?>? Items, ApiPageInfo? Page);

    private sealed record LibraryRow
    {
        public string? Id { get; init; }
        public string? Name { get; init; }
        public string? Type { get; init; }
    }

    private sealed record TitleRow
    {
        public string? ContentId { get; init; }
        public string? Title { get; init; }
        public int? Year { get; init; }
    }

    private sealed record SeasonRow
    {
        public int SeasonNumber { get; init; }
    }
}
