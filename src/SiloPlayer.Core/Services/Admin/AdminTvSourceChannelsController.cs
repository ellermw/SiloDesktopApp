using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The channels a source lists (WebUI <c>SourceChannelsPanel</c>): found by search, a state and the source's own groups, a page at a time. A source
/// can list tens of thousands, so the server filters, searches and pages, and only the page shown is read: when it is shown, after a write, and
/// once the source says that it was refreshed. The counts come with the source.
/// <para>
/// It belongs to one source's page and one thread, the page's: call it from there, and its answers come back there. It lives as long as the lease
/// it was given. It draws nothing; <see cref="Changed"/> says to look again, often also when nothing visible changed.
/// </para>
/// </summary>
public sealed partial class AdminTvSourceChannelsController : IDisposable
{
    public const int PageSize = 50;
    private static readonly TimeSpan SearchWait = TimeSpan.FromMilliseconds(300);
    /// <summary>How long an answer is good for before it is read again when it is shown once more.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(5);
    private const int KeepAtMost = 60;

    /// <summary>One page of a filter: after a cursor, or the first.</summary>
    private sealed record Query(AdminTvSourceChannelFilter Filter, string? Cursor);

    private sealed class Held(AdminTvSourceChannelPage page, DateTimeOffset readAt)
    {
        public AdminTvSourceChannelPage Page { get; set; } = page;
        public DateTimeOffset ReadAt { get; } = readAt;
        public bool Stale { get; set; }
    }

    private readonly AdminTvSourceChannelsApi _api;
    private readonly MonitorAuthorityLease _owner;
    private readonly Action _sourceChanged;
    private readonly TimeProvider _time;
    private readonly AdminTvGuideOffers _offers;
    private readonly AdminTvGroupBrowser _groups;
    private readonly Dictionary<Query, Held> _pages = [];
    private readonly Dictionary<Query, CancellationTokenSource> _reading = [];
    private readonly HashSet<Query> _failed = [];
    private readonly List<(string Cursor, long Offset)> _cursors = [];
    private bool _hasSource;
    private AdminTvSourceChannelFilter _filter = AdminTvSourceChannelFilter.Everything;
    private Query _asked = new(AdminTvSourceChannelFilter.Everything, null);
    private AdminTvSourceChannelPage? _shown;
    private CancellationTokenSource? _typing;
    private bool _started;
    private bool _groupsAnswered;
    // The chosen group is on another page of the groups, or outside their search: whether the source still has it was asked at this time.
    private (string Group, DateTimeOffset At)? _groupKnown;
    private bool _groupCheckFailed;
    private CancellationTokenSource? _checkingGroup;
    private bool _disposed;

    /// <param name="owner">The page's lease. Reads end with it; writes already started end with its authority.</param>
    /// <param name="sourceChanged">Asks the page to read the source again after a write.</param>
    public AdminTvSourceChannelsController(AdminTvSourceChannelsApi api, MonitorAuthorityLease owner, string sourceId, Action sourceChanged, TimeProvider? time = null)
    {
        _api = api;
        _owner = owner;
        _sourceChanged = sourceChanged;
        _time = time ?? TimeProvider.System;
        SourceId = sourceId;
        _offers = new(api, owner, _time);
        _groups = new(api.Lineup, owner, [sourceId], one: true, _time, OnGroups, () => null);
    }

    // A whole action (including subsequent chunks or a second write) survives navigation, but never a change of authority.
    internal static MonitorAuthorityLease? CaptureWrite(MonitorAuthorityLease page)
    {
        if (!page.IsCurrent) return null;
        MonitorAuthorityLease write;
        try { write = page.Owner.Capture(); }
        catch (MonitorAuthorityRetiredException) { return null; }
        catch (ObjectDisposedException) { return null; }
        // Capture re-evaluates authority. Never transfer an old page's action to a new epoch.
        if (page.IsCurrent && write.Epoch == page.Epoch) return write;
        write.Dispose();
        return null;
    }

    public event Action? Changed;
    /// <summary>Also raised for a write that lands after the section was left.</summary>
    public event Action<AdminTvListToast>? Toast;

