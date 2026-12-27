using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;

namespace SiloPlayer.Core.Services.Admin;

public enum AdminTvCollectionChannelState
{
    /// <summary>The collection holds it: ticked, and it cannot be unticked here.</summary>
    Held,
    /// <summary>It is in it through a group kept in sync. It can still be made its own.</summary>
    Synced,
    On,
    Off,
}

/// <summary>One channel in "Channels".</summary>
public sealed record AdminTvCollectionChannelChoice(AdminTvListChannel Channel, AdminTvCollectionChannelState State, bool IsTicked)
{
    public string Number => string.IsNullOrEmpty(Channel.Number) ? Text.None : Channel.Number;
    public string Badge => Text.T(State switch
    {
        AdminTvCollectionChannelState.Held => "builder.collection.addHeld",
        AdminTvCollectionChannelState.Synced => "collections.contents.synced",
        AdminTvCollectionChannelState.On => "channels.state.on",
        _ => "channels.state.off",
    });
}

/// <summary>
/// Channels to add to a collection, several at once (WebUI <c>CollectionChannelPicker</c>). The server searches and narrows the lineup, and a page of
/// what it keeps is shown in channel number order. Tick the ones wanted, across pages and searches, and add them; or add every channel the search keeps,
/// whose ids the server gives without a channel being read.
/// </summary>
public sealed class AdminTvCollectionChannelPicker : IDisposable
{
    /// <summary>Synced groups looked through at a time.</summary>
    private const int GroupReads = 6;
    private const int PageSize = AdminTvCollectionsApi.PageSize;
    private const int Kept = 60;
    private static readonly TimeSpan SearchWait = TimeSpan.FromMilliseconds(300);

    /// <summary>The kinds of program a channel can mostly show, as the server names them.</summary>
    public static IReadOnlyList<string> Kinds { get; } = ["movie", "series", "sports", "news", "kids", "music", "documentary", "shopping"];
    public static string KindText(string? kind) => kind == null ? Text.T("collections.contents.anyKind")
        : Text.T("collections.contents.mostlyKind", ("kind", AppStrings.Get("web.tv.kind." + kind, fallback: char.ToUpperInvariant(kind[0]) + kind[1..])));

    internal static string LimitText => Text.T("collections.channelLimit", ("limit", Text.Number(AdminTvCollectionsApi.ChannelLimit)));
    private static string TooMany(long found) => Text.T("builder.collection.addAllTooMany", ("count_text", Text.Number(found)), ("limit_text", Text.Number(AdminTvCollectionsApi.ChannelLimit)));

    private sealed record Query(AdminTvCollectionQuery Of, string? Cursor);

    private readonly AdminTvCollectionEditorController _page;
    private readonly AdminTvCollectionAdd _add;
    private readonly AdminTvCollectionRead _typing = new();
    private readonly AdminTvCollectionRead _read = new();
    private readonly AdminTvCollectionRead _adding = new();
    private readonly Dictionary<Query, (AdminTvListPage Page, DateTimeOffset ReadAt)> _pages = [];
    private readonly List<string> _cursors = [];
    private readonly List<string> _ticked = [];
    private AdminTvChannelChoice _choice = new() { State = AdminTvChannelState.All };
    private Query? _asked;
    private Query? _shownFor;
    private AdminTvListPage? _shown;
    private Exception? _error;
    private long? _cut;
    private string _failedAdd = "";

    internal AdminTvCollectionChannelPicker(AdminTvCollectionEditorController page, AdminTvCollectionAdd add)
    {
        _page = page;
        _add = add;
        Follow();
    }

    // --- What the list is narrowed by ---------------------------------------------------

