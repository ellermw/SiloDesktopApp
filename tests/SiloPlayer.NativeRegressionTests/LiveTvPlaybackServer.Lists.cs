using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

// What the player's channel list reads, over the same channels and by the server's own rules: the filters, the search, the places a
// list can be opened at and the cursors that lead on from there.
internal sealed partial class LiveTvPlaybackServer
{
    /// <summary>What a channel of the list has on.</summary>
    internal sealed record Airing(string? Title, string? Mark = null, bool Unlisted = false);

    internal sealed class ChannelLists
    {
        internal required Func<Channel, Airing> OnAir { get; init; }
        internal IReadOnlyList<(string Id, string Name, string[] Channels)> Collections { get; init; } = [];
        /// <summary>A search that holds this word also finds this channel, by a program three hours from now.</summary>
        internal (string Word, string ChannelId, string Title) Later { get; init; } = ("", "", "");
        internal volatile bool Fails, Partial, GroupsOffline;
        /// <summary>What each read of a page of rows named, without its size and its artwork.</summary>
        internal ConcurrentQueue<string> Asked { get; } = new();
        internal DateTimeOffset Opened { get; } = DateTimeOffset.UtcNow;
        internal DateTimeOffset LaterAt => new DateTimeOffset(Opened.Year, Opened.Month, Opened.Day, Opened.Hour, 30, 0, TimeSpan.Zero).AddHours(3);
        internal (string Name, int Count)[]? Groups { get; set; }
    }

    /// <summary>Null: the server has the player's own routes and no lists.</summary>
    internal ChannelLists? Lists { get; init; }