    public string SourceId { get; }
    /// <summary>The source as the server last answered it.</summary>
    public AdminTvSourceChannelsSource Source { get; private set; } = new();
    /// <summary>Every guide source, the ones that are off included.</summary>
    public IReadOnlyList<AdminTvSourceChannelsGuide> Guides { get; private set; } = [];
    /// <summary>A channel can be matched by hand: a guide source is on.</summary>
    public bool CanMatch => Guides.Any(guide => guide.Enabled);
    /// <summary>What was read of guides, shared with the pickers and the editor.</summary>
    public AdminTvGuideOffers Offers => _offers;

    // --- What the page tells the section ----------------------------------------------

    /// <summary>The source and the guide sources as they are now. The same records again change nothing.</summary>
    public void Show(JsonObject source, IReadOnlyList<JsonObject> guides)
    {
        if (_disposed) return;
        var next = AdminTvSourceChannelsSource.From(source);
        var inputs = guides.Select(AdminTvSourceChannelsGuide.From).ToArray();
        if (_hasSource && Source == next && Guides.SequenceEqual(inputs)) return;
        if (_started && (next.ChannelCount > Source.ChannelCount || next.EnabledCount > Source.EnabledCount)) GuideDue();
        _hasSource = true;
        Source = next;
        Guides = inputs;
        _offers.MarkStale();
        if (!CanMatch) ClosePicker();
        Picker?.Follow(Picker.Target, Guides);
        Editing?.Follow(Guides);
        if (!_started)
        {
            // A source without channels has nothing to list, to search or to group.
            if (Source.ChannelCount > 0) Start();
        }
        else ReadListAgain();
        MatchOnce();
        Raise();
    }

    /// <summary>Lineup and guide events can replace rows or validators without changing any counts.</summary>
    public void LineupChanged()
    {
        if (_disposed || !_owner.IsCurrent) return;
        _offers.MarkStale();
        _collectionsReadAt = null;
        _settings = null;
        Editing?.RefreshOffers();
        ReadListAgain();
    }

    private void Start()
    {
        _started = true;
        _ = ReadSettingsAsync();
        _ = _groups.StartAsync();
        Sync();
    }

    // --- The filters --------------------------------------------------------------------

    /// <summary>The search as it is typed.</summary>
    public string Typed { get; private set; } = "";
    /// <summary>The search typed has been sent: what is asked for is what the box says.</summary>
    public bool SearchSent => Typed.Trim() == _filter.Search;
    public AdminTvSourceChannelState State => _filter.State;
    /// <summary>The group the list is narrowed to; null for all.</summary>
    public string? Group => _filter.Group;
    /// <summary>What the server is asked to keep.</summary>
    public AdminTvSourceChannelFilter Filter => _filter;

    /// <summary>The source's groups, a page at a time.</summary>
    public AdminTvGroupBrowser Groups => _groups;
    /// <summary>The source has groups to choose from, or one is chosen.</summary>
    public bool OffersGroups => _groups.Names.Count > 0 || _groups.Searchable || Group != null;
    /// <summary>The groups, or whether the chosen one is still there, could not be read.</summary>
    public bool GroupsFailed => _groups.Failed || _groupCheckFailed;

    public void SetTyped(string text)
    {
        if (text.Length > AdminTvSourceChannelFilter.MaxSearchLength) text = text[..AdminTvSourceChannelFilter.MaxSearchLength];
        if (text == Typed) return;
        Typed = text;
        Cancel(ref _typing);
        // The box says another search already: nothing of the whole list is chosen any more.
        Choice.LetGoOfWhole();
        Sync();
        if (!SearchSent) _ = SendWhenRestedAsync();
    }

    private async Task SendWhenRestedAsync()
    {
        using var typing = new CancellationTokenSource();
        _typing = typing;
        try { await Task.Delay(SearchWait, _time, typing.Token); }
        catch (OperationCanceledException) { return; }
        finally { if (ReferenceEquals(_typing, typing)) _typing = null; }
        Narrow(_filter with { Search = Typed.Trim() });
    }

    public void SetState(AdminTvSourceChannelState state) => Narrow(_filter with { State = state });
    public void SetGroup(string? group) => Narrow(_filter with { Group = string.IsNullOrEmpty(group) ? null : group });
    /// <summary>"Show unmatched" of the line about guides.</summary>
    public void ShowUnmatched() => SetState(AdminTvSourceChannelState.NoGuide);

