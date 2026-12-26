using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>One block of an On Now list: its items, where it starts and the list's length.</summary>
public sealed record OnNowBlock(TvList<TvOnNowItem> Items, int Offset, int Total, string? LineupRevision, string? SearchRevision, bool SearchPartial)
{
    /// <summary>What to hold when <paramref name="next"/> comes for <paramref name="held"/>: the same object for each channel whose news is the same.</summary>
    internal static OnNowBlock Merge(OnNowBlock held, OnNowBlock next)
    {
        var known = new Dictionary<string, TvOnNowItem>(StringComparer.Ordinal);
        foreach (var item in held.Items) known[item.Channel.Id] = item;
        return next with
        {
            Items = new(next.Items.Select(item => known.TryGetValue(item.Channel.Id, out var before) && before.Equals(item) ? before : item)),
        };
    }

    internal OnNowBlock WithFavorite(string channelId, bool favorite)
    {
        var at = Items.FindIndex(item => item.Channel.Id == channelId);
        if (at < 0) return this;
        var turned = TvReadCoordinator.Turned(Items[at], channelId, favorite);
        if (ReferenceEquals(turned, Items[at])) return this;
        var items = new TvList<TvOnNowItem>(Items) { [at] = turned };
        return this with { Items = items };
    }
}

/// <summary>Some blocks of an On Now list, as one.</summary>
public sealed record OnNowList
{
    public static readonly OnNowList Nothing = new();

    /// <summary>The list's run read so far, in its order; null until its first block is in.</summary>
    public IReadOnlyList<TvOnNowItem>? Items { get; init; }
    /// <summary>Every block read of the same lineup, in order, past any not in or that failed. Null until a block is in.</summary>
    public IReadOnlyList<TvOnNowItem>? ReadItems { get; init; }
    /// <summary>The list's length by the server's count.</summary>
    public int? Total { get; init; }
    /// <summary>Rows by their place in the whole list, also past gaps.</summary>
    public IReadOnlyDictionary<int, TvOnNowItem> ByPosition { get; init; } = new Dictionary<int, TvOnNowItem>();
    /// <summary>The block each channel came from.</summary>
    public IReadOnlyDictionary<string, int> BlockOf { get; init; } = new Dictionary<string, int>();
    /// <summary>Blocks came from different search results, or repeated a channel.</summary>
    public bool Drifted { get; init; }
    /// <summary>The server had not looked through every program title yet: worth asking again soon.</summary>
    public bool SearchPartial { get; init; }
    /// <summary>When the last answer came (this PC's clock).</summary>
    public DateTimeOffset AnsweredAt { get; init; }
    public bool IsFetching { get; init; }
    /// <summary>What the first block failed with. A failed refresh may still have rows.</summary>
    public Exception? Error { get; init; }
    /// <summary>A block after the first that failed, and what with.</summary>
    public int? FailedBlock { get; init; }
    public Exception? FailedError { get; init; }
    /// <summary>What is given is of the lineup before: the present one is being read.</summary>
    public bool Stale { get; init; }

    /// <summary>How many blocks the run holds.</summary>
    internal int RunBlocks { get; init; }
    /// <summary>Every block asked for has answered or failed.</summary>
    internal bool Settled { get; init; }
}

/// <summary>
/// On Now for some blocks of one list, each one small read opened at the block's place (WebUI <c>useTVOnNowBlocks</c>):
/// the cards on screen or a shelf's first ones, never the whole lineup. Make one for each filter.
/// <para>
/// Blocks are kept by the lineup they were read under, so two lineups' places never stand side by side. After a change
/// the blocks are read under the new lineup and what was shown stays, whole, until as many of the new one's are in (or
/// all have answered): the list does not shrink under the viewer or jump back to its start.
/// </para>
/// <para>
/// Used from one thread, the view's: <c>post</c> queues news from the reads to it (it never runs it in place), and
/// <see cref="Changed"/> is raised there, once however many answers came together. Items whose news did not change are the
/// same objects as before, so the view compares references and touches only what differs.
/// </para>
/// </summary>
public sealed class OnNowBlocks : IDisposable
{
    /// <summary>Rows of a block: the first screen of any lineup is one read.</summary>
    public const int DefaultSize = 50;