    private (int Status, object? Body, string? Problem)? AnswerList(Call call, NameValueCollection query)
    {
        if (Lists is not { } lists || call.Method != "GET") return null;
        switch (call.Path)
        {
            case "/api/v2/tv/collections":
                return (200, new { items = lists.Collections.Select(one => new { id = one.Id, name = one.Name, channel_count = one.Channels.Length, hidden = false }).ToArray(), lineup_revision = Revision }, null);
            case "/api/v2/tv/groups":
                if (lists.GroupsOffline) return (503, null, "dependency_unavailable");
                lists.Groups ??= [.. Channels.Where(channel => channel.Group != null).GroupBy(channel => channel.Group!).OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => (group.Key, group.Count()))];
                return (200, new { items = lists.Groups.Select(one => new { name = one.Name, channel_count = one.Count }).ToArray(), page = new { has_more = false }, lineup_revision = Revision }, null);
            // How long a list is: asked for with its first channel.
            case "/api/v2/tv/channels" when query["around"] == null && query["offset"] == null && query["limit"] == "1":
                var counted = ListOf(lists, query);
                return (200, new { items = counted.Take(1).Select(Of).ToArray(), position = new { offset = 0, total = counted.Count }, lineup_revision = Revision }, null);
            case "/api/v2/tv/on-now" when query["channel_id"] == null: break;
            case "/api/v2/tv/guide": break;
            default: return null;
        }
        lists.Asked.Enqueue(string.Join('&', query.AllKeys.Where(key => key is not ("limit" or "logo_width")).OrderBy(key => key, StringComparer.Ordinal).Select(key => key + "=" + query[key])));
        if (lists.Fails) return (500, null, "internal");
        var list = ListOf(lists, query);
        var limit = int.Parse(query["limit"] ?? "50", CultureInfo.InvariantCulture);
        var from = 0;
        if (query["cursor"] is { } cursor)
        {
            // "f:120" goes on from there, "b:120" ends there.
            var at = int.Parse(cursor.AsSpan(2), CultureInfo.InvariantCulture);
            from = cursor[0] == 'b' ? Math.Max(0, at - limit) : at;
            if (cursor[0] == 'b') limit = at - from;
        }
        else if (query["around"] is { } around)
        {
            var index = list.FindIndex(channel => channel.Id == around);
            if (index < 0) return (404, null, "not_found");
            from = Math.Max(0, Math.Min(index - limit / 2, list.Count - limit));
        }
        else if (query["from_number"] is { } number)
        {
            var wanted = NumberOf(number);
            var index = list.FindIndex(channel => NumberOf(channel.Number) >= wanted);
            from = index < 0 ? Math.Max(0, list.Count - limit) : index;
        }
        else if (query["offset"] is { } offset) from = int.Parse(offset, CultureInfo.InvariantCulture);
        var page = list.Skip(from).Take(limit).ToArray();
        var to = from + page.Length;
        if (call.Path == "/api/v2/tv/guide")
        {
            var start = DateTimeOffset.Parse(query["start"]!, CultureInfo.InvariantCulture);
            var end = DateTimeOffset.Parse(query["end"]!, CultureInfo.InvariantCulture);
            IEnumerable<object> Cells(Channel channel)
            {
                var at = start;
                if (channel.Id == lists.Later.ChannelId && lists.LaterAt >= start && lists.LaterAt < end)
                {
                    if (at < lists.LaterAt) yield return new { start_at = at, end_at = lists.LaterAt, status = "unavailable" };
                    var until = lists.LaterAt.AddHours(1);
                    at = until < end ? until : end;
                    yield return new { start_at = lists.LaterAt, end_at = at, status = "program", program = new
                        { id = "later", channel_id = channel.Id, media_item_id = "later-item", title = lists.Later.Title, start_at = lists.LaterAt, end_at = until, categories = Array.Empty<string>(), is_live = false, is_new = false } };
                }
                if (at < end) yield return new { start_at = at, end_at = end, status = "unavailable" };
            }
            return (200, new { items = page.Select(channel => new { channel = Of(channel), cells = Cells(channel) }), start, end,
                position = new { offset = from, total = list.Count }, page = new { has_more = to < list.Count }, lineup_revision = Revision,
                server_time = DateTimeOffset.UtcNow, timezone = "UTC", utc_offsets = Array.Empty<object>() }, null);
        }
        return (200, new
        {
            items = page.Select(channel => ItemOf(lists, channel, query["q"])).ToArray(),
            page = new { has_more = to < list.Count, next_cursor = to < list.Count ? "f:" + to : null },
            position = new { offset = from, total = list.Count, previous_cursor = from > 0 ? "b:" + from : null },
            lineup_revision = Revision, server_time = DateTimeOffset.UtcNow, search_partial = query["q"] != null && lists.Partial,
        }, null);
    }

    private static double NumberOf(string number) => double.Parse(number.Replace('-', '.'), CultureInfo.InvariantCulture);

    private List<Channel> ListOf(ChannelLists lists, NameValueCollection query)
    {
        IEnumerable<Channel> list = Channels;
        if (query["collection_id"] is { } collection)
        {
            var held = lists.Collections.First(one => one.Id == collection).Channels;
            list = list.Where(channel => held.Contains(channel.Id));
        }
        if (query["favorites_only"] != null) list = list.Where(channel => channel.Favorite);
        if (query["group"] is { } group) list = list.Where(channel => channel.Group == group);
        if (query["q"] is { } q)
            list = list.Where(channel => channel.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || channel.Number == q
                || lists.OnAir(channel).Title?.Contains(q, StringComparison.OrdinalIgnoreCase) == true || IsLater(lists, channel, q));
        return [.. list];
    }

    private static bool IsLater(ChannelLists lists, Channel channel, string? q)
        => q != null && lists.Later.Word.Length > 0 && channel.Id == lists.Later.ChannelId && q.Contains(lists.Later.Word, StringComparison.OrdinalIgnoreCase);

    private JsonObject ItemOf(ChannelLists lists, Channel channel, string? q)
    {
        var said = JsonSerializer.SerializeToNode(Of(channel))!.AsObject();
        if (IsLater(lists, channel, q))
            said["matched"] = JsonSerializer.SerializeToNode(new { by = "upcoming", program_title = lists.Later.Title, program_id = "later", program_start_at = lists.LaterAt, program_end_at = lists.LaterAt.AddHours(1) });
        var item = new JsonObject { ["channel"] = said };
        var airing = lists.OnAir(channel);
        if (airing.Title == null)
        {
            item["reason"] = "no_program";
            return item;
        }
        // Each channel's programs begin at their own minutes, the same ones in every answer.
        var seed = channel.Id.Aggregate(7, (sum, letter) => (sum * 31 + letter) % 9973);
        var from = lists.Opened.AddMinutes(-(3 + seed % 41));
        item["now"] = new JsonObject
        {
            ["program"] = JsonSerializer.SerializeToNode(new
            {
                id = "p-" + channel.Id, channel_id = channel.Id, start_at = from, end_at = lists.Opened.AddMinutes(19 + seed * 7 % 71), title = airing.Title, categories = Array.Empty<string>(),
                is_live = airing.Mark == "live", is_new = airing.Mark == "new", is_premiere = airing.Mark == "premiere", listing = airing.Unlisted ? "none" : "guide",
            }),
        };
        return item;
    }
}
