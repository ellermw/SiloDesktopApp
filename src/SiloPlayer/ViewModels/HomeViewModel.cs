using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Messaging;

namespace SiloPlayer.ViewModels;

public partial class HomeViewModel : ObservableObject,
    IRecipient<MediaSurfaceChanged>,
    IRecipient<HomePreferenceChanged>,
    IRecipient<HomeDismissalApplied>,
    IRecipient<HomeDismissalUndone>,
    IRecipient<NotInterestedChange>,
    IRecipient<PlaybackProgressUpdated>
{
    private readonly HomeApi _homeApi;
    private readonly AuthService _authService;
    private readonly SettingsApi? _settingsApi;
    private readonly ImageService? _images;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private IReadOnlyList<HomeSection> _layoutOrder = [];
    private readonly Dictionary<string, HomeSectionWithItems> _rawSections = new(StringComparer.Ordinal);
    private readonly HashSet<(int Generation, string SectionId)> _completingSections = [];
    private readonly HashSet<string> _completionWantedSections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _completionRetryAfter = new(StringComparer.Ordinal);
    private long _rowCompletionOrder;
    private long _progressRemovalRevision;
    private readonly Dictionary<string, (long Revision, string? SeriesId)> _progressRemovals = new(StringComparer.Ordinal);
    private HashSet<string> _avoidDuplicateTypes = new(StringComparer.Ordinal);
    private readonly HashSet<(string ContentId, string Type, string Url)> _recentProgressArtwork = [];
    private DateTimeOffset _progressArtworkSince;

    public HomeViewModel(HomeApi homeApi, AuthService authService, SettingsApi? settingsApi = null, ImageService? images = null)
    {
        _homeApi = homeApi;
        _authService = authService;
        _settingsApi = settingsApi;
        _images = images;
        // F4: subscribe to media state changes + playback progress so the
        // home screen's Continue Watching / Next Up rows reflect activity
        // from anywhere in the app without a full reload.
        WeakReferenceMessenger.Default.Register<MediaSurfaceChanged>(this);
        WeakReferenceMessenger.Default.Register<HomePreferenceChanged>(this);
        WeakReferenceMessenger.Default.Register<HomeDismissalApplied>(this);
        WeakReferenceMessenger.Default.Register<HomeDismissalUndone>(this);
        WeakReferenceMessenger.Default.Register<NotInterestedChange>(this);
        WeakReferenceMessenger.Default.Register<PlaybackProgressUpdated>(this);
    }

    public void Receive(HomePreferenceChanged message)
    {
        if (!_homeApi.IsCurrentContext(message.Context)) return;
        _ = RunOnUiThreadAsync(() =>
        {
            if (!_homeApi.IsCurrentContext(message.Context) || _loadedContext != message.Context) return;
            if (message.ReloadLayout) _ = RefreshPreferenceLayoutAsync(message.Context);
            else QueueRealtimeRefresh("home_preference", message.Context);
        });
    }

    private async Task RefreshPreferenceLayoutAsync(ApiRequestContext context)
    {
        var loading = _layoutLoad;
        if (loading != null) await loading.Task;
        if (!_homeApi.IsCurrentContext(context) || _loadedContext != context) return;
        InvalidateCache();
        if (_isActive) await LoadAsync();
    }

    // F4 — messenger receivers.
    public void Receive(NotInterestedChange message)
    {
        _ = RunOnUiThreadAsync(() =>
        {
            if (!_homeApi.IsCurrentContext(message.Context) || _loadedProfileId != message.Context.ProfileId) return;
            // Retire reads begun before this mutation, but leave a live token
            // for near-end demand delivered before the debounced refresh.
            // Fresh REST state remains authoritative for missed events too.
            _sectionLoadCts?.Cancel();
            _sectionLoadCts?.Dispose();
            _sectionLoadCts = new CancellationTokenSource();
            ++_sectionLoadGeneration;
            if (message.Marked.HasValue && NotInterestedPolicy.Apply(FeaturedSections.Concat(Sections).Concat(_rawSections.Values), message.ItemId, message.Marked.Value))
                BumpRenderRevision();
            QueueRealtimeRefresh("user_state:not_interested");
        });
    }

    public void Receive(MediaSurfaceChanged message)
    {
        var owner = message.Context ?? _homeApi.CaptureContext();
        _ = RunOnUiThreadAsync(() =>
        {
            if (!_homeApi.IsCurrentContext(owner) || _loadedContext != owner) return;
            switch (message.Kind)
            {
                case MediaSurfaceChangeKind.WatchedMarked:
                case MediaSurfaceChangeKind.HomeDismissed:
                    RemoveFromProgressRows(message.ContentId, message.SeriesId);
                    break;
            }

            QueueRealtimeRefresh($"media_surface:{message.Kind}", owner);
        });
    }

    public void Receive(HomeDismissalApplied message)
    {
        _ = RunOnUiThreadAsync(() =>
        {
            if (!_homeApi.IsCurrentContext(message.Context) || _loadedProfileId != message.Context.ProfileId) return;
            _lastDismissedSurface = message.Surface; _lastDismissedItemId = message.Item.ContentId;
            _dismissContext = message.Context;
            _dismissSnapshot = HomeDismissalSnapshot.Capture(FeaturedSections.Concat(Sections), message.Item.ContentId,
                HomeDismissalPolicy.SeriesIdentity(message.Item));
            SetLocalizedMessage(nameof(UndoMessage), () => message.Item.Type is "episode" or "series"
                ? SiloPlayer.Core.Localization.AppStrings.Get("web.home.dismiss.removedContinueWatchingAndNextUp")
                : message.Surface == "next_up" ? SiloPlayer.Core.Localization.AppStrings.Get("web.home.dismiss.removedNextUp")
                : message.Item.Type == "audiobook" ? SiloPlayer.Core.Localization.AppStrings.Get("web.home.dismiss.removedContinueListening")
                : message.Item.Type == "ebook" ? SiloPlayer.Core.Localization.AppStrings.Get("web.home.dismiss.removedContinueReading")
                : SiloPlayer.Core.Localization.AppStrings.Get("web.home.dismiss.removedContinueWatching"), value => UndoMessage = value ?? "");
            ShowUndoBanner = true;
            _ = AutoHideUndoBannerAsync();
        });
    }

    public void Receive(HomeDismissalUndone message)
    {
        _ = RunOnUiThreadAsync(() =>
        {
            if (!_homeApi.IsCurrentContext(message.Context) || _loadedContext != message.Context) return;
            if (_lastDismissedSurface == message.Surface && _lastDismissedItemId == message.ItemId
                && _dismissContext == message.Context)
            {
                // This surface still offers the same Undo: finish it as its own Undo does.
                RestoreSuccessfulUndo();
                ShowUndoBanner = false;
                ClearDismissState();
            }
            else
            {
                // Responses read before the Undo describe the dismissed state.
                _sectionLoadCts?.Cancel();
                _sectionLoadCts?.Dispose();
                _sectionLoadCts = new CancellationTokenSource();
                ++_sectionLoadGeneration;
                _progressRemovals.Remove(message.ItemId);
            }
            QueueRealtimeRefresh("home_dismissal_undo", message.Context);
        });
    }

    public void Receive(PlaybackProgressUpdated message)
    {
        var owner = message.Identity ?? _homeApi.CaptureIdentityContext();
        if (!_homeApi.IsCurrentIdentityContext(owner)) return;
        _ = RunOnUiThreadAsync(() =>
        {
            if (!_homeApi.IsCurrentIdentityContext(owner) || _loadedIdentityContext != owner) return;
            // Apply the position/removal optimistically, then fetch the server's
            // authoritative rows so Next Up can advance to the following episode.
            var progressSections = message.RefreshServerProgress
                ? Enumerable.Empty<HomeSectionWithItems>()
                : FeaturedSections.Concat(Sections).Concat(_rawSections.Values);
            foreach (var section in progressSections)
            {
                if (section.SectionType is not ("continue_watching" or "next_up")) continue;
                for (int i = 0; i < section.Items.Count; i++)
                {
                    var item = section.Items[i];
                    if (item.ContentId != message.ContentId) continue;

                    if (message.Completed)
                    {
                        HomeRowWindow.RemoveAt(section, i);
                    }
                    else
                    {
                        item.PositionSeconds = message.PositionSeconds;
                        if (message.DurationSeconds > 0)
                            item.DurationSeconds = message.DurationSeconds;
                        item.ProgressUpdatedAt = message.UpdatedAt.ToString("o");
                    }
                    break;
                }
            }

            BumpRenderRevision();
            var settlement = WaitForProgressWriteAsync(message.Persisted);
            var rows = message.Completed || message.CanCompleteMultipartItem ? RefreshRows.All : RefreshRows.Progress;
            if (_pendingProgressSave is { } pending && pending.Owner == owner)
            {
                if (!ReferenceEquals(_coveredProgressSave, pending)) rows |= pending.Rows;
                if (!pending.Settlement.IsCompleted) settlement = Task.WhenAll(pending.Settlement, settlement);
            }
            var save = _pendingProgressSave = new PendingProgressSave(owner, settlement, rows);
            _ = RefreshAfterProgressSaveAsync(save);
        });
    }

    private static async Task WaitForProgressWriteAsync(Task persisted)
    {
        try { await persisted.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch { /* The write owner reports failures. Reconcile after settlement or timeout. */ }
    }

    private async Task RefreshAfterProgressSaveAsync(PendingProgressSave save)
    {
        await save.Settlement.ConfigureAwait(false);
        var owner = save.Owner;

        await RunOnUiThreadAsync(() =>
        {
            if (!_homeApi.IsCurrentIdentityContext(owner) || _loadedIdentityContext != owner) return;
            // A queued progress pass takes on the settled save's row scope.
            if (!ReferenceEquals(_pendingProgressSave, save) ||
                ReferenceEquals(_coveredProgressSave, save) ||
                (_realtimeRefreshRequested & RefreshRows.Progress) != 0) return;
            var context = _homeApi.CaptureContext();
            lock (_realtimeRefreshSync)
            {
                if (_pendingRealtimeRefresh is { } pending && pending.Context == context
                    && (pending.Rows & RefreshRows.Progress) != 0) return;
            }
            QueueRealtimeRefresh(save.Rows == RefreshRows.All ? "playback_completed" : "playback_progress", context, save.Rows);
        }).ConfigureAwait(false);
    }

    private void RemoveFromProgressRows(string contentId, string? seriesId)
    {
        // Keep the server's whole-show predicate, including members absent
        // from the first20 cards, for reads already in flight at dismissal.
        _progressRemovals[contentId] = (++_progressRemovalRevision, seriesId);
        var removedAny = false;
        foreach (var section in FeaturedSections.Concat(Sections).Concat(_rawSections.Values))
        {
            if (section.SectionType is not ("continue_watching" or "next_up")) continue;
            for (int i = section.Items.Count - 1; i >= 0; i--)
            {
                var item = section.Items[i];
                if (item.ContentId == contentId
                    || (seriesId != null && (item.SeriesId == seriesId || item.ContentId == seriesId)))
                {
                    HomeRowWindow.RemoveAt(section, i);
                    removedAny = true;
                }
            }
        }
        if (removedAny)
            BumpRenderRevision();
    }

    public ObservableCollection<HomeSectionWithItems> FeaturedSections { get; } = [];
    public ObservableCollection<HomeSectionWithItems> Sections { get; } = [];

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _errorMessage;

    // Scoped to the synchronous restore so row listeners can capture its attribution.
    [field: ThreadStatic]
    internal static string? CurrentUndoRestoreOperation { get; private set; }

    // Dismissal undo state
    [ObservableProperty]
    private bool _showUndoBanner;

    [ObservableProperty]
    private string _undoMessage = "";

    private string? _lastDismissedSurface;
    private HomeDismissalSnapshot? _dismissSnapshot;
    private ApiRequestContext? _dismissContext;
    private long _undoGeneration;
    private string? _lastDismissedItemId;
    private MediaItem? _lastDismissedItem;
    private HomeSectionWithItems? _lastDismissedSection;
    private int _lastDismissedIndex;
    private bool _lastDismissedWasInitial;

    private DateTime _lastLoadedAt = DateTime.MinValue;
    private TaskCompletionSource? _layoutLoad;
    private bool _localizedReloadPending;
    private bool _hasLoadedLayout;
    private CancellationTokenSource? _sectionLoadCts;
    // Cancelled when Home is left, so a layout read still in flight stops with it.
    private CancellationTokenSource _navigationCts = new();
    private int _sectionLoadGeneration;
    private (int Generation, Task Completion)? _layoutSectionBatch;
    private string? _loadedProfileId;
    private ApiRequestContext? _loadedContext;
    // _loadedContext with reconnect catch-ups taken out (HomeApi.CaptureContextAndOwner).
    private ApiRequestContext? _loadedOwner;
    private ApiIdentityContext? _loadedIdentityContext;
    private sealed record PendingProgressSave(ApiIdentityContext Owner, Task Settlement, RefreshRows Rows);
    private PendingProgressSave? _pendingProgressSave;
    private PendingProgressSave? _coveredProgressSave;

    private sealed class PendingRealtimeRefresh(CancellationTokenSource cancellation, ApiRequestContext? context,
        DateTimeOffset due, bool fixedDeadline)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public ApiRequestContext? Context { get; } = context;
        public DateTimeOffset Due { get; } = due;
        public bool FixedDeadline { get; set; } = fixedDeadline;
        public RefreshRows Rows { get; set; }
        public string? BurstReason;
        public string? ItemReason;
    }

    private readonly object _realtimeRefreshSync = new();
    private PendingRealtimeRefresh? _pendingRealtimeRefresh;
    private bool _realtimeRefreshInProgress;
    [Flags]
    private enum RefreshRows { None = 0, Progress = 1, Favorites = 2, Watchlist = 4, Ratings = 8, All = 15 }
    private RefreshRows _realtimeRefreshRequested;
    private bool _realtimeVisible = true;
    private bool _realtimeDirty;
    private bool _realtimeFocused = true;
    private bool _catalogDirty;
    private bool _isActive;
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RealtimeRefreshDebounce = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan CompletionRetryCooldown = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CatalogBurstRefreshCooldown = TimeSpan.FromSeconds(30);
    private readonly HomeRealtimeRefreshGate _realtimeRefreshGate = new(
        RealtimeRefreshDebounce,
        CatalogBurstRefreshCooldown);

    // F12: maximum number of concurrent per-section fetches. Matches the
    // webui `MAX_CONCURRENT_SECTION_REQUESTS = 5` limit so we don't overwhelm
    // the server with 15+ parallel section requests.
    private const int MaxConcurrentSectionRequests = 5;

    [ObservableProperty]
    private bool _hasConfiguredSections;

    [ObservableProperty]
    private int _renderRevision;

    private void BumpRenderRevision() => RenderRevision++;
    public ApiRequestContext? SurfaceContext => _loadedContext;
    /// <summary>The profile this surface was loaded for.</summary>
    internal string? LoadedProfileId => _loadedProfileId;
    /// <summary>True once the layout of this surface arrived.</summary>
    internal bool HasLoadedLayout => _hasLoadedLayout;
    /// <summary>Changes only when the mounted owner's data is actually retired.</summary>
    public long SurfaceGeneration { get; private set; }

    /// <summary>
    /// Tracks whether the cached Home surface is the current navigation target.
    /// Realtime events still invalidate inactive data, but only a visible Home
    /// page performs network work immediately.
    /// </summary>
    public void SetActive(bool active)
    {
        CancellationTokenSource? pending = null;
        lock (_realtimeRefreshSync)
        {
            _isActive = active;
            if (!active)
            {
                pending = _pendingRealtimeRefresh?.Cancellation;
                _pendingRealtimeRefresh = null;
                _realtimeDirty = false;
                _catalogDirty = false;
                _realtimeRefreshRequested = RefreshRows.None;
            }
        }
        pending?.Cancel();
        pending?.Dispose();

        if (active)
        {
            // Back or the Home button: give rows that were cut off their own live scope.
            if (_sectionLoadCts is { IsCancellationRequested: true }) RenewSectionLoadScope();
            return;
        }

        // Leaving Home. Rows already loaded stay mounted for Back; reads that
        // have not started never start, and reads in flight are cancelled.
        // Whatever did not finish stays unfinished and resumes on return.
        _navigationCts.Cancel();
        _sectionLoadCts?.Cancel();
        ++_sectionLoadGeneration;
        // A refresh cut off here has patched only some rows: reload on return.
        if (_realtimeRefreshInProgress) InvalidateCache();
    }

    private void RenewSectionLoadScope()
    {
        _sectionLoadCts?.Cancel();
        _sectionLoadCts?.Dispose();
        _sectionLoadCts = new CancellationTokenSource();
        ++_sectionLoadGeneration;
    }

    public void SetRealtimeVisibility(bool visible)
    {
        CancellationTokenSource? pending = null;
        bool refresh;
        lock (_realtimeRefreshSync)
        {
            if (_realtimeVisible == visible) return;
            _realtimeVisible = visible;
            refresh = visible && _realtimeDirty && _isActive;
            if (visible)
            {
                _realtimeDirty = false;
                if (refresh) _catalogDirty = false;
            }
            else if (_pendingRealtimeRefresh is { } queued)
            {
                _realtimeDirty = true;
                pending = queued.Cancellation;
                _pendingRealtimeRefresh = null;
            }
        }
        pending?.Cancel();
        pending?.Dispose();
        if (refresh) QueueRealtimeRefresh("home_visible");
    }

    public void SetRealtimeFocus(bool focused)
    {
        bool refresh;
        lock (_realtimeRefreshSync)
        {
            _realtimeFocused = focused;
            refresh = focused && _realtimeVisible && _isActive && _catalogDirty;
            if (refresh) _catalogDirty = false;
        }
        if (refresh) QueueRealtimeRefresh("catalog:home_focus");
    }

    public void QueueUserStateRefresh(string eventName, string? change) =>
        QueueRealtimeRefresh($"user_state:{eventName}", null, change switch
        {
            "progress" => RefreshRows.Progress,
            "watched" => RefreshRows.All, // Any recipe can hide watched titles.
            "favorite" => RefreshRows.Favorites,
            "watchlist" => RefreshRows.Watchlist,
            "rating" => RefreshRows.Ratings,
            _ => RefreshRows.All,
        });

    public void QueueRealtimeRefresh(string reason, ApiRequestContext? context = null) =>
        QueueRealtimeRefresh(reason, context, RefreshRows.All);

    private void QueueRealtimeRefresh(string reason, ApiRequestContext? context, RefreshRows rows)
    {
        InvalidateCache();
        CancellationTokenSource? previous;
        lock (_realtimeRefreshSync)
        {
            if (!_isActive) return;
            if (!_realtimeVisible)
            {
                _realtimeDirty = true;
                return;
            }

            context ??= _homeApi.CaptureContext();
            var now = DateTimeOffset.UtcNow;
            var delay = _realtimeRefreshGate.GetDelay(reason, now);
            var due = now + delay;
            var burstReason = HomeRealtimeRefreshGate.IsCatalogBurst(reason) ? reason : null;
            var itemReason = HomeRealtimeRefreshGate.IsCatalogItemChange(reason) ? reason : null;
            var fixedDeadline = burstReason != null || itemReason != null;
            if (fixedDeadline && !_realtimeFocused)
            {
                _catalogDirty = true;
                return;
            }
            var existing = _pendingRealtimeRefresh;
            previous = existing?.Cancellation;
            if (existing != null)
            {
                // Catalog events must not be pushed back, even during the initial debounce.
                // A pending refresh for a different explicit context cannot cover this event.
                if ((fixedDeadline || existing.FixedDeadline) && existing.Due <= due
                    && (!existing.Context.HasValue || existing.Context == context))
                {
                    existing.Rows |= rows;
                    existing.FixedDeadline = true;
                    existing.BurstReason ??= burstReason;
                    existing.ItemReason ??= itemReason;
                    return;
                }

                if (existing.Context == context)
                {
                    // The earlier timer serves both catalog windows; account for both when it fires.
                    rows |= existing.Rows;
                    fixedDeadline |= existing.FixedDeadline;
                    burstReason ??= existing.BurstReason;
                    itemReason ??= existing.ItemReason;
                }
            }

            var cts = new CancellationTokenSource();
            _pendingRealtimeRefresh = new PendingRealtimeRefresh(cts, context, due, fixedDeadline)
            {
                Rows = rows,
                BurstReason = burstReason,
                ItemReason = itemReason,
            };
            _ = QueueRealtimeRefreshAsync(reason, delay, cts, context);
        }
        previous?.Cancel();
        previous?.Dispose();
    }

    private async Task QueueRealtimeRefreshAsync(
        string reason,
        TimeSpan delay,
        CancellationTokenSource owner,
        ApiRequestContext? context)
    {
        try
        {
            await Task.Delay(delay, owner.Token).ConfigureAwait(false);
            await RunOnUiThreadAsync(() =>
            {
                if (context.HasValue && (!_homeApi.IsCurrentContext(context.Value) || _loadedContext != context)) return;
                RefreshRows rows;
                lock (_realtimeRefreshSync)
                {
                    if (_pendingRealtimeRefresh is not { } pending || !ReferenceEquals(pending.Cancellation, owner) || !_isActive)
                        return;
                    _pendingRealtimeRefresh = null;
                    rows = pending.Rows;
                    owner.Dispose();
                    if (pending.FixedDeadline && !_realtimeFocused)
                    {
                        _catalogDirty = true;
                        return;
                    }
                    var now = DateTimeOffset.UtcNow;
                    if (pending.BurstReason is { } burstReason) _realtimeRefreshGate.MarkRefreshed(burstReason, now);
                    if (pending.ItemReason is { } itemReason) _realtimeRefreshGate.MarkRefreshed(itemReason, now);
                }
                _ = RefreshMountedSectionsAsync(reason, rows);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested)
        {
            // A newer event superseded this debounce window or Home went inactive.
        }
        finally
        {
            lock (_realtimeRefreshSync)
            {
                if (ReferenceEquals(_pendingRealtimeRefresh?.Cancellation, owner))
                {
                    _pendingRealtimeRefresh = null;
                    owner.Dispose();
                }
            }
        }
    }

    private async Task RefreshMountedSectionsAsync(string reason, RefreshRows rows)
    {
        _realtimeRefreshRequested |= rows;
        if (_realtimeRefreshInProgress) return;

        _realtimeRefreshInProgress = true;
        try
        {
            while (_realtimeRefreshRequested != RefreshRows.None && _isActive)
            {
                lock (_realtimeRefreshSync)
                {
                    if (!_realtimeVisible)
                    {
                        _realtimeDirty = true;
                        _realtimeRefreshRequested = RefreshRows.None;
                        return;
                    }
                }
                // Replacing an unfinished layout batch must cover all its rows,
                // including cached slots already marked LoadCompleted.
                var refreshRows = _realtimeRefreshRequested;
                if ((_layoutSectionBatch is { } batch && batch.Generation == _sectionLoadGeneration && !batch.Completion.IsCompleted)
                    || FeaturedSections.Concat(Sections).Any(section => !section.LoadCompleted))
                    refreshRows = RefreshRows.All;

                // A dirty Home can resume before the local stop write settles.
                // Fold its scope into this pass rather than schedule a second one.
                if ((refreshRows & RefreshRows.Progress) != 0 &&
                    _pendingProgressSave is { } pending && pending.Owner == _loadedIdentityContext &&
                    !ReferenceEquals(_coveredProgressSave, pending))
                {
                    if (!pending.Settlement.IsCompleted)
                    {
                        _realtimeRefreshRequested |= pending.Rows;
                        await pending.Settlement;
                        continue;
                    }
                    refreshRows |= pending.Rows;
                    _coveredProgressSave = pending;
                }
                _realtimeRefreshRequested = RefreshRows.None;

                // Preserve the mounted visual tree and patch the affected rows from the
                // authoritative section endpoints. If the first layout has not
                // loaded yet, fall back to the ordinary initial-load path.
                if (!_hasLoadedLayout || FeaturedSections.Count + Sections.Count == 0
                    || !_loadedContext.HasValue || !_homeApi.IsCurrentContext(_loadedContext.Value))
                {
                    await LoadAsync();
                    continue;
                }

                _sectionLoadCts?.Cancel();
                _sectionLoadCts?.Dispose();
                _sectionLoadCts = new CancellationTokenSource();
                var generation = ++_sectionLoadGeneration;
                LocalLog.AppendLine("home_refresh.txt", $"realtime | reason={reason} | generation={generation}");
                await FetchSectionItemsInBatchesAsync(generation, _sectionLoadCts.Token, waitForStillSurface: true, refreshRows: refreshRows);
                if (refreshRows == RefreshRows.All && generation == _sectionLoadGeneration)
                    _lastLoadedAt = DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            LocalLog.AppendLine("home_error.txt", $"realtime_refresh | reason={reason} | {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _realtimeRefreshInProgress = false;
        }
    }

    public async Task CatchUpAfterReconnectAsync(ApiRequestContext context)
    {
        if (!_homeApi.IsCurrentContext(context)) return;
        AdoptReconnectContext(context);
        await LoadAsync();
    }

    /// <summary>
    /// Moves retained same-owner content to a reconnect's request context without
    /// fetching, so later refreshes patch rows instead of resetting the surface.
    /// </summary>
    public void AdoptReconnectContext(ApiRequestContext context)
    {
        var (current, owner) = _homeApi.CaptureContextAndOwner();
        if (current != context) return;
        // Only transport recovery for the same owner may keep mounted content.
        // Explicit permission changes still use the ordinary route retirement.
        if (_loadedIdentityContext is { } identity && _homeApi.IsCurrentIdentityContext(identity))
        {
            _sectionLoadCts?.Cancel();
            _sectionLoadCts?.Dispose();
            _sectionLoadCts = new CancellationTokenSource();
            ++_sectionLoadGeneration;
            _loadedContext = context;
            _loadedOwner = owner;
            InvalidateCache();
            LocalLog.AppendLine("home_refresh.txt", $"transport_catchup | readGeneration={context.RequestContextGeneration} | retainedRows={Sections.Count}");
        }
    }

    [RelayCommand]
    private async Task LoadAsync()
    {
        if (_layoutLoad != null) return;

        var profileId = _authService.SelectedProfileId;
        var (context, owner) = _homeApi.CaptureContextAndOwner();
        // A reconnect catch-up while another page was open moved only the read generation: same owner,
        // same access. Keep the mounted rows and refresh them in place below, as the WebUI keeps cached
        // rows while it refetches. Any other change still retires the surface.
        if (_loadedContext is { } loaded && loaded != context && _loadedOwner == owner &&
            string.Equals(_loadedProfileId, profileId, StringComparison.Ordinal))
            AdoptReconnectContext(context);
        if (_loadedContext != context || !string.Equals(_loadedProfileId, profileId, StringComparison.Ordinal))
        {
            SurfaceGeneration++;
            _sectionLoadCts?.Cancel();
            ++_sectionLoadGeneration;
            FeaturedSections.Clear();
            Sections.Clear();
            _rawSections.Clear();
            _completionWantedSections.Clear();
            _completionRetryAfter.Clear();
            _progressRemovals.Clear();
            _layoutOrder = [];
            _avoidDuplicateTypes.Clear();
            _recentProgressArtwork.Clear();
            ClearDismissState();
            ShowUndoBanner = false;
            HasConfiguredSections = false;
            _hasLoadedLayout = false;
            _lastLoadedAt = DateTime.MinValue;
            _loadedProfileId = profileId;
            _loadedContext = context;
            _loadedOwner = owner;
            _loadedIdentityContext = _homeApi.CaptureIdentityContext();
        }

        // Skip API call if data was loaded recently and we already have content
        if (_hasLoadedLayout
            && DateTime.UtcNow - _lastLoadedAt < CacheDuration)
        {
            ResumeUnfinishedSections();
            return;
        }

        // A scope retired by an earlier departure is renewed here: only a load that
        // starts while Home is the page can be cut off by the next departure.
        if (_navigationCts.IsCancellationRequested) _navigationCts = new CancellationTokenSource();
        var navigation = _navigationCts.Token;
        var load = _layoutLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hadContent = FeaturedSections.Count + Sections.Count > 0;
        IsLoading = !hadContent;
        SetLocalizedMessage(nameof(ErrorMessage), () => null, value => ErrorMessage = value);

        try
        {
            // F12: phase 1 — fetch layout (metadata only, no items). Renders
            // the section skeleton immediately so the user sees structure
            // while items fetch in the background.
            var layout = await _homeApi.GetLayoutAsync(navigation);
            if (!_homeApi.IsCurrentContext(context)) return;

            using var stall = MeasureResponseApplication();
            _layoutOrder = layout.Sections;
            var activeIds = layout.Sections.Select(section => section.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var staleId in _rawSections.Keys.Where(id => !activeIds.Contains(id)).ToList())
                _rawSections.Remove(staleId);
            _completionWantedSections.RemoveWhere(id => !activeIds.Contains(id));
            foreach (var staleId in _completionRetryAfter.Keys.Where(id => !activeIds.Contains(id)).ToList())
                _completionRetryAfter.Remove(staleId);

            var previous = FeaturedSections
                .Concat(Sections)
                .ToDictionary(section => section.Id, StringComparer.Ordinal);
            var nextFeatured = new List<HomeSectionWithItems>();
            var nextRows = new List<HomeSectionWithItems>();

            // Preserve populated slots when the recipe is unchanged. The
            // current WebUI keeps cached rows mounted while refreshing; doing
            // the same avoids a full blank/skeleton flash on every stale
            // refresh or playback-state invalidation.
            // A row of collections has no title to show as the hero (WebUI homeSectionState): it stays a normal row.
            var heroSectionId = layout.Sections.FirstOrDefault(section => section.Featured && section.SectionType != "collection_posters")?.Id;
            foreach (var meta in layout.Sections)
            {
                HomeSectionWithItems slot;
                if (previous.TryGetValue(meta.Id, out var cached)
                    && MetadataMatches(cached, meta)
                    && !cached.LoadFailed)
                {
                    slot = cached;
                }
                else
                {
                    slot = CreateLayoutSlot(meta, cached);
                }

                // Match WebUI homeSectionState: the first featured section is
                // the hero slot; every other layout section, including any
                // additional featured section, remains visible as a normal row.
                if (string.Equals(meta.Id, heroSectionId, StringComparison.Ordinal))
                    nextFeatured.Add(slot);
                else
                    nextRows.Add(slot);
            }

            var featuredChanged = ReconcileCollection(FeaturedSections, nextFeatured);
            var rowsChanged = ReconcileCollection(Sections, nextRows);
            if (featuredChanged || rowsChanged)
                BumpRenderRevision();
            HasConfiguredSections = layout.Sections.Count > 0;
            _hasLoadedLayout = true;

            _lastLoadedAt = DateTime.UtcNow;
            IsLoading = false;  // Skeleton is showing; background fetch fills it in.

            // F12: phase 2 — fetch each section's items with a concurrency
            // cap so slow sections don't block fast ones. Each section is a
            // fire-and-forget task that patches its placeholder when done.
            _sectionLoadCts?.Cancel();
            _sectionLoadCts?.Dispose();
            _sectionLoadCts = new CancellationTokenSource();
            var generation = ++_sectionLoadGeneration;
            // Home was left while its layout was arriving: keep the skeleton, start no rows.
            if (navigation.IsCancellationRequested) _sectionLoadCts.Cancel();
            ApplySectionProjection();
            if (!_sectionLoadCts.IsCancellationRequested)
                _layoutSectionBatch = (generation, FetchSectionItemsInBatchesAsync(generation, _sectionLoadCts.Token));
        }
        catch (Exception) when (navigation.IsCancellationRequested)
        {
            // Home was left during the layout read. Nothing was applied and no
            // error is shown; the next visit loads the layout again.
            IsLoading = false;
        }
        catch (Exception ex)
        {
            if (!_homeApi.IsCurrentContext(context)) return;
            if (!hadContent)
                SetLocalizedMessage(nameof(ErrorMessage), () => SiloPlayer.Core.Localization.AppStrings.Get("web.home.page.loadFailedTitle", fallback: "Unable to load the homepage"), value => ErrorMessage = value);
            else
                LocalLog.AppendLine("home_error.txt", $"layout_refresh | {ex.GetType().Name}: {ex.Message}");
            IsLoading = false;
        }
        finally
        {
            _layoutLoad = null;
            load.TrySetResult();
            if (_localizedReloadPending)
            {
                _localizedReloadPending = false;
                if (_isActive) _ = LoadAsync();
            }
            // Home was left and re-entered before this load unwound: the new visit returned at
            // _layoutLoad, so finish it here (a layout that arrived late resumes its rows).
            if (navigation.IsCancellationRequested && _isActive) _ = LoadAsync();
            if (!_homeApi.IsCurrentContext(context))
            {
                IsLoading = false;
                // A cached page can remain mounted while its profile/server
                // changes. Finish the new owner even when its first load was
                // coalesced behind this retired request.
                if (_isActive) _ = LoadAsync();
            }
        }
    }

    private static readonly TimeSpan SurfaceQuietTime = TimeSpan.FromMilliseconds(150);
    private readonly object _surfaceMotionGate = new();
    private long _lastSurfaceMotion;
    private TaskCompletionSource? _surfaceStill;
    private Timer? _surfaceStillTimer;
    private int _surfaceWaiters;

    /// <summary>Rearms the quiet deadline while Home is scrolling.</summary>
    public void NoteSurfaceMotion()
    {
        lock (_surfaceMotionGate)
        {
            _lastSurfaceMotion = System.Diagnostics.Stopwatch.GetTimestamp();
            _surfaceStillTimer?.Change(SurfaceQuietTime, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task WaitForStillSurfaceAsync(CancellationToken ct)
    {
        Task still;
        lock (_surfaceMotionGate)
        {
            var remaining = SurfaceQuietTime - System.Diagnostics.Stopwatch.GetElapsedTime(_lastSurfaceMotion);
            if (_lastSurfaceMotion == 0 || remaining <= TimeSpan.Zero) return;
            if (_surfaceStill == null)
            {
                _surfaceStill = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _surfaceStillTimer = new Timer(_ => SignalStillSurface(), null, remaining, Timeout.InfiniteTimeSpan);
            }
            still = _surfaceStill.Task;
            _surfaceWaiters++;
        }

        try { await still.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
        catch (TimeoutException) { /* Continuous scrolling must not hold results indefinitely. */ }
        finally
        {
            lock (_surfaceMotionGate)
            {
                if (--_surfaceWaiters == 0)
                {
                    _surfaceStillTimer?.Dispose();
                    _surfaceStillTimer = null;
                    _surfaceStill = null;
                }
            }
        }
    }

    private void SignalStillSurface()
    {
        lock (_surfaceMotionGate)
        {
            var remaining = SurfaceQuietTime - System.Diagnostics.Stopwatch.GetElapsedTime(_lastSurfaceMotion);
            if (remaining > TimeSpan.Zero)
            {
                _surfaceStillTimer?.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }
            _surfaceStillTimer?.Dispose();
            _surfaceStillTimer = null;
            _surfaceStill?.TrySetResult();
            _surfaceStill = null;
        }
    }

    private static RefreshRows RowsAffectedBy(string type) => type switch
    {
        "continue_watching" or "next_up" or "next_in_series" or "history" or "watch_history" or "profile_activity_feed" => RefreshRows.Progress,
        // These recipes still serve cards with playback state.
        "favorites" or "forgotten_favorites" => RefreshRows.Favorites | RefreshRows.Progress,
        "watchlist" => RefreshRows.Watchlist | RefreshRows.Progress,
        "ratings" or "my_ratings" => RefreshRows.Ratings | RefreshRows.Progress,
        // General recipes can show personalized cards or use user state to select them.
        _ => RefreshRows.All,
    };

    private static UiStallLog.Operation MeasureResponseApplication() =>
        UiStallLog.Shared.Measure("page-load-apply", new(nameof(Views.HomePage)));

    /// <summary>
    /// Back to a Home that was left while rows were still loading: read only the
    /// rows that never finished. Rows that finished stay as they are.
    /// </summary>
    private void ResumeUnfinishedSections()
    {
        if (!_isActive || _realtimeRefreshInProgress) return;
        if (!_loadedContext.HasValue || !_homeApi.IsCurrentContext(_loadedContext.Value)) return;
        if (_layoutSectionBatch is { } batch && batch.Generation == _sectionLoadGeneration && !batch.Completion.IsCompleted) return;
        // Finished rows that still owe a whole-row completion resume it too.
        if (_completionWantedSections.Count == 0 && !FeaturedSections.Concat(Sections).Any(section => !section.LoadCompleted)) return;
        if (_sectionLoadCts is null or { IsCancellationRequested: true }) RenewSectionLoadScope();
        var generation = _sectionLoadGeneration;
        LocalLog.AppendLine("home_refresh.txt", $"resume | generation={generation}");
        _layoutSectionBatch = (generation, FetchSectionItemsInBatchesAsync(generation, _sectionLoadCts!.Token, onlyUnfinished: true));
    }

    private async Task FetchSectionItemsInBatchesAsync(int generation, CancellationToken ct, bool waitForStillSurface = false,
        RefreshRows refreshRows = RefreshRows.All, bool onlyUnfinished = false)
    {
        _ = LoadRecipeTypesAsync(generation, ct);
        // Gather all placeholder sections in display order (featured first).
        var targets = FeaturedSections.Concat(Sections).Where(section =>
            (refreshRows == RefreshRows.All || (refreshRows & RowsAffectedBy(section.SectionType)) != 0)
            && (!onlyUnfinished || !section.LoadCompleted)).ToList();
        if (_loadedContext is not { } owner) return;
        var language = _homeApi.LanguageGeneration;
        var removalRevision = _progressRemovalRevision;
        // Capture cache state on the UI thread before semaphore continuations
        // resume on worker threads. The cache itself belongs to this thread.
        var reads = targets.ToDictionary(section => section.Id, section => (
            Whole: ShouldReadWhole(section),
            ConfiguredLimit: WholeItemLimit(section.Id),
            ExpandedLimit: ExpandedItemLimit(section.Id),
            Hero: IsHero(section.Id),
            Shown: _rawSections.TryGetValue(section.Id, out var cached) ? HomeSectionDedupe.Snapshot(cached) : null));

        // This generation retired earlier completions. Refetched rows re-arm
        // demand when their results apply; skipped rows have no such result.
        // Rows skipped as finished may still owe a completion that leaving cancelled.
        if (refreshRows != RefreshRows.All || onlyUnfinished)
            foreach (var id in _completionWantedSections.Where(id => !reads.ContainsKey(id)).ToArray())
                _ = CompleteSectionAsync(id, userDemand: false);
        if (targets.Count == 0) return;

        var pending = new List<(HomeSectionWithItems Completed, HomeSectionWithItems? Shown, bool Whole)>();
        Task? pendingProjection = null;

        async Task ApplyPendingAsync()
        {
            await RunOnUiThreadAsync(() =>
            {
                pendingProjection = null;
                var ready = pending.ToArray();
                pending.Clear();
                if (!_homeApi.IsCurrentReadContext(owner, language)) return;

                using var stall = MeasureResponseApplication();
                var wholeReads = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (completed, shown, whole) in ready)
                {
                    if (!IsCurrentSectionLoad(generation, ct, completed.Id)) continue;
                    ApplySectionReadResult(completed, shown, whole, removalRevision, deferProjection: true);
                    if (whole) wholeReads.Add(completed.Id);
                }
                if (ready.Length > 0 && generation == _sectionLoadGeneration && !ct.IsCancellationRequested)
                    ApplySectionProjectionCore(null, wholeReads);
            }, defer: true).ConfigureAwait(false);
        }

        using var gate = new SemaphoreSlim(MaxConcurrentSectionRequests);
        var tasks = targets.Select(async section =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            var reading = true;
            try
            {
                var sectionId = section.Id;
                var isCurrent = false;
                await RunOnUiThreadAsync(() => isCurrent = IsCurrentSectionLoad(generation, ct, sectionId)
                    && _homeApi.IsCurrentReadContext(owner, language)).ConfigureAwait(false);
                if (!isCurrent) return;
                var read = reads[sectionId];
                // Reuse completion's uncapped read for every expanded row,
                // including rows that have since been promoted to the hero.
                var resp = await (read.ExpandedLimit is { } limit
                    ? _homeApi.GetWholeSectionItemsAsync(owner, language, sectionId, limit, ct, read.Hero)
                    : read.Whole ? _homeApi.GetSectionItemsAsync(owner, language, sectionId, ct, read.Hero)
                    : _homeApi.GetInitialSectionItemsAsync(owner, language, sectionId, read.ConfiguredLimit, ct)).ConfigureAwait(false);
                // Limit network concurrency independently of dispatcher work.
                // Keep backpressure on live refreshes during an active scroll.
                if (!waitForStillSurface)
                {
                    reading = false;
                    gate.Release();
                }
                ct.ThrowIfCancellationRequested();
                if (waitForStillSurface) await WaitForStillSurfaceAsync(ct).ConfigureAwait(false);
                Task? projection = null;
                await RunOnUiThreadAsync(() =>
                {
                    if (!IsCurrentSectionLoad(generation, ct, sectionId)) return;
                    // Keep the mounted row when the server returns JSON null.
                    var completed = resp?.Section ?? CloneSection(section, loadFailed: false);
                    pending.Add((completed, read.Shown, read.Whole));
                    projection = pendingProjection ??= ApplyPendingAsync();
                    if (projection.IsCompleted) pendingProjection = null;
                }).ConfigureAwait(false);
                if (projection != null) await projection.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // A newer layout generation owns the surface now.
            }
            catch (Exception ex)
            {
                LogSectionFetchFailure(section.Id, ex);
                try
                {
                    await RunOnUiThreadAsync(() =>
                    {
                        if (!IsCurrentSectionLoad(generation, ct, section.Id)) return;
                        var mounted = FindMountedSection(section.Id);
                        if (mounted is not { LoadCompleted: true })
                        {
                            using var stall = MeasureResponseApplication();
                            ReplaceInBoundCollection(CloneSection(section, loadFailed: true, loadCompleted: true));
                        }
                    }).ConfigureAwait(false);
                }
                catch (Exception uiEx)
                {
                    LogSectionFetchFailure(section.Id, uiEx);
                }
            }
            finally { if (reading) gate.Release(); }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Expected when a newer layout refresh supersedes this batch.
        }
    }

    public async Task RetrySectionAsync(string sectionId)
    {
        var current = FeaturedSections.Concat(Sections).FirstOrDefault(s => s.Id == sectionId);
        if (current == null) return;

        var retryGeneration = _sectionLoadGeneration;
        var retryProfileId = _loadedProfileId;
        var retryToken = _sectionLoadCts?.Token ?? CancellationToken.None;
        if (_loadedContext is not { } owner) return;
        var language = _homeApi.LanguageGeneration;
        var removalRevision = _progressRemovalRevision;
        var whole = ShouldReadWhole(current);
        var configuredLimit = WholeItemLimit(sectionId);
        var expandedLimit = ExpandedItemLimit(sectionId);
        var hero = IsHero(sectionId);
        var shown = _rawSections.TryGetValue(sectionId, out var retryRaw) ? HomeSectionDedupe.Snapshot(retryRaw) : null;
        ReplaceInBoundCollection(CloneSection(current, loadFailed: false, loadCompleted: false));
        try
        {
            var response = await (expandedLimit is { } limit
                ? _homeApi.GetWholeSectionItemsAsync(owner, language, sectionId, limit, retryToken, hero)
                : whole ? _homeApi.GetSectionItemsAsync(owner, language, sectionId, retryToken, hero)
                : _homeApi.GetInitialSectionItemsAsync(owner, language, sectionId, configuredLimit, retryToken));
            if (!IsCurrentSectionRetry(retryGeneration, retryToken, retryProfileId, sectionId))
                return;

            using var stall = MeasureResponseApplication();
            var completed = response?.Section ?? CloneSection(current, loadFailed: false);
            ApplySectionReadResult(completed, shown, whole, removalRevision);
        }
        catch (Exception ex)
        {
            if (!IsCurrentSectionRetry(retryGeneration, retryToken, retryProfileId, sectionId))
                return;

            LogSectionFetchFailure(sectionId, ex);
            ReplaceInBoundCollection(CloneSection(current, loadFailed: true, loadCompleted: true));
        }
    }

    // The hero is always read whole, so only those reads ask for hero-sized backdrops.
    private bool IsHero(string sectionId) => FeaturedSections.Any(section => section.Id == sectionId);

    private bool ShouldReadWhole(HomeSectionWithItems section)
        => _layoutOrder.FirstOrDefault(entry => entry.Id == section.Id)?.Featured == true
            || (_rawSections.TryGetValue(section.Id, out var cached) && HomeRowWindow.IsExpanded(cached));

    private int? ExpandedItemLimit(string sectionId)
        => _rawSections.TryGetValue(sectionId, out var cached) && HomeRowWindow.IsExpanded(cached)
            ? WholeItemLimit(sectionId) : null;

    // Pass the layout's display budget, never the bounded response's echo.
    // HomeApi keeps completion uncapped independently of this value.
    private int WholeItemLimit(string sectionId)
        => _layoutOrder.FirstOrDefault(entry => entry.Id == sectionId)?.ItemLimit ?? 0;

    private void ApplySectionReadResult(HomeSectionWithItems completed, HomeSectionWithItems? shown, bool whole, long removalRevision, bool deferProjection = false)
    {
        completed.LoadFailed = false;
        completed.LoadCompleted = true;
        completed.Items ??= new ObservableCollection<MediaItem>();
        if (!PrepareReadResult(completed, shown, whole)) return;
        FilterProgressRemovals(completed, removalRevision);
        // Refresh membership, order and card data belong to the server. The
        // stable prefix merge is only for CompleteSectionAsync's first expansion.
        PreserveExpandedState(completed);
        ApplyRefreshedSection(completed, whole, deferProjection);
        // Demand survives a bounded read overtaking completion, but a whole
        // refresh already serviced it; do not chain an identical whole read.
        if (whole || completed.HasReadWhole || !completed.CanComplete)
        {
            _completionWantedSections.Remove(completed.Id);
            _completionRetryAfter.Remove(completed.Id);
        }
        else if (_completionWantedSections.Contains(completed.Id)) _ = CompleteSectionAsync(completed.Id, userDemand: false);
    }

    private void FilterProgressRemovals(HomeSectionWithItems incoming, long readRevision)
    {
        if (incoming.SectionType is not ("continue_watching" or "next_up")) return;
        for (var index = incoming.Items.Count - 1; index >= 0; index--)
        {
            var item = incoming.Items[index];
            if (_progressRemovals.Any(removal => removal.Value.Revision > readRevision &&
                (item.ContentId == removal.Key || (removal.Value.SeriesId is { } series && (item.SeriesId == series || item.ContentId == series)))))
                HomeRowWindow.RemoveAt(incoming, index);
        }
    }

    private bool PrepareReadResult(HomeSectionWithItems incoming, HomeSectionWithItems? shown, bool whole)
    {
        if (!_rawSections.TryGetValue(incoming.Id, out var current)) return true;
        // A whole-row completion can overtake a bounded refresh in the same
        // generation. Its expanded result must keep ownership of the cache.
        if (!whole && HomeRowWindow.IsExpanded(current)) return false;
        if (shown != null) HomeRowWindow.FilterRemoved(shown, current, incoming);
        return true;
    }

    private void PreserveExpandedState(HomeSectionWithItems incoming)
    {
        _rawSections.TryGetValue(incoming.Id, out var cached);
        if (cached?.ShownCount is { } shown)
        {
            // Retain the priority budget and completion order, not stale cards,
            // even while the layout promotes this expanded row to featured.
            incoming.ShownCount = Math.Min(shown, incoming.Items.Count);
            incoming.CompletedOrder = cached.CompletedOrder;
        }
    }

    /// <summary>Recover the rest of a partial row without shifting cards already shown.</summary>
    public Task CompleteSectionAsync(string sectionId) => CompleteSectionAsync(sectionId, userDemand: true);

    private async Task CompleteSectionAsync(string sectionId, bool userDemand)
    {
        var generation = _sectionLoadGeneration;
        var ct = _sectionLoadCts?.Token ?? CancellationToken.None;
        var key = (generation, sectionId);
        // CanComplete excludes successful uncapped reads for both automatic
        // and user demand, including later frames of the same scroll gesture.
        if (!IsCurrentSectionLoad(generation, ct, sectionId)
            || !_rawSections.TryGetValue(sectionId, out var raw) || !raw.CanComplete) return;
        // Only fresh user navigation can bypass a failed cycle's cooldown.
        // In particular, hidden-row projection must not rearm it on every refresh.
        if (!userDemand && _completionRetryAfter.TryGetValue(sectionId, out var retryAfter)
            && DateTimeOffset.UtcNow < retryAfter) return;
        _completionRetryAfter.Remove(sectionId);
        _completionWantedSections.Add(sectionId);
        if (!_completingSections.Add(key)) return;
        var owner = _loadedContext!.Value;
        var language = _homeApi.LanguageGeneration;
        var removalRevision = _progressRemovalRevision;
        var shown = HomeSectionDedupe.Snapshot(raw);
        var itemLimit = WholeItemLimit(sectionId);
        var exhausted = false;
        try
        {
            // Retry one transient failure/null response without requiring a
            // ViewChanged event at maximum offset. Bound retries so a broken
            // endpoint cannot create an automatic request loop.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var applied = false;
                try
                {
                    var response = await _homeApi.GetWholeSectionItemsAsync(owner, language, sectionId, itemLimit, ct).ConfigureAwait(false);
                    await RunOnUiThreadAsync(() =>
                    {
                        if (!IsCurrentSectionLoad(generation, ct, sectionId)
                            || !_homeApi.IsCurrentReadContext(owner, language)
                            || !_rawSections.TryGetValue(sectionId, out var current) || !current.CanComplete
                            || response.Section == null) return;
                        using var stall = MeasureResponseApplication();
                        response.Section.Items ??= new ObservableCollection<MediaItem>();
                        FilterProgressRemovals(response.Section, removalRevision);
                        var completed = HomeRowWindow.Complete(shown, response.Section, current, ++_rowCompletionOrder);
                        ApplyRefreshedSection(completed, whole: true);
                        _completionWantedSections.Remove(sectionId);
                        applied = true;
                    }).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || !_homeApi.IsCurrentReadContext(owner, language)) { throw; }
                catch (Exception ex) { LogSectionFetchFailure(sectionId, ex); }

                if (applied) return;
                if (attempt == 1)
                {
                    exhausted = true;
                    return;
                }
                await Task.Delay(RealtimeRefreshDebounce, ct).ConfigureAwait(false);
                var stillWanted = false;
                await RunOnUiThreadAsync(() => stillWanted = IsCurrentSectionLoad(generation, ct, sectionId)
                    && _homeApi.IsCurrentReadContext(owner, language)
                    && _completionWantedSections.Contains(sectionId)).ConfigureAwait(false);
                if (!stillWanted) return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !_homeApi.IsCurrentReadContext(owner, language)) { }
        catch (Exception ex)
        {
            LogSectionFetchFailure(sectionId, ex);
        }
        finally
        {
            await RunOnUiThreadAsync(() =>
            {
                if (exhausted && IsCurrentSectionLoad(generation, ct, sectionId)
                    && _homeApi.IsCurrentReadContext(owner, language))
                {
                    _completionWantedSections.Remove(sectionId);
                    _completionRetryAfter[sectionId] = DateTimeOffset.UtcNow + CompletionRetryCooldown;
                }
                _completingSections.Remove(key);
            }).ConfigureAwait(false);
        }
    }

    private static HomeSectionWithItems CloneSection(
        HomeSectionWithItems source,
        bool loadFailed,
        bool? loadCompleted = null) => new()
    {
        Id = source.Id,
        SectionType = source.SectionType,
        LibraryId = source.LibraryId,
        Title = source.Title,
        TitleKey = source.TitleKey,
        TitleArgs = SectionTitles.CopyArguments(source.TitleArgs),
        KeyedTitle = source.KeyedTitle,
        Featured = source.Featured,
        ItemLimit = source.ItemLimit,
        TotalCount = source.TotalCount,
        IsCustom = source.IsCustom,
        Customized = source.Customized,
        LoadFailed = loadFailed,
        LoadCompleted = loadCompleted ?? source.LoadCompleted,
        HasMore = source.HasMore,
        HasReadWhole = source.HasReadWhole,
        ShownCount = source.ShownCount,
        CompletedOrder = source.CompletedOrder,
        ReadLanguageGeneration = source.ReadLanguageGeneration,
        Items = loadFailed
            ? new ObservableCollection<MediaItem>()
            : new ObservableCollection<MediaItem>(source.Items ?? []),
        Collections = loadFailed ? [] : [.. source.Collections],
    };

    private static HomeSectionWithItems CreateLayoutSlot(
        HomeSection meta,
        HomeSectionWithItems? cached) => new()
    {
        Id = meta.Id,
        SectionType = meta.SectionType,
        LibraryId = cached?.LibraryId,
        Title = meta.Title,
        TitleKey = meta.TitleKey,
        TitleArgs = SectionTitles.CopyArguments(meta.TitleArgs),
        KeyedTitle = meta.KeyedTitle,
        Featured = meta.Featured,
        ItemLimit = meta.ItemLimit,
        TotalCount = cached?.TotalCount ?? 0,
        IsCustom = meta.IsCustom,
        Customized = meta.Customized,
        LoadFailed = false,
        LoadCompleted = cached?.LoadCompleted == true && cached.LoadFailed == false,
        HasMore = cached?.HasMore ?? false,
        HasReadWhole = cached?.HasReadWhole ?? false,
        ShownCount = cached?.ShownCount,
        CompletedOrder = cached?.CompletedOrder ?? 0,
        ReadLanguageGeneration = cached?.ReadLanguageGeneration,
        Items = cached?.LoadCompleted == true && cached.LoadFailed == false
            ? cached.Items
            : new ObservableCollection<MediaItem>(),
        Collections = cached?.LoadCompleted == true && cached.LoadFailed == false ? [.. cached.Collections] : [],
    };

    private static bool MetadataMatches(HomeSectionWithItems current, HomeSection meta) =>
        current.Id == meta.Id
        && current.SectionType == meta.SectionType
        && current.Title == meta.Title
        && current.TitleKey == meta.TitleKey
        && current.KeyedTitle == meta.KeyedTitle
        && ((current.TitleArgs == null && meta.TitleArgs == null)
            || (current.TitleArgs != null && meta.TitleArgs != null && current.TitleArgs.Count == meta.TitleArgs.Count
                && current.TitleArgs.All(pair => meta.TitleArgs.TryGetValue(pair.Key, out var value) && value == pair.Value)))
        && current.Featured == meta.Featured
        && current.ItemLimit == meta.ItemLimit
        && current.IsCustom == meta.IsCustom
        && current.Customized == meta.Customized;

    private static bool ReconcileCollection(
        ObservableCollection<HomeSectionWithItems> target,
        IReadOnlyList<HomeSectionWithItems> desired)
    {
        if (target.Count == desired.Count
            && target.Select(section => section.Id).SequenceEqual(desired.Select(section => section.Id), StringComparer.Ordinal))
        {
            var changed = false;
            for (var i = 0; i < desired.Count; i++)
            {
                if (!ReferenceEquals(target[i], desired[i]))
                {
                    target[i] = desired[i];
                    changed = true;
                }
            }
            return changed;
        }

        target.Clear();
        foreach (var section in desired)
            target.Add(section);
        return true;
    }

    private bool IsCurrentSectionLoad(int generation, CancellationToken ct, string sectionId) =>
        !ct.IsCancellationRequested
        && generation == _sectionLoadGeneration
        && _loadedContext.HasValue && _homeApi.IsCurrentContext(_loadedContext.Value)
        && FeaturedSections.Concat(Sections).Any(section => section.Id == sectionId);

    private bool IsCurrentSectionRetry(
        int generation,
        CancellationToken ct,
        string? profileId,
        string sectionId) =>
        string.Equals(_loadedProfileId, profileId, StringComparison.Ordinal)
        && IsCurrentSectionLoad(generation, ct, sectionId);

    private Task RunOnUiThreadAsync(Action action, [System.Runtime.CompilerServices.CallerMemberName] string operation = "",
        bool defer = false)
    {
        var actionId = LocalLog.CurrentOperationId;
        var dispatcher = App.MainWindowInstance?.DispatcherQueue ?? _dispatcher;
        if (dispatcher == null || (dispatcher.HasThreadAccess && !defer))
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(defer ? Microsoft.UI.Dispatching.DispatcherQueuePriority.Low
            : Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            try
            {
                action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                LocalLog.AppendException("errors.txt", ex, $"HomeViewModel.RunOnUiThreadAsync caller={operation}", actionId);
                tcs.SetException(ex);
            }
        }))
        {
            tcs.SetException(new InvalidOperationException("Failed to enqueue home section update on the UI thread."));
        }

        return tcs.Task;
    }

    private static void LogSectionFetchFailure(string sectionId, Exception ex)
    {
        LocalLog.AppendLine("home_error.txt", $"section={sectionId} | {ex}");
    }

    private void ReplaceInBoundCollection(HomeSectionWithItems updated)
    {
        // Home sections are observed as a whole via CollectionChanged on
        // FeaturedSections / Sections. Replacing the item at its current
        // index fires Replace notifications so HomePage can re-render just
        // that row. This is still O(N) but N is ≤ ~20 for home sections.
        for (int i = 0; i < FeaturedSections.Count; i++)
        {
            if (FeaturedSections[i].Id == updated.Id)
            {
                FeaturedSections[i] = updated;
                BumpRenderRevision();
                return;
            }
        }
        for (int i = 0; i < Sections.Count; i++)
        {
            if (Sections[i].Id == updated.Id)
            {
                Sections[i] = updated;
                BumpRenderRevision();
                return;
            }
        }
    }

    private HomeSectionWithItems? FindMountedSection(string sectionId) =>
        FeaturedSections.Concat(Sections).FirstOrDefault(section => section.Id == sectionId);

    private void ApplyRefreshedSection(HomeSectionWithItems updated, bool whole = false, bool deferProjection = false)
    {
        if (_images != null && updated.SectionType is HomeDismissalPolicy.ContinueWatching or HomeDismissalPolicy.NextUp)
        {
            var now = DateTimeOffset.UtcNow;
            // The disk cache renews protection at most once a minute. Keep
            // this memo short-lived so it cannot outlive disk-cache eviction.
            if (now - _progressArtworkSince >= TimeSpan.FromMinutes(1) || _recentProgressArtwork.Count >= 1024)
            {
                _recentProgressArtwork.Clear();
                _progressArtworkSince = now;
            }
            foreach (var item in updated.Items.Take(128))
            {
                ProtectProgressArtwork(item.ContentId, "poster", item.PosterUrl);
                ProtectProgressArtwork(item.ContentId, "backdrop", item.BackdropUrl);
                ProtectProgressArtwork(item.ContentId, "logo", item.LogoUrl);
            }
        }
        _rawSections[updated.Id] = HomeSectionDedupe.Snapshot(updated);
        if (!deferProjection) ApplySectionProjection(whole ? updated.Id : null);
    }

    private void ProtectProgressArtwork(string contentId, string type, string? url)
    {
        if (url is { Length: > 0 } && _recentProgressArtwork.Add((contentId, type, url)))
            _images!.ProtectProgressArtwork(contentId, type, url);
    }

    private void ApplySectionProjection(string? wholeReadSectionId = null) =>
        ApplySectionProjectionCore(wholeReadSectionId, null);

    private void ApplySectionProjectionCore(string? wholeReadSectionId, ISet<string>? wholeReads)
    {
        var projected = HomeSectionDedupe.Project(_layoutOrder, _rawSections, _avoidDuplicateTypes);
        foreach (var entry in _layoutOrder)
        {
            if (!projected.TryGetValue(entry.Id, out var section)) continue;
            // Layout metadata owns hero placement. A cached partial response
            // must not demote a row that the new layout just made featured.
            if (section.Featured != entry.Featured)
            {
                section = HomeSectionDedupe.Snapshot(section);
                section.Featured = entry.Featured;
            }
            if (TryApplyRefreshedSection(FeaturedSections, section)) continue;
            TryApplyRefreshedSection(Sections, section);
        }
        // A duplicate-filtered or dismissed partial row has no carousel left
        // to report near-end demand. Recover it once, before expansion. Even a
        // successful whole read may remain hidden and truncated; do not
        // automatically repeat it when projecting other rows.
        foreach (var section in FeaturedSections.Concat(Sections).Where(section => section.CanComplete && section.Items.Count == 0
            && section.Id != wholeReadSectionId && wholeReads?.Contains(section.Id) != true
            && _rawSections.TryGetValue(section.Id, out var raw) && !raw.HasReadWhole && !HomeRowWindow.IsExpanded(raw)).ToList())
            _ = CompleteSectionAsync(section.Id, userDemand: false);
    }

    private async Task LoadRecipeTypesAsync(int generation, CancellationToken ct)
    {
        if (_settingsApi == null) return;
        try
        {
            var catalog = await _settingsApi.GetRecipeCatalogAsync(ct).ConfigureAwait(false);
            await RunOnUiThreadAsync(() =>
            {
                if (ct.IsCancellationRequested || generation != _sectionLoadGeneration
                    || !_loadedContext.HasValue || !_homeApi.IsCurrentContext(_loadedContext.Value)) return;
                using var stall = MeasureResponseApplication();
                var types = HomeSectionDedupe.AvoidTypes(catalog);
                if (types.SetEquals(_avoidDuplicateTypes)) return;
                _avoidDuplicateTypes = types;
                ApplySectionProjection();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // Older servers can omit the recipe gallery. Keep rows as served.
            LocalLog.AppendLine("home_error.txt", $"recipe_catalog | {ex.GetType().Name}");
        }
    }

    private bool TryApplyRefreshedSection(
        ObservableCollection<HomeSectionWithItems> sections,
        HomeSectionWithItems updated)
    {
        NotInterestedPolicy.FilterMarked(updated);
        for (var i = 0; i < sections.Count; i++)
        {
            var mounted = sections[i];
            if (!string.Equals(mounted.Id, updated.Id, StringComparison.Ordinal))
                continue;

            // The initial empty layout slot is cheap to replace once. Every
            // subsequent refresh reconciles against the mounted collection so
            // unchanged cards, images, focus, and scroll position stay alive.
            if (!mounted.LoadCompleted && mounted.Items.Count == 0)
            {
                sections[i] = HomeSectionDedupe.Snapshot(updated);
                BumpRenderRevision();
                return true;
            }

            var change = HomeSectionReconciler.Apply(mounted, updated);
            if (change == HomeSectionChange.None)
                return true;

            if (change.HasFlag(HomeSectionChange.Metadata))
                sections[i] = mounted;
            BumpRenderRevision();
            return true;
        }
        return false;
    }

    public Task RetryLayoutAsync()
    {
        _settingsApi?.InvalidateRecipeCatalog();
        InvalidateCache();
        return LoadCommand.ExecuteAsync(null);
    }

    public void InvalidateCache()
    {
        _lastLoadedAt = DateTime.MinValue;
    }

    public void InvalidateLocalizedReads()
    {
        _localizedReloadPending |= _layoutLoad != null;
        _sectionLoadCts?.Cancel();
        _sectionLoadCts?.Dispose();
        _sectionLoadCts = new CancellationTokenSource();
        ++_sectionLoadGeneration;
        QueueRealtimeRefresh("metadata_language");
    }

    [RelayCommand]
    private async Task DismissItemAsync(DismissRequest request)
    {
        if (request.Section == null || request.Item == null) return;

        var surface = request.Section.SectionType switch
        {
            "continue_watching" => "continue_watching",
            "next_up" => "next_up",
            _ => null
        };
        if (surface == null) return;
        var dismissalSeriesId = HomeDismissalPolicy.SeriesIdentity(request.Item);
        if (surface == "next_up" && string.IsNullOrWhiteSpace(dismissalSeriesId)) return;

        // Save undo state
        _lastDismissedSurface = surface;
        _lastDismissedItemId = request.Item.ContentId;
        _lastDismissedItem = request.Item;
        _lastDismissedSection = request.Section;
        _lastDismissedIndex = request.Section.Items.IndexOf(request.Item);
        _lastDismissedWasInitial = !request.Section.ShownCount.HasValue || _lastDismissedIndex < request.Section.ShownCount.Value;

        // Remove from UI immediately
        var dismissedIndex = request.Section.Items.IndexOf(request.Item);
        if (dismissedIndex >= 0) HomeRowWindow.RemoveAt(request.Section, dismissedIndex);
        if (_rawSections.TryGetValue(request.Section.Id, out var raw))
        {
            var original = raw.Items.FirstOrDefault(item => item.ContentId == request.Item.ContentId);
            if (original != null) HomeRowWindow.RemoveAt(raw, raw.Items.IndexOf(original));
        }
        BumpRenderRevision();

        // Show undo banner
        UndoMessage = $"\"{request.Item.Title}\" dismissed";
        ShowUndoBanner = true;

        try
        {
            var body = surface == "continue_watching"
                ? new { progress_updated_at = request.Item.ProgressUpdatedAt }
                : (object)new { series_id = dismissalSeriesId! };

            if (surface == "continue_watching" && string.IsNullOrWhiteSpace(request.Item.ProgressUpdatedAt))
                throw new InvalidOperationException("Continue-watching item is missing its progress timestamp.");

            await _homeApi.DismissItemAsync(surface, request.Item.ContentId, body);
        }
        catch (Exception ex)
        {
            // Restore on failure
            LocalLog.AppendException("errors.txt", ex, "HomeViewModel.DismissItemAsync");
            RestoreDismissedItem();
            QueueRealtimeRefresh("home_dismissal_undo", _loadedContext);
            ShowUndoBanner = false;
            ClearDismissState();
            return;
        }

        // Auto-hide after 5 seconds
        _ = AutoHideUndoBannerAsync();
    }

    [RelayCommand]
    private async Task UndoDismissalAsync()
    {
        if (_lastDismissedSurface == null || _lastDismissedItemId == null) return;
        // Bind the DELETE to the dismissal's owner: a profile, access or server change that
        // lands after this check refuses the request instead of sending it under the replacement.
        var owner = _dismissContext ?? _homeApi.CaptureContext();
        if (!_homeApi.IsCurrentContext(owner)) { ClearDismissState(); ShowUndoBanner = false; return; }
        var generation = _undoGeneration;

        ShowUndoBanner = false;

        try
        {
            await _homeApi.UndoDismissalAsync(owner, _lastDismissedSurface, _lastDismissedItemId);
            if (generation != _undoGeneration || (_dismissContext.HasValue && !_homeApi.IsCurrentContext(_dismissContext.Value))) return;
            RestoreSuccessfulUndo();
            QueueRealtimeRefresh("home_dismissal_undo", _loadedContext);
        }
        catch (Exception ex)
        {
            // A retired owner was refused, not failed: nothing here is left to retry.
            if (!_homeApi.IsCurrentContext(owner)) { if (generation == _undoGeneration) ClearDismissState(); return; }
            LocalLog.AppendException("errors.txt", ex, "HomeViewModel.UndoDismissalAsync");
            if (generation == _undoGeneration) { SetLocalizedMessage(nameof(ErrorMessage), () => SiloPlayer.Core.Localization.AppStrings.Get("web.home.dismiss.undoFailed", fallback: "Could not undo the dismissal. Try again."), value => ErrorMessage = value); ShowUndoBanner = true; }
            return;
        }

        ClearDismissState();
    }

    private void RestoreSuccessfulUndo()
    {
        const string operation = "home-undo-restore";
        using var stall = UiStallLog.Shared.Measure(operation, new(nameof(Views.HomePage)));
        var previous = CurrentUndoRestoreOperation;
        CurrentUndoRestoreOperation = operation;
        try { RestoreDismissedItem(); }
        finally { CurrentUndoRestoreOperation = previous; }
    }

    private void RestoreDismissedItem()
    {
        // Responses read before Undo describe the dismissed state. Retire
        // their generation before restoring the visible/cache snapshot.
        _sectionLoadCts?.Cancel();
        _sectionLoadCts?.Dispose();
        _sectionLoadCts = new CancellationTokenSource();
        ++_sectionLoadGeneration;
        if (_lastDismissedItemId != null) _progressRemovals.Remove(_lastDismissedItemId);
        if (_dismissSnapshot != null)
        {
            _dismissSnapshot.Restore(FeaturedSections.Concat(Sections));
            _dismissSnapshot.Restore(_rawSections.Values);
            BumpRenderRevision(); return;
        }
        if (_lastDismissedSection != null && _lastDismissedItem != null)
        {
            var idx = Math.Min(_lastDismissedIndex, _lastDismissedSection.Items.Count);
            _lastDismissedSection.Items.Insert(idx, _lastDismissedItem);
            if (_lastDismissedWasInitial && _lastDismissedSection.ShownCount.HasValue) _lastDismissedSection.ShownCount++;
            if (_rawSections.TryGetValue(_lastDismissedSection.Id, out var raw)
                && !raw.Items.Any(item => item.ContentId == _lastDismissedItem.ContentId))
            {
                raw.Items.Insert(Math.Min(_lastDismissedIndex, raw.Items.Count), _lastDismissedItem);
                if (_lastDismissedWasInitial && raw.ShownCount.HasValue) raw.ShownCount++;
            }
            BumpRenderRevision();
        }
    }

    private void ClearDismissState()
    {
        _dismissSnapshot = null; _dismissContext = null;
        _undoGeneration++;
        _lastDismissedSurface = null;
        _lastDismissedItemId = null;
        _lastDismissedItem = null;
        _lastDismissedSection = null;
        _lastDismissedIndex = 0;
        _lastDismissedWasInitial = false;
    }

    private async Task AutoHideUndoBannerAsync()
    {
        var generation = ++_undoGeneration;
        await Task.Delay(5000);
        if (ShowUndoBanner && generation == _undoGeneration)
        {
            ShowUndoBanner = false;
            ClearDismissState();
        }
    }
}

public class DismissRequest
{
    public HomeSectionWithItems? Section { get; set; }
    public MediaItem? Item { get; set; }
}
