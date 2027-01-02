using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Shares bounded, short-lived item-detail requests between card intent and
/// the detail page. Entries are keyed by item and library scope, because a
/// library-scoped read is a different server request. Consumer cancellation
/// never cancels a request another surface may still use.
/// <para>
/// Speculative intent (<see cref="Prefetch"/>) owns at most one request at a
/// time. Newer intent replaces and cancels the older speculative request, and
/// a speculative request starts only after earlier speculative requests have
/// finished, so pointer sweeps cannot fan out. Foreground reads
/// (<see cref="GetAsync(string, int?, CancellationToken)"/>) adopt a matching
/// request, which then belongs to its foreground consumers, or start immediately. They
/// never wait behind unrelated speculative work, and they cancel unadopted
/// speculative work for other keys.
/// </para>
/// </summary>
public sealed class ItemDetailPrefetchCache
{
    private readonly record struct Key(string ContentId, int? LibraryId);

    private sealed class Entry(Key key, DateTimeOffset createdAt, bool speculative)
    {
        public Key Key { get; } = key;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public Task<MediaItemDetail> Task { get; set; } = null!;
        public CancellationTokenSource? Request { get; set; } = new();
        // True only while the request is speculative, unadopted and unsettled.
        public bool Speculative { get; set; } = speculative;
        public int Consumers { get; set; }
        public bool HasPrefetchConsumer { get; set; }
        // Lets an adopted request skip the speculative start gate.
        public TaskCompletionSource? Promoted { get; } = speculative
            ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
    }

    private readonly object _sync = new();
    private readonly Dictionary<Key, Entry> _entries = new();
    private readonly HashSet<MetadataRead> _metadataReads = [];
    private readonly Func<string, int?, CancellationToken, Task<MediaItemDetail>> _fetch;
    private readonly bool _supportsLibraryScope;
    private readonly Func<string> _contextKey;
    private readonly TimeProvider _time;
    private readonly TimeSpan _ttl;
    private readonly int _capacity;
    private string? _activeContextKey;
    // The single unadopted speculative entry, if any.
    private Entry? _speculative;
    // Completes once every previously started speculative request has settled.
    private Task _speculativeTail = Task.CompletedTask;
    // Removal sequence: a consumer that awaited a task across a Clear or an
    // Invalidate of its item must not apply that pre-mutation result.
    private long _sequence;
    private long _clearedAt;
    private readonly Dictionary<string, long> _invalidatedAt = new(StringComparer.Ordinal);
    private const int MaxReadAttempts = 3;
    private readonly Dictionary<string, (Task Pending, long Revision)> _progressSaves = new(StringComparer.Ordinal);
    private long _progressSaveRevision;
    private readonly Func<ApiIdentityContext>? _progressContext;
    private ApiIdentityContext? _progressSaveContext;

    public long ProgressSaveRevision
    {
        get { lock (_sync) { EnsureProgressContext(); return _progressSaveRevision; } }
    }

    private void EnsureProgressContext()
    {
        var context = _progressContext?.Invoke();
        // Access-only read invalidation must not retire same-profile writes.
        if (_progressSaveContext == context) return;
        _progressSaveContext = context;
        _progressSaves.Clear();
        ++_progressSaveRevision;
    }

