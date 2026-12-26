using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Core.Services.LiveTv;

public enum ChannelGroupKind { All, Favorites, Collection, Source }

/// <summary>One entry of the channel list's groups.</summary>
/// <param name="Count">How many channels it holds; null until the server has said.</param>
public sealed record ChannelGroup(string Key, ChannelGroupKind Kind, string Name, int? Count)
{
    internal TvListFilter Filter => Kind switch
    {
        ChannelGroupKind.Favorites => new() { FavoritesOnly = true },
        ChannelGroupKind.Collection => new() { CollectionId = Key[ChannelListGroups.CollectionPrefix.Length..] },
        ChannelGroupKind.Source => new() { Group = Name },
        _ => TvListFilter.Everything,
    };
}

/// <summary>
/// What the channel list can be narrowed to (WebUI <c>useChannelTrayGroups.ts</c>): all, favorites, each collection, and the
/// one group of a source's own that was chosen. A source's groups can run to thousands, so the rest are only counted here
/// and picked in a list of their own (<see cref="ChannelGroupPicker"/>).
/// <para>Used from the view's thread; <c>post</c> queues news to it.</para>
/// </summary>
public sealed class ChannelListGroups : IDisposable
{
    public const string AllKey = "all";
    public const string FavoritesKey = "favorites";
    internal const string CollectionPrefix = "collection:";
    internal const string SourcePrefix = "source:";

    private readonly Action<Action> _post;
    private readonly TvRead<TvCollectionList>.TvWatch _collections;
    private readonly TvRead<TvGroupList>.TvWatch _sources;
    private readonly TvRead<TvCount>.TvWatch _all;
    private readonly TvRead<TvCount>.TvWatch _favorites;
    // The playing channel's own read, while the list is to open on its group.
    private TvRead<TvOnNowItem>.TvWatch? _playing;
    private string? _playingGroup;
    private string? _picked;
    private int _posted;
    private bool _disposed;

    /// <param name="onPlayingGroup">The viewer last browsed by group: the list opens on the playing channel's.</param>
    /// <param name="playingGroup">That group, where the player knows the channel already (empty for none); null asks for it.</param>
    public ChannelListGroups(TvReadCoordinator reads, string channelId, bool onPlayingGroup, string? playingGroup, Action<Action> post)
    {
        _post = post;
        _collections = reads.Collections().Watch(Heard);
        _sources = reads.Groups().Watch(Heard);
        _all = reads.Count(TvListFilter.Everything).Watch(Heard);
        _favorites = reads.Count(new() { FavoritesOnly = true }).Watch(Heard);
        if (onPlayingGroup)
        {
            _playingGroup = playingGroup;
            if (playingGroup == null) _playing = reads.ChannelOnNow(channelId).Watch(Heard);
        }
        Update();
    }

    /// <summary>The entries, the group chosen, or whether it is known where to open changed.</summary>
    public event Action? Changed;

    public IReadOnlyList<ChannelGroup> Entries { get; private set; } = [];
    /// <summary>The one the list is narrowed to. One that went away gives way to All.</summary>
    public ChannelGroup Current { get; private set; } = null!;
    /// <summary>Every group of the sources' own, by name; null until they are read. The way to them is offered when there are any.</summary>
    public IReadOnlyList<TvGroup>? Sources { get; private set; }
    /// <summary>It is known where the list opens.</summary>
    public bool Ready { get; private set; }
    /// <summary>Every entry and its count is in, or could not be had: they can be shown together, and none makes room for a late one.</summary>
    public bool Settled { get; private set; }

    public static string KeyOf(string? sourceGroup) => sourceGroup == null ? AllKey : SourcePrefix + sourceGroup;

    public void Pick(string key)
    {
        _picked = key;
        _playing?.Leave();
        _playing = null;
        _playingGroup = null;
        Update();
    }

    /// <summary>The interface language changed.</summary>
    public void Refresh() => Update();

    private void Heard()
    {
        if (Interlocked.Exchange(ref _posted, 1) != 0) return;
        _post(() =>
        {
            Interlocked.Exchange(ref _posted, 0);
            if (_disposed) return;
            var before = (Entries, Current, Sources, Ready, Settled);
            Update();
            if (!Entries.SequenceEqual(before.Entries) || Current != before.Current || !ReferenceEquals(Sources, before.Sources) || Ready != before.Ready || Settled != before.Settled)
                Changed?.Invoke();
        });
    }

