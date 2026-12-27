using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Core.Services;

public static class VirtualGridSlotAllocator
{
    /// <summary>
    /// Preserves already-realized items while a bounded card pool grows in batches.
    /// Unassigned indices remain placeholders until the next creation batch.
    /// </summary>
    public static Dictionary<int, T> Assign<T>(IReadOnlyList<T> slots,
        IReadOnlyDictionary<int, T> current, int startIndex, int endIndex,
        Func<T, object?>? boundItem = null, Func<int, object?>? itemAt = null, int? focusedIndex = null) where T : class
    {
        var retained = new Dictionary<int, T>();
        var retainedSet = new HashSet<T>();
        // Reserve exact instances first, then titles whose rendered metadata changed.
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
            if (mounted.Count > 0)
            {
                var byId = new Dictionary<string, T>(StringComparer.Ordinal);
                foreach (var (item, slot) in mounted)
                    if (item is MediaItem { ContentId: { Length: > 0 } id }) byId.TryAdd(id, slot);
                for (var index = startIndex; index <= endIndex && byId.Count > 0; index++)
                    if (!retained.ContainsKey(index) && itemAt(index) is MediaItem { ContentId: { } id } && byId.Remove(id, out var slot))
                    {
                        retained.Add(index, slot);
                        retainedSet.Add(slot);
                    }
            }

            // If the focused title left the range, rebind its control in place instead of recycling it at the edge.
            if (focusedIndex is int position && current.TryGetValue(position, out var focused) && !retainedSet.Contains(focused)
                && retained.Remove(position, out var displaced))
                retainedSet.Remove(displaced);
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