    private void Narrow(AdminTvSourceChannelFilter filter)
    {
        if (filter == _filter) return;
        _filter = filter;
        // A cursor belongs to the filter that made it. What failed before is tried again when it is asked for again.
        _cursors.Clear();
        _failed.Clear();
        CheckGroup();
        Sync();
    }

    /// <summary>Reads the groups again, or only whether the chosen one is there, whichever failed.</summary>
    public Task RetryGroupsAsync()
    {
        if (_groups.Failed) return _groups.RetryAsync();
        _groupKnown = null;
        CheckGroup();
        return Task.CompletedTask;
    }

    private void OnGroups()
    {
        if (_disposed) return;
        if (!_groups.Loading) _groupsAnswered = true;
        CheckGroup();
        Raise();
    }

    /// <summary>
    /// Whether the chosen group is still in the source. It can be on another page of the groups or outside their search, so only a complete listing
    /// or a question about that one name can tell that it is gone; then every group is shown again.
    /// </summary>
    private void CheckGroup()
    {
        if (Group is not { } group || _groups.Loading || (!_groups.Failed && _groups.Names.Contains(group)))
        {
            Cancel(ref _checkingGroup);
            _groupCheckFailed = false;
            return;
        }
        if (!_groups.Failed && !_groups.Searchable) SetGroup(null);
        else if (_checkingGroup == null && !(_groupKnown is { } known && known.Group == group && _time.GetUtcNow() - known.At < Fresh)) _ = AskForGroupAsync(group);
    }

    private async Task AskForGroupAsync(string group)
    {
        var checking = _checkingGroup = new();
        _groupCheckFailed = false;
        try
        {
            var there = await _api.HasGroupAsync(_owner, SourceId, group, checking.Token);
            if (!ReferenceEquals(_checkingGroup, checking)) return;
            _checkingGroup = null;
            _groupKnown = (group, _time.GetUtcNow());
            if (Group != group) CheckGroup();
            else if (!there) SetGroup(null);
        }
        catch (Exception)
        {
            if (!ReferenceEquals(_checkingGroup, checking) || !_owner.IsCurrent) return;
            _checkingGroup = null;
            _groupCheckFailed = Group == group;
        }
        finally { checking.Dispose(); }
        Raise();
    }

    // --- The page shown -----------------------------------------------------------------

    /// <summary>The page shown: the one asked for, or the one before it while that is read. Null before the first, and after a read that failed.</summary>
    public AdminTvSourceChannelPage? Page => Failed ? null : _shown;
    public IReadOnlyList<AdminTvSourceChannel> Rows => Page?.Items ?? [];
    /// <summary>The page asked for could not be read. The filters stay, to be changed.</summary>
    public bool Failed => _failed.Contains(_asked);
    public bool CountFailed => _asked.Cursor != null && _failed.Contains(_asked with { Cursor = null });
    /// <summary>
    /// What decides how the section is laid out was not answered yet: the list and the groups. The section shows its placeholders until then, so
    /// that nothing is put in between once it is drawn.
    /// </summary>
    public bool IsOpening => !_hasSource || (_started && !(_groupsAnswered && (_shown != null || Failed)));
    /// <summary>The source lists nothing: neither filters nor a table are shown.</summary>
    public bool IsEmpty => Source.ChannelCount == 0;
    /// <summary>The rows shown are not the ones asked for: nothing is done to them, and they are dimmed.</summary>
    public bool IsPlaceholder => !Failed && !_pages.ContainsKey(_asked);
    private bool IsPending => !SearchSent || IsPlaceholder;
    /// <summary>How many channels the filter keeps, as the first page last said; null while that is not known.</summary>
    public long? Total => SearchSent && !CountFailed && _pages.TryGetValue(_asked with { Cursor = null }, out var first) ? first.Page.Matching : null;
    /// <summary>The page and count have answered, including failures. A whole choice requires a positive count.</summary>
    public bool Settled => !IsPending && (Total != null || Failed || CountFailed);