    private readonly TvReadCoordinator _reads;
    private readonly Action<Action> _post;
    private readonly SortedDictionary<int, TvRead<OnNowBlock>.TvWatch> _watches = [];
    private IReadOnlyList<int> _asked = [];
    private string _lineupKey = TvLineupRevision.FirstKey;
    // The last list given whole, held while the next lineup's is read.
    private OnNowList? _held;
    private string? _heldKey;
    private int _posted;
    private bool _disposed;

    public OnNowBlocks(TvReadCoordinator reads, TvListFilter filter, Action<Action> post, int size = DefaultSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        _reads = reads;
        Filter = filter;
        Size = size;
        _post = post;
        _reads.LineupChanged += Post;
        _reads.WindowShownChanged += Post;
    }

    public TvListFilter Filter { get; }
    public int Size { get; }
    public OnNowList Current { get; private set; } = OnNowList.Nothing;
    public event Action? Changed;

    /// <summary>
    /// The blocks to read and give, the first of them the one the list stands on. None reads nothing and keeps what is
    /// given. A block no longer named is stopped if it is still being read, and kept a minute for scrolling back.
    /// </summary>
    public void Show(params IReadOnlyList<int> blocks)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_asked.SequenceEqual(blocks)) return;
        _asked = [.. blocks];
        Update();
    }

    /// <summary>Reads every block asked for again. A read already on its way is kept.</summary>
    public void Refresh() => RefreshBlocks(_asked);

    /// <summary>Reads these blocks again, and no other.</summary>
    public void RefreshBlocks(IEnumerable<int> blocks)
    {
        foreach (var block in blocks.Distinct())
            if (_watches.TryGetValue(block, out var watch)) _ = watch.Read.RefreshAsync();
    }

    /// <summary>Reads again the blocks that failed.</summary>
    public void RetryFailed() => RefreshBlocks(_watches.Where(watch => watch.Value.Read.State.Error != null).Select(watch => watch.Key).ToList());

    /// <summary>
    /// Reads the list again whole: its order changed between blocks. The blocks on screen are read now, and those kept from
    /// before are not used again.
    /// </summary>
    public void Reopen()
    {
        _reads.ForgetOnNowBlocks(Filter);
        Refresh();
    }

    /// <summary>The block that holds a place in the list.</summary>
    public int BlockAt(int position) => Math.Max(0, position) / Size;

    private void Post()
    {
        if (Interlocked.Exchange(ref _posted, 1) != 0) return;
        _post(() =>
        {
            Interlocked.Exchange(ref _posted, 0);
            if (!_disposed) Update();
        });
    }

    private void Update()
    {
        // While nobody can see the window the new lineup is owed, as every reload is.
        var key = _watches.Count > 0 && !_reads.WindowShown ? _lineupKey : _reads.LineupKey;
        if (key != _lineupKey)
        {
            _lineupKey = key;
            Release(_watches.Keys.ToList());
        }
        Release(_watches.Keys.Except(_asked).ToList());
        foreach (var block in _asked)
            if (!_watches.ContainsKey(block)) _watches.Add(block, _reads.BlockOfOnNow(Filter, Size, block, _lineupKey).Watch(Post));
        if (_asked.Count == 0) return;

        var next = Settle(Combine());
        if (Same(Current, next)) return;
        Current = next;
        Changed?.Invoke();
    }

    private void Release(List<int> blocks)
    {
        foreach (var block in blocks)
            if (_watches.Remove(block, out var watch)) watch.Dispose();
    }

    /// <summary>What the present lineup's blocks give, or the lineup before in its place while it is not whole.</summary>
    private OnNowList Settle(OnNowList own)
    {
        var whole = own.Items != null && (_held == null || _heldKey == _lineupKey || own.Settled || own.RunBlocks >= _held.RunBlocks);
        if (whole) (_held, _heldKey) = (own, _lineupKey);
        if (_held == null || _heldKey == _lineupKey || own.Error != null) return own;
        return own with
        {
            Items = _held.Items,
            ReadItems = _held.ReadItems,
            Total = _held.Total,
            ByPosition = _held.ByPosition,
            BlockOf = _held.BlockOf,
            SearchPartial = _held.SearchPartial,
            Stale = true,
        };
    }

    /// <summary>The blocks as one list. Of one lineup only: the first block's or, with it not in, the first one in.</summary>
    private OnNowList Combine()
    {
        var states = _asked.Select(block => _watches[block].Read.State).ToList();
        var first = states[0];
        var basis = first.Data ?? states.FirstOrDefault(state => state.Data != null)?.Data;
        var byPosition = new Dictionary<int, TvOnNowItem>();
        var blockOf = new Dictionary<string, int>(StringComparer.Ordinal);
        List<TvOnNowItem>? readItems = basis != null ? [] : null;
        List<TvOnNowItem>? items = first.Data != null ? [] : null;
        var runBlocks = 0;
        var drifted = false;
        for (var at = 0; at < states.Count; at++)
        {
            if (states[at].Data is not { } data || data.LineupRevision != basis!.LineupRevision) continue;
            if (data.SearchRevision != basis.SearchRevision)
            {
                drifted = true;
                continue;
            }
            if (data.Total != basis.Total) drifted = true;
            // A shelf shows only the uninterrupted run; the cards on screen can use a later block though an earlier one failed.
            var contiguous = at == runBlocks;
            if (contiguous) runBlocks++;
            for (var index = 0; index < data.Items.Count; index++)
            {
                var item = data.Items[index];
                if (!blockOf.TryAdd(item.Channel.Id, _asked[at]))
                {
                    drifted = true;
                    continue;
                }
                byPosition[data.Offset + index] = item;
                readItems!.Add(item);
                if (contiguous) items?.Add(item);
            }
        }
        var failedAt = states.FindIndex(1, state => state.Error != null);
        return new()
        {
            Items = items,
            ReadItems = readItems,
            Total = basis?.Total,
            ByPosition = byPosition,
            BlockOf = blockOf,
            Drifted = drifted,
            SearchPartial = basis?.SearchPartial == true,
            AnsweredAt = states.Max(state => state.AnsweredAt),
            IsFetching = states.Any(state => state.IsFetching),
            Error = first.Error,
            FailedBlock = failedAt < 0 ? null : _asked[failedAt],
            FailedError = failedAt < 0 ? null : states[failedAt].Error,
            RunBlocks = runBlocks,
            Settled = states.All(state => state.Data != null || state.Error != null),
        };
    }

    private static bool Same(OnNowList a, OnNowList b)
        => a.Total == b.Total && a.Drifted == b.Drifted && a.SearchPartial == b.SearchPartial && a.AnsweredAt == b.AnsweredAt
            && a.IsFetching == b.IsFetching && ReferenceEquals(a.Error, b.Error) && a.FailedBlock == b.FailedBlock
            && ReferenceEquals(a.FailedError, b.FailedError) && a.Stale == b.Stale && a.RunBlocks == b.RunBlocks && a.Settled == b.Settled
            && SameItems(a.Items, b.Items) && SameItems(a.ReadItems, b.ReadItems) && a.ByPosition.Keys.SequenceEqual(b.ByPosition.Keys);

    private static bool SameItems(IReadOnlyList<TvOnNowItem>? a, IReadOnlyList<TvOnNowItem>? b)
        => ReferenceEquals(a, b) || a != null && b != null && a.Count == b.Count && a.Zip(b).All(pair => ReferenceEquals(pair.First, pair.Second));

    /// <summary>Stops, and lets what is on its way finish for the way back (the page was left).</summary>
    public void Leave() => End(finish: true);

    /// <summary>Stops, and stops what nobody else is waiting for (another filter, another search).</summary>
    public void Dispose() => End(finish: false);

    private void End(bool finish)
    {
        if (_disposed) return;
        _disposed = true;
        _reads.LineupChanged -= Post;
        _reads.WindowShownChanged -= Post;
        foreach (var watch in _watches.Values)
        {
            if (finish) watch.Leave();
            else watch.Dispose();
        }
        _watches.Clear();
    }
}