    /// <summary>The search as it is typed.</summary>
    public string Typed { get; private set; } = "";
    /// <summary>The search typed has been sent.</summary>
    public bool SearchSent => Typed.Trim() == _choice.Search;
    /// <summary>The choices as the menus show them. A source or a collection deleted elsewhere while it was the filter reads as all of them.</summary>
    public AdminTvChannelChoice Choice => _choice with
    {
        Origin = !_page.HasLivePart || _choice.Origin.SourceId is { } source && _page.Sources is { } sources && sources.All(row => row.Id != source) ? AdminTvChannelOrigin.All : _choice.Origin,
        Collection = _choice.Collection.Id is { } id && Collections is { } collections && collections.All(row => row.Id != id) ? AdminTvChannelCollection.All : _choice.Collection,
    };
    /// <summary>The kind most of what a channel shows is of, or null for any.</summary>
    public string? Mostly { get; private set; }
    public IReadOnlyList<AdminTvListSource> Sources => _page.Sources ?? [];
    public IReadOnlyList<AdminTvCollectionRecord>? Collections => _page.CollectionsRead.Value;
    /// <summary>The groups to choose from, or null where the list is not narrowed by one.</summary>
    public AdminTvGroupBrowser? Groups { get; private set; }
    /// <summary>A choice behind the Filters button is not the usual one: the button says so while they are closed.</summary>
    public bool IsLimited => Choice is var choice && (choice.State != AdminTvChannelState.All || choice.Collection != AdminTvChannelCollection.All || choice.Origin.SourceId != null || choice.Group != null);

    public void SetTyped(string text)
    {
        if (text.Length > AdminTvChannelFilter.MaxSearchLength) text = text[..AdminTvChannelFilter.MaxSearchLength];
        if (text == Typed) return;
        Typed = text;
        _typing.Stop();
        // Another search is being typed: ids on their way are of the one before.
        ForgetAdding();
        if (!SearchSent) _ = _typing.RunAsync(_page.Owner, async ct => { await Task.Delay(SearchWait, _page.Time, ct); return true; }, _ => Choose(_choice with { Search = Typed.Trim() }), _ => { });
        _page.Raise();
    }

    public void SetState(AdminTvChannelState state) => Choose(_choice with { State = state });
    public void SetCollection(AdminTvChannelCollection collection) => Choose(_choice with { Collection = collection });
    public void SetGroup(string? group) => Choose(_choice with { Group = string.IsNullOrEmpty(group) ? null : group });
    /// <summary>A group chosen under one source may not be in another, so it goes with the source.</summary>
    public void SetOrigin(AdminTvChannelOrigin origin) => Choose(_choice with { Origin = origin, Group = null });
    public void SetMostly(string? kind)
    {
        if (kind == Mostly) return;
        Mostly = kind;
        Follow();
        _page.Raise();
    }

    private void Choose(AdminTvChannelChoice choice)
    {
        if (choice == _choice) return;
        _choice = choice;
        Follow();
        _page.Raise();
    }

    // --- The page shown -------------------------------------------------------------------

    private AdminTvListPage? Shown => _error != null ? null : _shown;
    /// <summary>The page shown; the one before stays while the next is read. Null before the first, and when it could not be read.</summary>
    public IReadOnlyList<AdminTvCollectionChannelChoice>? Rows
    {
        get
        {
            if (Shown is not { } page) return null;
            var synced = _page.Contents.Groups.Where(group => !group.IsMissing).Select(group => group.Key).ToHashSet();
            var ticked = _ticked.ToHashSet(StringComparer.Ordinal);
            return [.. page.Items.Select(channel =>
            {
                var held = _page.Holds(channel.Id);
                var through = !held && channel.Enabled && channel.Live is { Present: true, SourceGroup: { } group } live
                    && !_page.LeavesOut(channel.Id) && synced.Contains(new(live.Source.Id, group));
                return new AdminTvCollectionChannelChoice(channel, held ? AdminTvCollectionChannelState.Held : through ? AdminTvCollectionChannelState.Synced
                    : channel.Enabled ? AdminTvCollectionChannelState.On : AdminTvCollectionChannelState.Off, held || ticked.Contains(channel.Id));
            })];
        }
    }

    public long Matching => Shown?.Counts.Matching ?? 0;
    public string Title => Text.Counted("builder.collection.addTitle", Matching);
    /// <summary>Why the page could not be read, or null.</summary>
    public string? Failed => _error == null ? null : AdminTvCollectionRows.ErrorText(_error);
    /// <summary>The page on screen is the one asked for: only then is its count a promise.</summary>
    public bool Settled => SearchSent && _error == null && _shownFor == _asked && !_read.IsRunning;
    public int PageNumber => _cursors.Count + 1;
    public long PageCount => Math.Max(PageNumber, (Matching + PageSize - 1) / PageSize);
    public bool HasPager => _error == null && (_cursors.Count > 0 || _shown?.NextCursor != null);
    public bool CanGoBack => _cursors.Count > 0;
    // A page shown while the next is read has the cursor of its own filters, which the server refuses with others.
    public bool CanGoNext => _error == null && _shown?.NextCursor != null && _shownFor == _asked && !_read.IsRunning;