    public bool HasPager => _cursors.Count > 0 || Page?.NextCursor != null;
    public int PageNumber => _cursors.Count + 1;
    /// <summary>A short non-final page means the limit cannot predict how many pages remain.</summary>
    public long? PageCount => Total is not { } total || Page == null || IsPlaceholder ? null
        : Page.NextCursor == null ? PageNumber
        : Rows.Count == PageSize && RowsBefore == (long)_cursors.Count * PageSize && total > RowsBefore + Rows.Count
            ? (total + PageSize - 1) / PageSize : null;
    /// <summary>Rows on the pages before the one shown.</summary>
    public long RowsBefore => _cursors.Count == 0 ? 0 : _cursors[^1].Offset;
    public bool CanGoBack => _cursors.Count > 0;
    public bool CanGoNext => Page?.NextCursor != null && !IsPending;

    public void NextPage()
    {
        if (!CanGoNext) return;
        _cursors.Add((Page!.NextCursor!, RowsBefore + Rows.Count));
        _failed.Clear();
        Sync();
    }

    public void PreviousPage()
    {
        if (!CanGoBack) return;
        _cursors.RemoveAt(_cursors.Count - 1);
        _failed.Clear();
        Sync();
    }

    /// <summary>Reads the page that failed again.</summary>
    public void Retry()
    {
        if (!_started || _disposed) return;
        if (Failed || !CountFailed) _ = FetchAsync(_asked);
        if (CountFailed) _ = FetchAsync(_asked with { Cursor = null });
        Raise();
    }

    /// <summary>Brings everything in line with the filter and the cursor: what is read, what is shown, and what stays chosen.</summary>
    private void Sync()
    {
        if (_disposed || !_started || !_owner.IsCurrent) return;
        while (true)
        {
            _asked = new(_filter, _cursors.Count > 0 ? _cursors[^1].Cursor : null);
            // The first page carries how many the filter keeps; it is the same read while that page is shown.
            var first = _asked with { Cursor = null };
            foreach (var other in _reading.Keys.Where(query => query != _asked && query != first).ToArray()) StopReading(other);
            Need(_asked);
            Need(first);
            if (!_pages.TryGetValue(_asked, out var held)) break;
            _shown = held.Page;
            // A later page that has emptied (its channels were switched away or removed) is not a place to be left: back to the first.
            if (_cursors.Count == 0 || held.Page.Items.Count > 0 || _reading.ContainsKey(_asked)) break;
            _cursors.Clear();
        }
        // A whole choice goes with the filter it was made under, and with a list that failed or holds nothing.
        if (Choice.IsWhole && (Choice.Whole != _filter || Failed || CountFailed || Total == 0)) Choice.LetGoOfWhole();
        if (AskingOff is { Ids: null } && !Choice.IsWhole) CloseOff();
        FollowPicker();
        Raise();
    }

    private void Need(Query query)
    {
        if (_reading.ContainsKey(query)) return;
        if (_pages.TryGetValue(query, out var held))
        {
            var age = _time.GetUtcNow() - held.ReadAt;
            if (age >= KeepFor) _pages.Remove(query);
            else if (!held.Stale && age < Fresh) return;
        }
        // A read that failed waits to be tried again.
        if (!_failed.Contains(query)) _ = FetchAsync(query);
    }

