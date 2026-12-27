using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>Which parts of the Channels page changed, so that the page touches nothing else.</summary>
[Flags]
public enum AdminTvListChange
{
    None = 0,
    Header = 1,
    Filters = 2,
    Rows = 4,
    Selection = 8,
    Notices = 16,
    Airings = 32,
    Dialogs = 64,
    Groups = 128,
    All = 255,
}

public enum AdminTvToastKind { Success, Warning, Error }

/// <summary>A toast of the page. <see cref="ShowsShared"/>: its action opens the list on the channels that share a number.</summary>
public sealed record AdminTvListToast(AdminTvToastKind Kind, string Message)
{
    /// <summary>How long it stays when it is not the usual time.</summary>
    public int? DurationMs { get; init; }
    public string? ActionLabel { get; init; }
    public Func<Task>? Action { get; init; }
    public bool ShowsShared { get; init; }
}

/// <summary>
/// Live › Channels (WebUI <c>AdminTvChannels</c>): the filters, the pages of the list and their cursors, what is chosen, and every read and write.
/// <para>
/// It belongs to one page and one thread: call it from the page's, and its answers come back there. It draws nothing; <see cref="Changed"/> says
/// which parts to look at again. The page shown stays until the next answer is in, and a page read in the last 30 seconds is not read again.
/// </para>
/// </summary>
public sealed partial class AdminTvChannelsController : IDisposable
{
    /// <summary>Rows a page: one read of what is shown.</summary>
    public const int PageSize = 50;
    private static readonly TimeSpan SearchWait = TimeSpan.FromMilliseconds(300);
    /// <summary>How long an answer is good for before it is read again when it is shown once more.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);
    private const int CachedPages = 60;
    private static readonly TimeSpan SettingsAgain = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SourcesAgain = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AiringsAgain = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AiringsFresh = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LineupWait = TimeSpan.FromSeconds(1);

    private sealed record Query(AdminTvChannelFilter Filter, AdminTvChannelSort Sort, string? Cursor);
    private sealed class Cached(AdminTvListPage page, DateTimeOffset readAt) { public AdminTvListPage Page { get; } = page; public DateTimeOffset ReadAt { get; } = readAt; public bool Stale; }

    private readonly AdminTvChannelsApi _api;
    private readonly AdminMonitorAuthority _authority;
    private readonly TimeProvider _time;
    private readonly AdminAuthorityLifetime _lifetime;
    private readonly Shared<AdminTvListSettings> _settings;
    private readonly Shared<IReadOnlyList<AdminTvListSource>> _sources;
    private readonly Shared<IReadOnlyList<AdminTvListCollection>> _collections;
    private readonly Shared<AdminTvListNumbers> _numbers;
    private readonly Shared<AdminTvLastSwitch> _lastSwitch;
    private readonly Dictionary<Query, Cached> _pages = [];
    private readonly Dictionary<AdminTvAiringQuery, (AdminTvLineupAirings Airings, DateTimeOffset ReadAt)> _airingsRead = [];
    private readonly List<string> _cursors = [];
    private SynchronizationContext? _context;
    private AdminTvChannelChoice _choice = new();
    private AdminTvChannelFilter _filter = AdminTvChannelFilter.From(new());
    private AdminTvChannelSort _orderedBy;
    private CancellationTokenSource? _typing;
    private Query? _asked;
    private AdminTvListPage? _shown;
    private Query? _shownFor;
    private Exception? _failed;
    private CancellationTokenSource? _fetch;
    private bool _fetchQuiet;
    private long? _numbersFor;
    private AdminTvAiringQuery? _airingsFor;
    private CancellationTokenSource? _airingsLoop;
    private AdminTvLineupAirings? _airings;
    private IReadOnlyDictionary<string, string>? _collectionNames;
    private CancellationTokenSource? _lineupWait;
    private bool _lineupChanged;
    private bool _refreshPending;
    private bool _refreshGroups;
    private bool _holdsNews;
    private IReadOnlyList<AdminTvListSource>? _groupSources;
    private bool _disposed;