    public void NextPage()
    {
        if (!CanGoNext) return;
        _cursors.Add(_shown!.NextCursor!);
        Ask();
        _page.Raise();
    }

    public void PreviousPage()
    {
        if (!CanGoBack) return;
        _cursors.RemoveAt(_cursors.Count - 1);
        Ask();
        _page.Raise();
    }

    /// <summary>
    /// Reads the search again after a failure, from its first page and on the server: a later page may have failed for its cursor, and the first page held
    /// from before carries the cursor that failed.
    /// </summary>
    public void Retry()
    {
        _pages.Clear();
        _cursors.Clear();
        _asked = null;
        Ask();
        _page.Raise();
    }

    private void Follow()
    {
        var before = _asked?.Of;
        var query = new AdminTvCollectionQuery(AdminTvChannelFilter.From(Choice), Mostly: Mostly);
        if (query != before)
        {
            // Another search starts from its first page; what the last press came to was about the one before.
            _cursors.Clear();
            ForgetAdding();
        }
        FollowGroups();
        Ask();
    }

    private void Ask()
    {
        var query = new Query(new(AdminTvChannelFilter.From(Choice), Mostly: Mostly), _cursors.LastOrDefault());
        if (query == _asked) return;
        _asked = query;
        _error = null;
        if (_pages.TryGetValue(query, out var kept) && _page.Time.GetUtcNow() - kept.ReadAt < AdminTvCollectionKept<object>.Fresh)
        {
            _read.Stop();
            _shown = kept.Page;
            _shownFor = query;
            return;
        }
        _ = ReadAsync(query);
    }

    private async Task ReadAsync(Query query)
    {
        if (await _read.RunAsync(_page.Owner, ct => _page.Api.ChannelsAsync(_page.Owner!, query.Of, "number", PageSize, query.Cursor, ct), page =>
        {
            if (_pages.Count >= Kept) _pages.Clear();
            _pages[query] = (page, _page.Time.GetUtcNow());
            _shown = page;
            _shownFor = query;
            _page.Known.Take(page.Items);
        }, error => _error = error)) _page.Raise();
    }

    private void FollowGroups()
    {
        var origin = Choice.Origin;
        if (_page.Owner is not { } owner || !_page.HasLivePart || _page.Sources is not { Count: > 0 } sources || origin == AdminTvChannelOrigin.Virtual)
        {
            Groups?.Dispose();
            Groups = null;
            return;
        }
        var one = origin.SourceId != null;
        IReadOnlyList<string> ids = one ? [origin.SourceId!] : [.. sources.Select(source => source.Id)];
        if (Groups?.Covers(ids, one, owner) == true) return;
        Groups?.Dispose();
        Groups = new(_page.Api.Lineup, owner, ids, one, _page.Time, OnGroups, () => _choice.Group);
        _ = Groups.StartAsync();
    }

    private void OnGroups()
    {
        if (Groups is { Loading: false, Failed: false, MissingGroup: { } missing } && _choice.Group == missing) SetGroup(null);
        _page.Raise();
    }

    internal void SharedAnswered() => Follow();

    // --- Adding ---------------------------------------------------------------------------

