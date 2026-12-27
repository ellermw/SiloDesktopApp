using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>What a guide cell holds, as this build draws it.</summary>
public enum GuideCellKind
{
    /// <summary>Nothing to show: nothing is scheduled, or the server says something this build does not know.</summary>
    Unavailable,
    Program,
    /// <summary>A run of short programs shown as one entry, with a count and no title.</summary>
    Block,
    /// <summary>A live channel's time that no guide listing covers. The channel plays as always.</summary>
    Unlisted,
}

/// <summary>
/// A stretch of one channel's time in the guide. <see cref="Key"/> is what it is known by, for the selection, the keyboard and
/// drawing: a program by its id and its own start, a block by its own start. The server cuts a cell to the window it is asked
/// for, so where the cell starts names only time with nothing in it.
/// </summary>
public sealed record GuideCell(string Key, long StartMs, long EndMs, TvGuideCell Cell, TvProgramSummary? Summary = null)
{
    public GuideCellKind Kind => KindOf(Cell);

    public TvProgram? Program => Kind == GuideCellKind.Program ? Cell.Program : null;

    public bool Contains(long ms) => ms >= StartMs && ms < EndMs;

    public static GuideCellKind KindOf(TvGuideCell cell) => cell switch
    {
        { Status: "program", Program: { } program } => program.IsUnlisted ? GuideCellKind.Unlisted : GuideCellKind.Program,
        { Status: "block", Block: not null } => GuideCellKind.Block,
        _ => GuideCellKind.Unavailable,
    };

    public static GuideCell Of(string channelId, TvGuideCell cell, IReadOnlyDictionary<string, TvProgramSummary>? summaries = null)
        => new(KeyOf(channelId, cell), cell.StartAt.ToUnixTimeMilliseconds(), cell.EndAt.ToUnixTimeMilliseconds(), cell,
            cell.Program?.MediaItemId is { } item ? summaries?.GetValueOrDefault(item) : null);

    /// <summary>Time with nothing to show.</summary>
    internal static GuideCell Gap(string channelId, long fromMs, long toMs) => Of(channelId, new()
    {
        StartAt = DateTimeOffset.FromUnixTimeMilliseconds(fromMs),
        EndAt = DateTimeOffset.FromUnixTimeMilliseconds(toMs),
        Status = "unavailable",
        Reason = "no_program",
    });

    private static string KeyOf(string channelId, TvGuideCell cell) => KindOf(cell) switch
    {
        GuideCellKind.Program or GuideCellKind.Unlisted => $"{channelId}:program:{cell.Program!.Id}@{cell.Program.StartAt.ToUnixTimeMilliseconds()}",
        GuideCellKind.Block => $"{channelId}:block:{cell.Block!.StartAt.ToUnixTimeMilliseconds()}",
        _ => $"{channelId}:{cell.StartAt.ToUnixTimeMilliseconds()}",
    };

    /// <summary>
    /// The two are drawn alike. A read signs every picture's address again, so an answer that brings no news still brings
    /// another cell; the view takes it, for the address, and draws nothing.
    /// </summary>
    public bool DrawsAs(GuideCell other)
        => ReferenceEquals(this, other) || Key == other.Key && StartMs == other.StartMs && EndMs == other.EndMs
            && Unsigned(Cell).Equals(Unsigned(other.Cell)) && Equals(Unsigned(Summary), Unsigned(other.Summary));

    private static TvGuideCell Unsigned(TvGuideCell cell)
        => cell.Program?.ImageUrl is { } url ? cell with { Program = cell.Program with { ImageUrl = TvImages.Identity(url) } } : cell;

    private static TvProgramSummary? Unsigned(TvProgramSummary? summary) => summary == null ? null : summary with
    {
        BackdropUrl = Unsigned(summary.BackdropUrl),
        PosterUrl = Unsigned(summary.PosterUrl),
        LogoUrl = Unsigned(summary.LogoUrl),
    };

    internal static string? Unsigned(string? url) => url == null ? null : TvImages.Identity(url);
}

