using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Core.Services;

/// <summary>What the person did to one title: <see cref="Saved"/> is what the server held when they first touched it.</summary>
public sealed record TasteSeedEdit(MediaItem Item, bool Picked, bool Saved);

public enum TasteSeedRecoveryNotice { None, RefreshFailed, Added, Removed, Unknown, UpdateFailed }

/// <param name="Saved">The changes are on the server (or there were none): the picker may close.</param>
/// <param name="Confirmed">What the server acknowledged: true for a new favorite, false for a removed one.</param>
/// <param name="Sent">A write was attempted, so favorites and recommendations may have changed.</param>
/// <param name="Failure">Why nothing was saved. An unfinished save is <see cref="TasteSeedSession.SaveError"/>.</param>
public sealed record TasteSeedSaveOutcome(bool Saved, IReadOnlyDictionary<string, bool> Confirmed, bool Sent = false,
    int Added = 0, int Removed = 0, Exception? Failure = null);

/// <summary>
/// One profile's visit to "Pick what you love", as the WebUI's <c>pages/TasteSeed.tsx</c> behaves: an append-only
/// browse grid mixed by taste, up to three frozen refine rounds, explicit changes only, and recovery of a save whose
/// outcome is unknown. Not thread-safe: the picker calls it from its own thread.
/// </summary>
public sealed class TasteSeedSession
{
    public const int MinimumPicks = 3;
    private readonly RecommendationsApi _api;
    private readonly long _accessGeneration;
    private readonly Dictionary<string, MediaItem> _items = new(StringComparer.Ordinal);
    private readonly List<string> _itemOrder = [];
    private readonly List<List<string>> _pages = [];
    private readonly List<string> _browseOrder = [];
    private readonly Dictionary<string, TasteSeedEdit> _edits = new(StringComparer.Ordinal);
    private readonly List<string> _editOrder = [];
    private readonly HashSet<string> _locked = new(StringComparer.Ordinal);
    private readonly List<TasteSeedRound> _rounds = [];
    private readonly HashSet<string> _cursors = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, bool>? _checked;
    private bool _checkFailed, _retryFailed, _browsing, _refining;
    private Task<IReadOnlyList<MediaItem>?>? _fetch;
    private string? _cursor;

    public TasteSeedSession(RecommendationsApi api)
    {
        _api = api;
        Owner = api.CaptureIdentityContext();
        _accessGeneration = api.AccessGeneration;
    }

    public ApiIdentityContext Owner { get; }
    public bool IsCurrentOwner => _api.IsCurrentIdentityContext(Owner);
    private bool IsCurrentLineup => _api.TasteSeedPages.IsCurrent(Owner, _accessGeneration);
    public bool CanPreserveOnReconnect => IsCurrentLineup;
    public event Action? Changed;

    /// <summary>The first cards are still being read.</summary>
    public bool IsLoading { get; private set; }
    public bool IsFetching => _fetch != null;
    public bool IsFetchingNextPage => _fetch != null && _pages.Count > 0;
    public Exception? LoadError { get; private set; }
    public bool HasNextPage => _cursor != null;
    public bool HasItems => _items.Count > 0;
    /// <summary>The catalog was read and holds nothing this profile may see.</summary>
    public bool IsEmpty => !IsLoading && LoadError == null && _pages.Count > 0 && _items.Count == 0 && !HasNextPage;
    public bool IsSaving { get; private set; }
    public bool IsRecovering { get; private set; }
    public TasteSeedSaveException? SaveError { get; private set; }
    public bool RequestingRound { get; private set; }

    public IReadOnlyList<MediaItem> Browsed
    {
        get
        {
            var visible = new List<MediaItem>(_browseOrder.Count);
            foreach (var id in _browseOrder)
                if (_items.TryGetValue(id, out var item)) visible.Add(item);
            if (visible.Count > 0) return visible;
            var first = _pages.FirstOrDefault(page => page.Count > 0);
            return first == null ? [] : first.Take(TasteSeedPages.FirstPageSize).Select(id => _items[id]).ToList();
        }
    }