    public AdminTvChannelsController(AdminTvChannelsApi api, AdminMonitorAuthority authority, TimeProvider? time = null)
    {
        _api = api;
        _authority = authority;
        _time = time ?? TimeProvider.System;
        _lifetime = new(authority);
        _lifetime.Retired += OnRetired;
        _settings = new(this, (lease, ct) => _api.SettingsAsync(lease, ct)!, () => LiveOn == true ? null : SettingsAgain, OnSettings);
        // Whether a source keeps failing is said only while live channels are on.
        _sources = new(this, (lease, ct) => _api.SourcesAsync(lease, ct)!, () => Settings is { LiveEnabled: true } ? SourcesAgain : null, OnSources);
        _collections = new(this, (lease, ct) => _api.CollectionsAsync(lease, ct)!, () => null, OnCollections);
        _numbers = new(this, (lease, ct) => _api.NextNumberAsync(lease, ct)!, () => null, () => Raise(AdminTvListChange.Header));
        _lastSwitch = new(this, (lease, ct) => _api.LastSwitchAsync(lease, ct), () => null, () => Raise(AdminTvListChange.Notices));
    }

    public event Action<AdminTvListChange>? Changed;
    public event Action<AdminTvListToast>? Toast;
    /// <summary>The administrator's authority ended: everything read is gone. Open again if it is available.</summary>
    public event Action? Retired;

    public MonitorAuthorityLease? Owner => _lifetime.Owner;

    // --- What is read and shared ------------------------------------------------

    public AdminTvListSettings? Settings => _settings.Value;
    /// <summary>Whether live channels are on: the feature and its live part. Null until the settings are read.</summary>
    public bool? LiveOn => Settings is { } settings ? settings.Enabled && settings.LiveEnabled : null;
    public IReadOnlyList<AdminTvListSource>? Sources => _sources.Value;
    /// <summary>False once the server said that it has no live channels: no source, no group and nothing to import.</summary>
    public bool HasLivePart => !Presentation.IsNotInBuild(_sources.Error);
    /// <summary>The sources worth a warning: only while live channels are on.</summary>
    public IReadOnlyList<AdminTvListSource> FailingSources => Settings is { LiveEnabled: true } ? [.. (Sources ?? []).Where(source => source.IsFailing)] : [];
    public IReadOnlyList<AdminTvListCollection>? Collections => _collections.Value;
    public bool CollectionsFailed => _collections.Error != null;
    public IReadOnlyDictionary<string, string>? CollectionNames => _collectionNames;
    public string? NextNumber => _numbers.Value?.NextNumber;
    public AdminTvLastSwitch? LastSwitch => _lastSwitch.Value;
    public Task RetryCollectionsAsync() => _collections.ReadAsync();

    // --- The filters ------------------------------------------------------------

    /// <summary>The search as it is typed.</summary>
    public string Typed { get; private set; } = "";
    /// <summary>The search typed has been sent: what is asked for is what the box says.</summary>
    public bool SearchSent => Typed.Trim() == _choice.Search;
    public AdminTvChannelSort Sort { get; private set; }
    /// <summary>Rows can be dragged to another place: only in the order of their numbers.</summary>
    public bool Arranging { get; private set; }

    /// <summary>
    /// The choices as the controls show them. A source or a collection deleted elsewhere while it was the filter reads as all of them.
    /// </summary>
    public AdminTvChannelChoice Choice => _choice;

    /// <summary>What the server is asked to keep.</summary>
    public AdminTvChannelFilter Filter => _filter;

    /// <summary>The groups to choose from, or null where a list is not narrowed by one.</summary>
    public AdminTvGroupBrowser? Groups { get; private set; }

    public void SetTyped(string text)
    {
        if (text.Length > AdminTvChannelFilter.MaxSearchLength) text = text[..AdminTvChannelFilter.MaxSearchLength];
        if (text == Typed) return;
        Typed = text;
        Cancel(ref _typing);
        Sync(AdminTvListChange.Filters);
        if (!SearchSent) _ = SendWhenRestedAsync();
    }