    // Keep final saves alive independently of detail-page recipients. Scoped
    // loads use this barrier whether or not this cache serves their scope.
    public void TrackProgressSave(Task persisted, string? contentId = null, string? seriesId = null,
        Func<bool>? isCurrent = null)
    {
        List<CancellationTokenSource>? cancel = null;
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            if (isCurrent?.Invoke() == false) return;
            EnsureProgressContext();
            ++_progressSaveRevision;
            InvalidateUserStateLocked([contentId], string.IsNullOrWhiteSpace(seriesId) ? [] : [seriesId], ref cancel);
            // The empty key is reserved for writes whose entire scope is unknown.
            foreach (var id in new[] { contentId, seriesId }.OfType<string>().Where(id => id.Length > 0)
                .DefaultIfEmpty(string.Empty).Distinct(StringComparer.Ordinal))
            {
                var pending = _progressSaves.TryGetValue(id, out var previous) && !previous.Pending.IsCompleted
                    ? Task.WhenAll(previous.Pending, settled.Task) : settled.Task;
                _progressSaves[id] = (pending, _progressSaveRevision);
            }
        }
        CancelAll(cancel);
        // Register outside the gate: an already settled write can invoke its
        // continuation inline, including cancellation callbacks.
        CompleteProgressSave(persisted, contentId, seriesId, isCurrent, settled);
    }

    private static bool ProgressScopeMatches(string id, string? contentId, string? seriesId) =>
        contentId == null || id.Length == 0 || id == contentId || id == seriesId;

    private long ProgressSaveRevisionLocked(string? contentId, string? seriesId) =>
        _progressSaves.Where(pair => ProgressScopeMatches(pair.Key, contentId, seriesId))
            .Select(pair => pair.Value.Revision).DefaultIfEmpty(0).Max();

    public long GetProgressSaveRevision(string contentId, string? seriesId = null)
    {
        lock (_sync)
        {
            EnsureProgressContext();
            return ProgressSaveRevisionLocked(contentId, seriesId);
        }
    }

    // Capture every scope before a read, since its series may only become
    // known in the response. Pending saves are deliberately absent: even if
    // they settle during the read, that snapshot still needs reconciliation.
    public IReadOnlyDictionary<string, long> CaptureSettledProgressSaves()
    {
        lock (_sync)
        {
            EnsureProgressContext();
            return _progressSaves.Where(pair => pair.Value.Pending.IsCompleted)
                .ToDictionary(pair => pair.Key, pair => pair.Value.Revision, StringComparer.Ordinal);
        }
    }

    public bool HasProgressSavesSince(
        IReadOnlyDictionary<string, long> settled, string contentId, string? seriesId = null)
    {
        lock (_sync)
        {
            EnsureProgressContext();
            return _progressSaves.Any(pair => ProgressScopeMatches(pair.Key, contentId, seriesId)
                && (!settled.TryGetValue(pair.Key, out var revision) || revision != pair.Value.Revision));
        }
    }

    public async Task WaitForProgressSettlementAsync(
        CancellationToken cancellationToken, string? contentId = null, string? seriesId = null)
    {
        while (true)
        {
            Task pending;
            long revision;
            lock (_sync)
            {
                EnsureProgressContext();
                revision = ProgressSaveRevisionLocked(contentId, seriesId);
                pending = Task.WhenAll(_progressSaves.Where(pair => ProgressScopeMatches(pair.Key, contentId, seriesId))
                    .Select(pair => pair.Value.Pending));
            }
            await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                EnsureProgressContext();
                if (revision == ProgressSaveRevisionLocked(contentId, seriesId)) return;
            }
        }
    }

    private void CompleteProgressSave(Task persisted, string? contentId, string? seriesId,
        Func<bool>? isCurrent, TaskCompletionSource settled) => _ = persisted.ContinueWith(save =>
    {
        // The write owner reports errors; readers wait for settlement only.
        _ = save.Exception;
        List<CancellationTokenSource>? cancel = null;
        lock (_sync)
            if (isCurrent?.Invoke() != false)
                InvalidateUserStateLocked([contentId], string.IsNullOrWhiteSpace(seriesId) ? [] : [seriesId], ref cancel);
        CancelAll(cancel);
        settled.TrySetResult();
    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    public ItemDetailPrefetchCache(CatalogApi catalogApi, AuthService authService)
        : this((contentId, libraryId, cancellationToken) => libraryId.HasValue
                ? catalogApi.GetItemDetailAsync(contentId, libraryId, cancellationToken)
                : catalogApi.GetItemDetailAsync(contentId, cancellationToken),
            contextKey: () => string.Join('\n',
                authService.ConfiguredServerUrl,
                authService.CurrentUser?.Id,
                authService.SelectedProfileId,
                catalogApi.CaptureContext().RequestContextGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
                catalogApi.LocalizedReadGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture)))
    {
        _progressContext = catalogApi.CaptureIdentityContext;
    }

    /// <summary>
    /// Creates an unscoped-only cache. Library-scoped reads are not served
    /// (<see cref="SupportsLibraryScope"/> is false), so callers keep reading
    /// them directly and scoped speculative intent is ignored.
    /// </summary>
    public ItemDetailPrefetchCache(
        Func<string, CancellationToken, Task<MediaItemDetail>> fetch,
        TimeSpan? ttl = null,
        int capacity = 32,
        Func<string>? contextKey = null,
        TimeProvider? timeProvider = null)
        : this(Unscoped(fetch), supportsLibraryScope: false, ttl, capacity, contextKey, timeProvider)
    {
    }

    /// <summary>Creates a cache that serves both unscoped and library-scoped reads.</summary>
    public ItemDetailPrefetchCache(
        Func<string, int?, CancellationToken, Task<MediaItemDetail>> fetch,
        TimeSpan? ttl = null,
        int capacity = 32,
        Func<string>? contextKey = null,
        TimeProvider? timeProvider = null)
        : this(fetch ?? throw new ArgumentNullException(nameof(fetch)), supportsLibraryScope: true,
            ttl, capacity, contextKey, timeProvider)
    {
    }

    private ItemDetailPrefetchCache(
        Func<string, int?, CancellationToken, Task<MediaItemDetail>> fetch,
        bool supportsLibraryScope,
        TimeSpan? ttl,
        int capacity,
        Func<string>? contextKey,
        TimeProvider? timeProvider)
    {
        _fetch = fetch;
        _supportsLibraryScope = supportsLibraryScope;
        _contextKey = contextKey ?? (() => string.Empty);
        _time = timeProvider ?? TimeProvider.System;
        _ttl = ttl ?? TimeSpan.FromMinutes(2);
        _capacity = Math.Max(1, capacity);
    }

    private static Func<string, int?, CancellationToken, Task<MediaItemDetail>> Unscoped(
        Func<string, CancellationToken, Task<MediaItemDetail>> fetch)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        return (contentId, _, cancellationToken) => fetch(contentId, cancellationToken);
    }

    /// <summary>True when library-scoped detail is read through this cache.</summary>
    public bool SupportsLibraryScope => _supportsLibraryScope;

    // Keep a mark only for the lifetime of a read, even if capacity or TTL
    // evicts its entry, or a prepared route reads directly from the API.
    public sealed class MetadataRead : IDisposable
    {
        private readonly ItemDetailPrefetchCache _cache;
        internal readonly string ContentId;
        internal readonly int? LibraryId;
        internal volatile bool Invalidated;

        internal MetadataRead(ItemDetailPrefetchCache cache, string contentId, int? libraryId)
        {
            _cache = cache;
            ContentId = contentId;
            LibraryId = libraryId;
        }

        public void Dispose()
        {
            lock (_cache._sync) _cache._metadataReads.Remove(this);
        }
    }

    /// <summary>Track changes from before a prepared GET until its destination watch takes over.</summary>
    public MetadataRead TrackMetadataRead(string contentId, int? libraryId)
    {
        var read = new MetadataRead(this, contentId, libraryId);
        lock (_sync) _metadataReads.Add(read);
        return read;
    }

    /// <summary>Cumulative request counters for request-count and concurrency diagnosis.</summary>
    public DetailPrefetchCounters Counters
    {
        get
        {
            lock (_sync)
                return new(_speculativeStarted, _speculativeCancelled, _speculativeAdopted,
                    _foregroundStarted, _foregroundReused, _speculativeRunning, _peakSpeculativeRunning);
        }
    }

    private int _speculativeStarted, _speculativeCancelled, _speculativeAdopted,
        _foregroundStarted, _foregroundReused, _speculativeRunning, _peakSpeculativeRunning;

    /// <summary>
    /// Starts or joins an owned read that the caller awaits. Like a foreground
    /// read it is never cancelled by newer speculative intent.
    /// </summary>
    public Task PrefetchAsync(string contentId, int? libraryId = null)
    {
        var key = KeyFor(contentId, libraryId);
        List<CancellationTokenSource>? cancel = null;
        Entry entry;
        lock (_sync) entry = AcquireLocked(key, speculative: false, ref cancel);
        CancelAll(cancel);
        return AwaitConsumerAsync(entry, CancellationToken.None);
    }

    /// <summary>
    /// Starts a speculative request without leaking failures into the UI
    /// event that expressed intent. At most one speculative request is live;
    /// newer intent replaces it. Failed requests are evicted by
    /// <see cref="FetchAndObserveAsync"/>, so normal navigation can retry.
    /// </summary>
    public void Prefetch(string? contentId, int? libraryId = null)
    {
        if (string.IsNullOrWhiteSpace(contentId))
            return;
        // Nothing could consume a scoped result this cache cannot serve.
        if (libraryId.HasValue && !_supportsLibraryScope)
            return;

        var key = new Key(contentId, libraryId);
        List<CancellationTokenSource>? cancel = null;
        lock (_sync) AcquireLocked(key, speculative: true, ref cancel);
        CancelAll(cancel);
    }

    /// <summary>
    /// Returns detail that was not invalidated while this caller awaited it.
    /// Clear() cannot retract a task already handed out, so a result whose
    /// item was cleared or invalidated during the await is read again; after
    /// <see cref="MaxReadAttempts"/> reads a <see cref="UserStateChangedException"/>
    /// is thrown instead of returning state known to be superseded.
    /// </summary>
    public Task<MediaItemDetail> GetAsync(
        string contentId,
        CancellationToken cancellationToken)
        => GetAsync(contentId, null, cancellationToken);

    /// <inheritdoc cref="GetAsync(string, CancellationToken)"/>
    public async Task<MediaItemDetail> GetAsync(
        string contentId,
        int? libraryId,
        CancellationToken cancellationToken)
    {
        var key = KeyFor(contentId, libraryId);
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long observed;
            Entry entry;
            using var read = new MetadataRead(this, contentId, libraryId);
            List<CancellationTokenSource>? cancel = null;
            lock (_sync)
            {
                entry = AcquireLocked(key, speculative: false, ref cancel);
                observed = _sequence;
                _metadataReads.Add(read);
            }
            CancelAll(cancel);
            var detail = await AwaitConsumerAsync(entry, cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                if (!read.Invalidated && !RemovedSince(contentId, observed)) return detail;
            }
            if (attempt >= MaxReadAttempts) throw new UserStateChangedException(contentId);
        }
    }

    /// <summary>
    /// Shares one initial snapshot with a detail page that owns its own scoped
    /// realtime and progress-save reconciliation. Invalidation evicts the entry
    /// for later callers without adding an independent corrective read here.
    /// </summary>
    public async Task<MediaItemDetail> GetSnapshotAsync(
        string contentId, int? libraryId, CancellationToken cancellationToken)
    {
        var key = KeyFor(contentId, libraryId);
        cancellationToken.ThrowIfCancellationRequested();
        List<CancellationTokenSource>? cancel = null;
        Entry entry;
        lock (_sync) entry = AcquireLocked(key, speculative: false, ref cancel);
        CancelAll(cancel);
        return await AwaitConsumerAsync(entry, cancellationToken).ConfigureAwait(false);
    }

    private async Task<MediaItemDetail> AwaitConsumerAsync(Entry entry, CancellationToken cancellationToken)
    {
        try
        {
            return await entry.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CancellationTokenSource? cancel = null;
            lock (_sync)
            {
                if (--entry.Consumers == 0 && !entry.HasPrefetchConsumer && entry.Request is { } request)
                {
                    RemoveIfCurrentLocked(entry);
                    entry.Request = null;
                    cancel = request;
                }
            }
            if (cancel != null) CancelRequest(cancel);
        }
    }

    private Key KeyFor(string contentId, int? libraryId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);
        if (libraryId.HasValue && !_supportsLibraryScope)
            throw new NotSupportedException("This detail cache does not serve library-scoped reads.");
        return new Key(contentId, libraryId);
    }

    private bool RemovedSince(string contentId, long observed)
        => _clearedAt > observed || (_invalidatedAt.TryGetValue(contentId, out var at) && at > observed);

    /// <summary>Retires a scoped mutation, including cached members of its named series.</summary>
    public void InvalidateUserState(IEnumerable<string?> contentIds, IReadOnlyCollection<string> seriesIds)
    {
        List<CancellationTokenSource>? cancel = null;
        lock (_sync) InvalidateUserStateLocked(contentIds, seriesIds, ref cancel);
        CancelAll(cancel);
    }

    private void InvalidateUserStateLocked(IEnumerable<string?> contentIds, IReadOnlyCollection<string> seriesIds,
        ref List<CancellationTokenSource>? cancel)
    {
        var ids = contentIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0 || (seriesIds.Count == 0 && ids.Any(id => !IsMovie(id) && !IsBook(id))))
        {
            ClearLocked(ref cancel);
            return;
        }

        EnsureCurrentContext(ref cancel);
        // Book details can embed progress for other books in series and related rails.
        var booksChanged = ids.Any(IsBook);
        ids.UnionWith(seriesIds);
        foreach (var entry in _entries.Values.Where(entry => ids.Contains(entry.Key.ContentId) ||
                     (booksChanged && IsBook(entry.Key.ContentId)) ||
                     (seriesIds.Count > 0 && IsInChangedSeries(entry, seriesIds))).ToArray())
        {
            ids.Add(entry.Key.ContentId);
            RemoveEntryLocked(entry, ref cancel);
        }
        foreach (var id in ids)
            _invalidatedAt[id] = ++_sequence;
    }

    private static bool IsInChangedSeries(Entry entry, IReadOnlyCollection<string> seriesIds)
    {
        var id = entry.Key.ContentId;
        if (IsMovie(id) || IsBook(id)) return false;
        if (seriesIds.Any(parent => SharesSeriesAnchor(id, parent))) return true;
        if (!entry.Task.IsCompletedSuccessfully) return true;
        var detail = entry.Task.Result;
        return detail.SeriesId is { } parent ? seriesIds.Contains(parent) : detail.Type is "season" or "episode";
    }

    private static bool IsMovie(string id) =>
        id.StartsWith("movie-", StringComparison.Ordinal) || id.StartsWith("movie:", StringComparison.Ordinal);

    private static bool IsBook(string id) =>
        id.StartsWith("audiobook-", StringComparison.Ordinal) || id.StartsWith("audiobook:", StringComparison.Ordinal) ||
        id.StartsWith("ebook-", StringComparison.Ordinal) || id.StartsWith("ebook:", StringComparison.Ordinal);

    private static bool SharesSeriesAnchor(string id, string series) =>
        series.StartsWith("series-", StringComparison.Ordinal) &&
        ((id.StartsWith("season-", StringComparison.Ordinal) && id.AsSpan(7).StartsWith(series.AsSpan(7), StringComparison.Ordinal)
            && id.Length > series.Length && id[series.Length] == '-') ||
         (id.StartsWith("episode-", StringComparison.Ordinal) && id.AsSpan(8).StartsWith(series.AsSpan(7), StringComparison.Ordinal)
            && id.Length > series.Length + 1 && id[series.Length + 1] == '-'));

    /// <summary>Removes every library scope of the item.</summary>
    public void Invalidate(string? contentId)
    {
        if (string.IsNullOrWhiteSpace(contentId)) return;
        List<CancellationTokenSource>? cancel = null;
        lock (_sync)
        {
            EnsureCurrentContext(ref cancel);
            foreach (var entry in _entries.Values.Where(candidate => candidate.Key.ContentId == contentId).ToList())
                RemoveEntryLocked(entry, ref cancel);
            _invalidatedAt[contentId] = ++_sequence;
        }
        CancelAll(cancel);
    }

    /// <summary>
    /// Drops every library scope of the item when the cache holds one, after a
    /// remote catalog change (another device's metadata save, a refresh job).
    /// A consumer still awaiting a dropped request reads again, as with
    /// <see cref="Invalidate"/>. Unlike that, an uncached item records nothing,
    /// so a scan's stream of catalog events cannot grow the per-item marks.
    /// </summary>
    public bool InvalidateCached(string? contentId)
    {
        if (string.IsNullOrWhiteSpace(contentId)) return false;
        List<CancellationTokenSource>? cancel = null;
        var removed = false;
        lock (_sync)
        {
            EnsureCurrentContext(ref cancel);
            foreach (var read in _metadataReads)
                if (read.ContentId == contentId) read.Invalidated = true;
            foreach (var entry in _entries.Values.Where(candidate => candidate.Key.ContentId == contentId).ToList())
            {
                RemoveEntryLocked(entry, ref cancel);
                removed = true;
            }
            if (removed) _invalidatedAt[contentId] = ++_sequence;
        }
        CancelAll(cancel);
        return removed;
    }

    /// <summary>Include other scopes of items known to be in the refreshed library.</summary>
    internal void InvalidateLibrary(int libraryId, HashSet<string> knownItems)
    {
        List<CancellationTokenSource>? cancel = null;
        lock (_sync)
        {
            EnsureCurrentContext(ref cancel);
            foreach (var key in _entries.Keys)
                if (key.LibraryId == libraryId) knownItems.Add(key.ContentId);
            foreach (var read in _metadataReads)
                if (read.LibraryId == libraryId) knownItems.Add(read.ContentId);

            foreach (var read in _metadataReads)
                if (read.LibraryId == null || knownItems.Contains(read.ContentId)) read.Invalidated = true;
            foreach (var entry in _entries.Values.Where(e => e.Key.LibraryId == null || knownItems.Contains(e.Key.ContentId)).ToArray())
                RemoveEntryLocked(entry, ref cancel);
        }
        CancelAll(cancel);
    }

    /// <summary>Invalidate all detail scopes, including outstanding foreground and prepared reads.</summary>
    public void InvalidateAllCached()
    {
        List<CancellationTokenSource>? cancel = null;
        lock (_sync)
        {
            foreach (var read in _metadataReads) read.Invalidated = true;
            ClearLocked(ref cancel);
        }
        CancelAll(cancel);
    }

    public void Clear()
    {
        List<CancellationTokenSource>? cancel = null;
        lock (_sync) ClearLocked(ref cancel);
        CancelAll(cancel);
    }

    public void InvalidateProfileHistory()
    {
        List<CancellationTokenSource>? cancel = null;
        lock (_sync)
        {
            EnsureProgressContext();
            // An import is already persisted. Advance the all-items progress stamp
            // captured before initial and prepared GETs, preserving any local save.
            var pending = _progressSaves.TryGetValue(string.Empty, out var previous)
                ? previous.Pending : Task.CompletedTask;
            _progressSaves[string.Empty] = (pending, ++_progressSaveRevision);
            ClearLocked(ref cancel);
        }
        CancelAll(cancel);
    }

    private void ClearLocked(ref List<CancellationTokenSource>? cancel)
    {
        RetireSpeculativeLocked(ref cancel);
        _entries.Clear();
        _activeContextKey = null;
        MarkClearedLocked();
    }

    private Entry AcquireLocked(Key key, bool speculative, ref List<CancellationTokenSource>? cancel)
    {
        EnsureCurrentContext(ref cancel);
        var now = _time.GetUtcNow();
        PruneExpired(now, ref cancel);
        // Foreground intent for another item supersedes unadopted speculation.
        if (!speculative && _speculative is { } pending && pending.Key != key)
            RetireSpeculativeLocked(ref cancel);

        if (_entries.TryGetValue(key, out var cached))
        {
            if (!speculative)
            {
                if (cached.Speculative) AdoptLocked(cached);
                else _foregroundReused++;
                cached.Consumers++;
            }
            else if (!cached.Speculative)
            {
                // Explicit prefetch intent can also join a foreground read.
                cached.HasPrefetchConsumer = true;
            }
            return cached;
        }

        // A newer speculative intent replaces the older one.
        if (speculative) RetireSpeculativeLocked(ref cancel);
        while (_entries.Count >= _capacity)
            RemoveEntryLocked(_entries.Values.MinBy(candidate => candidate.CreatedAt)!, ref cancel);

        var entry = new Entry(key, now, speculative);
        var gate = speculative ? _speculativeTail : null;
        // Coalesce rapid replacements even if cancelling the previous fetch settles it
        // inline. The first intent starts immediately and promotion bypasses both waits.
        if (gate is { IsCompleted: false })
            gate = Task.WhenAll(gate, Task.Delay(TimeSpan.FromMilliseconds(40), entry.Request!.Token));
        entry.Task = FetchAndObserveAsync(entry, gate, entry.Request!.Token);
        _entries[key] = entry;
        _ = ObserveFetchAsync(entry.Task);
        if (speculative)
        {
            _speculative = entry;
            // Settled tails are dropped so a long session never chains completed work.
            _speculativeTail = _speculativeTail.IsCompleted
                ? Settled(entry.Task) : Task.WhenAll(_speculativeTail, Settled(entry.Task));
            _speculativeStarted++;
        }
        else
        {
            entry.Consumers++;
            _foregroundStarted++;
        }
        return entry;
    }

    private void AdoptLocked(Entry entry)
    {
        // Foreground consumers take over the matching speculative intent.
        entry.Speculative = false;
        if (ReferenceEquals(_speculative, entry)) _speculative = null;
        entry.Promoted?.TrySetResult();
        _speculativeAdopted++;
    }

    private void RetireSpeculativeLocked(ref List<CancellationTokenSource>? cancel)
    {
        if (_speculative is not { } entry) return;
        _speculative = null;
        RemoveIfCurrentLocked(entry);
        entry.Speculative = false;
        cancel ??= new List<CancellationTokenSource>();
        cancel.Add(entry.Request!);
        entry.Request = null;
        _speculativeCancelled++;
    }

    private void RemoveEntryLocked(Entry entry, ref List<CancellationTokenSource>? cancel)
    {
        if (ReferenceEquals(entry, _speculative)) RetireSpeculativeLocked(ref cancel);
        else RemoveIfCurrentLocked(entry);
    }

    private void RemoveIfCurrentLocked(Entry entry)
    {
        if (_entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
            _entries.Remove(entry.Key);
    }

    // Cancel after the dictionary mutation: cancellation can run the
    // request's continuation inline, and that continuation takes this lock.
    private static void CancelAll(List<CancellationTokenSource>? cancel)
    {
        if (cancel == null) return;
        foreach (var source in cancel)
            CancelRequest(source);
    }

    private static void CancelRequest(CancellationTokenSource source)
    {
        try { source.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { /* registrations report their own failures */ }
    }

    private static Task Settled(Task task) => task.ContinueWith(static _ => { }, CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private void EnsureCurrentContext(ref List<CancellationTokenSource>? cancel)
    {
        var contextKey = _contextKey() ?? string.Empty;
        if (_activeContextKey != null
            && !string.Equals(_activeContextKey, contextKey, StringComparison.Ordinal))
        {
            RetireSpeculativeLocked(ref cancel);
            _entries.Clear();
            MarkClearedLocked();
        }
        _activeContextKey = contextKey;
    }

    private void MarkClearedLocked()
    {
        _clearedAt = ++_sequence;
        _invalidatedAt.Clear(); // a clear supersedes every per-item mark
    }

    private static async Task ObserveFetchAsync(Task<MediaItemDetail> fetch)
    {
        try
        {
            await fetch.ConfigureAwait(false);
        }
        catch
        {
            // A discarded or speculative read may finish without a waiter.
            // FetchAndObserveAsync already evicted the failed cache entry.
        }
    }

    private async Task<MediaItemDetail> FetchAndObserveAsync(
        Entry entry,
        Task? speculativeGate,
        CancellationToken cancellationToken)
    {
        // Ensure the caller can publish the shared task into the dictionary
        // before even a synchronously-completed fetch reports failure.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var counted = false;
        try
        {
            // Speculative work starts only after earlier speculative requests
            // settle, unless a foreground consumer adopts it first.
            if (speculativeGate is { IsCompleted: false })
                await Task.WhenAny(speculativeGate, entry.Promoted!.Task)
                    .WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                // Retirement clears the request under this lock before cancelling outside it.
                if (entry.Request == null) throw new OperationCanceledException(cancellationToken);
                if (entry.Speculative)
                {
                    counted = true;
                    _peakSpeculativeRunning = Math.Max(_peakSpeculativeRunning, ++_speculativeRunning);
                }
            }
            using var timing = LibraryPerformanceTrace.Measure(
                counted ? "detail-read-speculative" : "detail-read-foreground");
            var detail = await _fetch(entry.Key.ContentId, entry.Key.LibraryId, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            Settle(entry, failed: false, counted);
            return detail;
        }
        catch
        {
            Settle(entry, failed: true, counted);
            throw;
        }
    }

    private void Settle(Entry entry, bool failed, bool counted)
    {
        CancellationTokenSource? request;
        lock (_sync)
        {
            if (counted) _speculativeRunning--;
            request = entry.Request;
            entry.Request = null;
            entry.Speculative = false;
            if (ReferenceEquals(_speculative, entry)) _speculative = null;
            if (failed) RemoveIfCurrentLocked(entry);
        }
        request?.Dispose();
    }

    private void PruneExpired(DateTimeOffset now, ref List<CancellationTokenSource>? cancel)
    {
        foreach (var entry in _entries.Values
                     .Where(candidate => now - candidate.CreatedAt >= _ttl)
                     .ToList())
        {
            RemoveEntryLocked(entry, ref cancel);
        }
    }
}

/// <summary>Cumulative detail-cache request counters for opt-in diagnosis.</summary>
public readonly record struct DetailPrefetchCounters(
    int SpeculativeStarted,
    int SpeculativeCancelled,
    int SpeculativeAdopted,
    int ForegroundStarted,
    int ForegroundReused,
    int SpeculativeRunning,
    int PeakSpeculativeRunning);