/// <summary>A channel and its cells in time order, each starting where the one before ends.</summary>
public sealed class GuideRow(TvChannel channel, IReadOnlyList<GuideCell> cells)
{
    public TvChannel Channel { get; } = channel;
    public IReadOnlyList<GuideCell> Cells { get; } = cells;

    /// <summary>The cell that holds <paramref name="ms"/>, or the nearest one when it is outside the row; -1 for a row without cells.</summary>
    public int IndexAt(long ms)
    {
        if (Cells.Count == 0) return -1;
        var (low, high) = (0, Cells.Count - 1);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (Cells[middle].EndMs <= ms) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    public GuideCell? CellAt(long ms) => IndexAt(ms) is >= 0 and var at ? Cells[at] : null;

    /// <summary>The cells that overlap a span: the first, and the one after the last.</summary>
    public (int From, int End) Within(GuideSpan span)
    {
        if (Cells.Count == 0) return (0, 0);
        var from = IndexAt(span.FromMs);
        var end = from;
        while (end < Cells.Count && Cells[end].StartMs < span.ToMs) end++;
        return (from, end);
    }

    /// <summary>The two channels are drawn alike (see <see cref="GuideCell.DrawsAs"/>).</summary>
    public static bool DrawsAs(TvChannel a, TvChannel b)
        => ReferenceEquals(a, b) || (a with { LogoUrl = GuideCell.Unsigned(a.LogoUrl) }).Equals(b with { LogoUrl = GuideCell.Unsigned(b.LogoUrl) });

    internal GuideRow With(TvChannel channel) => new(channel, Cells);

    /// <summary>
    /// A row of these cells, made of what <paramref name="before"/> has where the news is the same: the same cells, and the
    /// same row when nothing in it differs. The view compares references and touches only what changed.
    /// </summary>
    internal static GuideRow Of(TvChannel channel, List<GuideCell> cells, GuideRow? before)
    {
        if (before == null) return new(channel, cells.ToArray());
        if (before.Channel.Equals(channel)) channel = before.Channel;
        var same = cells.Count == before.Cells.Count;
        var at = 0;
        for (var index = 0; index < cells.Count; index++)
        {
            while (at < before.Cells.Count && before.Cells[at].EndMs <= cells[index].StartMs) at++;
            if (at < before.Cells.Count && cells[index].Equals(before.Cells[at])) cells[index] = before.Cells[at];
            same = same && ReferenceEquals(cells[index], before.Cells[index]);
        }
        return !same ? new(channel, cells.ToArray()) : ReferenceEquals(channel, before.Channel) ? before : before.With(channel);
    }
}

/// <summary>How the parts of a row that were read apart become one (WebUI <c>lib/tv/guide.ts</c>, <c>guideTimeline.ts</c>).</summary>
internal static class GuideJoin
{
    /// <summary>
    /// Joins a cell from a later read onto a row. The rows of one read do not all end at the same instant: a page cut short in
    /// time ends before the pages read ahead of it, so the next pass repeats time some rows already have. Only the part of
    /// <paramref name="next"/> past the row's end is new. It extends the row's last cell when both are the same program, the
    /// usual case of one program cut in two; otherwise it starts where the row ends, so there is neither an overlap nor a hole.
    /// </summary>
    public static void Append(string channelId, List<GuideCell> cells, GuideCell next)
    {
        if (cells.Count == 0)
        {
            cells.Add(next);
            return;
        }
        var last = cells[^1];
        if (next.EndMs <= last.EndMs) return;
        if (next.StartMs <= last.EndMs && IsOneThing(last.Cell, next.Cell))
        {
            cells[^1] = last with { EndMs = next.EndMs, Cell = last.Cell with { EndAt = next.Cell.EndAt } };
            return;
        }
        if (next.StartMs < last.EndMs)
        {
            var cut = next.Cell with { StartAt = DateTimeOffset.FromUnixTimeMilliseconds(last.EndMs) };
            next = GuideCell.Of(channelId, cut) with { Summary = next.Summary };
        }
        // Two cells of a row share no key. No schedule does that; one that changed between two passes of a read might.
        if (cells.Exists(held => held.Key == next.Key)) next = next with { Key = $"{next.Key}@{next.StartMs}" };
        cells.Add(next);
    }

