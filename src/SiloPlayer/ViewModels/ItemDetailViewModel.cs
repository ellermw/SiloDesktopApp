using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Messaging;
using SiloPlayer.Services;

namespace SiloPlayer.ViewModels;

public partial class ItemDetailViewModel : ObservableObject,
    IRecipient<MediaSurfaceChanged>,
    IRecipient<MediaStateInvalidated>,
    IRecipient<NotInterestedChange>,
    IRecipient<PlaybackProgressUpdated>
{
    private readonly CatalogApi _catalogApi;
    private readonly ItemDetailPrefetchCache _detailPrefetchCache;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _companionLoadCts;
    private CancellationTokenSource? _metadataLoadCts;
    public bool IsMetadataRefreshing => _metadataLoadCts != null;
    private long _similarLoadGeneration;
    private long _seasonsLoadGeneration;
    private long _episodesLoadGeneration;
    // Distinguish remapped rows from an empty or still-pending initial list.
    private long _parentPlaybackRevision;
    public long ParentPlaybackRevision => Volatile.Read(ref _parentPlaybackRevision);
    private long _watchedStateGeneration;
    // Write authority is independent of progress/read invalidation revisions.
    private long _watchedWriteGeneration;
    private MediaSurfaceChanged? _suppressedWatchedFeedback;
    private MediaSurfaceChanged? _suppressedViewerFeedback;
    private bool _stateRefreshActive = true;
    private readonly SynchronizationContext? _stateContext = SynchronizationContext.Current;
    private readonly object _remoteStateGate = new();
    private readonly RealtimeMediaStateRefresh _localProgressRefresh;
    private readonly TimeProvider _initialProgressTimeProvider;
    private Task? _remoteStateRefresh;
    private MediaStateInvalidated? _pendingRemoteState;
    private MediaStateInvalidated? _activeRemoteState;
    private MediaStateInvalidated? _initialRemoteState;
    private bool _remoteStateRetryViewerOnly;
    private long _initialStateRevision;
    private long _remoteStateGeneration;
    private long _remotePlaybackStateGeneration;
    private long _localStateGeneration;
    private Task _pendingLocalProgressSave = Task.CompletedTask;
    private readonly List<(PlaybackProgressUpdated Message, Task Settled)> _initialProgressSaves = [];
    private CancellationTokenSource? _progressSettlementCts;
    internal TimeProvider InitialProgressClock { get; init; } = TimeProvider.System;
    private CancellationTokenSource? _remoteStateReadCts;
    private ApiRequestContext? _remoteStateReadContext;
    public long WatchedStateRevision => Volatile.Read(ref _watchedStateGeneration);
    // Companion loads retry coalesced remote changes without retiring local write feedback.
    public long RemoteStateRevision => Volatile.Read(ref _remoteStateGeneration);
    public int? LibraryId { get; private set; }
    public bool OwnsSeriesEpisodeSelection { get; set; }

    public Task LoadInLibraryAsync(string contentId, int? libraryId, Task? pendingProgressSave = null)
        => LoadRouteInLibraryAsync(contentId, libraryId, pendingProgressSave, null, CancellationToken.None);

    internal async Task LoadRouteInLibraryAsync(string contentId, int? libraryId, Task? pendingProgressSave,
        MediaItemDetail? preparedItem, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, long>? preparedProgress = null)
    {
        // A new page can miss the close message while the final write is still pending.
        var refreshAfterSave = pendingProgressSave is { IsCompleted: false };
        var owner = _catalogApi.CaptureIdentityContext();
        LibraryId = libraryId;
        var loading = LoadRouteAsync(contentId, preparedItem, cancellationToken, preparedProgress);
        var lifetime = _boxSetLifetime;
        await loading;
        if (refreshAfterSave && !_boxSetRetired && _boxSetLifetime == lifetime
            && Item?.ContentId == contentId && LibraryId == libraryId && _catalogApi.IsCurrentIdentityContext(owner))
            _ = RefreshBoxSetAfterProgressSaveAsync(pendingProgressSave!);
    }
    // Library-scoped reads share the same bounded cache as card intent when it
    // can serve that scope; the scope is part of the key, never interchangeable.
    private Task<MediaItemDetail> ReadDetailAsync(string contentId, CancellationToken ct) => LibraryId is not { } libraryId
        ? _detailPrefetchCache.GetAsync(contentId, ct)
        : _detailPrefetchCache.SupportsLibraryScope
            ? _detailPrefetchCache.GetSnapshotAsync(contentId, libraryId, ct)
            : _catalogApi.GetItemDetailAsync(contentId, libraryId, ct);

    private long _overviewRevision;
    private MediaItemDetail? _overviewEpisode, _seriesOverview;
    private int? _overviewLibrary;
    private ApiRequestContext? _overviewContext;
    private long _overviewLanguage;
    public bool OverviewResolutionFailed { get; private set; }

    // Keep description ownership separate from episode identity and playback actions.
    private bool IsOverviewScopeCurrent => LibraryId == _overviewLibrary &&
        _overviewLanguage == _catalogApi.LocalizedReadGeneration && _overviewContext is { } context &&
        _catalogApi.IsCurrentContext(context);
    public MediaItemDetail? OverviewSource
    {
        get
        {
            if (Item is not { } item) return null;
            if (ReferenceEquals(item, _overviewEpisode) && !IsOverviewScopeCurrent) return null;
            if (item.Type != "episode" || !string.IsNullOrWhiteSpace(item.Overview)) return item;
            return ReferenceEquals(item, _overviewEpisode) && IsOverviewScopeCurrent ? _seriesOverview : null;
        }
    }

    // A retired description may remain visible, but must never be used for translation.
    public MediaItemDetail? OverviewDisplaySource
    {
        get
        {
            if (OverviewSource is { } source) return source;
            if (!ReferenceEquals(Item, _overviewEpisode) || LibraryId != _overviewLibrary ||
                _overviewContext is not { } previous) return null;
            var current = _catalogApi.CaptureContext();
            if (previous.AuthenticationGeneration != current.AuthenticationGeneration ||
                previous.BaseUrl != current.BaseUrl || previous.ProfileId != current.ProfileId) return null;
            return !string.IsNullOrWhiteSpace(Item?.Overview) ? Item :
                Item?.Type == "episode" ? _seriesOverview : null;
        }
    }

    public async Task<MediaItemDetail?> ResolveOverviewAsync(CancellationToken ct = default)
    {
        var revision = ++_overviewRevision;
        var item = Item;
        var refreshItem = item != null && ReferenceEquals(item, _overviewEpisode) && !IsOverviewScopeCurrent;
        if (!ReferenceEquals(item, _overviewEpisode))
        {
            _seriesOverview = null;
            _overviewContext = null;
        }
        _overviewEpisode = item;
        OverviewResolutionFailed = false;
        var library = LibraryId;
        var context = _catalogApi.CaptureContext();
        var language = _catalogApi.LocalizedReadGeneration;
        // Do not revalidate a retired source until its new-scope read has succeeded.
        OnPropertyChanged(nameof(OverviewSource));
        if (item == null) return null;
        bool Current() => !ct.IsCancellationRequested && revision == _overviewRevision && ReferenceEquals(Item, item) &&
            LibraryId == library && _catalogApi.IsCurrentContext(context) && language == _catalogApi.LocalizedReadGeneration;
        try
        {
            MediaItemDetail? refreshed = null, series = null;
            if (refreshItem)
            {
                refreshed = await _catalogApi.GetItemDetailAsync(item.ContentId, library, ct);
                if (!Current()) return null;
                if (refreshed.ContentId != item.ContentId) { OverviewResolutionFailed = true; return null; }
            }
            if (!Current()) return null;
            var source = refreshed ?? item;
            var seriesId = source.HasAuthoritativeSeriesId ? source.SeriesId : item.SeriesId;
            if (source.Type == "episode" && string.IsNullOrWhiteSpace(source.Overview) &&
                !string.IsNullOrWhiteSpace(seriesId))
            {
                series = await _catalogApi.GetItemDetailAsync(seriesId, library, ct);
                if (!Current()) return null;
                if (series.ContentId != seriesId) { OverviewResolutionFailed = true; return null; }
            }
            // Publish text, provenance and scope together, only after all required reads succeed.
            if (refreshed != null)
            {
                item.Overview = refreshed.Overview;
                item.PendingTranslationLanguage = refreshed.PendingTranslationLanguage;
                item.MachineTranslatedFields = refreshed.MachineTranslatedFields;
                var parentChanged = refreshed.HasAuthoritativeSeriesId && refreshed.SeriesId != item.SeriesId;
                if (refreshed.HasAuthoritativeSeriesId) item.SeriesId = refreshed.SeriesId;
                if (refreshed.SeriesTitle != null || parentChanged) item.SeriesTitle = refreshed.SeriesTitle;
            }
            _seriesOverview = series;
            _overviewLibrary = library;
            _overviewContext = context;
            _overviewLanguage = language;
            OnPropertyChanged(nameof(OverviewSource));
            return OverviewSource;
        }
        catch (Exception)
        {
            // Optional description reads must not fail the detail page; preserve the last published text.
            if (Current()) OverviewResolutionFailed = true;
            return null;
        }
    }

    public async Task RefreshOverviewAsync(MediaItemDetail source, CancellationToken ct)
    {
        var item = Item;
        var revision = _overviewRevision;
        var library = LibraryId;
        var context = _catalogApi.CaptureContext();
        var language = _catalogApi.LocalizedReadGeneration;
        if (!ReferenceEquals(OverviewSource, source)) return;
        var refreshed = await _catalogApi.GetItemDetailAsync(source.ContentId, library, ct);
        if (ct.IsCancellationRequested || revision != _overviewRevision || !ReferenceEquals(Item, item) ||
            !ReferenceEquals(OverviewSource, source) || LibraryId != library || !_catalogApi.IsCurrentContext(context) ||
            language != _catalogApi.LocalizedReadGeneration || refreshed.ContentId != source.ContentId) return;
        source.Overview = refreshed.Overview;
        source.PendingTranslationLanguage = refreshed.PendingTranslationLanguage;
        source.MachineTranslatedFields = refreshed.MachineTranslatedFields;
        OnPropertyChanged(nameof(OverviewSource));
    }

    public ItemDetailViewModel(
        CatalogApi catalogApi,
        ItemDetailPrefetchCache detailPrefetchCache)
        : this(catalogApi, detailPrefetchCache, null)
    {
    }

    internal ItemDetailViewModel(
        CatalogApi catalogApi,
        ItemDetailPrefetchCache detailPrefetchCache,
        TimeProvider? localProgressTimeProvider,
        TimeProvider? initialProgressTimeProvider = null)
    {
        _catalogApi = catalogApi;
        _detailPrefetchCache = detailPrefetchCache;
        _localProgressRefresh = new(catalogApi, EnqueueStateRefresh, Receive, localProgressTimeProvider);
        _initialProgressTimeProvider = initialProgressTimeProvider ?? TimeProvider.System;
        // F4: subscribe to media-surface changes so if the same item is
        // favorited / watchlisted / watched from another surface (context
        // menu on a poster card, etc.), this VM reflects it immediately.
        WeakReferenceMessenger.Default.Register<MediaSurfaceChanged>(this);
        WeakReferenceMessenger.Default.Register<MediaStateInvalidated>(this);
        WeakReferenceMessenger.Default.Register<NotInterestedChange>(this);
        WeakReferenceMessenger.Default.Register<PlaybackProgressUpdated>(this);
    }

    public void Receive(NotInterestedChange message)
    {
        if (!_catalogApi.IsCurrentContext(message.Context)) return;
        _detailPrefetchCache.Invalidate(message.ItemId);
        if (Item == null) return;
        if (Item.ContentId == message.ItemId && message.Marked.HasValue)
        {
            Interlocked.Increment(ref _localStateGeneration);
            (Item.UserState ??= new()).NotInterested = message.Marked.Value;
            OnPropertyChanged(nameof(Item));
        }
        if (message.Marked == true)
            for (var index = SimilarItems.Count - 1; index >= 0; index--)
                if (SimilarItems[index].ContentId == message.ItemId) SimilarItems.RemoveAt(index);
        if (_similarLoaded) _ = LoadSimilarAsync();
    }

    public void Receive(MediaSurfaceChanged message)
    {
        if (message.Context is { } context && !_catalogApi.IsCurrentContext(context)) return;
        _detailPrefetchCache.Invalidate(message.ContentId);
        if (ReferenceEquals(message, _suppressedViewerFeedback)) return;
        if (message.Kind == MediaSurfaceChangeKind.PlaybackProgress)
        {
            if (_stateRefreshActive) _localProgressRefresh.Invalidate(StateInvalidation(message));
            return;
        }
        // A library-scoped GET bypasses the speculative cache. Keep accepted
        // local mutations in the initial invalidation scope so its pre-write
        // snapshot is corrected before commit, even while Item is still null.
        if (Item == null && !ReferenceEquals(message, _suppressedWatchedFeedback)
            && message.Kind is (MediaSurfaceChangeKind.WatchedMarked or MediaSurfaceChangeKind.WatchedCleared
                or MediaSurfaceChangeKind.FavoriteAdded or MediaSurfaceChangeKind.FavoriteRemoved
                or MediaSurfaceChangeKind.WatchlistAdded or MediaSurfaceChangeKind.WatchlistRemoved
                or MediaSurfaceChangeKind.RatingChanged))
        {
            var invalidation = StateInvalidation(message);
            if (message.Kind is not (MediaSurfaceChangeKind.WatchedMarked or MediaSurfaceChangeKind.WatchedCleared))
                invalidation = invalidation with { ViewerStateContentIds = new HashSet<string>([message.ContentId]) };
            lock (_remoteStateGate)
            {
                if (_stateRefreshActive && _loadCts is { IsCancellationRequested: false })
                {
                    _initialRemoteState = MergeState(_initialRemoteState, invalidation);
                    ++_initialStateRevision;
                }
            }
            // Retained box-set membership also needs watched changes while
            // the detail snapshot is temporarily null during a reload.
        }
        if (message.Kind == MediaSurfaceChangeKind.ItemMetadataRefreshed && IsBoxSetMemberOrReading(message.ContentId)) _ = RefreshBoxSetAsync();
        if (message.Kind is MediaSurfaceChangeKind.WatchedMarked or MediaSurfaceChangeKind.WatchedCleared)
        {
            if (IsBoxSetMemberOrReading(message.ContentId)) _ = RefreshBoxSetAsync();
            ApplyWatchedChange(message);
            return;
        }
        // Ignore our own publishes (already reflected in state) and anything
        // that doesn't match the currently displayed item.
        if (Item == null || message.ContentId != Item.ContentId) return;

        switch (message.Kind)
        {
            case MediaSurfaceChangeKind.FavoriteAdded:
            case MediaSurfaceChangeKind.FavoriteRemoved:
                Interlocked.Increment(ref _localStateGeneration);
                (Item.UserState ??= new()).IsFavorite = IsFavorite = message.Kind == MediaSurfaceChangeKind.FavoriteAdded;
                break;
            case MediaSurfaceChangeKind.WatchlistAdded:
            case MediaSurfaceChangeKind.WatchlistRemoved:
                Interlocked.Increment(ref _localStateGeneration);
                (Item.UserState ??= new()).InWatchlist = InWatchlist = message.Kind == MediaSurfaceChangeKind.WatchlistAdded;
                break;
            case MediaSurfaceChangeKind.RatingChanged:
                Interlocked.Increment(ref _localStateGeneration);
                Item.UserRating = UserRating = message.Rating;
                break;
        }
    }

    public void Receive(MediaStateInvalidated message) => _ = RefreshMediaStateAsync(message);

    private MediaStateInvalidated StateInvalidation(MediaSurfaceChanged message) =>
        new(message.Context ?? _catalogApi.CaptureContext(), new HashSet<string>([message.ContentId], StringComparer.Ordinal),
            string.IsNullOrEmpty(message.SeriesId) ? new HashSet<string>() : new HashSet<string>([message.SeriesId], StringComparer.Ordinal));

    // Only containers have a complete retained-state refresh. Direct viewer
    // changes also refresh leaves, without touching their page-owned playback
    // state. Targeted catch-up retains the initial-load correction/retry path.
    private bool IsRelatedState(MediaStateInvalidated message, MediaItemDetail item) =>
        ((item.Type is "series" or "season") || (message.CatchUp && !message.ProfileHistoryChanged && message.ContentIds.Contains(item.ContentId))
            || message.ViewerStateContentIds?.Contains(item.ContentId) == true) && (
            message.CatchUp || message.ContentIds.Contains(item.ContentId)
            || (!string.IsNullOrEmpty(item.SeriesId) && message.ContentIds.Contains(item.SeriesId))
            || message.SeriesIds.Contains(item.ContentId)
            || (!string.IsNullOrEmpty(item.SeriesId) && message.SeriesIds.Contains(item.SeriesId))
            || Seasons.Any(s => message.ContentIds.Contains(s.ContentId))
            || Episodes.Any(e => message.ContentIds.Contains(e.ContentId)));

    // A direct event or import during initial loading also owns a corrective leaf read;
    // mounted leaf companions still belong to navigation, not container refresh.
    private bool IsRelatedInitialState(MediaStateInvalidated message, MediaItemDetail item) =>
        message.ProfileHistoryChanged || message.ContentIds.Contains(item.ContentId) || IsRelatedState(message, item);

    private static string? ProgressSeriesScope(MediaItemDetail item) =>
        item.Type is "series" or "season" ? item.SeriesId : null;

    /// <summary>Refresh retained state without replacing the detail or changing playback/room intent.</summary>
    public Task RefreshMediaStateAsync(MediaStateInvalidated message)
    {
        if (_stateContext != null && !ReferenceEquals(SynchronizationContext.Current, _stateContext))
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _stateContext.Post(async _ =>
            {
                try { await RefreshMediaStateCoreAsync(message); completion.TrySetResult(); }
                catch (Exception ex) { completion.TrySetException(ex); }
            }, null);
            return completion.Task;
        }
        return RefreshMediaStateCoreAsync(message);
    }

    private Task RefreshMediaStateCoreAsync(MediaStateInvalidated message)
    {
        lock (_remoteStateGate)
        {
            if (!_stateRefreshActive || !_catalogApi.IsCurrentContext(message.Context)) return Task.CompletedTask;
            if (Item is not { } item)
            {
                if (_loadCts is { IsCancellationRequested: false })
                {
                    _initialRemoteState = MergeState(_initialRemoteState, message);
                    ++_initialStateRevision;
                }
                return Task.CompletedTask;
            }
            if (!IsRelatedState(message, item)) return Task.CompletedTask;
            if (_remoteStateReadContext is { } reading && reading != message.Context) _remoteStateReadCts?.Cancel();
            if (!message.RefreshDetails) return Task.CompletedTask;
            // A later event may recover an exhausted sweep, but must reconcile
            // its full catch-up state before dismissing the inline retry UI.
            if (RemoteStateErrorMessage != null) message = message with { CatchUp = true };
            Interlocked.Increment(ref _remoteStateGeneration);
            // A still-owned snapshot finishes even when another sweep is due.
            // Retain its scope in the trailing work until all of its reads settle.
            _pendingRemoteState = MergeState(_pendingRemoteState, MergeState(_activeRemoteState, message));
            // Only a sweep that owns playback reconciliation can supersede a
            // post-playback read. Viewer-only leaves preserve playback state.
            if (!IsViewerOnlyLeaf(_pendingRemoteState, item))
                Interlocked.Increment(ref _remotePlaybackStateGeneration);
            return _remoteStateRefresh ??= RefreshRemoteStateLoopAsync();
        }
    }

    [RelayCommand]
    private Task RetryRemoteStateAsync() => RefreshMediaStateAsync(new(
        _catalogApi.CaptureContext(), new HashSet<string>(Item == null ? [] : [Item.ContentId]),
        new HashSet<string>(), CatchUp: true,
        ViewerStateContentIds: _remoteStateRetryViewerOnly && Item != null ? new HashSet<string>([Item.ContentId]) : null));

    private void EnqueueStateRefresh(Action action)
    {
        if (_stateContext == null || ReferenceEquals(SynchronizationContext.Current, _stateContext)) action();
        else _stateContext.Post(_ => action(), null);
    }

    // Older/local callers without explicit kinds treat non-viewer IDs as playback scope.
    private static IEnumerable<string> PlaybackScope(MediaStateInvalidated message) =>
        message.PlaybackStateContentIds is { } ids ? ids
            : message.ContentIds.Where(id => message.ViewerStateContentIds?.Contains(id) != true);

    private static bool IsViewerOnlyLeaf(MediaStateInvalidated message, MediaItemDetail item) =>
        item.Type is not ("series" or "season")
        && message.ViewerStateContentIds?.Contains(item.ContentId) == true
        && !PlaybackScope(message).Contains(item.ContentId);

    private static MediaStateInvalidated MergeState(MediaStateInvalidated? earlier, MediaStateInvalidated later) =>
        earlier == null || earlier.Context != later.Context ? later : later with
        {
            ContentIds = earlier.ContentIds.Concat(later.ContentIds).ToHashSet(StringComparer.Ordinal),
            SeriesIds = earlier.SeriesIds.Concat(later.SeriesIds).ToHashSet(StringComparer.Ordinal),
            ViewerStateContentIds = (earlier.ViewerStateContentIds ?? new HashSet<string>())
                .Concat(later.ViewerStateContentIds ?? new HashSet<string>()).ToHashSet(StringComparer.Ordinal),
            PlaybackStateContentIds = PlaybackScope(earlier).Concat(PlaybackScope(later)).ToHashSet(StringComparer.Ordinal),
            CatchUp = earlier.CatchUp || later.CatchUp,
            ProfileHistoryChanged = earlier.ProfileHistoryChanged || later.ProfileHistoryChanged,
            RefreshDetails = earlier.RefreshDetails || later.RefreshDetails,
            ReloadStructure = earlier.ReloadStructure || later.ReloadStructure
        };

    private async Task RefreshRemoteStateLoopAsync()
    {
        // Yield so the owning task is assigned before a synchronous fixture/cache response completes.
        await Task.Yield();
        while (true)
        {
            MediaStateInvalidated message;
            lock (_remoteStateGate)
            {
                if (_pendingRemoteState is not { } pending)
                {
                    // Retire ownership atomically with the empty-queue check.
                    // A concurrent sender now starts a loop instead of losing a wakeup.
                    _activeRemoteState = null;
                    _remoteStateRefresh = null;
                    return;
                }
                message = pending;
                _pendingRemoteState = null;
                _activeRemoteState = message;
            }
            var item = Item;
            var libraryId = LibraryId;
            var selectedSeason = SelectedSeasonNumber;
            var episodesSeasonContentId = EpisodesSeasonContentId;
            var episodesGeneration = Volatile.Read(ref _episodesLoadGeneration);
            var revision = Volatile.Read(ref _localStateGeneration);
            using var readOwner = new CancellationTokenSource();
            var ct = readOwner.Token;
            bool Current() => _stateRefreshActive && ReferenceEquals(Item, item) && LibraryId == libraryId
                && !ct.IsCancellationRequested && revision == Volatile.Read(ref _localStateGeneration)
                && _catalogApi.IsCurrentContext(message.Context);
            var itemChanged = false;
            var seasonsChanged = false;
            var episodesChanged = false;
            Exception? refreshFailure = null;
            var refreshCompleted = false;
            var viewerOnlyLeaf = item != null && IsViewerOnlyLeaf(message, item);
            try
            {
                lock (_remoteStateGate)
                {
                    // Even an early local-revision rejection must retain the
                    // active scope through the finally block below.
                    if (item == null || !Current() || !IsRelatedState(message, item)) continue;
                    _remoteStateReadCts = readOwner;
                    _remoteStateReadContext = message.Context;
                }
                // An echoed/other-device event must not retire the accepted
                // feedback or rollback authority of an in-flight local mark.
                do
                {
                    if (ToggleWatchedCommand is { IsRunning: true, ExecutionTask: { } mutation })
                        await mutation.WaitAsync(ct);
                    foreach (var command in new IAsyncRelayCommand[] { ToggleFavoriteCommand, ToggleWatchlistCommand, SetRatingCommand })
                        if (command is { IsRunning: true, ExecutionTask: { } viewerMutation })
                            await viewerMutation.WaitAsync(ct);
                    await _detailPrefetchCache.WaitForProgressSettlementAsync(ct, item.ContentId, ProgressSeriesScope(item));
                    revision = await WaitForLocalProgressSettlementAsync(ct);
                    // A mutation can start while another write/save is pending.
                } while (ToggleWatchedCommand.IsRunning || ToggleFavoriteCommand.IsRunning
                    || ToggleWatchlistCommand.IsRunning || SetRatingCommand.IsRunning);
                if (!Current()) continue;
                _detailPrefetchCache.Invalidate(item.ContentId);
                // Mounted reads own their transport and snapshot. Raw ticks
                // still clear speculative cache entries, without retrying or
                // discarding this request each time another device advances.
                var refreshed = await ReadRemoteStateAsync(
                    () => _catalogApi.GetItemDetailAsync(item.ContentId, libraryId, ct), message.CatchUp, Current, ct);
                if (!Current()) continue;
                // Viewer-only leaf refreshes must not partially advance catalog
                // playback state while /watch and resume controls remain mounted.
                if (!viewerOnlyLeaf)
                {
                    if (refreshed.HasAuthoritativeSeriesId && item.SeriesId != refreshed.SeriesId)
                    {
                        item.SeriesId = refreshed.SeriesId;
                        ResetParentPlaybackState(item);
                        episodesChanged = true;
                        itemChanged = true;
                    }
                    if (refreshed.SeriesTitle != null && item.SeriesTitle != refreshed.SeriesTitle)
                    { item.SeriesTitle = refreshed.SeriesTitle; itemChanged = true; }
                    // Keep aggregate feedback and later local watched deltas on the
                    // same server total. Missing legacy counts leave known totals intact.
                    if (refreshed.EpisodeCount.HasValue && item.EpisodeCount != refreshed.EpisodeCount)
                    { item.EpisodeCount = refreshed.EpisodeCount; itemChanged = true; }
                    if (refreshed.SeasonCount.HasValue && item.SeasonCount != refreshed.SeasonCount)
                    { item.SeasonCount = refreshed.SeasonCount; itemChanged = true; }
                    // Optimistic flags can differ even when the retained REST
                    // snapshot is unchanged (for example, a write retired by reconnect).
                    if (refreshed.UserData is { } userData
                        && (!SameUserData(item.UserData, userData) || IsWatched != userData.Played))
                    {
                        item.UserData = userData;
                        IsWatched = userData.Played;
                        itemChanged = true;
                    }
                    if (refreshed.HasAuthoritativePlayTarget && (!item.HasAuthoritativePlayTarget
                        || item.PlayContentId != refreshed.PlayContentId || item.PlaySeasonNumber != refreshed.PlaySeasonNumber))
                    {
                        item.PlayContentId = refreshed.PlayContentId;
                        item.PlaySeasonNumber = refreshed.PlaySeasonNumber;
                        itemChanged = true;
                    }
                }
                // Direct item invalidations also include cross-device viewer-state
                // changes. Reconcile from REST, never from an event's scalar payload.
                if (message.CatchUp || message.ContentIds.Contains(item.ContentId))
                {
                    if (viewerOnlyLeaf && refreshed.UserState is { } viewerState)
                        viewerState.Played = item.UserState?.Played ?? item.UserData?.Played ?? IsWatched;
                    if (refreshed.UserState != null && (item.UserState == null
                        || IsFavorite != refreshed.UserState.IsFavorite || InWatchlist != refreshed.UserState.InWatchlist
                        || (item.UserState.Played, item.UserState.IsFavorite, item.UserState.InWatchlist, item.UserState.NotInterested)
                            != (refreshed.UserState.Played, refreshed.UserState.IsFavorite, refreshed.UserState.InWatchlist, refreshed.UserState.NotInterested)))
                    {
                        item.UserState = refreshed.UserState;
                        IsFavorite = item.UserState.IsFavorite;
                        InWatchlist = item.UserState.InWatchlist;
                        itemChanged = true;
                    }
                    if (refreshed.HasAuthoritativeUserRating && (!item.HasAuthoritativeUserRating
                        || item.UserRating != refreshed.UserRating || UserRating != refreshed.UserRating))
                    {
                        item.UserRating = refreshed.UserRating;
                        UserRating = item.UserRating;
                        itemChanged = true;
                    }
                }
                // Notify the retained snapshot once all companion reads settle,
                // including successful detail changes when a companion fails.
                if (!Current()) continue;
                // LoadSeasonsAsync stays active through auto-selected episodes;
                // its already-committed seasons still need remote count refreshes.
                if (item.Type == "series" && (message.ReloadStructure || _seasonsLoaded || !IsSeasonsLoading && Seasons.Count > 0))
                {
                    try
                    {
                        var seasons = await ReadRemoteStateAsync(
                            () => _catalogApi.GetSeasonsAsync(item.ContentId, libraryId, ct), message.CatchUp, Current, ct);
                        if (!Current()) continue;
                        if (message.ReloadStructure)
                        {
                            Seasons.Clear();
                            foreach (var season in seasons.Seasons) Seasons.Add(season);
                            _seasonsLoaded = true;
                            seasonsChanged = true;
                        }
                        else seasonsChanged = ApplySeasonState(seasons);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        refreshFailure = ex;
                        LocalLog.AppendException("state_trace.txt", ex, "realtime_seasons_state_refresh");
                    }
                }
                if (!Current()) continue;
                // A named series relates its aggregate seasons, not its other episode leaves.
                // Ordinary state events only patch retained rows. Metadata refresh
                // also reconciles membership, without changing the selected season.
                var refreshEpisodes = (Episodes.Count > 0 || message.ReloadStructure) && (message.CatchUp || message.ContentIds.Contains(item.ContentId)
                    || (!string.IsNullOrEmpty(item.SeriesId) && message.ContentIds.Contains(item.SeriesId))
                    || Seasons.Any(s => message.ContentIds.Contains(s.ContentId))
                    || Episodes.Any(e => message.ContentIds.Contains(e.ContentId)));
                if (refreshEpisodes)
                {
                    try
                    {
                        EpisodesResponse? episodes = null;
                        if (item.Type == "season")
                            episodes = await ReadRemoteStateAsync(
                                () => _catalogApi.GetItemEpisodesAsync(item.ContentId, libraryId, ct), message.CatchUp, Current, ct);
                        else if (item.Type == "series" && episodesSeasonContentId != null)
                            episodes = await ReadRemoteStateAsync(
                                () => _catalogApi.GetItemEpisodesAsync(episodesSeasonContentId, libraryId, ct), message.CatchUp, Current, ct);
                        else if (item.Type == "series" && selectedSeason >= 0)
                            episodes = await ReadRemoteStateAsync(
                                () => _catalogApi.GetEpisodesAsync(item.ContentId, selectedSeason, libraryId, ct), message.CatchUp, Current, ct);
                        if (!Current()) continue;
                        if (episodes != null && SelectedSeasonNumber == selectedSeason && EpisodesSeasonContentId == episodesSeasonContentId
                            && episodesGeneration == Volatile.Read(ref _episodesLoadGeneration))
                        {
                            if (message.ReloadStructure)
                            {
                                Episodes.Clear();
                                foreach (var episode in episodes.Episodes) Episodes.Add(episode);
                                episodesChanged = true;
                            }
                            else
                                foreach (var loaded in Episodes)
                                    if (episodes.Episodes.FirstOrDefault(e => e.ContentId == loaded.ContentId) is { UserData: { } fresh }
                                        && !SameUserData(loaded.UserData, fresh))
                                    { loaded.UserData = fresh; episodesChanged = true; }
                        }
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        refreshFailure ??= ex;
                        LocalLog.AppendException("state_trace.txt", ex, "realtime_episodes_state_refresh");
                    }
                }
                if (message.CatchUp && _similarLoaded && Current()) await LoadSimilarAsync();
                refreshCompleted = true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                refreshFailure = ex;
                LocalLog.AppendException("state_trace.txt", ex, "realtime_detail_state_refresh");
            }
            finally
            {
                // Values committed before a later local mutation still need
                // painting; navigation/profile retirement must never paint them.
                if (_stateRefreshActive && !ct.IsCancellationRequested && ReferenceEquals(Item, item)
                    && LibraryId == libraryId && _catalogApi.IsCurrentContext(message.Context))
                {
                    // A reconnect may have retired a sweep after it committed
                    // values but before it notified the preserved page. Repaint
                    // catch-up even when those retained values compare equal.
                    var repaint = message.CatchUp && refreshCompleted;
                    if (itemChanged || repaint) OnPropertyChanged(nameof(Item));
                    if (seasonsChanged || repaint) OnPropertyChanged(nameof(Seasons));
                    if (episodesChanged || repaint) OnPropertyChanged(nameof(Episodes));
                    // A partial sweep is not a completed catch-up. Offer an
                    // inline retry without covering mounted content or changing
                    // the initial-load failure state used by reconnect handling.
                    // A viewer-only leaf sweep cannot recover a playback
                    // failure, or downgrade its Retry to viewer-only scope.
                    if (Current() && (refreshFailure != null || refreshCompleted)
                        && (RemoteStateErrorMessage == null || !viewerOnlyLeaf || _remoteStateRetryViewerOnly))
                    {
                        _remoteStateRetryViewerOnly = refreshFailure != null && viewerOnlyLeaf;
                        SetLocalizedMessage(nameof(RemoteStateErrorMessage), () => refreshFailure == null ? null
                            : "Silo couldn't refresh this item. Displayed information may be out of date.", value => RemoteStateErrorMessage = value);
                    }
                }
                lock (_remoteStateGate)
                {
                    if (ReferenceEquals(_remoteStateReadCts, readOwner))
                    {
                        _remoteStateReadCts = null;
                        _remoteStateReadContext = null;
                    }
                    // A local toggle can retire this snapshot before its write
                    // publishes feedback. Keep the scope alive so the next pass
                    // waits for that write instead of losing the remote change.
                    if (_stateRefreshActive && !ct.IsCancellationRequested
                        && ReferenceEquals(Item, item) && LibraryId == libraryId
                        && _catalogApi.IsCurrentContext(message.Context)
                        && revision != Volatile.Read(ref _localStateGeneration))
                        _pendingRemoteState = MergeState(_pendingRemoteState, message);
                    if (ReferenceEquals(_activeRemoteState, message)) _activeRemoteState = null;
                }
            }
        }
    }

    private static async Task<T> ReadRemoteStateAsync<T>(
        Func<Task<T>> read, bool catchUp, Func<bool> current, CancellationToken ct)
    {
        // Keep the active merged scope and its read owner throughout recovery.
        // Reconnect can precede REST readiness; normal events get one trailing
        // retry, while catch-up gets three, with bounded exponential backoff.
        var attempts = catchUp ? 4 : 2;
        for (var attempt = 1; ; attempt++)
        {
            try { return await read(); }
            catch (Exception) when (!ct.IsCancellationRequested && current() && attempt < attempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500 * (1 << (attempt - 1))), ct);
                // Profile departure or newer local intent must not authorize
                // another read under a different owner during the delay.
                if (!current()) throw;
            }
        }
    }

    private bool ApplySeasonState(SeasonsResponse seasons)
    {
        var changed = false;
        var retained = seasons.Seasons.Select(fresh =>
        {
            var loaded = Seasons.FirstOrDefault(s => s.ContentId == fresh.ContentId);
            if (loaded == null) return fresh;
            if (loaded.EpisodeCount != fresh.EpisodeCount)
            { loaded.EpisodeCount = fresh.EpisodeCount; changed = true; }
            if (fresh.UserData != null && !SameUserData(loaded.UserData, fresh.UserData))
            { loaded.UserData = fresh.UserData; changed = true; }
            return loaded;
        }).ToArray();
        if (!Seasons.SequenceEqual(retained))
        {
            Seasons.Clear();
            foreach (var season in retained) Seasons.Add(season);
            changed = true;
        }
        _seasonsLoaded = true;
        return changed;
    }

    private static bool SameUserData(ItemDetailUserData? left, ItemDetailUserData right) => left != null
        && (left.Played, left.IsInProgress, left.PositionSeconds, left.DurationSeconds, left.WatchedCount,
            left.UnplayedCount, left.InProgressCount, left.LastFileId, left.LastResolution, left.LastHdr, left.LastCodecVideo, left.LastEditionKey)
        == (right.Played, right.IsInProgress, right.PositionSeconds, right.DurationSeconds, right.WatchedCount,
            right.UnplayedCount, right.InProgressCount, right.LastFileId, right.LastResolution, right.LastHdr, right.LastCodecVideo, right.LastEditionKey);

    private static bool SameUserData(SeasonUserData? left, SeasonUserData right) => left != null
        && (left.Played, left.WatchedCount, left.UnplayedCount, left.InProgressCount)
        == (right.Played, right.WatchedCount, right.UnplayedCount, right.InProgressCount)
        // Missing and explicit zero differ only when the poster could show a remaining count.
        && (right.Played || right.UnplayedCount <= 0 || left.ReportedWatchedCount == right.ReportedWatchedCount);

    private static bool SameUserData(EpisodeUserData? left, EpisodeUserData right) => left != null
        && (left.Played, left.IsInProgress, left.PositionSeconds, left.DurationSeconds)
        == (right.Played, right.IsInProgress, right.PositionSeconds, right.DurationSeconds);

    private async Task<long> WaitForLocalProgressSettlementAsync(CancellationToken ct)
    {
        while (true)
        {
            Task pending;
            lock (_remoteStateGate) pending = _pendingLocalProgressSave;
            await pending.WaitAsync(ct);
            // A newer final save may have joined while this barrier waited.
            lock (_remoteStateGate)
                if (ReferenceEquals(pending, _pendingLocalProgressSave))
                    // Return the revision of this settled barrier, rather than
                    // letting a caller borrow a newer still-pending save's revision.
                    return Volatile.Read(ref _localStateGeneration);
        }
    }

    private static bool ProgressAffectsDetail(PlaybackProgressUpdated message, string contentId, string? seriesId) =>
        message.ContentId == contentId || message.SeriesId == contentId
        || (!string.IsNullOrEmpty(seriesId) && (message.ContentId == seriesId || message.SeriesId == seriesId));

    private async Task<bool> WaitForInitialProgressSettlementAsync(
        string contentId, string? seriesId, CancellationToken barrierToken, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                // The initial GET can outlast the wait budget. Still accept saves
                // that already settled; only waiting for pending work is bounded.
                Task[] pending;
                lock (_remoteStateGate)
                    pending = _initialProgressSaves.Where(save => ProgressAffectsDetail(save.Message, contentId, seriesId))
                        .Select(save => save.Settled).ToArray();
                await _detailPrefetchCache.WaitForProgressSettlementAsync(barrierToken, contentId, seriesId);
                await Task.WhenAll(pending).WaitAsync(barrierToken);
                lock (_remoteStateGate)
                    if (pending.Length == _initialProgressSaves.Count(save => ProgressAffectsDetail(save.Message, contentId, seriesId)))
                        return true;
                barrierToken.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Navigation owns ct; the separate five-second budget only bounds
            // the loading skeleton, never the save itself or the trailing read.
            return false;
        }
    }

    private async Task RefreshAfterInitialProgressSettlementAsync(
        MediaItemDetail item, int? libraryId, ApiRequestContext context, CancellationToken ct)
    {
        try
        {
            await _detailPrefetchCache.WaitForProgressSettlementAsync(ct, item.ContentId, ProgressSeriesScope(item));
            await WaitForLocalProgressSettlementAsync(ct);
            EnqueueStateRefresh(() =>
            {
                if (!ct.IsCancellationRequested && _stateRefreshActive && ReferenceEquals(Item, item)
                    && LibraryId == libraryId && _catalogApi.IsCurrentContext(context))
                    _ = RefreshMediaStateAsync(new(context, new HashSet<string>([item.ContentId]),
                        new HashSet<string>(), CatchUp: true));
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async Task ProgressSaveSettledAsync(Task persisted)
    {
        // The write owner reports failure. A read waits for settlement rather
        // than preserving a failed task as a permanent refresh prohibition.
        try { await persisted.ConfigureAwait(false); }
        catch (Exception) { }
    }

    internal void ApplyWatchedChange(MediaSurfaceChanged message, Season? containingSeason = null)
    {
        if (!_stateRefreshActive || ReferenceEquals(message, _suppressedWatchedFeedback)) return;
        var item = Item;
        if (item == null) return;
        var played = message.Kind == MediaSurfaceChangeKind.WatchedMarked;
        var own = item.ContentId == message.ContentId;
        var ancestor = item.SeriesId == message.ContentId || item.Type == "episode"
            && containingSeason != null && containingSeason.ContentId == message.ContentId && containingSeason.SeasonNumber == item.SeasonNumber;
        var cascade = (own && item.Type is "series" or "season") || ancestor;
        var season = Seasons.FirstOrDefault(s => s.ContentId == message.ContentId);
        var changedEpisodes = Episodes.Where(e => cascade
            || e.ContentId == message.ContentId || season?.SeasonNumber == e.SeasonNumber).ToArray();
        if (!own && !ancestor && season == null && changedEpisodes.Length == 0)
        {
            if ((item.Type is "series" or "season")
                && (item.ContentId == message.SeriesId || (item.SeriesId == message.SeriesId && message.SeriesId != null)))
                _ = RefreshMediaStateAsync(StateInvalidation(message));
            return;
        }

        lock (_remoteStateGate)
        {
            Interlocked.Increment(ref _watchedStateGeneration);
            Interlocked.Increment(ref _watchedWriteGeneration);
            Interlocked.Increment(ref _localStateGeneration);
            if (_activeRemoteState is { } active) _pendingRemoteState = MergeState(_pendingRemoteState, active);
        }
        _detailPrefetchCache.Invalidate(item.ContentId);
        if (!string.IsNullOrEmpty(item.SeriesId)) _detailPrefetchCache.Invalidate(item.SeriesId);
        var watchedDelta = 0;
        var progressDelta = 0;
        foreach (var episode in changedEpisodes)
        {
            episode.UserData ??= new();
            var data = episode.UserData;
            var delta = (played ? 1 : 0) - (data.Played ? 1 : 0);
            var progress = data.IsInProgress ? -1 : 0;
            watchedDelta += delta;
            progressDelta += progress;
            data.Played = played;
            data.IsInProgress = false;
            data.PositionSeconds = 0;
            _detailPrefetchCache.Invalidate(episode.ContentId);
            if (!own && !ancestor && season == null)
            {
                var parentSeason = Seasons.FirstOrDefault(s => s.SeasonNumber == episode.SeasonNumber);
                if (parentSeason != null)
                {
                    parentSeason.UserData ??= new() { UnplayedCount = parentSeason.EpisodeCount };
                    var parent = parentSeason.UserData;
                    parent.WatchedCount = Math.Clamp(parent.WatchedCount + delta, 0, parentSeason.EpisodeCount);
                    parent.UnplayedCount = Math.Max(0, parentSeason.EpisodeCount - parent.WatchedCount);
                    parent.InProgressCount = Math.Max(0, parent.InProgressCount + progress);
                    parent.Played = parentSeason.EpisodeCount > 0 && parent.UnplayedCount == 0;
                    _detailPrefetchCache.Invalidate(parentSeason.ContentId);
                }
            }
        }
        foreach (var affected in Seasons.Where(s => cascade || s == season))
        {
            var old = affected.UserData;
            if (!own && !ancestor)
            {
                watchedDelta = (played ? affected.EpisodeCount : 0) - (old?.WatchedCount ?? 0);
                progressDelta = -(old?.InProgressCount ?? 0);
            }
            affected.UserData = new() { Played = played, WatchedCount = played ? affected.EpisodeCount : 0,
                UnplayedCount = played ? 0 : affected.EpisodeCount };
            _detailPrefetchCache.Invalidate(affected.ContentId);
        }
        item.UserData ??= new();
        if (own || ancestor)
        {
            item.UserData.Played = played;
            item.UserData.IsInProgress = false;
            item.UserData.PositionSeconds = 0;
            if (item.Type is "series" or "season")
            {
                var total = item.EpisodeCount ?? (item.Type == "series" ? Seasons.Sum(s => s.EpisodeCount) : Episodes.Count);
                item.UserData.WatchedCount = played ? total : 0;
                item.UserData.UnplayedCount = played ? 0 : total;
                item.UserData.InProgressCount = 0;
            }
        }
        else if (item.Type is "series" or "season")
        {
            var total = item.EpisodeCount ?? (item.Type == "series" ? Seasons.Sum(s => s.EpisodeCount) : Episodes.Count);
            item.UserData.WatchedCount = Math.Clamp(item.UserData.WatchedCount + watchedDelta, 0, total);
            item.UserData.UnplayedCount = Math.Max(0, total - item.UserData.WatchedCount);
            item.UserData.InProgressCount = Math.Max(0, item.UserData.InProgressCount + progressDelta);
            item.UserData.Played = total > 0 && item.UserData.UnplayedCount == 0;
        }
        IsWatched = item.UserData.Played;
        OnPropertyChanged(nameof(Item));
        if (changedEpisodes.Length > 0) OnPropertyChanged(nameof(Episodes));
        if (Seasons.Count > 0) OnPropertyChanged(nameof(Seasons));
    }

    public void Receive(PlaybackProgressUpdated message)
    {
        if (message.Identity is { } identity && !_catalogApi.IsCurrentIdentityContext(identity)) return;
        if (IsBoxSetMemberOrReading(message.ContentId)) _ = RefreshBoxSetAfterPlaybackAsync(message);
        _detailPrefetchCache.Invalidate(message.ContentId);
        // Retain scope until the initial snapshot supplies its series ID. An
        // unrelated save must not hold this page's loading state or retry.
        MediaItemDetail? progressItem = null;
        lock (_remoteStateGate)
        {
            // Classify the save under the same gate as the initial commit so
            // it cannot fall between the initial and mounted save barriers.
            if (Item == null && _loadCts is { IsCancellationRequested: false })
                _initialProgressSaves.Add((message, ProgressSaveSettledAsync(message.Persisted)));
            if (_stateRefreshActive && Item is { } item && (item.ContentId == message.ContentId
                || item.PlayContentId == message.ContentId
                || ((item.Type is "series" or "season") && !string.IsNullOrEmpty(message.SeriesId)
                    && (item.ContentId == message.SeriesId || item.SeriesId == message.SeriesId))
                || Episodes.Any(e => e.ContentId == message.ContentId)))
            {
                var settled = ProgressSaveSettledAsync(message.Persisted);
                Interlocked.Increment(ref _watchedStateGeneration);
                Interlocked.Increment(ref _localStateGeneration);
                _pendingLocalProgressSave = _pendingLocalProgressSave.IsCompleted
                    ? settled : Task.WhenAll(_pendingLocalProgressSave, settled);
                if (_activeRemoteState is { } active) _pendingRemoteState = MergeState(_pendingRemoteState, active);
                progressItem = item;
            }
        }
        // The Idle callback may have run while Item was null. Container saves
        // and multipart leaf saves own a refresh after the save barriers.
        if (progressItem != null && (message.RefreshServerProgress || progressItem.Type is "series" or "season"))
            _localProgressRefresh.Invalidate(new(_catalogApi.CaptureContext(),
                new HashSet<string>([progressItem.ContentId]), new HashSet<string>(),
                CatchUp: message.RefreshServerProgress && progressItem.Type is not ("series" or "season")));
        if (message.RefreshServerProgress) return;
        var episodeStateChanged = false;
        foreach (var episode in Episodes.Where(episode => episode.ContentId == message.ContentId))
        {
            episode.UserData ??= new EpisodeUserData();
            var data = episode.UserData;
            var previous = (data.Played, data.IsInProgress, data.PositionSeconds, data.DurationSeconds);
            data.PositionSeconds = message.PositionSeconds;
            if (message.DurationSeconds > 0) data.DurationSeconds = message.DurationSeconds;
            data.IsInProgress = message.PositionSeconds > 0 && !message.Completed;
            if (message.Completed) data.Played = true;
            episodeStateChanged |= previous != (data.Played, data.IsInProgress, data.PositionSeconds, data.DurationSeconds);
        }
        if (episodeStateChanged) OnPropertyChanged(nameof(Episodes));
        // Progress update for the item we're currently displaying → refresh
        // the resume position so the "Resume at X:XX" label reflects the
        // latest watch state. We don't refetch the whole detail — just patch
        // the user_data on Item in place.
        if (Item == null || message.ContentId != Item.ContentId) return;
        Item.UserData ??= new ItemDetailUserData();
        var detailWasUnwatched = EpisodeSpoilerPolicy.IsUnwatched(Item.UserData.Played, Item.UserData.IsInProgress, Item.UserData.PositionSeconds);
        Item.UserData.PositionSeconds = message.PositionSeconds;
        if (message.DurationSeconds > 0) Item.UserData.DurationSeconds = message.DurationSeconds;
        Item.UserData.IsInProgress = message.PositionSeconds > 0 && !message.Completed;
        if (message.Completed)
        {
            Item.UserData.Played = true;
            IsWatched = true;
        }
        if (detailWasUnwatched != EpisodeSpoilerPolicy.IsUnwatched(Item.UserData.Played, Item.UserData.IsInProgress, Item.UserData.PositionSeconds))
            OnPropertyChanged(nameof(Item));
    }

    /// <summary>
    /// Read the displayed item's state after final progress saves, including
    /// episodes retired by autoplay and aggregate season/series completion.
    /// Keep the existing page mounted and reject results after navigation.
    /// </summary>
    public async Task RefreshWatchedStateAsync(
        Task pendingProgressSave, CancellationToken cancellationToken)
    {
        var item = Item;
        if (item?.Type is not ("movie" or "episode" or "series" or "season")) return;
        var generation = Volatile.Read(ref _watchedWriteGeneration);
        var context = _catalogApi.CaptureContext();
        var libraryId = LibraryId;
        long localRevision;
        long remoteRevision;
        bool Current() => _stateRefreshActive && !cancellationToken.IsCancellationRequested
            && ReferenceEquals(Item, item) && LibraryId == libraryId && _catalogApi.IsCurrentContext(context)
            && generation == Volatile.Read(ref _watchedWriteGeneration)
            && localRevision == Volatile.Read(ref _localStateGeneration)
            && remoteRevision == Volatile.Read(ref _remotePlaybackStateGeneration);
        try
        {
            await ProgressSaveSettledAsync(pendingProgressSave).WaitAsync(cancellationToken);
            localRevision = await WaitForLocalProgressSettlementAsync(cancellationToken);
            // Progress arriving during settlement belongs to this refresh;
            // watched commands and navigation still retire its authority.
            // A playback-owning sweep begun after this read owns the newer
            // snapshot, even if this response (or its seasons) completes last.
            remoteRevision = Volatile.Read(ref _remotePlaybackStateGeneration);
            if (!Current() || ToggleWatchedCommand.IsRunning) return;
            _detailPrefetchCache.Invalidate(item.ContentId);
            // Mounted snapshots own their request; realtime cache invalidation
            // must not exhaust speculative-prefetch retries and drop this refresh.
            var refreshed = await _catalogApi.GetItemDetailAsync(item.ContentId, libraryId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!Current()) return;
            var parentChanged = refreshed.HasAuthoritativeSeriesId && item.SeriesId != refreshed.SeriesId;
            if (parentChanged)
            {
                item.SeriesId = refreshed.SeriesId;
                ResetParentPlaybackState(item);
            }
            if (refreshed.SeriesTitle != null) item.SeriesTitle = refreshed.SeriesTitle;
            if (refreshed.UserData is { } userData)
            {
                item.UserData = userData;
                IsWatched = userData.Played;
            }
            if (refreshed.EpisodeCount.HasValue) item.EpisodeCount = refreshed.EpisodeCount;
            if (refreshed.SeasonCount.HasValue) item.SeasonCount = refreshed.SeasonCount;
            // Omitted legacy targets preserve the known action; explicit null
            // is authoritative and must clear it just like a remote refresh.
            if (refreshed.HasAuthoritativePlayTarget)
            {
                item.PlayContentId = refreshed.PlayContentId;
                item.PlaySeasonNumber = refreshed.PlaySeasonNumber;
            }
            OnPropertyChanged(nameof(Item));
            // The mounted page owns canonical rows and their fallback action.
            // A remapped season needs the same reload signal as a remote sweep.
            if (parentChanged) OnPropertyChanged(nameof(Episodes));
            if (item.Type == "series" && (_seasonsLoaded || !IsSeasonsLoading && Seasons.Count > 0))
            {
                var seasons = await _catalogApi.GetSeasonsAsync(item.ContentId, libraryId, cancellationToken);
                if (!Current()) return;
                if (ApplySeasonState(seasons)) OnPropertyChanged(nameof(Seasons));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Watched-state refresh failed: {ex.Message}");
        }
    }

    [ObservableProperty]
    private MediaItemDetail? _item;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _errorMessage;
    [ObservableProperty]
    private DetailFailureKind _failureKind;

    [ObservableProperty]
    private string? _remoteStateErrorMessage;

    [ObservableProperty]
    private string? _metadataRefreshErrorMessage;

    [ObservableProperty]
    private bool _isFavorite;

    [ObservableProperty]
    private bool _inWatchlist;

    [ObservableProperty]
    private bool _isWatched;

    partial void OnIsWatchedChanged(bool value) => Interlocked.Increment(ref _watchedStateGeneration);

    [ObservableProperty]
    private int? _userRating;

    // Series support
    [ObservableProperty]
    private bool _isSeries;

    [ObservableProperty]
    private bool _isSeasonsLoading;

    [ObservableProperty]
    private bool _isEpisodesLoading;

    [ObservableProperty]
    private bool _seasonsLoadFailed;

    [ObservableProperty]
    private bool _episodesLoadFailed;

    [ObservableProperty]
    private bool _similarLoadFailed;

    [ObservableProperty]
    private int _selectedSeasonNumber = -1;

    // Non-null when the visible rows came from the canonical season item route.
    public string? EpisodesSeasonContentId { get; set; }

    public ObservableCollection<Season> Seasons { get; } = [];
    public ObservableCollection<Episode> Episodes { get; } = [];
    public ObservableCollection<MediaItem> SimilarItems { get; } = [];
    private bool _similarLoaded;
    private (string SeriesId, ApiRequestContext Context, long Language)? _seriesSimilarOwner;
    internal bool HasLoadedSeriesRecommendations => _seriesSimilarOwner is { } owner
        && Item is { } item && owner.SeriesId == (item.Type == "series" ? item.ContentId : item.SeriesId)
        && _catalogApi.IsCurrentContext(owner.Context) && owner.Language == _catalogApi.MetadataLanguageGeneration;
    private bool _seasonsLoaded;

    public string RuntimeDisplay => Item?.Runtime > 0
        ? Item.Runtime >= 60
            ? Item.Runtime % 60 == 0
                ? $"{Item.Runtime / 60}h"
                : $"{Item.Runtime / 60}h {Item.Runtime % 60}m"
            : $"{Item.Runtime}m"
        : "";

    public string GenresDisplay =>
        Item?.Genres.Count > 0 ? string.Join(", ", Item.Genres) : "";

    public string RatingDisplay =>
        Item?.RatingTmdb != null ? $"{Item.RatingTmdb:F1}" : "";

    public void CancelPendingLoads()
    {
        RetireBoxSet();
        RetireItemCollections();
        CancelDetailLoad();
    }

    private void CancelDetailLoad()
    {
        _localProgressRefresh.Reset();
        _metadataLoadCts?.Cancel();
        _metadataLoadCts = null;
        lock (_remoteStateGate)
        {
            _stateRefreshActive = false;
            _pendingRemoteState = null;
            _activeRemoteState = null;
            _initialRemoteState = null;
            _remoteStateRetryViewerOnly = false;
            _pendingLocalProgressSave = Task.CompletedTask;
            _initialProgressSaves.Clear();
            _progressSettlementCts?.Cancel();
            _progressSettlementCts?.Dispose();
            _progressSettlementCts = null;
            _remoteStateReadCts?.Cancel();
        }
        Interlocked.Increment(ref _watchedStateGeneration);
        Interlocked.Increment(ref _watchedWriteGeneration);
        Interlocked.Increment(ref _localStateGeneration);
        ++_overviewRevision;
        _seriesOverview = null;
        _overviewContext = null;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        _companionLoadCts?.Cancel();
        _companionLoadCts?.Dispose();
        _companionLoadCts = null;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task LoadAsync(string contentId)
        => LoadRouteAsync(contentId, null, CancellationToken.None);

    private async Task LoadRouteAsync(string contentId, MediaItemDetail? preparedItem, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, long>? preparedProgress = null)
    {
        // Translation polling reloads the same movie; it does not retire its
        // visible membership row or detach focused controls below that row.
        if (!CanPreserveBoxSet(contentId)) RetireBoxSet();
        else CancelBoxSetRead();
        var seriesId = OwnsSeriesEpisodeSelection ? preparedItem?.Type switch
        {
            "series" => preparedItem.ContentId,
            "episode" => preparedItem.SeriesId,
            _ => null,
        } : null;
        var collectionsLibrary = HasSeriesCollectionsLibrary ? SeriesCollectionsLibraryId : LibraryId;
        var keepSeriesCollections = seriesId != null && CanKeepAlsoIn(seriesId, collectionsLibrary);
        // A refresh this load cancels was asked for by a library change, so it must run again.
        var collectionsRefreshDue = _itemCollectionsCts != null;
        var keepSeriesSimilar = seriesId != null && HasLoadedSeriesRecommendations && _seriesSimilarOwner?.SeriesId == seriesId;
        if (_alsoInContentId != contentId && !keepSeriesCollections) RetireItemCollections();
        else CancelItemCollectionsRead();
        CancelDetailLoad();
        _stateRefreshActive = true;
        _boxSetRetired = false;
        var loadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loadCts = loadCts;
        var ct = loadCts.Token;
        var loadContext = _catalogApi.CaptureContext();
        var initialRevision = _initialStateRevision;
        var localRevision = Volatile.Read(ref _localStateGeneration);
        var initialProgressRevision = 0;
        var libraryId = LibraryId;
        bool Current() => ReferenceEquals(_loadCts, loadCts) && !ct.IsCancellationRequested
            && LibraryId == libraryId && _catalogApi.IsCurrentContext(loadContext);

        IsLoading = preparedItem == null;
        SetLocalizedMessage(nameof(ErrorMessage), () => null, value => ErrorMessage = value);
        FailureKind = DetailFailureKind.None;
        SetLocalizedMessage(nameof(RemoteStateErrorMessage), () => null, value => RemoteStateErrorMessage = value);
        SetLocalizedMessage(nameof(MetadataRefreshErrorMessage), () => null, value => MetadataRefreshErrorMessage = value);
        Item = null;
        Interlocked.Increment(ref _similarLoadGeneration);
        Interlocked.Increment(ref _seasonsLoadGeneration);
        Interlocked.Increment(ref _episodesLoadGeneration);
        IsSeries = false;
        IsSeasonsLoading = false;
        IsEpisodesLoading = false;
        Seasons.Clear();
        Episodes.Clear();
        if (!keepSeriesSimilar)
        {
            SimilarItems.Clear();
            _similarLoaded = false;
            _seriesSimilarOwner = null;
        }
        _seasonsLoaded = false;
        SeasonsLoadFailed = false;
        EpisodesLoadFailed = false;
        SimilarLoadFailed = false;
        SelectedSeasonNumber = -1;
        EpisodesSeasonContentId = null;
        UserRating = null;

        try
        {
            using var progressDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), _initialProgressTimeProvider);
            using var progressWait = CancellationTokenSource.CreateLinkedTokenSource(ct, progressDeadline.Token);
            var progressSettled = await WaitForInitialProgressSettlementAsync(contentId, null, progressWait.Token, ct);
            if (!Current()) return;
            // A prepared GET may predate a save that settled during the wait above.
            var settledProgressSaves = preparedProgress ?? _detailPrefetchCache.CaptureSettledProgressSaves();
            MediaItemDetail item;
            try { item = preparedItem ?? await ReadDetailAsync(contentId, ct); }
            catch (UserStateChangedException) when (!ct.IsCancellationRequested)
            {
                item = await _catalogApi.GetItemDetailAsync(contentId, LibraryId, ct);
            }
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_loadCts, loadCts) || !_catalogApi.IsCurrentContext(loadContext)) return;
            // The progress loop below also covers imports received before a prepared
            // snapshot reached this route. Let that read reconcile the whole batch once.
            if (progressSettled && _initialRemoteState is { ProfileHistoryChanged: true }
                && _detailPrefetchCache.HasProgressSavesSince(settledProgressSaves, contentId, ProgressSeriesScope(item)))
                initialRevision = _initialStateRevision;
            if (initialRevision != _initialStateRevision && _initialRemoteState is { } invalidation && IsRelatedInitialState(invalidation, item))
            {
                initialRevision = _initialStateRevision;
                try
                {
                    item = await ReadRemoteStateAsync(
                        () => _catalogApi.GetItemDetailAsync(contentId, libraryId, ct), invalidation.CatchUp, Current, ct);
                }
                catch (Exception ex) when (Current())
                {
                    // A corrective read must not turn a successful initial
                    // snapshot into a full-page failure. Keep it and offer retry.
                    LocalLog.AppendException("state_trace.txt", ex, "initial_detail_state_refresh");
                    SetLocalizedMessage(nameof(RemoteStateErrorMessage), () => "Silo couldn't refresh this item. Displayed information may be out of date.", value => RemoteStateErrorMessage = value);
                }
                ct.ThrowIfCancellationRequested();
                if (!Current()) return;
            }
            while (progressSettled)
            {
                int nextInitialProgressRevision;
                lock (_remoteStateGate)
                    nextInitialProgressRevision = _initialProgressSaves.Count(save => ProgressAffectsDetail(save.Message, contentId, ProgressSeriesScope(item)));
                if (localRevision == Volatile.Read(ref _localStateGeneration)
                    && !_detailPrefetchCache.HasProgressSavesSince(settledProgressSaves, contentId, ProgressSeriesScope(item))
                    && initialProgressRevision == nextInitialProgressRevision) break;
                progressSettled = await WaitForInitialProgressSettlementAsync(contentId, ProgressSeriesScope(item), progressWait.Token, ct);
                if (!Current()) return;
                if (!progressSettled) break;
                localRevision = Volatile.Read(ref _localStateGeneration);
                settledProgressSaves = _detailPrefetchCache.CaptureSettledProgressSaves();
                lock (_remoteStateGate)
                    initialProgressRevision = _initialProgressSaves.Count(save => ProgressAffectsDetail(save.Message, contentId, ProgressSeriesScope(item)));
                // Own a fresh read after settlement, including for leaves and
                // library-scoped pages. A new save during it requires another.
                try
                {
                    item = await ReadRemoteStateAsync(
                        () => _catalogApi.GetItemDetailAsync(contentId, libraryId, ct), false, Current, ct);
                }
                catch (Exception ex) when (Current())
                {
                    LocalLog.AppendException("state_trace.txt", ex, "initial_final_progress_state_refresh");
                    SetLocalizedMessage(nameof(RemoteStateErrorMessage), () => "Silo couldn't refresh this item. Displayed information may be out of date.", value => RemoteStateErrorMessage = value);
                    break;
                }
                ct.ThrowIfCancellationRequested();
                if (!Current()) return;
            }
            lock (_remoteStateGate)
            {
                if (!Current()) return;
                // Publish under the save gate, then drain, including saves
                // delivered reentrantly by the Item change notifications.
                Item = item;
                var initialSaves = _initialProgressSaves
                    .Where(save => ProgressAffectsDetail(save.Message, contentId, ProgressSeriesScope(item))).ToArray();
                if (localRevision != Volatile.Read(ref _localStateGeneration)
                    || initialProgressRevision != initialSaves.Length
                    || _detailPrefetchCache.HasProgressSavesSince(settledProgressSaves, contentId, ProgressSeriesScope(item)))
                    progressSettled = false;
                _pendingLocalProgressSave = Task.WhenAll(initialSaves.Select(save => save.Settled)
                    .Append(_pendingLocalProgressSave));
                _initialProgressSaves.Clear();
            }
            _ = RefreshBoxSetAsync();
            if (collectionsRefreshDue || seriesId == null || !CanKeepAlsoIn(seriesId, collectionsLibrary)) _ = RefreshItemCollectionsAsync();

            // Server commit 4172a16 inlines favorite/watchlist/rating on the item
            // detail response via `user_state` + `user_rating`. Prefer those over
            // the legacy three-way parallel fetch. Fall back to dedicated endpoints
            // only if the server didn't populate `user_state` (older servers).
            if (Item?.UserState != null)
            {
                IsFavorite = Item.UserState.IsFavorite;
                InWatchlist = Item.UserState.InWatchlist;
            }
            else
            {
                IsFavorite = false;
                InWatchlist = false;
                await CheckFavoriteWatchlistAsync(contentId, loadCts);
                if (!Current()) return;
            }

            UserRating = Item?.UserRating;

            IsWatched = Item?.UserData?.Played ?? false;
            IsSeries = Item?.Type == "series";
            OnPropertyChanged(nameof(RuntimeDisplay));
            OnPropertyChanged(nameof(GenresDisplay));
            OnPropertyChanged(nameof(RatingDisplay));
            MediaStateInvalidated? trailing;
            lock (_remoteStateGate)
            {
                if (!Current()) return;
                trailing = _initialRemoteState;
                _initialRemoteState = null;
            }
            // Let navigation paint the committed detail without waiting for
            // the shared, ownership-guarded realtime loop to drain.
            if (initialRevision != _initialStateRevision && trailing != null && IsRelatedInitialState(trailing, item))
            {
                // An import in the initial batch must not mask a direct leaf
                // event received while the corrective read was in flight.
                var targetedLeaf = item.Type is not ("series" or "season") && trailing.ContentIds.Contains(item.ContentId);
                _ = RefreshMediaStateAsync(trailing with
                {
                    RefreshDetails = true,
                    CatchUp = trailing.CatchUp || targetedLeaf,
                    ProfileHistoryChanged = trailing.ProfileHistoryChanged && !targetedLeaf
                });
            }
            if (!progressSettled)
            {
                _progressSettlementCts = new CancellationTokenSource();
                _ = RefreshAfterInitialProgressSettlementAsync(item, libraryId, loadContext, _progressSettlementCts.Token);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_loadCts, loadCts) || ct.IsCancellationRequested) return;
            System.Diagnostics.Debug.WriteLine($"Item detail load failed for {contentId}: {ex}");
            FailureKind = DetailFailurePolicy.Classify(ex);
            if (FailureKind == DetailFailureKind.NotFound) _detailPrefetchCache.Invalidate(contentId);
            SetLocalizedMessage(nameof(ErrorMessage), () => DetailFailurePolicy.Message(FailureKind), value => ErrorMessage = value);
        }
        finally
        {
            if (ReferenceEquals(_loadCts, loadCts))
            {
                IsLoading = false;
                _loadCts.Dispose();
                _loadCts = null;
            }
        }
    }

    /// <summary>
    /// Invalidates prefetched detail after a server-side metadata or state
    /// mutation. Mounted containers retain their rows and playback-state owner.
    /// </summary>
    public Task ReloadAsync(string contentId)
    {
        _detailPrefetchCache.Invalidate(contentId);
        return _stateRefreshActive && Item is { Type: "series" or "season" } item && item.ContentId == contentId
            ? ReloadContainerMetadataAsync(item) : LoadAsync(contentId);
    }

    /// <summary>
    /// A remote metadata change or a finished refresh job: drops cached detail
    /// and patches the mounted item in place for any type. Container rows are
    /// reconciled by the owned state sweep; selections and companions stay
    /// mounted. Returns false if the refresh did not commit.
    /// </summary>
    public async Task<bool> RefreshServerMetadataAsync(string contentId, bool structural = false)
    {
        _detailPrefetchCache.Invalidate(contentId);
        if (!_stateRefreshActive || IsLoading || Item is not { } item || item.ContentId != contentId) return false;
        var context = _catalogApi.CaptureContext();
        var libraryId = LibraryId;
        if (!await ReloadContainerMetadataAsync(item, structural)) return false;
        if (item.Type is "series" or "season")
        {
            // Metadata refresh can discover files, including from another device.
            // Reuse the owned sweep's write barriers for counts and row membership.
            await RefreshMediaStateAsync(new(context, new HashSet<string>([contentId]), new HashSet<string>(),
                CatchUp: true, ReloadStructure: true));
            if (RemoteStateErrorMessage != null) return false;
        }
        return _stateRefreshActive && ReferenceEquals(Item, item) && LibraryId == libraryId
            && _catalogApi.IsCurrentContext(context);
    }

    /// <summary>A same-ID Match can also change structure and the server play target.</summary>
    public async Task ReloadAfterMatchAsync(string contentId)
    {
        var item = Item;
        var context = _catalogApi.CaptureContext();
        var libraryId = LibraryId;
        await ReloadAsync(contentId);
        if (item?.ContentId != contentId || !ReferenceEquals(Item, item) || LibraryId != libraryId
            || !_stateRefreshActive || !_catalogApi.IsCurrentContext(context)) return;
        // Use the owned sweep's write barriers and stale-state guards rather
        // than copying viewer/playback state out of the metadata response.
        await RefreshMediaStateAsync(new(context, new HashSet<string>([contentId]), new HashSet<string>(), CatchUp: true));
    }

    private void ResetParentPlaybackState(MediaItemDetail item)
    {
        item.ResetPlayTarget();
        Interlocked.Increment(ref _parentPlaybackRevision);
        // Retained rows and in-flight selections still belong to the old parent.
        Interlocked.Increment(ref _episodesLoadGeneration);
        IsEpisodesLoading = false;
        EpisodesSeasonContentId = null;
        Episodes.Clear();
    }

    private async Task<bool> ReloadContainerMetadataAsync(MediaItemDetail item, bool structural = false)
    {
        _metadataLoadCts?.Cancel();
        using var owner = new CancellationTokenSource();
        _metadataLoadCts = owner;
        var context = _catalogApi.CaptureContext();
        var identity = _catalogApi.CaptureIdentityContext();
        var libraryId = LibraryId;
        var completed = false;
        bool Current() => !owner.IsCancellationRequested && ReferenceEquals(_metadataLoadCts, owner)
            && _stateRefreshActive && ReferenceEquals(Item, item) && LibraryId == libraryId
            && _catalogApi.IsCurrentContext(context);
        try
        {
            var fresh = await _catalogApi.GetItemDetailAsync(item.ContentId, libraryId, owner.Token);
            if (!Current() || fresh.ContentId != item.ContentId) return false;
            // Metadata polling/editing must not retire companion reads, selected
            // rows, or newer local/remote viewer state. Keep the mounted snapshot
            // identity too: initial companion reads may still be using it.
            // Type is navigation-owned: changing it requires type-specific
            // page companions, not a retained metadata refresh.
            item.Status = fresh.Status;
            item.Title = fresh.Title;
            item.MachineTranslatedFields = fresh.MachineTranslatedFields;
            item.SortTitle = fresh.SortTitle;
            item.OriginalTitle = fresh.OriginalTitle;
            item.Year = fresh.Year;
            item.Overview = fresh.Overview;
            item.Tagline = fresh.Tagline;
            item.PendingTranslationLanguage = fresh.PendingTranslationLanguage;
            item.Runtime = fresh.Runtime;
            item.ContentRating = fresh.ContentRating;
            item.AdvisoryAge = fresh.AdvisoryAge;
            item.Themes = fresh.Themes;
            item.Genres = fresh.Genres;
            item.Ratings = fresh.Ratings;
            item.RatingTmdb = fresh.RatingTmdb;
            item.RatingImdb = fresh.RatingImdb;
            item.RatingRtCritic = fresh.RatingRtCritic;
            item.RatingRtAudience = fresh.RatingRtAudience;
            item.ImdbId = fresh.ImdbId;
            item.TmdbId = fresh.TmdbId;
            item.TvdbId = fresh.TvdbId;
            item.PosterIsEpisodeStill = fresh.PosterIsEpisodeStill;
            item.BackdropIsEpisodeStill = fresh.BackdropIsEpisodeStill;
            item.PosterUrl = fresh.PosterUrl;
            item.PosterThumbhash = fresh.PosterThumbhash;
            item.BackdropUrl = fresh.BackdropUrl;
            item.BackdropThumbhash = fresh.BackdropThumbhash;
            item.LogoUrl = fresh.LogoUrl;
            item.Cast = fresh.Cast;
            item.Crew = fresh.Crew;
            item.Studios = fresh.Studios;
            item.Networks = fresh.Networks;
            item.Countries = fresh.Countries;
            item.LockedFields = fresh.LockedFields;
            item.Videos = fresh.Videos;
            item.Extras = fresh.Extras;
            item.Audiobook = fresh.Audiobook;
            item.Ebook = fresh.Ebook;
            item.Manga = fresh.Manga;
            // Book chapter/read/download rows use the catalog inventory, not
            // /watch. Keep viewer state and the mounted item intact.
            if (structural && (item.Type.Equals("ebook", StringComparison.OrdinalIgnoreCase)
                || item.Type.Equals("audiobook", StringComparison.OrdinalIgnoreCase)))
                item.Versions = fresh.Versions;
            item.ReleaseDate = fresh.ReleaseDate;
            item.FirstAirDate = fresh.FirstAirDate;
            item.LastAirDate = fresh.LastAirDate;
            item.AirTime = fresh.AirTime;
            item.AirTimezone = fresh.AirTimezone;
            item.AirDate = fresh.AirDate;
            item.EpisodeLabels = fresh.EpisodeLabels;
            item.ShowStatus = fresh.ShowStatus;
            if (fresh.HasAuthoritativeSeriesId && item.SeriesId != fresh.SeriesId)
            {
                Interlocked.Increment(ref _localStateGeneration);
                item.SeriesId = fresh.SeriesId;
                ResetParentPlaybackState(item);
                OnPropertyChanged(nameof(Episodes));
            }
            // Omitted legacy identity fields must not erase the mounted breadcrumb
            // or numbering. Explicit zero/false values are still supplied metadata.
            if (fresh.SeriesTitle != null) item.SeriesTitle = fresh.SeriesTitle;
            if (fresh.SeasonNumber.HasValue) item.SeasonNumber = fresh.SeasonNumber;
            if (fresh.EpisodeNumber.HasValue) item.EpisodeNumber = fresh.EpisodeNumber;
            if (fresh.IsSpecials.HasValue) item.IsSpecials = fresh.IsSpecials;
            item.FolderPaths = fresh.FolderPaths;
            SetLocalizedMessage(nameof(MetadataRefreshErrorMessage), () => null, value => MetadataRefreshErrorMessage = value);
            OnPropertyChanged(nameof(Item));
            OnPropertyChanged(nameof(RuntimeDisplay));
            OnPropertyChanged(nameof(GenresDisplay));
            OnPropertyChanged(nameof(RatingDisplay));
            completed = Current();
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!Current()) return false;
            LocalLog.AppendException("state_trace.txt", ex, "container_metadata_refresh");
            SetLocalizedMessage(nameof(MetadataRefreshErrorMessage), () => "Silo couldn't refresh this item's metadata. Displayed information may be out of date.", value => MetadataRefreshErrorMessage = value);
        }
        finally
        {
            if (ReferenceEquals(_metadataLoadCts, owner))
            {
                if (!completed && !owner.IsCancellationRequested && _stateRefreshActive
                    && ReferenceEquals(Item, item) && LibraryId == libraryId && _catalogApi.IsCurrentIdentityContext(identity))
                    SetLocalizedMessage(nameof(MetadataRefreshErrorMessage), () => "Silo couldn't refresh this item's metadata. Displayed information may be out of date.", value => MetadataRefreshErrorMessage = value);
                _metadataLoadCts = null;
            }
        }
        return completed;
    }

    private async Task CheckFavoriteWatchlistAsync(string contentId, CancellationTokenSource owner)
    {
        var item = Item;
        var context = _catalogApi.CaptureContext();
        var localRevision = Volatile.Read(ref _localStateGeneration);
        var remoteRevision = RemoteStateRevision;
        try
        {
            var ct = owner.Token;
            var favTask = _catalogApi.GetFavoriteItemAsync(contentId, ct);
            var wlTask = _catalogApi.GetWatchlistItemAsync(contentId, ct);
            await Task.WhenAll(favTask, wlTask);
            if (!ReferenceEquals(_loadCts, owner) || !_stateRefreshActive || !ReferenceEquals(Item, item)
                || Item?.ContentId != contentId || !_catalogApi.IsCurrentContext(context)
                || localRevision != Volatile.Read(ref _localStateGeneration) || remoteRevision != RemoteStateRevision) return;
            IsFavorite = await favTask;
            InWatchlist = await wlTask;
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested)
        {
        }
        catch
        {
            // Non-fatal -- fall back to values from item detail
        }
    }

    [RelayCommand]
    private async Task LoadRatingAsync()
    {
        var item = Item;
        var contentId = item?.ContentId;
        if (!_stateRefreshActive || string.IsNullOrWhiteSpace(contentId)) return;
        var ct = (_companionLoadCts ??= new CancellationTokenSource()).Token;
        var context = _catalogApi.CaptureContext();
        var localRevision = Volatile.Read(ref _localStateGeneration);
        var remoteRevision = RemoteStateRevision;

        try
        {
            var rating = await _catalogApi.GetRatingAsync(contentId, ct);
            if (ct.IsCancellationRequested || !_stateRefreshActive || !ReferenceEquals(Item, item) || !_catalogApi.IsCurrentContext(context)
                || localRevision != Volatile.Read(ref _localStateGeneration) || remoteRevision != RemoteStateRevision) return;
            UserRating = rating;
        }
        catch
        {
            // Rating load failure is non-fatal
        }
    }

    [RelayCommand]
    private async Task SetRatingAsync(int rating)
    {
        if (!RatingScale.IsScore(rating)) return;
        var item = Item;
        var contentId = item?.ContentId;
        var seriesId = item?.SeriesId;
        if (string.IsNullOrWhiteSpace(contentId)) return;
        var context = _catalogApi.CaptureContext();
        var identity = _catalogApi.CaptureIdentityContext();
        bool Current() => _stateRefreshActive && ReferenceEquals(Item, item) && _catalogApi.IsCurrentContext(context);

        // B13 + F4: optimistic rating swap. Clicking an already-selected star
        // clears the rating (matches webui toggle-off). Revert on failure.
        int? priorRating = UserRating;
        int? nextRating = (UserRating == rating) ? null : rating;
        Interlocked.Increment(ref _localStateGeneration);
        UserRating = nextRating;
        try
        {
            if (nextRating == null)
                await _catalogApi.DeleteRatingAsync(contentId);
            else
                await _catalogApi.SetRatingAsync(contentId, nextRating.Value);

            var publicationContext = _catalogApi.CaptureContext();
            if (!_catalogApi.IsCurrentIdentityContext(identity)) return;
            var message = new MediaSurfaceChanged(
                MediaSurfaceChangeKind.RatingChanged, contentId, seriesId, nextRating, publicationContext);
            // Accepted writes still invalidate app-lifetime state after this viewer departs.
            if (!Current()) _suppressedViewerFeedback = message;
            try { WeakReferenceMessenger.Default.Send(message); }
            finally { _suppressedViewerFeedback = null; }
        }
        catch
        {
            if (Current())
                UserRating = priorRating;
        }
        finally { Interlocked.Increment(ref _localStateGeneration); }
    }

    [RelayCommand]
    private async Task ToggleWatchedAsync()
    {
        var item = Item;
        var contentId = item?.ContentId;
        var seriesId = item?.SeriesId;
        if (string.IsNullOrWhiteSpace(contentId)) return;
        var context = _catalogApi.CaptureContext();
        var identity = _catalogApi.CaptureIdentityContext();

        // B13 + F4: optimistic update — flip the flag immediately so the UI
        // responds instantly, then call the API. If it fails, revert. Publish
        // a MediaSurfaceChanged message on success so HomeViewModel's Continue
        // Watching row and HistoryViewModel refresh without a page reload.
        bool wasWatched = IsWatched;
        Interlocked.Increment(ref _localStateGeneration);
        IsWatched = !wasWatched;
        var generation = Interlocked.Increment(ref _watchedWriteGeneration);
        bool Current() => ReferenceEquals(Item, item) && _catalogApi.IsCurrentContext(context)
            && _stateRefreshActive && generation == Volatile.Read(ref _watchedWriteGeneration);
        try
        {
            if (wasWatched)
                await _catalogApi.MarkUnwatchedAsync(contentId);
            else
                await _catalogApi.MarkWatchedAsync(contentId);

            var publicationContext = _catalogApi.CaptureContext();
            if (!_catalogApi.IsCurrentIdentityContext(identity)) return;
            var message = new MediaSurfaceChanged(
                wasWatched ? MediaSurfaceChangeKind.WatchedCleared : MediaSurfaceChangeKind.WatchedMarked,
                contentId,
                seriesId, context: publicationContext);
            // Accepted writes still invalidate app-lifetime state after navigation
            // or newer local intent, without granting this VM stale feedback authority.
            if (!Current()) _suppressedWatchedFeedback = message;
            try { WeakReferenceMessenger.Default.Send(message); }
            finally { _suppressedWatchedFeedback = null; }
        }
        catch
        {
            if (Current())
                IsWatched = wasWatched;
        }
    }

    [RelayCommand]
    private async Task LoadSimilarAsync()
    {
        if (!_stateRefreshActive || Item == null) return;
        var ct = (_companionLoadCts ??= new CancellationTokenSource()).Token;
        var contentId = Item.ContentId;
        var seriesScope = OwnsSeriesEpisodeSelection && Item.Type == "episode" ? Item.SeriesId : null;
        var generation = Interlocked.Increment(ref _similarLoadGeneration);
        var context = _catalogApi.CaptureContext();
        var language = _catalogApi.MetadataLanguageGeneration;
        SimilarLoadFailed = false;
        _similarLoaded = true;
        try
        {
            var response = await _catalogApi.GetSimilarAsync(seriesScope ?? contentId, ct);
            if (ct.IsCancellationRequested || generation != Volatile.Read(ref _similarLoadGeneration)
                || Item?.ContentId != contentId || (seriesScope != null && Item.SeriesId != seriesScope)
                || !_catalogApi.IsCurrentContext(context) || language != _catalogApi.MetadataLanguageGeneration) return;

            _similarLoaded = true;
            if (OwnsSeriesEpisodeSelection && (seriesScope ?? (Item.Type == "series" ? contentId : null)) is { } series)
                _seriesSimilarOwner = (series, context, language);
            MediaItemCollectionReconciler.Apply(SimilarItems,
                response.Items.Where(item => item.UserState?.NotInterested != true).Take(12).ToArray());
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || generation != Volatile.Read(ref _similarLoadGeneration)
                || Item?.ContentId != contentId || !_catalogApi.IsCurrentContext(context)) return;
            SimilarLoadFailed = true;
            System.Diagnostics.Debug.WriteLine($"Similar-items load failed for {contentId}: {ex}");
        }
    }

    [RelayCommand]
    private async Task LoadSeasonsAsync()
    {
        if (!_stateRefreshActive || Item == null || !IsSeries || IsSeasonsLoading) return;

        var ct = (_companionLoadCts ??= new CancellationTokenSource()).Token;
        var contentId = Item.ContentId;
        var item = Item;
        var context = _catalogApi.CaptureContext();
        var identity = _catalogApi.CaptureIdentityContext();
        var libraryId = LibraryId;
        var generation = Interlocked.Increment(ref _seasonsLoadGeneration);
        var committed = false;
        bool OwnsList() => !ct.IsCancellationRequested && _stateRefreshActive && generation == Volatile.Read(ref _seasonsLoadGeneration)
            && ReferenceEquals(Item, item) && LibraryId == libraryId && _catalogApi.IsCurrentIdentityContext(identity);

        IsSeasonsLoading = true;
        SeasonsLoadFailed = false;
        try
        {
            SeasonsResponse response;
            var attempt = 0;
            while (true)
            {
                var watchedRevision = WatchedStateRevision;
                var remoteRevision = RemoteStateRevision;
                response = await _catalogApi.GetSeasonsAsync(contentId, libraryId, ct);
                if (!OwnsList() || !_catalogApi.IsCurrentContext(context)) return;
                if (watchedRevision == WatchedStateRevision && remoteRevision == RemoteStateRevision) break;
                // Empty initial lists are not repaired by a mounted-state sweep.
                // After the normal trailing read, allow one owned correction,
                // then expose Retry rather than install a known pre-event list.
                if (++attempt == 3)
                {
                    SeasonsLoadFailed = true;
                    return;
                }
            }
            AdoptSeriesSeasons(response.Seasons);
            committed = true;

            // Auto-select the first season
            if (Seasons.Count > 0 && !OwnsSeriesEpisodeSelection)
                await SelectSeasonAsync(Seasons[0].SeasonNumber);
        }
        catch (Exception ex)
        {
            if (!OwnsList()) return;
            SeasonsLoadFailed = true;
            System.Diagnostics.Debug.WriteLine($"Seasons load failed for {contentId}: {ex}");
        }
        finally
        {
            if (!committed && OwnsList()) SeasonsLoadFailed = true;
            if (generation == Volatile.Read(ref _seasonsLoadGeneration)
                && Item?.ContentId == contentId)
                IsSeasonsLoading = false;
        }
    }

    internal void AdoptSeriesSeasons(IReadOnlyList<Season> seasons)
    {
        Interlocked.Increment(ref _seasonsLoadGeneration);
        Seasons.Clear();
        foreach (var season in seasons) Seasons.Add(season);
        _seasonsLoaded = true;
        SeasonsLoadFailed = false;
        IsSeasonsLoading = false;
    }

    [RelayCommand]
    private async Task SelectSeasonAsync(int seasonNumber)
    {
        if (!_stateRefreshActive || Item == null || seasonNumber < 0) return;

        var ct = (_companionLoadCts ??= new CancellationTokenSource()).Token;
        var contentId = Item.ContentId;
        var item = Item;
        var context = _catalogApi.CaptureContext();
        var identity = _catalogApi.CaptureIdentityContext();
        var libraryId = LibraryId;
        var generation = Interlocked.Increment(ref _episodesLoadGeneration);
        var committed = false;
        bool OwnsList() => !ct.IsCancellationRequested && _stateRefreshActive && generation == Volatile.Read(ref _episodesLoadGeneration)
            && ReferenceEquals(Item, item) && LibraryId == libraryId && _catalogApi.IsCurrentIdentityContext(identity);

        SelectedSeasonNumber = seasonNumber;
        EpisodesSeasonContentId = null;
        IsEpisodesLoading = true;
        EpisodesLoadFailed = false;
        Episodes.Clear();

        try
        {
            EpisodesResponse response;
            var attempt = 0;
            while (true)
            {
                var watchedRevision = WatchedStateRevision;
                var remoteRevision = RemoteStateRevision;
                response = await _catalogApi.GetEpisodesAsync(contentId, seasonNumber, libraryId, ct);
                if (!OwnsList() || !_catalogApi.IsCurrentContext(context)) return;
                if (watchedRevision == WatchedStateRevision && remoteRevision == RemoteStateRevision) break;
                if (++attempt == 3)
                {
                    EpisodesLoadFailed = true;
                    return;
                }
            }
            foreach (var episode in response.Episodes)
                Episodes.Add(episode);
            committed = true;
        }
        catch (Exception ex)
        {
            if (!OwnsList()) return;
            EpisodesLoadFailed = true;
            System.Diagnostics.Debug.WriteLine($"Episode load failed for season {seasonNumber}: {ex}");
        }
        finally
        {
            if (!committed && OwnsList()) EpisodesLoadFailed = true;
            if (generation == Volatile.Read(ref _episodesLoadGeneration)
                && Item?.ContentId == contentId)
                IsEpisodesLoading = false;
        }
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync()
    {
        var item = Item;
        if (item == null) return;
        var contentId = item.ContentId;
        var seriesId = item.SeriesId;
        var context = _catalogApi.CaptureContext();
        var identity = _catalogApi.CaptureIdentityContext();
        bool Current() => _stateRefreshActive && ReferenceEquals(Item, item) && _catalogApi.IsCurrentContext(context);

        // B13 + F4: optimistic flip, revert on failure, publish on success.
        bool wasFavorite = IsFavorite;
        Interlocked.Increment(ref _localStateGeneration);
        IsFavorite = !wasFavorite;
        try
        {
            if (wasFavorite)
                await _catalogApi.RemoveFavoriteAsync(contentId);
            else
                await _catalogApi.AddFavoriteAsync(contentId);

            var publicationContext = _catalogApi.CaptureContext();
            if (!_catalogApi.IsCurrentIdentityContext(identity)) return;
            var message = new MediaSurfaceChanged(
                wasFavorite ? MediaSurfaceChangeKind.FavoriteRemoved : MediaSurfaceChangeKind.FavoriteAdded,
                contentId, seriesId, context: publicationContext);
            // App-lifetime surfaces still need accepted writes after this viewer departs.
            if (!Current()) _suppressedViewerFeedback = message;
            try { WeakReferenceMessenger.Default.Send(message); }
            finally { _suppressedViewerFeedback = null; }
        }
        catch
        {
            if (Current()) IsFavorite = wasFavorite;
        }
        finally { Interlocked.Increment(ref _localStateGeneration); }
    }

    [RelayCommand]
    private async Task ToggleWatchlistAsync()
    {
        var item = Item;
        if (item == null) return;
        var contentId = item.ContentId;
        var seriesId = item.SeriesId;
        var context = _catalogApi.CaptureContext();
        var identity = _catalogApi.CaptureIdentityContext();
        bool Current() => _stateRefreshActive && ReferenceEquals(Item, item) && _catalogApi.IsCurrentContext(context);

        // B13 + F4: optimistic flip, revert on failure, publish on success.
        bool wasInList = InWatchlist;
        Interlocked.Increment(ref _localStateGeneration);
        InWatchlist = !wasInList;
        try
        {
            if (wasInList)
                await _catalogApi.RemoveFromWatchlistAsync(contentId);
            else
                await _catalogApi.AddToWatchlistAsync(contentId);

            var publicationContext = _catalogApi.CaptureContext();
            if (!_catalogApi.IsCurrentIdentityContext(identity)) return;
            var message = new MediaSurfaceChanged(
                wasInList ? MediaSurfaceChangeKind.WatchlistRemoved : MediaSurfaceChangeKind.WatchlistAdded,
                contentId, seriesId, context: publicationContext);
            if (!Current()) _suppressedViewerFeedback = message;
            try { WeakReferenceMessenger.Default.Send(message); }
            finally { _suppressedViewerFeedback = null; }
        }
        catch
        {
            if (Current()) InWatchlist = wasInList;
        }
        finally { Interlocked.Increment(ref _localStateGeneration); }
    }
}
