using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// What is chosen on the Channels page (WebUI <c>AdminTvChannels</c>). Either channels one by one, at most <see cref="Limit"/>, kept across pages
/// and filters with the row as it was when ticked; or everything one filter keeps, which belongs to that filter and goes with it.
/// </summary>
public sealed class AdminTvChannelSelection
{
    /// <summary>What a server lets one bulk edit carry.</summary>
    public const int Limit = 200;

    private readonly OrderedDictionary<string, AdminTvListChannel> _chosen = new(StringComparer.Ordinal);
    // The row last ticked or cleared on its own: Shift takes every row from it.
    private string? _anchor;

    /// <summary>The filter everything is chosen of, or null.</summary>
    public AdminTvChannelFilter? Whole { get; private set; }
    public bool IsWhole => Whole != null;

    /// <summary>The channels chosen one by one, in the order they were chosen.</summary>
    public IReadOnlyList<AdminTvListChannel> Chosen => [.. _chosen.Values];
    public IReadOnlyList<string> Ids => [.. _chosen.Keys];
    public int Count => _chosen.Count;
    public bool IsEmpty => Whole == null && _chosen.Count == 0;
    public bool AtLimit => Whole == null && _chosen.Count >= Limit;

    public bool Contains(AdminTvListChannel channel) => Whole != null || _chosen.ContainsKey(channel.Id);

    /// <summary>Whether a row can be ticked or cleared: a full selection only lets go.</summary>
    public bool CanToggle(AdminTvListChannel channel) => !AtLimit || Contains(channel);

    /// <summary>How many of the rows shown are chosen.</summary>
    public int CountOn(IReadOnlyList<AdminTvListChannel> rows) => Whole != null ? rows.Count : rows.Count(row => _chosen.ContainsKey(row.Id));

    /// <summary>Chooses or lets go of rows, up to the limit.</summary>
    /// <param name="rows">The page shown: letting go of part of a whole filter leaves the rest of it chosen one by one.</param>
    public void Choose(IReadOnlyList<AdminTvListChannel> rows, IEnumerable<AdminTvListChannel> channels, bool on)
    {
        if (Whole != null)
        {
            Whole = null;
            _chosen.Clear();
            foreach (var row in rows) _chosen[row.Id] = row;
        }
        foreach (var channel in channels)
            if (!on) _chosen.Remove(channel.Id);
            else if (!_chosen.ContainsKey(channel.Id) && _chosen.Count < Limit) _chosen.Add(channel.Id, channel);
    }

    /// <summary>One row, or with <paramref name="extend"/> every row between it and the last one, as shown.</summary>
    public void ChooseRow(IReadOnlyList<AdminTvListChannel> rows, AdminTvListChannel channel, bool on, bool extend)
    {
        var to = IndexOf(rows, channel.Id);
        var from = extend && _anchor != null ? IndexOf(rows, _anchor) : -1;
        // The last one is on another page, or no longer listed: there is no range to take.
        if (from < 0 || to < 0)
        {
            _anchor = channel.Id;
            Choose(rows, [channel], on);
            return;
        }
        var range = rows.Skip(Math.Min(from, to)).Take(Math.Abs(from - to) + 1);
        // From the last row outwards: where the limit cuts the range, it ends in one piece.
        Choose(rows, from > to ? range.Reverse() : range, on);
    }

    public void ChooseWhole(AdminTvChannelFilter filter)
    {
        _anchor = null;
        _chosen.Clear();
        Whole = filter;
    }

    /// <summary>
    /// A whole choice goes when another filter is shown or a search is being typed. A filter come back to does not bring it back.
    /// True when it went.
    /// </summary>
    internal bool Follow(AdminTvChannelFilter filter, bool searchSent)
    {
        if (Whole == null || (searchSent && Whole == filter)) return false;
        Whole = null;
        return true;
    }

    internal void LetGoOfWhole() => Whole = null;

    /// <summary>Puts a whole choice back with the list it belongs to.</summary>
    internal void RestoreWhole(AdminTvChannelFilter? filter) => Whole = filter;

    /// <summary>Only these stay chosen, each with the validator it was chosen with.</summary>
    internal void Keep(IEnumerable<AdminTvListChannel> left)
    {
        var kept = left.ToArray();
        _chosen.Clear();
        foreach (var channel in kept) _chosen[channel.Id] = channel;
    }

    public void Clear()
    {
        _anchor = null;
        Whole = null;
        _chosen.Clear();
    }

    /// <summary>
    /// Whether a channel that is deleted stays away (WebUI <c>staysDeleted</c>): a virtual one, or a live one its source no longer lists. One it
    /// still lists comes back, as a new channel, at the next refresh, so it is turned off instead.
    /// </summary>
    public static bool StaysDeleted(AdminTvListChannel channel) => channel.Live is not { Present: true };

    /// <summary>Whether Delete is offered. Of a whole filter only the virtual channels are known to stay away.</summary>
    public bool CanDelete => Whole != null ? Whole.Kind == AdminTvChannelOrigin.Virtual.Kind : _chosen.Values.All(StaysDeleted);

    /// <summary>Whether a live channel may be among them, which can have its source's number back.</summary>
    public bool MayHoldLive => Whole != null ? Whole.Kind != AdminTvChannelOrigin.Virtual.Kind : _chosen.Values.Any(channel => channel.Live != null);

    private static int IndexOf(IReadOnlyList<AdminTvListChannel> rows, string id)
    {
        for (var index = 0; index < rows.Count; index++) if (rows[index].Id == id) return index;
        return -1;
    }
}
