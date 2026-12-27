namespace SiloPlayer.Core.Services.Tv;

/// <summary>A block of rows as the grid draws it: its rows over the time held for them, every row tiling that time.</summary>
/// <param name="Offset">Where its first row is in the list.</param>
public sealed record SheetBlock(int Offset, IReadOnlyList<GuideRow> Rows, long StartMs, long EndMs, string? LineupRevision)
{
    public GuideSpan Held => new(StartMs, EndMs);
}

/// <summary>
/// What the Full Guide draws: a list of <see cref="Total"/> rows of which only some are read. The grid lays out every row from
/// the count alone and draws a row it has no channel for as a placeholder; nothing walks the list to learn it. Rows are read in
/// blocks, and each block holds its own span of time. A sheet never changes; the blocks, rows and cells that brought no news
/// are the same objects as in the sheet before it.
/// </summary>
public sealed class GuideSheet
{
    private readonly Dictionary<int, SheetBlock> _byNumber = [];
    private Dictionary<string, int>? _byChannel;

    internal GuideSheet(int total, IReadOnlyList<SheetBlock> blocks, string? lineupRevision, GuideSpan held)
    {
        Total = total;
        Blocks = blocks;
        LineupRevision = lineupRevision;
        Held = held;
        foreach (var block in blocks)
        {
            var last = (block.Offset + Math.Max(block.Rows.Count, 1) - 1) / GuideBlock.RowCount;
            for (var number = block.Offset / GuideBlock.RowCount; number <= last; number++) _byNumber.TryAdd(number, block);
        }
    }

    /// <summary>Rows in the list.</summary>
    public int Total { get; }
    /// <summary>The read blocks near the screen, in list order.</summary>
    public IReadOnlyList<SheetBlock> Blocks { get; }
    public string? LineupRevision { get; }
    /// <summary>The time held for the rows on screen.</summary>
    public GuideSpan Held { get; }

    /// <summary>Every row of the list is in the sheet: a channel it does not have is not in the list.</summary>
    public bool IsWhole => Blocks.Sum(block => block.Rows.Count) >= Total;

    /// <summary>Every row read, in list order.</summary>
    public IEnumerable<GuideRow> Rows => Blocks.SelectMany(block => block.Rows);

    /// <summary>The block that holds a row; null when it is not read.</summary>
    public SheetBlock? BlockAt(int row)
        => row >= 0 && _byNumber.TryGetValue(row / GuideBlock.RowCount, out var block) && row >= block.Offset && row < block.Offset + block.Rows.Count ? block : null;

    public GuideRow? RowAt(int row) => BlockAt(row) is { } block ? block.Rows[row - block.Offset] : null;

    /// <summary>Where a channel is in the list, when its row is read.</summary>
    public int? IndexOf(string channelId)
    {
        if (_byChannel == null)
        {
            var found = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var block in Blocks)
                for (var at = 0; at < block.Rows.Count; at++) found.TryAdd(block.Rows[at].Channel.Id, block.Offset + at);
            _byChannel = found;
        }
        return _byChannel.TryGetValue(channelId, out var row) ? row : null;
    }

    public GuideRow? RowOf(string channelId) => IndexOf(channelId) is { } row ? RowAt(row) : null;
}