    // Two different blocks side by side are two cells.
    private static bool IsOneThing(TvGuideCell a, TvGuideCell b)
    {
        var kind = GuideCell.KindOf(a);
        return kind == GuideCell.KindOf(b) && kind switch
        {
            GuideCellKind.Program or GuideCellKind.Unlisted => a.Program!.Id == b.Program!.Id && a.Program.StartAt == b.Program.StartAt,
            GuideCellKind.Block => a.Block!.StartAt == b.Block!.StartAt,
            _ => true,
        };
    }

    /// <summary>
    /// Stretches of one block that follow one another, as one timeline. The rows are those of <paramref name="lead"/>, the
    /// stretch the view is at: the lineup as last read where the viewer is looking. A channel another stretch does not have
    /// (the lineup changed between the reads, and a reload is on its way) shows that time as nothing scheduled.
    /// <paramref name="before"/> finds the row a channel was drawn with, so what did not change stays the same object and empty
    /// time keeps its key.
    /// </summary>
    public static SheetBlock Stretches(IReadOnlyList<GuideBlock> parts, GuideBlock lead, Func<string, GuideRow?> before)
    {
        var others = parts.Select(part => ReferenceEquals(part, lead) ? null : ByChannel(part.Rows)).ToList();
        var rows = new GuideRow[lead.Rows.Count];
        for (var at = 0; at < rows.Length; at++)
        {
            var row = lead.Rows[at];
            var id = row.Channel.Id;
            var held = before(id);
            // The usual case: one stretch, drawn as it was read.
            if (parts.Count == 1 && held == null)
            {
                rows[at] = row;
                continue;
            }
            var cells = new List<GuideCell>();
            for (var index = 0; index < parts.Count; index++)
            {
                var part = parts[index];
                var next = others[index] is not { } known ? row.Cells : known.TryGetValue(id, out var found) ? found.Cells : [GuideCell.Gap(id, part.StartMs, part.EndMs)];
                // What starts at or before the row's end can go on with its last cell, or repeat time it has. The rest follows.
                var from = 0;
                for (; from < next.Count && cells.Count > 0 && next[from].StartMs <= cells[^1].EndMs; from++) Append(id, cells, next[from]);
                for (; from < next.Count; from++) cells.Add(next[from]);
            }
            if (held != null) KeepGapKeys(cells, held.Cells);
            rows[at] = GuideRow.Of(row.Channel, cells, held);
        }
        return new(lead.Offset, rows, parts[0].StartMs, parts[^1].EndMs, lead.LineupRevision);
    }

    private static Dictionary<string, GuideRow> ByChannel(IReadOnlyList<GuideRow> rows)
    {
        var found = new Dictionary<string, GuideRow>(rows.Count, StringComparer.Ordinal);
        foreach (var row in rows) found[row.Channel.Id] = row;
        return found;
    }

    /// <summary>
    /// Gives time with nothing to show the key it had. Such a cell has only its start to be known by, and that is wherever the
    /// held time begins: without this a row with nothing scheduled would be a new cell each time a stretch is added or
    /// dropped, and lose the viewer's pick.
    /// </summary>
    private static void KeepGapKeys(List<GuideCell> cells, IReadOnlyList<GuideCell> before)
    {
        HashSet<string>? taken = null;
        var at = 0;
        for (var index = 0; index < cells.Count; index++)
        {
            var cell = cells[index];
            if (cell.Kind != GuideCellKind.Unavailable) continue;
            while (at < before.Count && (before[at].Kind != GuideCellKind.Unavailable || before[at].EndMs <= cell.StartMs)) at++;
            if (at == before.Count) return;
            var same = before[at];
            if (same.StartMs >= cell.EndMs) continue;
            at++;
            if (same.Key == cell.Key) continue;
            taken ??= cells.Select(each => each.Key).ToHashSet(StringComparer.Ordinal);
            if (!taken.Add(same.Key)) continue;
            taken.Remove(cell.Key);
            cells[index] = cell with { Key = same.Key };
        }
    }
}