    public int RoundNumber => _rounds.Count;
    public TasteSeedRound? CurrentRound => _rounds.Count == 0 ? null : _rounds[^1];
    public IReadOnlyList<MediaItem> RoundCards => CurrentRound is { } round
        ? round.Ids.Where(_items.ContainsKey).Select(id => _items[id]).ToList()
        : [];

    /// <summary>The picks in the order they were made, those of later rounds included.</summary>
    public IReadOnlyList<MediaItem> Selected
    {
        get
        {
            var picks = new List<MediaItem>();
            foreach (var item in Browsed)
                if (item.UserState?.IsFavorite == true && !_edits.ContainsKey(item.ContentId)) picks.Add(item);
            foreach (var id in _editOrder)
                if (_edits[id].Picked) picks.Add(_items.GetValueOrDefault(id) ?? _edits[id].Item);
            return picks;
        }
    }

    public bool IsLocked(string id) => _locked.Contains(id);
    public bool Ready => Selected.Count >= MinimumPicks;
    /// <summary>Some writes may or may not have landed: nothing else is saved until that is settled.</summary>
    public bool NeedsRefresh => SaveError?.Unconfirmed.Count > 0;
    public bool LockPicks => NeedsRefresh || IsSaving || RequestingRound && IsFetchingNextPage;

    public int TotalRounds
    {
        get
        {
            if (HasNextPage) return TasteSeedRanking.MaxRounds;
            var available = Available();
            var left = _itemOrder.Count(id => available(_items[id]));
            return Math.Min(TasteSeedRanking.MaxRounds,
                _rounds.Count + (left + TasteSeedRanking.RoundSize - 1) / TasteSeedRanking.RoundSize);
        }
    }

    public bool LastRound => _rounds.Count > 0 && _rounds.Count >= TotalRounds;
    public bool CanRefine => Ready && !NeedsRefresh && _rounds.Count < TotalRounds;
    public bool RoundFailed => RequestingRound && LoadError != null && _pages.Count > 0 && CanRefine;
    public bool MoreToBrowse => _items.Count > Browsed.Count || HasNextPage;

    /// <summary>Whether the grid may take more cards as it is scrolled.</summary>
    public bool CanBrowseMore => _rounds.Count == 0 && !_browsing && !IsFetching && !IsLoading && LoadError == null
        && !LockPicks && HasItems && MoreToBrowse;