    /// <summary>What is ticked and not added since. It is spent only once the collection holds it.</summary>
    private IReadOnlyList<string> Chosen => [.. _ticked.Where(id => !_page.Holds(id))];
    private bool SelectionTooLarge(int chosen) => _page.Contents.ChannelIds.Count + chosen > AdminTvCollectionsApi.ChannelLimit;
    public string AddSelectedLabel => Text.Counted("builder.collection.addSelected", Chosen.Count);
    public bool CanAddSelected => _page.CanEdit && Chosen.Count is > 0 and var chosen && !SelectionTooLarge(chosen);
    public string AddAllLabel => Text.Counted("builder.collection.addAll", Matching);
    /// <summary>Only of the list on screen, and no more than one read of ids carries.</summary>
    public bool CanAddAll => _page.CanEdit && !IsAdding && Settled && Matching is > 0 and <= AdminTvCollectionsApi.ChannelLimit;
    public bool IsAdding => _adding.IsRunning;
    /// <summary>The collection cannot hold that many, or null.</summary>
    public string? Limit => _page.Overflow || SelectionTooLarge(Chosen.Count) ? LimitText : null;
    private bool OverLimit => Settled && Matching > AdminTvCollectionsApi.ChannelLimit;
    /// <summary>Why every channel of a search this large cannot be added at once, or null. Said beside the button that is off for it.</summary>
    public string? AddAllHint => OverLimit ? TooMany(Matching) : null;
    /// <summary>What the last press of "Add all matching" came to when it added nothing, or null. It is not said twice beside the same words.</summary>
    public string? AddAllError => _failedAdd.Length > 0 ? _failedAdd : _cut is { } cut && !OverLimit ? TooMany(cut) : null;

    public void Tick(string channelId, bool on)
    {
        if (!_page.CanEdit || _page.Holds(channelId) || _ticked.Contains(channelId) == on) return;
        if (on) _ticked.Add(channelId);
        else _ticked.Remove(channelId);
        _page.Raise();
    }

    public void AddSelected()
    {
        if (CanAddSelected) Add(Chosen);
    }

    private void Add(IReadOnlyList<string> ids)
    {
        _cut = null;
        _failedAdd = "";
        _add.AddOwn(ids);
        _ticked.RemoveAll(_page.Holds);
        _page.Raise();
    }

    /// <summary>
    /// Adds every channel the search keeps, at the end of the list as it is when their ids arrive. One it has through a synced group is not made its own as
    /// well, unless it is ticked by itself: the same search in each such group says which those are.
    /// </summary>
    public async Task AddAllAsync()
    {
        if (!CanAddAll || _asked is not { } asked) return;
        _cut = null;
        _failedAdd = "";
        var filter = asked.Of.Filter;
        var groups = _page.Contents.Groups.Where(group => !group.IsMissing).Select(group => group.Key)
            .Where(group => filter.Kind != "scheduled" && filter.Enabled != false && filter.HasRule != false
            && (filter.SourceId == null || filter.SourceId == group.SourceId) && (filter.SourceGroup == null || filter.SourceGroup == group.Group)).ToArray();
        IReadOnlyList<string>? ids = null;
        var adding = _adding.RunAsync(_page.Owner, async ct =>
        {
            var owner = _page.Owner!;
            var found = await _page.Api.IdsAsync(owner, asked.Of, ct);
            var through = new HashSet<string>(StringComparer.Ordinal);
            // The limit cut the ids: a part of the search is not what was asked for.
            if (found.Matching > found.Ids.Count) return (found, through);
            foreach (var some in groups.Chunk(GroupReads))
                foreach (var answer in await Task.WhenAll(some.Select(group =>
                    _page.Api.IdsAsync(owner, asked.Of with { Listed = true, Filter = filter with { SourceId = group.SourceId, SourceGroup = group.Group, Enabled = true } }, ct))))
                {
                    if (answer.Matching > answer.Ids.Count) return (found: answer, through);
                    through.UnionWith(answer.Ids);
                }
            return (found, through);
        }, answer =>
        {
            if (answer.found.Matching > answer.found.Ids.Count) _cut = answer.found.Matching;
            else ids = [.. answer.found.Ids.Where(id => !answer.through.Contains(id) || _page.LeavesOut(id))];
        }, error => _failedAdd = Presentation.ErrorText(error), _page.DraftToken);
        _page.Raise();
        await adding;
        if (ids != null) Add(ids);
        else _page.Raise();
    }

    private void ForgetAdding()
    {
        _cut = null;
        _failedAdd = "";
        _adding.Stop();
    }

    public void Dispose()
    {
        _typing.Stop();
        _read.Stop();
        _adding.Stop();
        Groups?.Dispose();
        Groups = null;
    }
}