    private void Update()
    {
        if (_playing is { } playing)
        {
            var state = playing.Read.State;
            // It is asked once: where the list opened is where it stays.
            if (state.Data is { } item) _playingGroup = item.Channel.Group ?? "";
            else if (state is { Error: not null, IsFetching: false }) _playingGroup = "";
            if (_playingGroup != null)
            {
                playing.Leave();
                _playing = null;
            }
        }
        Ready = _playing == null;
        Sources = _sources.Read.State.Data?.Items;
        Settled = Settled || Answered(_collections.Read.State) && Answered(_sources.Read.State) && Answered(_all.Read.State) && Answered(_favorites.Read.State);

        var wanted = _picked ?? (string.IsNullOrEmpty(_playingGroup) ? AllKey : SourcePrefix + _playingGroup);
        var source = wanted.StartsWith(SourcePrefix, StringComparison.Ordinal) ? wanted[SourcePrefix.Length..] : null;
        // Before the groups are read the name is taken at its word.
        var listed = source == null ? null : Sources?.FirstOrDefault(group => TvGroups.Same(group.Name, source));
        if (Sources != null && listed == null) source = null;

        var entries = new List<ChannelGroup>
        {
            new(AllKey, ChannelGroupKind.All, LiveStrings.Get("web.tv.guide.all", "All"), _all.Read.State.Data?.Total),
            // Always there, so favorites are one step away even before the first one.
            new(FavoritesKey, ChannelGroupKind.Favorites, LiveStrings.Get("web.tv.guide.favorites", "Favorites"), _favorites.Read.State.Data?.Total),
        };
        foreach (var collection in _collections.Read.State.Data?.Items ?? [])
            entries.Add(new(CollectionPrefix + collection.Id, ChannelGroupKind.Collection, collection.Name, collection.ChannelCount));
        if (source != null) entries.Add(new(SourcePrefix + source, ChannelGroupKind.Source, source, listed?.ChannelCount));
        Entries = entries;
        Current = entries.Find(entry => entry.Key == wanted) ?? entries[0];
    }

    private static bool Answered<T>(TvReadState<T> state) where T : class => state.Data != null || state.Error != null;

    /// <summary>What is on its way is let finish: it is as good the next time the list opens.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _collections.Leave();
        _sources.Leave();
        _all.Leave();
        _favorites.Leave();
        _playing?.Leave();
    }
}

/// <summary>
/// The sources' own groups, to pick one from (WebUI <c>GroupPicker.tsx</c>). A lineup can have thousands, so typing narrows
/// them; the first entry, "All groups", clears the choice. The keys move along the list while the box keeps the focus.
/// </summary>
public sealed class ChannelGroupPicker
{
    private IReadOnlyList<TvGroup> _groups;
    private readonly string? _chosen;
    private int? _moved;

    /// <param name="chosen">The group in use; null for every group.</param>
    public ChannelGroupPicker(IReadOnlyList<TvGroup> groups, string? chosen)
    {
        _groups = groups;
        _chosen = chosen;
        Narrow();
    }

    /// <summary>The groups the typing leaves. Place 0 of the list is "All groups"; group n is at place n + 1.</summary>
    public IReadOnlyList<TvGroup> Matches { get; private set; } = [];
    public string Typed { get; private set; } = "";
    /// <summary>How many places the list has, "All groups" among them.</summary>
    public int Count => Matches.Count + 1;
    /// <summary>The place of the group in use; -1 where the typing leaves it out.</summary>
    public int ChosenPlace { get; private set; }
    /// <summary>Nothing has the name typed.</summary>
    public bool NoMatch => Matches.Count == 0 && Typed.Trim().Length > 0;

    /// <summary>Where the keys are: the one in use when the picker opens, the first match once typing starts.</summary>
    public int ActivePlace => Math.Clamp(_moved ?? (Typed.Trim().Length > 0 ? 1 : Math.Max(0, ChosenPlace)), 0, Count - 1);

    public void Type(string text)
    {
        if (text == Typed) return;
        Typed = text;
        _moved = null;
        Narrow();
    }

    /// <summary>The lineup changed under it.</summary>
    internal void Update(IReadOnlyList<TvGroup> groups)
    {
        if (ReferenceEquals(groups, _groups)) return;
        _groups = groups;
        Narrow();
    }

    /// <param name="page">Rows a page key moves by.</param>
    /// <returns>Whether the picker takes the key; the ends are the box's own once something is typed.</returns>
    public bool Press(ChannelListKey key, int page)
    {
        var to = key switch
        {
            ChannelListKey.Down => ActivePlace + 1,
            ChannelListKey.Up => ActivePlace - 1,
            ChannelListKey.PageDown => ActivePlace + Math.Max(1, page),
            ChannelListKey.PageUp => ActivePlace - Math.Max(1, page),
            ChannelListKey.Home when Typed.Length == 0 => 0,
            ChannelListKey.End when Typed.Length == 0 => Count - 1,
            _ => (int?)null,
        };
        if (to is not { } place) return false;
        _moved = Math.Clamp(place, 0, Count - 1);
        return true;
    }

    /// <summary>The key of the group at a place, for <see cref="ChannelListModel.ChooseGroup"/>.</summary>
    public string KeyAt(int place) => ChannelListGroups.KeyOf(place <= 0 || place > Matches.Count ? null : Matches[place - 1].Name);

    /// <summary>What Enter picks. Null when nothing has the name typed: it must not pick "All groups" for a slip of the hand.</summary>
    public string? EnterKey => NoMatch ? null : KeyAt(ActivePlace);

    private void Narrow()
    {
        Matches = TvGroups.Matching(_groups, static group => group.Name, Typed);
        ChosenPlace = 0;
        if (_chosen == null) return;
        ChosenPlace = -1;
        for (var at = 0; at < Matches.Count && ChosenPlace < 0; at++)
            if (TvGroups.Same(Matches[at].Name, _chosen)) ChosenPlace = at + 1;
    }
}
