namespace SiloPlayer.Core.Services;

/// <summary>
/// The locks one edit sets and clears. The server leaves an item's other locks alone (official #6848), so two people editing one title do not drop each
/// other's.
/// </summary>
public sealed record MetadataLockChange(IReadOnlyList<int> Lock, IReadOnlyList<int> Unlock)
{
    public static MetadataLockChange None { get; } = new([], []);

    /// <summary>One lock set or cleared, as a lock button does.</summary>
    public static MetadataLockChange One(int field, bool locked) => locked ? new([field], []) : new([], [field]);

    public bool IsEmpty => Lock.Count == 0 && Unlock.Count == 0;

    /// <summary>The whole list after this change, for a server that takes nothing less.</summary>
    public int[] ApplyTo(IEnumerable<int> locks) => locks.Except(Unlock).Union(Lock).Order().ToArray();
}