    private async Task SendWhenRestedAsync()
    {
        if (Owner is not { IsCurrent: true } owner) return;
        using var typing = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        _typing = typing;
        try { await Task.Delay(SearchWait, _time, typing.Token); }
        catch (OperationCanceledException) { return; }
        finally { if (ReferenceEquals(_typing, typing)) _typing = null; }
        _choice = _choice with { Search = Typed.Trim() };
        Sync(AdminTvListChange.Filters);
    }

    public void SetState(AdminTvChannelState state) => Choose(_choice with { State = state });
    public void SetCollection(AdminTvChannelCollection collection) => Choose(_choice with { Collection = collection });
    public void SetGroup(string? group) => Choose(_choice with { Group = string.IsNullOrEmpty(group) ? null : group });
    /// <summary>A group chosen under one source may not be in another, so it goes with the source.</summary>
    public void SetOrigin(AdminTvChannelOrigin origin) => Choose(_choice with { Origin = origin, Group = null });

    private void Choose(AdminTvChannelChoice choice)
    {
        if (choice == _choice) return;
        _choice = choice;
        Sync(AdminTvListChange.Filters);
    }

    public void SetSort(AdminTvChannelSort sort)
    {
        if (sort == Sort) return;
        Sort = sort;
        if (sort != AdminTvChannelSort.Number) Arranging = false;
        Sync(AdminTvListChange.Filters);
    }

    public void ToggleArranging()
    {
        Arranging = !Arranging;
        if (Arranging) Sort = AdminTvChannelSort.Number;
        Sync(AdminTvListChange.Filters);
    }

    /// <summary>The page as it opens, from the start, on <paramref name="state"/>: what "Show them" of the shared-number warning asks for.</summary>
    public void StartOver(AdminTvChannelState state)
    {
        if (Working || HasQuestion || HoldsNews) return;
        ClearWork();
        Cancel(ref _typing);
        Typed = "";
        Sort = AdminTvChannelSort.Number;
        Arranging = false;
        _choice = new() { State = state };
        Sync(AdminTvListChange.All);
    }

    // --- The page shown ---------------------------------------------------------

    /// <summary>The page shown: the one asked for, or the one before it while that is read. Null before the first, and after a read that failed.</summary>
    public AdminTvListPage? Page => _failed != null && _shownFor != _asked ? null : _shown;
    public IReadOnlyList<AdminTvListChannel> Rows => Page?.Items ?? [];
    public AdminTvListCounts? Counts => Page?.Counts;
    public long Matching => Counts?.Matching ?? 0;
    /// <summary>The page asked for could not be read. The filters stay, to be changed.</summary>
    public bool Failed => _failed != null;
    /// <summary>Nothing was read yet.</summary>
    public bool IsFirstLoad => Page == null && _failed == null;
    /// <summary>The rows shown are of the query before.</summary>
    private bool IsPlaceholder => _failed == null && _shownFor != _asked;
    private bool IsFetching => _fetch != null && !_fetchQuiet;
    /// <summary>
    /// Something that decides how the page is laid out was not answered yet: the list, the switches, the sources, the names of the collections or
    /// the last switch of everything. The page shows its placeholders until then, so that nothing is put in between once it is drawn.
    /// </summary>
    public bool IsOpening => IsFirstLoad || !(_settings.Answered && _sources.Answered && _collections.Answered && _lastSwitch.Answered);
    /// <summary>
    /// The list on screen is the one asked for, and the search typed has been sent. Only then can the whole of it be chosen or acted on, since its
    /// count is the promise.
    /// </summary>
    public bool Settled => SearchSent && !IsPlaceholder && !IsFetching;
    public bool HasPager => _cursors.Count > 0 || Page?.NextCursor != null;
    public int PageNumber => _cursors.Count + 1;
    public long PageCount => Math.Max(PageNumber, (Matching + PageSize - 1) / PageSize);
    /// <summary>Rows on the pages before the one shown.</summary>
    public long RowsBefore => (long)_cursors.Count * PageSize;
    public bool CanGoBack => _cursors.Count > 0;
    // A page shown while the next is read has the cursor of its own filters, which the server refuses with others; and one being read again may hold
    // a cursor the server no longer takes.
    public bool CanGoNext => Page?.NextCursor != null && !IsPlaceholder && !IsFetching;