    private void StopReading(Query query)
    {
        if (!_reading.Remove(query, out var reading)) return;
        try { reading.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Reads one page. Null when it failed, or is not wanted any more.</summary>
    private async Task<AdminTvSourceChannelPage?> FetchAsync(Query query)
    {
        StopReading(query);
        var reading = _reading[query] = new();
        _failed.Remove(query);
        AdminTvSourceChannelPage? page = null;
        try
        {
            page = await _api.PageAsync(_owner, SourceId, query.Filter, PageSize, query.Cursor, ct: reading.Token);
            if (!_reading.TryGetValue(query, out var now) || !ReferenceEquals(now, reading)) return null;
            if (query.Cursor == null && page.Matching == null) throw new InvalidDataException("Missing source channel count.");
            Keep(query, page);
        }
        catch (Exception)
        {
            if (!_reading.TryGetValue(query, out var now) || !ReferenceEquals(now, reading) || !_owner.IsCurrent) return null;
            _failed.Add(query);
            page = null;
        }
        finally { reading.Dispose(); }
        _reading.Remove(query);
        Sync();
        return page;
    }

    private void Keep(Query query, AdminTvSourceChannelPage page)
    {
        var now = _time.GetUtcNow();
        var first = _asked with { Cursor = null };
        bool Shown(Query other) => other == _asked || other == first;
        foreach (var old in _pages.Where(pair => now - pair.Value.ReadAt >= KeepFor && !Shown(pair.Key)).Select(pair => pair.Key).ToArray()) _pages.Remove(old);
        while (_pages.Count >= KeepAtMost && _pages.Where(pair => !Shown(pair.Key)).ToArray() is { Length: > 0 } others) _pages.Remove(others.MinBy(pair => pair.Value.ReadAt).Key);
        _pages[query] = new(page, now);
    }

    /// <summary>Everything read of the list and its groups is old. What is shown stays until its answer is in.</summary>
    private void ReadListAgain()
    {
        if (_disposed || !_started || !_owner.IsCurrent) return;
        foreach (var held in _pages.Values) held.Stale = true;
        _failed.Clear();
        // A read on its way may have been answered before what is new.
        foreach (var query in _reading.Keys.ToArray()) StopReading(query);
        _groupKnown = null;
        Cancel(ref _checkingGroup);
        if (AskingOff is { Ids: null } question && !Working && WatchingState != AdminTvWatchingState.Checking) Ask(question);
        _ = _groups.RetryAsync();
        Sync();
    }

    /// <summary>After a write: channels, collections, guides and the source name each other, so all of it is read again.</summary>
    private void ReadAgain()
    {
        if (_disposed || !_owner.IsCurrent) return;
        _offers.MarkStale();
        _collectionsReadAt = null;
        var before = Source;
        _sourceChanged();
        // A host may have supplied changed records synchronously and already restarted the reads.
        if (ReferenceEquals(before, Source)) ReadListAgain();
    }

    /// <summary>
    /// Puts a channel as it was just written into the pages that list it, and takes it out of those whose filter it no longer meets, before they are
    /// read again.
    /// </summary>
    private void Write(AdminTvSourceChannel written)
    {
        foreach (var (query, held) in _pages)
        {
            var page = held.Page;
            var at = -1;
            for (var index = 0; index < page.Items.Count && at < 0; index++) if (page.Items[index].ChannelId == written.ChannelId) at = index;
            if (at < 0) continue;
            var items = page.Items.ToList();
            var kept = query.Filter.KeepsGuideOf(written);
            // The answer to a write carries no logo address.
            if (kept) items[at] = written with { LogoUrl = written.LogoUrl ?? items[at].LogoUrl };
            else items.RemoveAt(at);
            held.Page = page with { Items = items, Matching = kept || page.Matching is not { } matching ? page.Matching : matching - 1 };
        }
        ShowHeld();
    }

    /// <summary>Shows what a switch did at once, before the page is read again.</summary>
    private void WriteEnabled(Func<Query, AdminTvSourceChannel, bool> switched, bool enabled)
    {
        foreach (var (query, held) in _pages)
            if (held.Page.Items.Any(row => row.Enabled != enabled && switched(query, row)))
                held.Page = held.Page with { Items = [.. held.Page.Items.Select(row => row.Enabled != enabled && switched(query, row) ? row with { Enabled = enabled } : row)] };
        ShowHeld();
    }

    /// <summary>What was written into the pages held is on screen before anything is raised.</summary>
    private void ShowHeld()
    {
        if (_pages.TryGetValue(_asked, out var held)) _shown = held.Page;
    }

    private void Raise()
    {
        if (!_disposed) Changed?.Invoke();
    }

    private static void Cancel(ref CancellationTokenSource? source)
    {
        var running = source;
        source = null;
        try { running?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>The section is left: every read ends. A write on its way still lands, and is still said.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Changed = null;
        Cancel(ref _typing);
        Cancel(ref _checkingGroup);
        Cancel(ref _following);
        Cancel(ref _watching);
        foreach (var query in _reading.Keys.ToArray()) StopReading(query);
        _groups.Dispose();
        Collecting?.Close();
        Picker?.Dispose();
        Picker = null;
        Editing?.Dispose();
        Editing = null;
    }
}