    /// <summary>Reads the first cards, going on while pages hold nothing this profile may see.</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        IsLoading = true;
        LoadError = null;
        Raise();
        try
        {
            if (_pages.Count == 0 && await FetchAsync(ct) == null) return;
            while (_items.Count == 0 && HasNextPage)
                if (await FetchAsync(ct) == null) return;
        }
        finally
        {
            IsLoading = false;
            Raise();
        }
    }

    public async Task RetryLoadAsync(CancellationToken ct = default)
    {
        if (_items.Count == 0) { await LoadAsync(ct); return; }
        LoadError = null;
        if (RequestingRound || _rounds.Count > 0 || NeedsRefresh || IsSaving)
        {
            // Back or an unpick can leave a failed round read without an eligible Next action.
            // Retry the cursor without changing the visible round or appending to the grid.
            RequestingRound = false;
            if (HasNextPage) await FetchAsync(ct);
            Raise();
            return;
        }
        await BrowseMoreAsync(ct);
    }

    /// <summary>Appends the next cards, mixed by the picks at the time they arrive. Cards already shown never move.</summary>
    public async Task BrowseMoreAsync(CancellationToken ct = default)
    {
        if (_browsing || IsSaving || NeedsRefresh || _rounds.Count > 0) return;
        _browsing = true;
        try
        {
            do
            {
                var shown = Browsed.Select(item => item.ContentId).ToList();
                var browsed = shown.ToHashSet(StringComparer.Ordinal);
                var pool = _itemOrder.Where(id => !browsed.Contains(id)).Select(id => _items[id]).ToList();
                // A page can have too few alternatives once excess anime is set aside. Read at most one extra page.
                for (var read = 0; HasNextPage && read < 2; read++)
                {
                    var picks = Selected;
                    var buffered = TasteSeedRanking.Pool(pool, picks, TasteSeedPages.FirstPageSize).Count;
                    var needChoice = read == 0 && picks.Count > 0 && buffered == pool.Count;
                    if (buffered >= TasteSeedPages.FirstPageSize + (needChoice ? 1 : 0)) break;
                    var page = await FetchAsync(ct);
                    if (page == null)
                    {
                        // A failed lookahead must not strand cards already available for this batch.
                        if (pool.Count == 0 || LoadError == null || ct.IsCancellationRequested || !IsCurrentLineup) return;
                        break;
                    }
                    var held = pool.Select(item => item.ContentId).ToHashSet(StringComparer.Ordinal);
                    pool.AddRange(page.Where(item => !browsed.Contains(item.ContentId) && held.Add(item.ContentId)));
                    if (page.Count == 0) break;
                }
                var next = TasteSeedRanking.BrowseBatch(pool, Selected, TasteSeedPages.FirstPageSize);
                if (next.Count > 0)
                {
                    _browseOrder.Clear();
                    _browseOrder.AddRange(shown);
                    _browseOrder.AddRange(next.Select(item => item.ContentId));
                    return;
                }
                // Nothing to show yet: read on, as the WebUI's end marker does while it stays on screen.
            } while (HasNextPage);
        }
        finally
        {
            _browsing = false;
            Raise();
        }
    }

    /// <summary>Opens the next round. A page can supply several rounds: unseen cards come first.</summary>
    public async Task<bool> RefineAsync(CancellationToken ct = default)
    {
        if (!CanRefine || _refining || IsFetching || IsSaving) return false;
        _refining = true;
        try
        {
            var picks = Selected;
            var browsedCards = Browsed;
            var browsed = browsedCards.Select(item => item.ContentId).ToHashSet(StringComparer.Ordinal);
            var available = Available();
            var fresh = _itemOrder.Where(id => !browsed.Contains(id)).Select(id => _items[id]).Where(available).ToList();
            if (HasNextPage && TasteSeedRanking.Pool(fresh, picks, TasteSeedRanking.RoundSize).Count < TasteSeedRanking.RoundSize)
            {
                RequestingRound = true;
                LoadError = null;
                var held = fresh.Select(item => item.ContentId).ToHashSet(StringComparer.Ordinal);
                do
                {
                    var page = await FetchAsync(ct);
                    if (page == null) return false;
                    available = Available();
                    fresh.AddRange(page.Where(item => !browsed.Contains(item.ContentId) && available(item) && held.Add(item.ContentId)));
                } while (HasNextPage && fresh.Count == 0 && !browsedCards.Any(available));
            }
            RequestingRound = false;
            if (TasteSeedRanking.Pool(fresh, picks, TasteSeedRanking.RoundSize).Count < TasteSeedRanking.RoundSize)
                fresh.AddRange(browsedCards.Where(Available()));
            var round = TasteSeedRanking.Round(fresh, picks, _rounds);
            if (round.Ids.Count == 0) return false;
            _rounds.Add(round);
            return true;
        }
        finally
        {
            _refining = false;
            Raise();
        }
    }

    public void Back()
    {
        if (_rounds.Count == 0 || IsSaving || IsFetchingNextPage) return;
        RequestingRound = false;
        // Keep every round pick available for review and undo, beyond the three header pictures too.
        if (_rounds.Count == 1) KeepPicksShown();
        _rounds.RemoveAt(_rounds.Count - 1);
        Raise();
    }

    public void Toggle(string id, bool picked)
    {
        if (_locked.Contains(id) || LockPicks) return;
        var edit = _edits.GetValueOrDefault(id);
        var item = edit?.Item ?? _items.GetValueOrDefault(id);
        if (item == null) return;
        _editOrder.Remove(id);
        _editOrder.Add(id);
        _edits[id] = new(item, picked, edit?.Saved ?? item.UserState?.IsFavorite == true);
        Raise();
    }

    /// <summary>Saves the explicit changes only, even when a round loaded favorites the grid never showed.</summary>
    public async Task<TasteSeedSaveOutcome> SaveAsync()
    {
        var nothing = new Dictionary<string, bool>();
        if (!Ready || IsSaving || NeedsRefresh) return new(false, nothing);
        var add = _editOrder.Where(id => _edits[id] is { Picked: true, Saved: false }).ToList();
        var remove = _editOrder.Where(id => _edits[id] is { Picked: false, Saved: true }).ToList();
        if (add.Count == 0 && remove.Count == 0) return new(true, nothing);
        IsSaving = true;
        SaveError = null;
        Raise();
        try
        {
            var (added, removed) = await TasteSeedSave.RunAsync(_api, Owner, add, remove);
            var confirmed = add.ToDictionary(id => id, _ => true, StringComparer.Ordinal);
            foreach (var id in remove) confirmed[id] = false;
            return new(true, confirmed, Sent: true, added, removed);
        }
        catch (TasteSeedSaveException unfinished)
        {
            // Retain the picks even if later pages omit the saved cards.
            KeepPicksShown();
            if (unfinished.Interrupted) Lock(unfinished.Unconfirmed);
            Reconcile(unfinished.Confirmed);
            SaveError = unfinished;
            _checked = null;
            _checkFailed = _retryFailed = false;
            return new(false, unfinished.Confirmed, Sent: true);
        }
        catch (Exception ex)
        {
            return new(false, nothing, Sent: true, Failure: ex);
        }
        finally
        {
            // A partly failed save can also have changed favorites.
            _api.TasteSeedPages.Clear();
            IsSaving = false;
            Raise();
        }
    }

    // Recovery of an unfinished save: a failed request is either one removal or one batch of additions.

    public IReadOnlyList<string> PendingIds => SaveError?.Unconfirmed ?? [];
    public bool PendingIsRemoval => PendingIds.Any(id => _edits.GetValueOrDefault(id)?.Picked == false);
    public IReadOnlyList<string> MissingIds => PendingIds.Where(id => _checked?.ContainsKey(id) != true).ToList();
    /// <summary>The check succeeded but some titles have no readable membership.</summary>
    public bool PendingUnavailable => !PendingIsRemoval && _checked != null && MissingIds.Count > 0;
    public bool CanSkipPending => PendingUnavailable || !PendingIsRemoval && _checkFailed && _retryFailed;
    public MediaItem? Find(string id) => _items.GetValueOrDefault(id) ?? _edits.GetValueOrDefault(id)?.Item;

    public async Task<TasteSeedRecoveryNotice> RefreshPendingAsync(Action<IReadOnlyDictionary<string, bool>>? onConfirmed = null)
    {
        if (!NeedsRefresh || IsRecovering) return TasteSeedRecoveryNotice.None;
        var pending = PendingIds;
        var confirmed = new Dictionary<string, bool>(StringComparer.Ordinal);
        IsRecovering = true;
        Raise();
        try
        {
            var membership = await TasteSeedSave.CheckAsync(_api, Owner, pending);
            _checked = membership;
            _checkFailed = false;
            // Publish the known subset even if other titles are unavailable and later skipped.
            foreach (var (id, saved) in membership)
                if (_edits.TryGetValue(id, out var edit) && edit.Saved != saved) confirmed[id] = saved;
            _api.TasteSeedPages.Clear();
            if (membership.Count == pending.Count) Recovered(membership);
            else if (PendingIsRemoval) return TasteSeedRecoveryNotice.RefreshFailed;
            else Reconcile(membership);
        }
        catch (Exception)
        {
            _checked = null;
            _checkFailed = true;
            return TasteSeedRecoveryNotice.RefreshFailed;
        }
        finally
        {
            IsRecovering = false;
            Raise();
        }
        if (confirmed.Count > 0) onConfirmed?.Invoke(confirmed);
        return TasteSeedRecoveryNotice.None;
    }

    /// <summary>Repeats only the interrupted request.</summary>
    public async Task<(TasteSeedRecoveryNotice Notice, int Added)> RetryPendingAsync()
    {
        if (!NeedsRefresh || IsRecovering) return (TasteSeedRecoveryNotice.None, 0);
        var ids = PendingIds;
        var removal = PendingIsRemoval;
        IsRecovering = true;
        Raise();
        try
        {
            await TasteSeedSave.RunAsync(_api, Owner, removal ? [] : ids, removal ? ids : []);
            Recovered(ids.ToDictionary(id => id, _ => !removal, StringComparer.Ordinal));
            return (removal ? TasteSeedRecoveryNotice.Removed : TasteSeedRecoveryNotice.Added, 0);
        }
        catch (TasteSeedSaveException unfinished)
        {
            _retryFailed = true;
            if (unfinished.Interrupted) Lock(ids);
            return (TasteSeedRecoveryNotice.Unknown, unfinished.Added);
        }
        catch (Exception)
        {
            _retryFailed = true;
            return (TasteSeedRecoveryNotice.UpdateFailed, 0);
        }
        finally
        {
            _api.TasteSeedPages.Clear();
            IsRecovering = false;
            Raise();
        }
    }

    /// <summary>Abandons the edits that cannot be checked. It says nothing about whether the write reached Favorites.</summary>
    public void SkipPending()
    {
        if (!CanSkipPending || IsRecovering) return;
        var missing = MissingIds;
        Lock(missing);
        Recovered(_checked ?? new Dictionary<string, bool>(), missing);
        Raise();
    }

    private void Recovered(IReadOnlyDictionary<string, bool> membership, IReadOnlyList<string>? skipped = null)
    {
        foreach (var id in skipped ?? [])
        {
            _edits.Remove(id);
            _editOrder.Remove(id);
        }
        Reconcile(membership);
        SaveError = null;
        _checked = null;
        _checkFailed = _retryFailed = false;
    }

    // Only the baseline changes: click order and the original card stay.
    private void Reconcile(IReadOnlyDictionary<string, bool> membership)
    {
        foreach (var (id, saved) in membership)
        {
            if (_edits.TryGetValue(id, out var edit)) _edits[id] = edit with { Saved = saved };
            SetFavorite(id, saved);
        }
    }

    private void SetFavorite(string id, bool saved)
    {
        if (_items.TryGetValue(id, out var item)) (item.UserState ??= new()).IsFavorite = saved;
    }

    private void Lock(IEnumerable<string> ids) => _locked.UnionWith(ids);

    private void KeepPicksShown()
    {
        var order = Browsed.Select(item => item.ContentId).ToList();
        var held = order.ToHashSet(StringComparer.Ordinal);
        order.AddRange(Selected.Select(item => item.ContentId).Where(held.Add));
        _browseOrder.Clear();
        _browseOrder.AddRange(order);
    }

    // What a round may still offer.
    private Func<MediaItem, bool> Available()
    {
        var selected = Selected.Select(item => item.ContentId).ToHashSet(StringComparer.Ordinal);
        var shown = _rounds.SelectMany(round => round.Ids).ToHashSet(StringComparer.Ordinal);
        return item => !selected.Contains(item.ContentId) && !_edits.ContainsKey(item.ContentId)
            && !_locked.Contains(item.ContentId) && !shown.Contains(item.ContentId)
            && item.UserState?.IsFavorite != true && item.UserState?.NotInterested != true;
    }

    private async Task<IReadOnlyList<MediaItem>?> FetchAsync(CancellationToken ct)
    {
        if (_fetch is { } joined) return await joined;
        var fetch = ReadNextAsync(ct);
        if (fetch.IsCompleted) return await fetch;
        _fetch = fetch;
        Raise();
        try { return await fetch; }
        finally
        {
            _fetch = null;
        }
    }

    // The next page, taken into the lineup; null when it could not be read.
    private async Task<IReadOnlyList<MediaItem>?> ReadNextAsync(CancellationToken ct)
    {
        try
        {
            var page = await _api.TasteSeedPages.ReadAsync(Owner, _accessGeneration, _cursor).WaitAsync(ct);
            // The shared read may have completed before this consumer resumed.
            if (ct.IsCancellationRequested || !IsCurrentLineup) return null;
            var ids = new List<string>(page.Items.Count);
            foreach (var item in page.Items)
            {
                if (_items.TryAdd(item.ContentId, item)) _itemOrder.Add(item.ContentId);
                else _items[item.ContentId] = item;
                ids.Add(item.ContentId);
            }
            _pages.Add(ids);
            // A cursor seen before would read the same page for ever.
            _cursor = page.NextCursor != null && _cursors.Add(page.NextCursor) ? page.NextCursor : null;
            LoadError = null;
            return page.Items;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !IsCurrentLineup)
        {
            return null;
        }
        catch (Exception ex)
        {
            LoadError = ex;
            return null;
        }
    }

    private void Raise() => Changed?.Invoke();
}
