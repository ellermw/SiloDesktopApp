using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The details of a collection as the form holds them (WebUI <c>CollectionDetails</c>).</summary>
/// <param name="Order"><c>manual</c>, <c>number</c> or <c>name</c>.</param>
public sealed record AdminTvCollectionDetails(string Name, bool DefaultVisible, string Order)
{
    /// <summary>The orders a collection can have, as its menu lists them.</summary>
    public static IReadOnlyList<string> Orders { get; } = ["manual", "number", "name"];

    public static AdminTvCollectionDetails Of(AdminTvCollectionRecord record) => new(record.Name, record.DefaultVisible, record.ChannelOrder);

    /// <summary>Only what differs from the record.</summary>
    public JsonObject PatchOf(AdminTvCollectionRecord stored)
    {
        var patch = new JsonObject();
        if (Name.Trim() is var name && name != stored.Name) patch["name"] = name;
        if (DefaultVisible != stored.DefaultVisible) patch["default_visible"] = DefaultVisible;
        if (Order != stored.ChannelOrder) patch["channel_order"] = Order;
        return patch;
    }

    public bool Differs(AdminTvCollectionRecord stored) => Name.Trim() != stored.Name || DefaultVisible != stored.DefaultVisible || Order != stored.ChannelOrder;
}

/// <summary>
/// Everything a collection holds, as its page edits it (WebUI <c>collectionContents.ts</c>): its own channels in the administrator's order, the
/// source groups it keeps in sync, and the channels of those groups it does not hold. A channel of its own is never left out.
/// </summary>
public sealed record AdminTvCollectionContents(IReadOnlyList<string> ChannelIds, IReadOnlyList<AdminTvCollectionGroup> Groups, IReadOnlyList<string> LeftOut)
{
    public static AdminTvCollectionContents Of(AdminTvCollectionRecord record) => new(record.ChannelIds, record.Groups, record.LeftOutChannelIds);

    public bool IsEmpty => ChannelIds.Count == 0 && Groups.Count == 0;

    // Newly chosen or restored groups start with the source's total, before own and left-out channels are deducted.
    private IReadOnlyDictionary<AdminTvCollectionGroupKey, long> AddedCounts { get; init; } = new Dictionary<AdminTvCollectionGroupKey, long>();
    internal bool CountsPending { get; private init; }

    /// <summary>The same channels and groups. What a group counts now is the server's, not an edit.</summary>
    public bool SameAs(AdminTvCollectionContents other) =>
        (ReferenceEquals(ChannelIds, other.ChannelIds) || ChannelIds.SequenceEqual(other.ChannelIds, StringComparer.Ordinal))
        && (ReferenceEquals(Groups, other.Groups) || Groups.Select(group => group.Key).SequenceEqual(other.Groups.Select(group => group.Key)))
        && (ReferenceEquals(LeftOut, other.LeftOut)
            || LeftOut.Count == other.LeftOut.Count && LeftOut.Order(StringComparer.Ordinal).SequenceEqual(other.LeftOut.Order(StringComparer.Ordinal), StringComparer.Ordinal));

    /// <summary>Adds channels at the end of its own, each once. One it left out is held again.</summary>
    public AdminTvCollectionContents WithOwn(IEnumerable<string> ids)
    {
        var held = new HashSet<string>(StringComparer.Ordinal);
        var channels = ChannelIds.Concat(ids).Where(held.Add).ToArray();
        return this with { ChannelIds = channels, LeftOut = [.. LeftOut.Where(id => !held.Contains(id))] };
    }

    /// <summary>Starts keeping groups in sync, but for those it keeps already.</summary>
    public AdminTvCollectionContents WithGroups(IEnumerable<AdminTvCollectionGroup> groups)
    {
        var held = Groups.Select(group => group.Key).ToHashSet();
        var added = groups.Where(group => held.Add(group.Key)).ToArray();
        var counts = new Dictionary<AdminTvCollectionGroupKey, long>(AddedCounts);
        foreach (var group in added) counts[group.Key] = group.ChannelCount;
        return this with { Groups = [.. Groups, .. added], AddedCounts = counts };
    }

    /// <summary>Keep the original source totals in case the latest record no longer has a shelved group.</summary>
    internal AdminTvCollectionContents ForShelf(AdminTvCollectionRecord previous, AdminTvCollectionKnown known)
    {
        var totals = previous.Groups.ToDictionary(group => group.Key, group => group.ChannelCount + group.LeftOutCount);
        foreach (var id in previous.ChannelIds)
        {
            // An unread own channel could belong to any group. Leave unknown totals pending rather than guess.
            if (!known.TryGroup(id, out var key)) return this;
            if (key is { } group && totals.ContainsKey(group)) totals[group]++;
        }
        var counts = new Dictionary<AdminTvCollectionGroupKey, long>(AddedCounts);
        foreach (var (key, total) in totals) counts[key] = total;
        return this with { AddedCounts = counts };
    }

