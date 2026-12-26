using System.Globalization;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The first channels of a collection as viewers are shown them, with the edits on the page (WebUI <c>useCollectionPreview</c>). Saved contents are read
/// from the collection itself; edited ones are put together from its own channels and its groups. The channels shown stay until the next answer.
/// </summary>
public sealed class AdminTvCollectionPreview
{
    /// <summary>Channels the preview shows.</summary>
    public const int Size = 12;
    private const int Read = AdminTvCollectionsApi.PageSize;
    private const int MaxIds = AdminTvCollectionsApi.IdsPerRead;
    /// <summary>Own channels an unsaved preview reads, in as many reads as that takes.</summary>
    private const int MaxOwn = 1000;
    /// <summary>Groups an unsaved preview reads: the first of them fill it.</summary>
    private const int MaxGroups = 12;
    private const int Kept = 20;

    private readonly AdminTvCollectionsModel _page;
    private readonly AdminTvCollectionRead _read = new();
    private readonly Dictionary<string, (IReadOnlyList<AdminTvListChannel> Channels, DateTimeOffset ReadAt)> _answers = new(StringComparer.Ordinal);
    private (string Id, AdminTvCollectionContents Contents, string Order, bool Saved) _of;
    private string? _key;

    internal AdminTvCollectionPreview(AdminTvCollectionsModel page) => _page = page;

    /// <summary>The channels to show; null before the first answer, and when they could not be read.</summary>
    public IReadOnlyList<AdminTvListChannel>? Channels { get; private set; }
    public bool Failed { get; private set; }
    /// <summary>What is shown is of the contents before.</summary>
    public bool IsReading => _read.IsRunning;

    /// <param name="again">What was read before is out of date. The channels shown stay until the answer.</param>
    internal void Follow(string id, AdminTvCollectionContents contents, string order, bool saved, bool again = false)
    {
        if (again) _answers.Clear();
        else if (_key != null && _of.Id == id && ReferenceEquals(_of.Contents, contents) && _of.Order == order && _of.Saved == saved) return;
        _of = (id, contents, order, saved);
        var key = string.Join('\u0001', [id, saved ? "saved" : "edited", order,
            .. contents.ChannelIds.Take(MaxOwn), "\u0002", .. contents.Groups.Take(MaxGroups).SelectMany(group => new[] { group.SourceId, group.Group }),
            "\u0002", .. contents.LeftOut]);
        if (key == _key && !again) return;
        _key = key;
        if (_answers.TryGetValue(key, out var answer) && _page.Time.GetUtcNow() - answer.ReadAt < AdminTvCollectionKept<object>.Fresh)
        {
            _read.Stop();
            Channels = answer.Channels;
            Failed = false;
            return;
        }
        _ = ReadAsync();
    }

    /// <summary>Reads it again, on the server.</summary>
    public Task RetryAsync()
    {
        _answers.Clear();
        return ReadAsync();
    }

    private async Task ReadAsync()
    {
        if (_key is not { } key || _page.Owner is not { } owner) return;
        var of = _of;
        var reading = _read.RunAsync(owner, ct => ReadAsync(_page.Api, owner, of.Id, of.Contents, of.Order, of.Saved, ct), channels =>
        {
            if (_answers.Count >= Kept) _answers.Clear();
            _answers[key] = (channels, _page.Time.GetUtcNow());
            Channels = channels;
            Failed = false;
        }, _ => { Channels = null; Failed = true; });
        _page.Raise();
        if (await reading) _page.Raise();
    }

    internal void Clear()
    {
        _read.Stop();
        _answers.Clear();
        _key = null;
        _of = default;
        Channels = null;
        Failed = false;
    }

    private static async Task<IReadOnlyList<AdminTvListChannel>> ReadAsync(AdminTvCollectionsApi api, MonitorAuthorityLease owner, string id,
        AdminTvCollectionContents contents, string order, bool saved, CancellationToken ct)
    {
        var sort = order == "name" ? "name" : "number";
        Task<AdminTvListPage> PageAsync(AdminTvChannelFilter filter, int limit = Read, string? cursor = null) =>
            api.ChannelsAsync(owner, new(filter with { Available = true }, Listed: true), sort, limit, cursor, ct);
        if (saved && order != "manual") return [.. (await PageAsync(new() { CollectionId = id })).Items.Take(Size)];

        var passed = contents.ChannelIds.Concat(contents.LeftOut).ToHashSet(StringComparer.Ordinal);

        // What a group gives: read on past the channels left out of it, until the preview is full or the group ends.
        async Task<IReadOnlyList<AdminTvListChannel>> SyncedAsync(AdminTvCollectionGroupKey group)
        {
            var rows = new List<AdminTvListChannel>();
            string? cursor = null;
            do
            {
                var page = await PageAsync(new() { SourceId = group.SourceId, SourceGroup = group.Group }, cursor == null ? Read : MaxIds, cursor);
                rows.AddRange(page.Items.Where(channel => !passed.Contains(channel.Id)));
                // A cursor that repeats would loop for ever.
                cursor = page.NextCursor == cursor ? null : page.NextCursor;
            }
            while (cursor != null && rows.Count < Size);
            return rows;
        }

        // In manual order the first ones that are on fill it; sorted, any can.
        async Task<IReadOnlyList<AdminTvListChannel>> OwnAsync()
        {
            var rows = new List<AdminTvListChannel>();
            foreach (var ids in contents.ChannelIds.Take(MaxOwn).Chunk(MaxIds))
            {
                if (order == "manual" && rows.Count >= Size) break;
                rows.AddRange(await api.ChannelsByIdAsync(owner, ids, shownOnly: true, sort, ct));
            }
            return rows;
        }

        async Task<IReadOnlyList<AdminTvListChannel>> HeldAsync() => (await PageAsync(new() { CollectionId = id })).Items;

        var own = OwnAsync();
        var lists = contents.Groups.Count == 0 ? [] : saved ? [HeldAsync()] : contents.Groups.Take(MaxGroups).Select(group => SyncedAsync(group.Key)).ToArray();
        await Task.WhenAll(lists.Prepend(own));
        var synced = lists.SelectMany(list => list.Result).Where(channel => !passed.Contains(channel.Id)).DistinctBy(channel => channel.Id);
        return Order(await own, synced, contents.ChannelIds, order);
    }

    /// <summary>
    /// The first channels in the order viewers see: in manual order its own come first, in the administrator's order, then its groups' by number;
    /// else all of them by number or by name. One without a number is last.
    /// </summary>
    internal static IReadOnlyList<AdminTvListChannel> Order(IEnumerable<AdminTvListChannel> own, IEnumerable<AdminTvListChannel> synced, IReadOnlyList<string> ownOrder, string order)
    {
        var text = StringComparer.Create(AppStrings.FormatCulture, CompareOptions.NumericOrdering);
        IEnumerable<AdminTvListChannel> Sorted(IEnumerable<AdminTvListChannel> channels) => order == "name"
            ? channels.OrderBy(channel => channel.Name, text)
            : channels.OrderBy(channel => string.IsNullOrEmpty(channel.Number)).ThenBy(channel => channel.Number ?? "", text).ThenBy(channel => channel.Name, text);
        if (order != "manual") return [.. Sorted(own.Concat(synced)).Take(Size)];
        var place = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < ownOrder.Count; index++) place.TryAdd(ownOrder[index], index);
        return [.. own.OrderBy(channel => place.GetValueOrDefault(channel.Id, int.MaxValue)).Concat(Sorted(synced)).Take(Size)];
    }
}
