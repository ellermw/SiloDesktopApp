namespace SiloPlayer.Core.Services;

public static class VirtualGridSlotAllocator
{
    /// <summary>
    /// Preserves already-realized items while a bounded card pool grows in batches.
    /// Unassigned indices remain placeholders until the next creation batch.
    /// </summary>
    public static Dictionary<int, T> Assign<T>(IReadOnlyList<T> slots,
        IReadOnlyDictionary<int, T> current, int startIndex, int endIndex,
        Func<T, object?>? boundItem = null, Func<int, object?>? itemAt = null) where T : class
    {
        var retained = new Dictionary<int, T>();
        var retainedSet = new HashSet<T>();
        // Reserve surviving controls before reusing any index. Only the same model instance can move a slot.
        if (boundItem != null && itemAt != null && current.Count > 0)
        {
            var mounted = new Dictionary<object, T>(ReferenceEqualityComparer.Instance);
            foreach (var slot in current.Values)
                if (boundItem(slot) is { } item) mounted.TryAdd(item, slot);
            for (var index = startIndex; index <= endIndex && mounted.Count > 0; index++)
                if (itemAt(index) is { } item && mounted.Remove(item, out var slot))
                {
                    retained.Add(index, slot);
                    retainedSet.Add(slot);
                }
        }
        foreach (var (index, slot) in current)
            if (index >= startIndex && index <= endIndex && !retainedSet.Contains(slot) && retained.TryAdd(index, slot))
                retainedSet.Add(slot);
        var available = new Queue<T>(slots.Where(slot => !retainedSet.Contains(slot)));
        var result = new Dictionary<int, T>();
        for (var index = startIndex; index <= endIndex && result.Count < slots.Count; index++)
        {
            if (retained.TryGetValue(index, out var slot) || available.TryDequeue(out slot))
                result[index] = slot;
        }
        return result;
    }
}
