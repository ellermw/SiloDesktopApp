using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>
/// A block of the Full Guide as it was read: one page of rows of a list over one stretch of time, every row tiling it. It is
/// the unit the guide reads, keeps and drops, so what is on screen is one or two requests at any lineup size.
/// </summary>
public sealed record GuideBlock
{
    /// <summary>The most rows one guide page gives.</summary>
    public const int RowCount = 50;

    /// <summary>The list it is of (<see cref="TvListFilter.Key"/>).</summary>
    public required string ListKey { get; init; }
    /// <summary>Which block: rows <c>Number * RowCount</c> on.</summary>
    public required int Number { get; init; }
    /// <summary>Where its first row is in the list.</summary>
    public required int Offset { get; init; }
    /// <summary>How many rows the list holds in all.</summary>
    public required int Total { get; init; }
    public required IReadOnlyList<GuideRow> Rows { get; init; }
    public required long StartMs { get; init; }
    public required long EndMs { get; init; }
    public string? LineupRevision { get; init; }
    /// <summary>The order of a search's matches. It can change as programs end, independently of the lineup.</summary>
    public string? SearchRevision { get; init; }
    public bool SearchPartial { get; init; }

    /// <summary>What to hold when <paramref name="next"/> comes for <paramref name="held"/>: the same object for whatever brings no news.</summary>
    internal static GuideBlock Merge(GuideBlock held, GuideBlock next)
    {
        var known = new Dictionary<string, GuideRow>(held.Rows.Count, StringComparer.Ordinal);
        foreach (var row in held.Rows) known[row.Channel.Id] = row;
        var rows = new GuideRow[next.Rows.Count];
        var same = rows.Length == held.Rows.Count;
        for (var at = 0; at < rows.Length; at++)
        {
            rows[at] = GuideRow.Of(next.Rows[at].Channel, [.. next.Rows[at].Cells], known.GetValueOrDefault(next.Rows[at].Channel.Id));
            same = same && ReferenceEquals(rows[at], held.Rows[at]);
        }
        next = next with { Rows = same ? held.Rows : rows };
        return next.Equals(held) ? held : next;
    }

    internal bool? FavoriteOf(string channelId)
    {
        foreach (var row in Rows)
            if (row.Channel.Id == channelId) return row.Channel.Favorite;
        return null;
    }

    internal GuideBlock WithFavorite(string channelId, bool favorite)
    {
        for (var at = 0; at < Rows.Count; at++)
        {
            var row = Rows[at];
            if (row.Channel.Id != channelId) continue;
            if (row.Channel.Favorite == favorite) return this;
            var rows = Rows.ToArray();
            rows[at] = row.With(row.Channel with { Favorite = favorite });
            return this with { Rows = rows };
        }
        return this;
    }
}

/// <summary>Reads one block (WebUI <c>readGuideBlock</c>).</summary>
internal static class GuideBlockReader
{
    // A row cut short in time is read again from where it ended. Each pass moves forward by at least one cell, so this only
    // bounds a server that keeps answering less than it was asked for.
    private const int MaxPasses = 12;

    /// <summary>One page of the guide over a window, <paramref name="limit"/> rows from <paramref name="at"/>.</summary>
    public delegate Task<TvGuidePage> PageReader(DateTimeOffset start, DateTimeOffset end, int limit, TvPageAt at, CancellationToken ct);

    /// <summary>
    /// The block's page of channels over its stretch, and the rest of the stretch for rows the server cut short in time. A page
    /// the response limits cut to fewer channels goes on by its cursor for the rows still missing, never further: the next
    /// block is the next block's read. <paramref name="answered"/> gets the server's time as the first page arrives; the rest
    /// can take a while, and that is not the clocks being apart.
    /// </summary>
    public static async Task<GuideBlock> ReadAsync(PageReader readPage, string listKey, int number, GuideSpan span, Action<DateTimeOffset>? answered, CancellationToken ct)
    {
        var offset = number * GuideBlock.RowCount;
        var order = new List<TvChannel>();
        var cells = new Dictionary<string, List<GuideCell>>(StringComparer.Ordinal);
        TvGuidePage? first = null;
        var partial = false;
        var from = span.FromMs;
        for (var pass = 0; pass < MaxPasses && from < span.ToMs; pass++)
        {
            // A later pass reads the rows the first one found, no more.
            var wanted = pass == 0 ? GuideBlock.RowCount : order.Count;
            if (wanted == 0) break;
            var got = 0;
            var end = span.ToMs;
            var at = TvPageAt.Offset(offset);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var page = await readPage(DateTimeOffset.FromUnixTimeMilliseconds(from), DateTimeOffset.FromUnixTimeMilliseconds(span.ToMs), wanted - got, at, ct).ConfigureAwait(false);
                if (first == null)
                {
                    first = page;
                    answered?.Invoke(page.ServerTime);
                }
                // Every page of a block is of one lineup: a row read under two would hold another channel's time.
                else if (page.LineupRevision != first.LineupRevision || page.SearchRevision != first.SearchRevision) throw new TvLineupMovedException();
                partial |= page.SearchPartial;
                end = Math.Min(end, page.End.ToUnixTimeMilliseconds());
                foreach (var item in page.Items)
                {
                    var id = item.Channel.Id;
                    if (!cells.TryGetValue(id, out var row))
                    {
                        if (pass > 0) continue;
                        cells.Add(id, item.Cells.Select(cell => GuideCell.Of(id, cell, page.Summaries)).ToList());
                        order.Add(item.Channel);
                        continue;
                    }
                    foreach (var cell in item.Cells) GuideJoin.Append(id, row, GuideCell.Of(id, cell, page.Summaries));
                }
                got += page.Items.Count;
                if (got >= wanted || page.Items.Count == 0 || page.Page is not { HasMore: true, NextCursor: { Length: > 0 } cursor }) break;
                at = TvPageAt.Cursor(cursor);
            }
            if (end <= from) break;
            from = end;
        }

        var rows = new GuideRow[order.Count];
        for (var index = 0; index < rows.Length; index++)
        {
            var id = order[index].Id;
            var row = cells[id];
            // Time no pass reached is shown as nothing scheduled, so every row tiles the stretch.
            var covered = row.Count > 0 ? row[^1].EndMs : span.FromMs;
            if (covered < span.ToMs) GuideJoin.Append(id, row, GuideCell.Gap(id, covered, span.ToMs));
            rows[index] = new(order[index], row.ToArray());
        }
        var opened = first?.Position?.Offset ?? offset;
        return new()
        {
            ListKey = listKey,
            Number = number,
            Offset = opened,
            Total = first?.Position?.Total ?? opened + rows.Length,
            Rows = rows,
            StartMs = span.FromMs,
            EndMs = span.ToMs,
            LineupRevision = first?.LineupRevision,
            SearchRevision = first?.SearchRevision,
            SearchPartial = partial,
        };
    }

    /// <summary>The blocks that hold a run of rows.</summary>
    public static GuideRange OfRows(GuideRange rows) => new(Math.Max(0, rows.From) / GuideBlock.RowCount, Math.Max(0, Math.Max(rows.From, rows.To)) / GuideBlock.RowCount);

    /// <summary>The last block of a list. An empty list has one, which says that it is empty.</summary>
    public static int Last(int total) => Math.Max(0, (total + GuideBlock.RowCount - 1) / GuideBlock.RowCount - 1);
}
