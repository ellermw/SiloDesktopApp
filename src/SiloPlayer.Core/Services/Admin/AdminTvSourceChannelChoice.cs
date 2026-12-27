using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What "Show" narrows a source's channels to (WebUI <c>SourceChannelState</c>), in the order it is offered.</summary>
public enum AdminTvSourceChannelState { All, On, Off, WithGuide, NoGuide, ByName, SharedGuide, Gone, Unplayable }

/// <summary>
/// What the server is asked to keep of a source's channels (WebUI <c>sourceChannelQuery</c>). The same members narrow the list and name the
/// channels of a switch of everything listed.
/// </summary>
/// <param name="Search">The search that was sent, trimmed; empty for none.</param>
/// <param name="Group">One group as the source names it; null for all.</param>
public sealed record AdminTvSourceChannelFilter(AdminTvSourceChannelState State = AdminTvSourceChannelState.All, string Search = "", string? Group = null)
{
    /// <summary>What the server reads of a search, in characters.</summary>
    public const int MaxSearchLength = 200;

    public static AdminTvSourceChannelFilter Everything { get; } = new();

    private (string Name, bool? Flag, string? Match)? Narrows => State switch
    {
        AdminTvSourceChannelState.On => ("enabled", true, null),
        AdminTvSourceChannelState.Off => ("enabled", false, null),
        AdminTvSourceChannelState.WithGuide => ("matched", true, null),
        AdminTvSourceChannelState.NoGuide => ("matched", false, null),
        AdminTvSourceChannelState.ByName => ("match", null, "name"),
        AdminTvSourceChannelState.SharedGuide => ("match", null, "shared_guide_id"),
        AdminTvSourceChannelState.Gone => ("present", false, null),
        AdminTvSourceChannelState.Unplayable => ("playable", false, null),
        _ => null,
    };

    /// <summary>The members as a query carries them: a flag is the text true or false.</summary>
    internal IEnumerable<KeyValuePair<string, string>> ToQuery()
    {
        if (Group != null) yield return new("group", Group);
        if (Narrows is { } state) yield return new(state.Name, state.Match ?? (state.Flag == true ? "true" : "false"));
        if (Search.Length > 0) yield return new("q", Search);
    }

    /// <summary>The members as a switch carries them: a flag is a boolean. Empty when nothing is narrowed.</summary>
    internal JsonObject ToJson()
    {
        var json = new JsonObject();
        if (Group != null) json["group"] = Group;
        if (Narrows is { } state) json[state.Name] = state.Match != null ? JsonValue.Create(state.Match) : JsonValue.Create(state.Flag == true);
        if (Search.Length > 0) json["q"] = Search;
        return json;
    }

    /// <summary>Whether a channel whose guide was just written still belongs to the list. Only what a guide decides is looked at.</summary>
    internal bool KeepsGuideOf(AdminTvSourceChannel channel) => State switch
    {
        AdminTvSourceChannelState.WithGuide => channel.HasGuide,
        AdminTvSourceChannelState.NoGuide => !channel.HasGuide,
        AdminTvSourceChannelState.ByName => channel.Guide.Match == "name",
        AdminTvSourceChannelState.SharedGuide => channel.Guide.Match == "shared_guide_id",
        _ => true,
    };
}

/// <summary>
/// What is chosen of a source's channels (WebUI <c>SourceChannelsPanel</c>): channels one by one, kept across pages and filters until they are
/// acted on or cleared; or everything one filter keeps, which belongs to that filter and goes with it.
/// </summary>
public sealed class AdminTvSourceChannelChoice
{
    private readonly OrderedDictionary<string, bool> _chosen = new(StringComparer.Ordinal);
    // The row last ticked or cleared on its own: Shift takes every row from it.
    private string? _anchor;

    /// <summary>The filter everything is chosen of, or null.</summary>
    public AdminTvSourceChannelFilter? Whole { get; private set; }
    public bool IsWhole => Whole != null;
    /// <summary>The channels chosen one by one, in the order they were chosen.</summary>
    public IReadOnlyList<string> Ids => [.. _chosen.Keys];
    public int Count => _chosen.Count;

    public bool Contains(string channelId) => Whole != null || _chosen.ContainsKey(channelId);
    /// <summary>How many of the rows shown are chosen.</summary>
    public int CountOn(IReadOnlyList<AdminTvSourceChannel> rows) => Whole != null ? rows.Count : rows.Count(row => _chosen.ContainsKey(row.ChannelId));

    /// <summary>Chooses or lets go of rows.</summary>
    /// <param name="page">The page shown: letting go of part of a whole choice leaves the rest of this page chosen one by one.</param>
    public void Choose(IReadOnlyList<AdminTvSourceChannel> page, IEnumerable<AdminTvSourceChannel> rows, bool on)
    {
        if (Whole != null)
        {
            Whole = null;
            _chosen.Clear();
            foreach (var row in page) _chosen[row.ChannelId] = true;
        }
        foreach (var row in rows)
            if (on) _chosen.TryAdd(row.ChannelId, true);
            else _chosen.Remove(row.ChannelId);
    }

    /// <summary>One row, or with <paramref name="extend"/> every row between it and the last one, as shown.</summary>
    public void ChooseRow(IReadOnlyList<AdminTvSourceChannel> page, string channelId, bool on, bool extend)
    {
        var to = IndexOf(page, channelId);
        if (to < 0) return;
        var from = extend && _anchor != null ? IndexOf(page, _anchor) : -1;
        // On another page, or no longer listed: there is no range to take.
        if (from < 0)
        {
            _anchor = channelId;
            Choose(page, [page[to]], on);
            return;
        }
        Choose(page, page.Skip(Math.Min(from, to)).Take(Math.Abs(from - to) + 1), on);
    }

    public void ChooseWhole(AdminTvSourceChannelFilter filter)
    {
        _anchor = null;
        _chosen.Clear();
        Whole = filter;
    }

    /// <summary>Exactly these, one by one.</summary>
    internal void ChooseOnly(IEnumerable<string> ids)
    {
        Whole = null;
        _chosen.Clear();
        foreach (var id in ids) _chosen[id] = true;
    }

    /// <summary>Lets go of a whole choice; with <paramref name="only"/>, not of one made of another filter since.</summary>
    internal bool LetGoOfWhole(AdminTvSourceChannelFilter? only = null)
    {
        if (Whole == null || (only != null && Whole != only)) return false;
        Whole = null;
        return true;
    }

    /// <summary>Only what was sent: a channel ticked while the edit ran stays ticked.</summary>
    internal void LetGo(IEnumerable<string> sent)
    {
        foreach (var id in sent) _chosen.Remove(id);
    }

    public void Clear()
    {
        _anchor = null;
        Whole = null;
        _chosen.Clear();
    }

    private static int IndexOf(IReadOnlyList<AdminTvSourceChannel> rows, string id)
    {
        for (var index = 0; index < rows.Count; index++) if (rows[index].ChannelId == id) return index;
        return -1;
    }
}
