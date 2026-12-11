using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Core.Services;

/// <summary>
/// The not-yet-placed tail of a collection that is being reconciled in place. It is built once, from the
/// collection as it stood before the first change, and answers "where is the first card still waiting
/// with this ID, and how many waiting cards come before it" without scanning the collection again.
/// </summary>
/// <remarks>
/// A reconcile loop places incoming cards at positions 0, 1, 2 … and takes each card it keeps out of the
/// tail. Everything before the current position is placed, so a waiting card's live index is the current
/// position plus its <see cref="RankOf"/>. IDs are looked up through a dictionary of the waiting cards in
/// their original order, and the rank comes from a Fenwick tree over the original positions, so a lookup
/// costs a hash probe plus a logarithmic integer walk instead of a pass over the collection.
/// </remarks>
public sealed class ReconcileRemainder
{
    private sealed class Bucket
    {
        public readonly List<int> Slots = [];
        public int First;
    }

    private readonly IReadOnlyList<MediaItem> _items;
    private readonly bool[] _taken;
    private readonly int[] _waitingBefore;
    private readonly Dictionary<string, Bucket> _byId;
    private readonly Bucket _noId = new();
    private int _head;

    public ReconcileRemainder(IReadOnlyList<MediaItem> items, IEqualityComparer<string> idComparer)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(idComparer);
        _items = items.ToArray();
        _taken = new bool[_items.Count];
        _byId = new Dictionary<string, Bucket>(idComparer);
        _waitingBefore = new int[_items.Count + 1];
        for (var slot = 0; slot < _items.Count; slot++)
        {
            BucketFor(_items[slot].ContentId, create: true)!.Slots.Add(slot);
            _waitingBefore[slot + 1] = (slot + 1) & -(slot + 1); // every slot waits: a Fenwick tree of ones
        }
    }

    /// <summary>The slot of the first waiting card, or -1 when none is left.</summary>
    public int Head => _head < _items.Count ? _head : -1;

    /// <summary>The card held in a slot.</summary>
    public MediaItem this[int slot] => _items[slot];

    /// <summary>
    /// The first waiting card with this ID, in original order, that <paramref name="accept"/> takes (any when
    /// it is null); -1 when there is none. <paramref name="skipHead"/> leaves out the first waiting card.
    /// </summary>
    public int FindFirst(string? id, Func<MediaItem, bool>? accept = null, bool skipHead = false)
    {
        var bucket = BucketFor(id, create: false);
        if (bucket == null) return -1;
        while (bucket.First < bucket.Slots.Count && _taken[bucket.Slots[bucket.First]]) bucket.First++;
        for (var position = bucket.First; position < bucket.Slots.Count; position++)
        {
            var slot = bucket.Slots[position];
            if (_taken[slot] || (skipHead && slot == _head)) continue;
            if (accept == null || accept(_items[slot])) return slot;
        }
        return -1;
    }

    /// <summary>How many waiting cards come before this one in the original order.</summary>
    public int RankOf(int slot)
    {
        var waiting = 0;
        for (var node = slot; node > 0; node -= node & -node) waiting += _waitingBefore[node];
        return waiting;
    }

    /// <summary>Takes a card out of the tail: it has been kept, moved, replaced or dropped.</summary>
    public void Take(int slot)
    {
        if (_taken[slot]) return;
        _taken[slot] = true;
        for (var node = slot + 1; node < _waitingBefore.Length; node += node & -node) _waitingBefore[node]--;
        while (_head < _items.Count && _taken[_head]) _head++;
    }

    private Bucket? BucketFor(string? id, bool create)
    {
        if (id == null) return _noId;
        if (_byId.TryGetValue(id, out var bucket)) return bucket;
        if (!create) return null;
        bucket = new Bucket();
        _byId[id] = bucket;
        return bucket;
    }
}