    public void NextPage()
    {
        if (!CanGoNext) return;
        _cursors.Add(Page!.NextCursor!);
        Sync(AdminTvListChange.None);
    }

    public void PreviousPage()
    {
        if (!CanGoBack) return;
        _cursors.RemoveAt(_cursors.Count - 1);
        Sync(AdminTvListChange.None);
    }

    /// <summary>
    /// Reads the list again after a failure. A later page may have failed for its cursor, so the list starts again from its first page, on the
    /// server: the first page held from before carries the cursor that failed.
    /// </summary>
    public void Retry()
    {
        MarkStale();
        if (_cursors.Count == 0) _ = FetchAsync();
        else
        {
            _cursors.Clear();
            Sync(AdminTvListChange.None);
        }
    }

    /// <summary>What is on a channel of the page. Known is false where nothing can be said.</summary>
    public (bool Known, AdminTvAiring? Airing) AiringOf(AdminTvListChannel channel) =>
        _airings != null && _airingsFor != null ? _airings.Of(channel.Id, _airingsFor, _filter) : (false, null);

    // --- Opening and leaving ----------------------------------------------------

    /// <summary>Starts, or starts again after a departure, with the choices of the page's address.</summary>
    public void Open(AdminTvChannelChoice? choice = null, AdminTvChannelSort sort = AdminTvChannelSort.Number)
    {
        _context = SynchronizationContext.Current;
        _lifetime.Resume();
        _lifetime.Open();
        Clear();
        if (choice != null)
        {
            _choice = choice;
            Typed = choice.Search;
            Sort = sort;
            Arranging &= sort == AdminTvChannelSort.Number;
        }
        else _choice = _choice with { Search = Typed.Trim() };
        _ = _settings.ReadAsync();
        _ = _sources.ReadAsync();
        _ = _collections.ReadAsync();
        _ = _lastSwitch.ReadAsync();
        if (Owner is { } owner) _ = PollLineupAsync(owner);
        Sync(AdminTvListChange.All);
    }

    /// <summary>Leaves the page: every read, wait and question ends, and what was read is dropped.</summary>
    public void Suspend()
    {
        _lifetime.Retire();
        Clear();
    }

    private void OnRetired()
    {
        void Run()
        {
            if (_disposed || Owner != null) return;
            Clear();
            Raise(AdminTvListChange.All);
            Retired?.Invoke();
        }
        if (_context == null || ReferenceEquals(_context, SynchronizationContext.Current)) Run();
        else _context.Post(_ => Run(), null);
    }

    private void Clear()
    {
        Cancel(ref _typing);
        Cancel(ref _fetch);
        Cancel(ref _airingsLoop);
        Cancel(ref _lineupWait);
        _settings.Stop();
        _sources.Stop();
        _collections.Stop();
        _numbers.Stop();
        _lastSwitch.Stop();
        Groups?.Dispose();
        Groups = null;
        _collectionNames = null;
        _pages.Clear();
        _airingsRead.Clear();
        _cursors.Clear();
        _asked = _shownFor = null;
        _shown = null;
        _failed = null;
        _numbersFor = null;
        _airingsFor = null;
        _airings = null;
        _lineupChanged = _refreshPending = _refreshGroups = false;
        _groupSources = null;
        ClearWork();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Retired -= OnRetired;
        _lifetime.Dispose();
        Clear();
        Changed = null;
        Retired = null;
    }

    // --- Following the choices ---------------------------------------------------

    private void OnSettings()
    {
        _sources.Schedule();
        Sync(AdminTvListChange.Header | AdminTvListChange.Notices | AdminTvListChange.Dialogs);
    }