    /// <summary>Apply membership differences once, relative to the server's counts, not to a previous draft.</summary>
    internal AdminTvCollectionContents Counted(AdminTvCollectionRecord record, AdminTvCollectionKnown known)
    {
        if (Groups.Count == 0) return this;
        var saved = record.Groups.ToDictionary(group => group.Key);
        if (Groups.Any(group => !saved.ContainsKey(group.Key) && !AddedCounts.ContainsKey(group.Key)))
            return this with { CountsPending = true };
        var totals = Groups.ToDictionary(group => group.Key, group => saved.GetValueOrDefault(group.Key)
            ?? group with { ChannelCount = AddedCounts[group.Key], LeftOutCount = 0 });
        var adding = totals.Keys.Any(key => !saved.ContainsKey(key));
        var pending = false;

        void Adjust(IReadOnlyList<string> before, IReadOnlyList<string> after, bool excluded)
        {
            var was = before.ToHashSet(StringComparer.Ordinal);
            var now = after.ToHashSet(StringComparer.Ordinal);
            foreach (var id in was.Union(now))
            {
                if (!adding && was.Contains(id) == now.Contains(id)) continue;
                if (!known.TryGroup(id, out var key)) { pending = true; continue; }
                if (key == null || !totals.TryGetValue(key.Value, out var group) || group.IsMissing) continue;
                var delta = (saved.ContainsKey(key.Value) && was.Contains(id) ? 1 : 0) - (now.Contains(id) ? 1 : 0);
                if (delta != 0) totals[key.Value] = group with
                {
                    ChannelCount = group.ChannelCount + delta,
                    LeftOutCount = group.LeftOutCount - (excluded ? delta : 0),
                };
            }
        }

        Adjust(record.ChannelIds, ChannelIds, false);
        Adjust(record.LeftOutChannelIds, LeftOut, true);
        // A source can change between the count and the channel read.
        pending |= totals.Values.Any(group => group.ChannelCount < 0 || group.LeftOutCount < 0);
        return this with { Groups = [.. Groups.Select(group => totals[group.Key])], CountsPending = pending };
    }

    /// <summary>
    /// Stops keeping a group in sync. Kept, the channels it has now become the collection's own, but for the ones left out; either way none of them is
    /// left out of anything any more.
    /// </summary>
    /// <param name="ids">The channels the group has now, as far as they are known.</param>
    public AdminTvCollectionContents WithoutGroup(AdminTvCollectionGroupKey group, IReadOnlyCollection<string> ids, bool keep, IEnumerable<string>? exclusions = null)
    {
        var its = ids.ToHashSet(StringComparer.Ordinal);
        if (exclusions != null) its.UnionWith(exclusions);
        var groups = Groups.Where(held => held.Key != group).ToArray();
        var rest = this with
        {
            Groups = groups,
            // With no group left there is nothing to be left out of, known channel or not.
            LeftOut = groups.Length == 0 ? [] : [.. LeftOut.Where(id => !its.Contains(id))],
        };
        if (!keep) return rest;
        var leftOut = LeftOut.ToHashSet(StringComparer.Ordinal);
        return rest.WithOwn(ids.Where(id => !leftOut.Contains(id)));
    }

    /// <summary>Leaves a channel out of the group it comes from, or puts it back.</summary>
    /// <param name="group">The group, when it is known: its counts follow.</param>
    public AdminTvCollectionContents WithLeftOut(string id, AdminTvCollectionGroupKey? group, bool leftOut)
    {
        if (LeftOut.Contains(id, StringComparer.Ordinal) == leftOut) return this;
        var by = leftOut ? 1 : -1;
        return this with
        {
            LeftOut = leftOut ? [.. LeftOut, id] : [.. LeftOut.Where(held => held != id)],
            Groups = [.. Groups.Select(held => held.Key != group ? held : held with
            {
                ChannelCount = Math.Max(0, held.ChannelCount - by), LeftOutCount = Math.Max(0, held.LeftOutCount + by),
            })],
        };
    }

    /// <summary>Moves one of its own channels to another place.</summary>
    public AdminTvCollectionContents WithMoved(int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= ChannelIds.Count || to >= ChannelIds.Count) return this;
        var channels = ChannelIds.ToList();
        var id = channels[from];
        channels.RemoveAt(from);
        channels.Insert(to, id);
        return this with { ChannelIds = channels };
    }

    public AdminTvCollectionContents WithoutOwn(IReadOnlySet<string> ids) => this with { ChannelIds = [.. ChannelIds.Where(id => !ids.Contains(id))] };
}