    private void OnSources()
    {
        if (_groupSources != null && Sources != null && !_groupSources.SequenceEqual(Sources))
        {
            // An applied refresh can replace groups on the same source; retry status cannot.
            _refreshGroups |= !_groupSources.Select(source => (source.Id, source.LastSuccessAt))
                .SequenceEqual(Sources.Select(source => (source.Id, source.LastSuccessAt)));
            // Falling back to a previously visited filter must not reuse its pre-refresh rows.
            MarkStale();
        }
        _groupSources = Sources;
        Sync(AdminTvListChange.Notices | AdminTvListChange.Filters);
    }

    private void OnCollections()
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in Collections ?? []) names[row.Id] = row.Name;
        _collectionNames = Collections == null ? null : names;
        if (_choice.Collection.Id is { } id && _collectionNames != null && !names.ContainsKey(id))
        {
            // The selected collection vanished. Don't show a pre-write page as the new list.
            _choice = _choice with { Collection = AdminTvChannelCollection.All };
            _pages.Remove(new(AdminTvChannelFilter.From(_choice), Sort, null));
        }
        Sync(AdminTvListChange.Filters | AdminTvListChange.Dialogs);
    }

    /// <summary>
    /// Brings everything in line with the choices: the filter they make, the page it asks for, what stays chosen, and what is on. It is run after
    /// every change of a choice and after every answer that can change what a choice means.
    /// </summary>
    private void Sync(AdminTvListChange change)
    {
        if (Owner is not { IsCurrent: true }) return;
        // Reconcile the stored choice too: a removed source must not reappear in a later query.
        if (!HasLivePart || _choice.Origin.SourceId is { } source && Sources != null && Sources.All(row => row.Id != source))
            _choice = _choice with { Origin = AdminTvChannelOrigin.All, Group = null };
        else if (_choice.Group != null && (_choice.Origin == AdminTvChannelOrigin.Virtual || _sources.Answered && Sources is not { Count: > 0 }))
            _choice = _choice with { Group = null };
        if (_choice.Collection.Id is { } collection && Collections is { } collections && collections.All(row => row.Id != collection))
        {
            _choice = _choice with { Collection = AdminTvChannelCollection.All };
            // The cached first page can still show the deleted membership and pre-write channel states.
            _pages.Remove(new Query(AdminTvChannelFilter.From(_choice), Sort, null));
        }
        var filter = AdminTvChannelFilter.From(Choice);
        if (filter != _filter || Sort != _orderedBy)
        {
            // A filter or an order come back to starts from its first page: the cursors it had are of a list that may have moved since.
            _filter = filter;
            _orderedBy = Sort;
            _cursors.Clear();
            change |= AdminTvListChange.Filters;
        }
        if (Selection.Follow(_filter, SearchSent)) change |= AdminTvListChange.Selection;
        CloseAnsweredQuestions();
        SyncGroups();
        Ask();
        SyncAirings();
        Raise(change | AdminTvListChange.Rows | AdminTvListChange.Selection);
    }

    private void Raise(AdminTvListChange change)
    {
        if (!_disposed && change != AdminTvListChange.None) Changed?.Invoke(change);
    }

    private void Ask()
    {
        var query = new Query(_filter, Sort, _cursors.Count > 0 ? _cursors[^1] : null);
        if (query == _asked) return;
        _asked = query;
        _failed = null;
        if (_pages.TryGetValue(query, out var cached) && _time.GetUtcNow() - cached.ReadAt < CacheFor)
        {
            _shown = cached.Page;
            _shownFor = query;
            if (!cached.Stale && _time.GetUtcNow() - cached.ReadAt < Fresh)
            {
                Cancel(ref _fetch);
                AfterPage();
                if (_cursors.Count == 0 && query.Cursor != null) Ask();
                return;
            }
        }
        _ = FetchAsync();
    }

    /// <summary>Reads the page asked for. Null when it failed, or another page was asked for meanwhile.</summary>
    /// <param name="quiet">The page stays usable as it is meanwhile, and a failure is not shown.</param>
    private async Task<AdminTvListPage?> FetchAsync(bool quiet = false)
    {
        Cancel(ref _fetch);
        if (_asked is not { } query || Owner is not { IsCurrent: true } owner) return null;
        var fetch = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        _fetch = fetch;
        _fetchQuiet = quiet;
        _refreshPending = false;
        if (!quiet) Raise(AdminTvListChange.Rows | AdminTvListChange.Selection);
        try
        {
            var page = await _api.ChannelsAsync(owner, query.Filter, query.Sort, PageSize, query.Cursor, ct: fetch.Token);
            if (!ReferenceEquals(_fetch, fetch)) return null;
            _fetch = null;
            Remember(query, page);
            _shown = page;
            _shownFor = query;
            _failed = null;
            AfterPage();
            Sync(AdminTvListChange.Header | AdminTvListChange.Dialogs);
            return page;
        }
        catch (OperationCanceledException) when (fetch.IsCancellationRequested) { return null; }
        catch (Exception error)
        {
            if (!ReferenceEquals(_fetch, fetch)) return null;
            _fetch = null;
            if (!quiet) _failed = error;
            Sync(AdminTvListChange.Header | AdminTvListChange.Dialogs);
            return null;
        }
        finally
        {
            if (ReferenceEquals(_fetch, fetch)) _fetch = null;
            fetch.Dispose();
            if (_refreshPending && _fetch == null && owner.IsCurrent)
            {
                if (!Shown || HoldsNews || Working || HasQuestion) LineupChanged();
                else _ = FetchAsync(quiet: true);
            }
        }
    }

    private void Remember(Query query, AdminTvListPage page)
    {
        var now = _time.GetUtcNow();
        foreach (var old in _pages.Where(pair => now - pair.Value.ReadAt >= CacheFor).Select(pair => pair.Key).ToArray()) _pages.Remove(old);
        if (_pages.Count >= CachedPages) _pages.Remove(_pages.MinBy(pair => pair.Value.ReadAt).Key);
        _pages[query] = new(page, now) { Stale = _lineupChanged || _refreshPending };
    }

    private void MarkStale()
    {
        foreach (var cached in _pages.Values) cached.Stale = true;
    }

    private void AfterPage()
    {
        // The next number changes with the lineup's size.
        if (_shown is { } page && _numbersFor != page.Counts.Total)
        {
            _numbersFor = page.Counts.Total;
            _ = _numbers.ReadAsync();
        }
        // A later page that has emptied is not a place to be left: back to the first.
        if (Settled && Rows.Count == 0 && _cursors.Count > 0) _cursors.Clear();
    }

    private void SyncGroups()
    {
        var origin = Choice.Origin;
        if (Owner is not { } owner || !HasLivePart || Sources is not { Count: > 0 } sources || origin == AdminTvChannelOrigin.Virtual)
        {
            if (Groups == null) return;
            Groups.Dispose();
            Groups = null;
            Raise(AdminTvListChange.Groups);
            return;
        }
        // Keep the open picker's search, results and cursor history until it closes.
        if (_refreshGroups && HoldsNews && Groups != null) return;
        var one = origin.SourceId != null;
        IReadOnlyList<string> ids = one ? [origin.SourceId!] : [.. sources.Select(source => source.Id)];
        if (!_refreshGroups && Groups?.Covers(ids, one, owner) == true) return;
        _refreshGroups = false;
        Groups?.Dispose();
        Groups = new(_api, owner, ids, one, _time, OnGroups, () => _choice.Group);
        _ = Groups.StartAsync();
    }

    private void OnGroups()
    {
        if (Groups is { Loading: false, Failed: false, MissingGroup: { } missing } && _choice.Group == missing)
        {
            MarkStale();
            SetGroup(null);
        }
        Raise(AdminTvListChange.Groups);
    }

    // --- What is on -------------------------------------------------------------

    private void SyncAirings()
    {
        var query = IsPlaceholder ? _airingsFor : AdminTvAiringQuery.For(Rows, Settings, _filter, Sort);
        if (query == _airingsFor) return;
        _airingsFor = query;
        Cancel(ref _airingsLoop);
        _airings = null;
        if (query == null) return;
        var wait = TimeSpan.Zero;
        if (_airingsRead.TryGetValue(query, out var read))
        {
            _airings = read.Airings;
            if (_time.GetUtcNow() - read.ReadAt is var age && age < AiringsFresh) wait = AiringsAgain - age;
        }
        _ = FollowAiringsAsync(query, wait);
    }

    private async Task FollowAiringsAsync(AdminTvAiringQuery query, TimeSpan wait)
    {
        if (Owner is not { IsCurrent: true } owner) return;
        using var loop = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        _airingsLoop = loop;
        try
        {
            while (true)
            {
                if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, loop.Token);
                await WhenShownAsync(loop.Token);
                wait = AiringsAgain;
                try
                {
                    var airings = AdminTvLineupAirings.From(await _api.OnNowAsync(owner, query, loop.Token));
                    if (!ReferenceEquals(_airingsLoop, loop)) return;
                    if (_airingsRead.Count >= CachedPages) _airingsRead.Clear();
                    _airingsRead[query] = (airings, _time.GetUtcNow());
                    _airings = airings;
                }
                catch (Exception) when (!loop.IsCancellationRequested) { _airings = null; } // Nothing is said of what cannot be read.
                Raise(AdminTvListChange.Airings);
            }
        }
        catch (Exception) when (loop.IsCancellationRequested) { }
        finally { if (ReferenceEquals(_airingsLoop, loop)) _airingsLoop = null; }
    }

    private void ReadAiringsAgain()
    {
        if (_airingsFor is not { } query) return;
        Cancel(ref _airingsLoop);
        _ = FollowAiringsAsync(query, TimeSpan.Zero);
    }

    // --- Reading again ----------------------------------------------------------

    private TaskCompletionSource? _shownAgain;

    /// <summary>Whether the window shows the page. What is read again by itself waits while it does not, and is read at once when it is back.</summary>
    public bool Shown
    {
        get => _shownAgain == null;
        set
        {
            if (value == Shown) return;
            var waiting = _shownAgain;
            _shownAgain = value ? null : new(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting?.TrySetResult();
        }
    }

    private Task WhenShownAsync(CancellationToken ct) => _shownAgain?.Task.WaitAsync(ct) ?? Task.CompletedTask;

    /// <summary>Show schedule warnings and read the lineup again after channel creation.</summary>
    public void ChannelsMade(IReadOnlyList<string> warnings)
    {
        if (Owner is not { IsCurrent: true }) return;
        StartSaying();
        Warnings = Presentation.Warnings(warnings);
        Raise(AdminTvListChange.Notices);
        Invalidate();
    }

    /// <summary>
    /// After a write: channels, collections and sources name each other, so all of it is read again. What is shown stays until its answer is in.
    /// </summary>
    /// <param name="pageIsCurrent">The page shown was read since the write.</param>
    private void Invalidate(bool pageIsCurrent = false)
    {
        if (Owner is not { IsCurrent: true }) return;
        if (!pageIsCurrent) _lineupChanged = false;
        _refreshGroups = true;
        MarkStale();
        if (pageIsCurrent && !_lineupChanged && !_refreshPending && _shownFor is { } shown && _pages.TryGetValue(shown, out var cached)) cached.Stale = false;
        if (!pageIsCurrent) _ = FetchAsync();
        _ = _settings.ReadAsync();
        _ = _sources.ReadAsync();
        _ = _collections.ReadAsync();
        _ = _numbers.ReadAsync();
        _ = _lastSwitch.ReadAsync();
        ReadAiringsAgain();
    }

    /// <summary>A row is being dragged, or a dialog or a menu of the page is open: news from the server waits.</summary>
    public bool HoldsNews
    {
        get => _holdsNews;
        set
        {
            if (_holdsNews == value) return;
            _holdsNews = value;
            if (!value && _refreshGroups && Owner is { IsCurrent: true }) SyncGroups();
        }
    }

    // Profile events omit edits to channels the profile cannot see, including disabled ones.
    private async Task PollLineupAsync(MonitorAuthorityLease owner)
    {
        var token = owner.Token;
        try
        {
            while (owner.IsCurrent)
            {
                await Task.Delay(TimeSpan.FromMinutes(2), _time, token);
                await WhenShownAsync(token);
                if (owner.IsCurrent) LineupChanged();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    /// <summary>Coalesce TV and administrator events and quietly refresh once the page is at rest.</summary>
    public void LineupChanged()
    {
        _lineupChanged = true;
        _ = ReadNewsAsync();
    }

    private async Task ReadNewsAsync()
    {
        if (!_lineupChanged || _lineupWait != null || Owner is not { IsCurrent: true } owner) return;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        _lineupWait = wait;
        try
        {
            // Several changes come together: they are one read, once the page is at rest.
            do
            {
                await Task.Delay(LineupWait, _time, wait.Token);
                await WhenShownAsync(wait.Token);
            }
            while (_lineupChanged && (HoldsNews || Working || HasQuestion));
        }
        catch (OperationCanceledException) { return; }
        finally { if (ReferenceEquals(_lineupWait, wait)) _lineupWait = null; }
        if (!_lineupChanged) return;
        _lineupChanged = false;
        MarkStale();
        // A pending request can have taken its snapshot before the event. Follow it with one fresh read.
        _refreshPending = _fetch != null;
        if (!_refreshPending) _ = FetchAsync(quiet: true);
        _refreshGroups = true;
        _ = _sources.ReadAsync();
        _ = _settings.ReadAsync();
        _ = _collections.ReadAsync();
        _ = _numbers.ReadAsync();
    }

    private static void Cancel(ref CancellationTokenSource? source)
    {
        var running = source;
        source = null;
        try { running?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>One read the whole page shares: its last answer, and when it is read again by itself.</summary>
    private sealed class Shared<T>(AdminTvChannelsController page, Func<MonitorAuthorityLease, CancellationToken, Task<T?>> read, Func<TimeSpan?> again, Action answered)
        where T : class
    {
        private CancellationTokenSource? _running;
        private CancellationTokenSource? _waiting;

        /// <summary>The last answer. A read that fails keeps the one before it.</summary>
        public T? Value { get; private set; }
        /// <summary>Why the last read failed, or null.</summary>
        public Exception? Error { get; private set; }
        /// <summary>A read has ended, one way or the other.</summary>
        public bool Answered { get; private set; }

        public async Task ReadAsync()
        {
            Cancel(ref _waiting);
            Cancel(ref _running);
            if (page.Owner is not { IsCurrent: true } owner) return;
            var running = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
            _running = running;
            try
            {
                var value = await read(owner, running.Token);
                if (!ReferenceEquals(_running, running)) return;
                Value = value;
                Error = null;
            }
            catch (OperationCanceledException) when (running.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                if (!ReferenceEquals(_running, running)) return;
                Error = error;
            }
            finally
            {
                if (ReferenceEquals(_running, running)) _running = null;
                running.Dispose();
            }
            Answered = true;
            Schedule();
            answered();
        }

        public void Schedule()
        {
            Cancel(ref _waiting);
            if (_running == null && again() is { } after) _ = WaitAsync(after);
        }

        private async Task WaitAsync(TimeSpan after)
        {
            if (page.Owner is not { IsCurrent: true } owner) return;
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
            _waiting = waiting;
            try
            {
                await Task.Delay(after, page._time, waiting.Token);
                await page.WhenShownAsync(waiting.Token);
            }
            catch (OperationCanceledException) { return; }
            finally { if (ReferenceEquals(_waiting, waiting)) _waiting = null; }
            await ReadAsync();
        }

        public void Stop()
        {
            Cancel(ref _waiting);
            Cancel(ref _running);
            Value = null;
            Error = null;
            Answered = false;
        }
    }
}
