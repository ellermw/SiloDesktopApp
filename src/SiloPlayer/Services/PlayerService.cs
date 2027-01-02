// src/SiloPlayer/Services/PlayerService.cs
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.DirectConnections;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Helpers;
using SiloPlayer.Messaging;
using SiloPlayer.Player;
using SiloPlayer.Services.PlaybackMenus;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Networking.Connectivity;

namespace SiloPlayer.Services;

public enum PlayerState { Idle, Expanded, Fullscreen, Minimized, PictureInPicture }

public sealed record AudiobookChapterInfo(
    int Index,
    string RawTitle,
    double StartSeconds,
    double EndSeconds,
    int FileId)
{
    /// <summary>The chapter's own title, or the catalog's numbered fallback in the current interface language.</summary>
    public string Title => string.IsNullOrWhiteSpace(RawTitle)
        ? AppStrings.Get("web.audiobooks.chapter.fallbackTitle",
            new Dictionary<string, object?> { ["number"] = Index + 1 }, fallback: $"Chapter {Index + 1}")
        : RawTitle;
}

public partial class PlayerService : IDisposable
{
    private const string AutoSkipIntroSettingKey = "playback.auto_skip_intro";
    private const string AutoSkipCreditsSettingKey = "playback.auto_skip_credits";
    private const string AutoSkipRecapSettingKey = "playback.auto_skip_recap";
    private readonly PlaybackAuthorityScope _localAuthority;
    private PlaybackAuthorityScope _activeAuthority;
    private readonly SemaphoreSlim _authoritySwitchGate = new(1, 1);
    private CancellationTokenSource _authorityLifetimeCts = new();
    private PlaybackApi _playbackApi => _activeAuthority.PlaybackApi;
    private CatalogApi _catalogApi => _activeAuthority.CatalogApi;
    private AuthService _authService => _activeAuthority.Auth;
    private SiloApiClient _apiClient => _activeAuthority.ApiClient;
    private readonly SettingsService _settingsService;
    private SettingsApi _settingsApi => _activeAuthority.SettingsApi;
    public SettingsApi PlaybackSettingsApi => _settingsApi;
    public bool HasRemoteAuthority => !ReferenceEquals(_activeAuthority, _localAuthority);
    public PlaybackAuthorityScope ActiveAuthority => _activeAuthority;
    public event Action<PlaybackAuthorityScope>? RemoteAuthorityEnded;
    private readonly WatchDetailPrefetchCache<WatchDetailResponse> _watchDetailPrefetches =
        new(capacity: 8, lifetime: TimeSpan.FromMinutes(2));
    // Advances on every progress/watched mutation; each /watch response is
    // stamped with the revision current when its server read began, so a
    // snapshot a page still holds is not trusted after a mutation.
    private readonly UserStateRevision _userStateRevision;
    private readonly WatchDetailFreshness<WatchDetailResponse> _watchDetailFreshness;

    /// <summary>Retires held and prefetched /watch snapshots after a metadata job.</summary>
    public void InvalidateWatchDetail(string contentId)
    {
        _userStateRevision.Advance(contentId);
        _watchDetailPrefetches.Invalidate(contentId);
    }

    private readonly SemaphoreSlim _subtitleAppearanceLoadGate = new(1, 1);
    private Profile? _initialSubtitleProfile;
    private readonly SemaphoreSlim _playbackDialogGate = new(1, 1);
    private readonly AutoSkipMarkerIdentity _autoSkipMarkerIdentity = new();

    private readonly object _mpvLifecycleGate = new();
    private sealed record Retirement(Task Cleanup, MpvVideoWindow? Video);
    private readonly HashSet<Retirement> _retirements = [];
    private volatile bool _nativeShutdown;
    private volatile bool _updateExitPending;
    private bool NativePlaybackBlocked => _nativeShutdown || _updateExitPending;
    private MpvPlayer? _mpv;
    private VideoUpscalingMode _initializedUpscalingMode;
    private MpvVideoWindow? _videoWindow;
    private PlaybackManager? _playbackManager;
    private volatile bool _switchingContent;
    private volatile bool _playDrainPending;
    /// <summary>
    /// Pre-play subtitle selection captured from PlayAsync and applied to mpv
    /// before LoadFile. null = auto, -1 = off, 0+ = 0-based track index.
    /// </summary>
    private int? _pendingSubtitleSelection;
    private sealed record LegacyInitialSubtitleSelection(int Ordinal, PlaybackAuthorityScope Authority,
        ApiIdentityContext Context, PlaybackManager Manager, PlaybackStartResponse Session, long PlayGeneration,
        CancellationToken Token);
    private LegacyInitialSubtitleSelection? _pendingLegacySubtitleSelection;
    private int? _pendingInitialServerSubtitleIndex;
    private int? _pendingInitialSubtitleFileId;
    private int? _subtitleMenuFileId;
    private PlaybackStartResponse? _subtitleMenuSession;
    private volatile bool _subtitleMenuPending;
    private volatile bool _subtitleVersionSwitchActive;
    private SubtitleAutoSelect.Options? _pendingAutomaticSubtitleSelection;
    private int _activeSubtitleServerIndex = -1;
    private SubtitleTrackInfo? _executedSubtitleTrack;
    private int? _executedSubtitleFileId;
    private string? _executedSubtitleSessionId;
    private ApiRequestContext? _executedSubtitleContext;
    private int? _pendingSubtitlePreferenceIndex;
    private sealed record SubtitlePreferenceOwner(PlaybackAuthorityScope Authority, ApiRequestContext Context,
        PlaybackManager? Manager, int? MediaFileId, string? Key, CancellationToken Token)
    {
        public ApiIdentityContext Identity { get; init; }
        public SubtitleOperationOwner? OperationOwner { get; init; }
        public PlaybackManager.SubtitleSelectionIntent? PreviousIntent { get; init; }
        public PlaybackManager.SubtitleSelectionIntent? RequestedIntent { get; init; }
        public SubtitleTrackInfo? RequestedTrack { get; init; }
        public bool FollowsVersionSwitch { get; init; }
        // Accessed only under _subtitleTrackStateLock. An active picker owns
        // its own completion; only an explicitly deferred pick needs a rescue.
        public bool NeedsDeferredExecution { get; set; }
        public bool DeferredExecutionStarted { get; set; }
    }
    private SubtitlePreferenceOwner? _pendingSubtitlePreferenceOwner;
    private sealed record InitialSubtitleOwner(PlaybackAuthorityScope Authority, ApiIdentityContext Context,
        PlaybackManager Manager, int MediaFileId, long PlayGeneration, CancellationToken Token,
        PlaybackManager.SubtitleSelectionIntent PreviousIntent, PlaybackManager.SubtitleSelectionIntent RequestedIntent);
    private InitialSubtitleOwner? _pendingExplicitInitialSubtitleOwner;
    private volatile bool _qualitySwitchActive;
    private int _audioSwitchOperations;
    private bool _playingNextShown;
    private bool _postRollActive;
    private bool _postRollVideoEnded;
    private bool _restoreFullscreenAfterPostRollContinue;
    private readonly EpisodeNavigationState _episodeNavigation = new();
    // Premature-EOF loop-breaker. mpv keep-open=yes pauses at EOF; our handler
    // restarts the stream to punch through transient CDN/server drops. Track
    // last attempt time and streak length so rapid duplicate EOFs do not spawn
    // overlapping recovery attempts.
    private volatile bool _prematureEofRecoveryActive;
    private double _prematureEofRecoveryPosition;
    private long _prematureEofLastAttemptMs;
    private int _prematureEofStreak;
    private readonly PlaybackStallDetector _stallDetector =
        DirectPlaybackRecoveryPolicy.CreateStallDetector();
    private Timer? _stallWatchdogTimer;
    private int _stallWatchdogChecking;
    private long _stallRecoveryLastAttemptMs;
    private bool _displayRequestActive;
    private string _activeQualityTier = "original";
    private HlsProxy? _hlsProxy;
    private DirectStreamProxy? _directStreamProxy;
    private readonly ConcurrentQueue<DirectStreamProxy> _retiredDirectStreamProxies = new();
    private PlaybackTransportPlan? _activeTransportPlan;
    private volatile PlaybackTransportPlan? _invalidatedCopyPlan;
    private volatile Task<PlaybackTransportPlan?>? _copyInvalidation;
    private double _timelineOffsetSeconds;
    private double? _transportDurationSeconds;
    private double _audiobookPartOffsetSeconds;
    private double _audiobookTotalDurationSeconds;
    // Both positions use whole-book time. The listener stays at the catalog
    // end while the decoder reloads just inside the final part.
    private sealed record AudiobookCompletion(double Position, double ReloadPosition);
    private volatile AudiobookCompletion? _completedAudiobook;
    private long _audiobookSeekRevision;
    private long _audiobookSleepRevision;
    private long _audiobookSleepResumeRevision = -1;
    private long _lastAudiobookProgressReportTicks;
    private DateTimeOffset? _audiobookPausedAt;
    private Timer? _audiobookSleepTimer;
    private bool _canSeekAnywhere = true;
    private int? _requestedMediaFileId;

    public string ActiveQualityTier => _playbackManager?.CurrentSession?.ProtocolVersion >= 3
        ? _playbackManager.CurrentSession.ActiveQuality : _activeQualityTier;
    public string SelectedQualityIntent => _playbackManager?.CurrentSession?.ProtocolVersion >= 3
        ? _playbackManager.QualityPreference : PlaybackQualityPreferences.Normalize(_activeQualityTier);
    public string SelectedQualityMenuId => _playbackManager?.CurrentSession?.ProtocolVersion >= 3
        ? _playbackManager.SelectedQualityMenuId : SelectedQualityIntent;
    public bool IsQualitySwitchActive => _qualitySwitchActive;
    public IReadOnlyList<PlaybackQualityV3> AvailableQualities =>
        PlaybackQualityPreferences.MenuOptions(_playbackManager?.CurrentSession?.AvailableQualities ?? []);
    public int? ActiveMediaFileId => _playbackManager?.CurrentSession?.MediaFileId;
    public int? RequestedMediaFileId => _requestedMediaFileId ?? ActiveMediaFileId;

    public Task SelectQualityAsync(string qualityId) => SwitchQualityTierAsync(qualityId);
    private readonly SemaphoreSlim _transportRestartGate = new(1, 1);
    private readonly SemaphoreSlim _streamRecoveryGate = new(1, 1);
    private readonly SemaphoreSlim _planInvalidationGate = new(1, 1);
    private int _pendingPlanInvalidations;
    private CancellationTokenSource? _seekRestartCts;
    private long _seekRestartGeneration;
    private long? _seekRestartBusyRevision;
    private long _seekRestartBusyGeneration;
    private readonly SemaphoreSlim _playRequestGate = new(1, 1);
    private CancellationTokenSource? _playRequestCts;
    private CancellationTokenSource? _scopedViewerPlayCts;
    private readonly object _playIntentGate = new();
    private object _latestPlayIntent = new();
    private object? _viewerPlayReservation;
    private string? _retiredPlayContentId;
    private long _playRequestGeneration;
    private CancellationTokenSource? _fileLoadTimeoutCts;
    private long _fileLoadGeneration;
    // Actual file ownership survives watchdog cancellation at FILE_LOADED.
    private long _playbackFileGeneration;
    private CancellationTokenSource? _loadedMediaInitCts;
    private long _loadedMediaInitGeneration;
    private int _consecutiveFileLoadTimeouts;
    private bool? _restorePausedAfterLoad;
    private volatile bool _pausedBeforeEof;
    private bool? _subtitleReplanPauseIntent;
    private readonly ProgressiveRemuxIdleResume _idleRemuxResume = new();
    private PlaybackWebSocket? _webSocket;
    private sealed record PlaybackTerminalState(
        double Position,
        string Trigger,
        bool WasPaused,
        bool CanRetry,
        PlaybackStartResponse? RestartSession,
        bool SwitchToAutomatic = false);
    private PlaybackTerminalState? _playbackTerminalState;
    private bool? _recoveryPauseIntentOverride;
    private CancellationTokenSource? _playbackCts;
    // Native output belongs to the last submitted load, not a successor that
    // is still preparing its watch detail/session under a new playback CTS.
    private object? _mpvLoadingOverlayOwner;
    private CancellationTokenSource? _chapterThumbnailCts;
    private readonly ConcurrentDictionary<int, byte> _chapterThumbnailRequests = new();
    private readonly object _chapterThumbnailFileLock = new();
    private readonly HashSet<string> _chapterThumbnailRawFiles = [];
    // When nested, take subtitle state, then live state, then the manager's inventory gate.
    private readonly object _liveSubtitleLock = new();
    private sealed record LiveSubtitleSelection(int Sid, int PreviousSid, int MediaFileId, long FileLoadGeneration);
    private LiveSubtitleSelection? _liveSubtitleSelection;
    private readonly List<LiveSubtitleCue> _liveSubtitleCues = [];
    private CancellationTokenSource? _liveSubtitleResumeCts;
    private long _liveSubtitleJobId;
    private SubtitleOperationOwner? _liveSubtitleOperationOwner;
    private int _liveSubtitleFileId;
    private string? _liveSubtitlePath;
    private int _liveSubtitleSid;
    private long _liveSubtitleFileLoadGeneration;
    private int _preLiveSubtitleSid;
    private bool _resumeAfterLiveSubtitleBuffer;
    private object _subtitleActivationIntent = new();
    private sealed record SubtitleAiActivation(long JobId, int MediaFileId, Func<bool> IsCurrent);
    private SubtitleAiActivation? _subtitleAiActivation;
    // Refresh callbacks check membership while holding the inventory gate, so they must not take the live lock.
    private readonly ConcurrentDictionary<long, AcceptedSubtitleAiJob> _acceptedSubtitleAiJobs = new();
    private AcceptedSubtitleAiJob? _latestSubtitleAiJob;
    private long _subtitleAiInventoryRead;
    private long _publishedSubtitleAiInventoryRead;
    private sealed record KeylessSubtitleCandidate(SubtitleTrackInfo Track, int Index, string? TrackId,
        string? Language, bool Forced, bool HearingImpaired);
    private (List<SubtitleTrackInfo> Inventory, Dictionary<long, KeylessSubtitleCandidate> Candidates)? _publishedKeylessSubtitles;
    private Func<bool>? _liveSubtitleActivation;

    // Stored mpv event handlers for proper unsubscription
    private Action<double>? _mpvPositionHandler;
    private Action<double>? _mpvDurationHandler;
    private Action<bool>? _mpvPauseHandler;
    private Action<bool>? _mpvBufferingHandler;
    private Action? _mpvFileLoadedHandler;
    private Action? _mpvPlaybackRestartedHandler;
    private Action? _mpvShutdownHandler;
    private Action? _mpvEofReachedHandler;
    private Action? _mpvPlaybackEndedHandler;
    private Action<string>? _mpvPlaybackErrorHandler;
    private Action<string>? _mpvDirectStreamErrorHandler;
    private Action<string>? _mpvErrorHandler;

    public PlayerService(
        PlaybackApi playbackApi,
        CatalogApi catalogApi,
        AuthService authService,
        SiloApiClient apiClient,
        SettingsService settingsService,
        SettingsApi settingsApi,
        DirectMediaRouting? directMedia = null)
    {
        _localAuthority = new PlaybackAuthorityScope(apiClient, authService, playbackApi, catalogApi, settingsApi);
        _activeAuthority = _localAuthority;
        _settingsService = settingsService;
        _settingsService.TextWeightChanged += OnOscTextWeightChanged;
        DirectMedia = directMedia;
        _userStateRevision = DetailCacheInvalidation.AttachUserStateRevision(
            isCurrentIdentity: _localAuthority.ApiClient.IsCurrentIdentityContext);
        _watchDetailFreshness = new(_userStateRevision, finalSaveBarrier: TimeSpan.FromSeconds(5),
            contentOf: detail => detail.ContentId, seriesOf: detail => detail.SeriesId);
        _localAuthority.PlaybackApi.SubtitlePreferenceChanged += InvalidateWatchDetail;
        _localAuthority.SettingsApi.LocalProfileSettingChanged += OnLocalPlaybackSettingChanged;
        _localAuthority.Auth.ProfileChanged += CancelRetiredPlaybackSettings;
        _localAuthority.Auth.UserChanged += CancelRetiredPlaybackSettings;
        _localAuthority.Auth.LoggedOut += CancelRetiredPlaybackSettings;
        InitializeConnectionObservation();
        _stillWatching.Changed += PublishStillWatchingGate;
        AttachPlaybackLocalization();

        // Restore persisted volume + mute so the player starts where the user
        // left it instead of at 100%. These are applied to mpv on
        // EnsureMpvInitialized (see MpvPlayer.SetVolume/SetMute call sites).
        try
        {
            var settings = _settingsService.Load();
            Volume = Math.Clamp(settings.PlayerVolume, 0, 100);
            IsMuted = settings.PlayerMuted;
        }
        catch { /* settings file missing / corrupt — use defaults */ }
    }

    /// <summary>
    /// Persist the current <see cref="Volume"/> + <see cref="IsMuted"/> to
    /// AppSettings. Callers invoke this on every slider step, key repeat and
    /// OSC wheel notch, so the synchronous settings write is coalesced to one
    /// write after input settles; close and shutdown flush immediately.
    /// </summary>
    public void SaveVolumeState()
    {
        Interlocked.Increment(ref _volumeSaveRevision);
        ScheduleVolumeSave();
    }

    private void ScheduleVolumeSave()
    {
        if (_volumePersistenceDisposed) { SaveVolumeStateNow(); return; }
        var dispatcher = App.MainWindowInstance?.DispatcherQueue;
        if (dispatcher == null) { SaveVolumeStateNow(); return; }
        if (!dispatcher.HasThreadAccess)
        {
            if (!dispatcher.TryEnqueue(ScheduleVolumeSave)) SaveVolumeStateNow();
            return;
        }
        if (_volumeSaveTimer == null)
        {
            _volumeSaveTimer = dispatcher.CreateTimer();
            _volumeSaveTimer.Interval = TimeSpan.FromMilliseconds(500);
            _volumeSaveTimer.IsRepeating = false;
            _volumeSaveTimer.Tick += (_, _) => SaveVolumeStateInBackground();
        }
        _volumeSaveTimer.Stop();
        _volumeSaveTimer.Start();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _volumeSaveTimer;
    private long _volumeSaveRevision;
    private long _savedVolumeRevision;
    private volatile bool _volumePersistenceDisposed;
    private bool HasPendingVolumeSave => Volatile.Read(ref _volumeSaveRevision) != Volatile.Read(ref _savedVolumeRevision);

    private void SaveVolumeStateNow()
    {
        try { _volumeSaveTimer?.Stop(); } catch { /* Shutdown may run off the dispatcher. */ }
        try
        {
            var revision = Volatile.Read(ref _volumeSaveRevision);
            var settings = _settingsService.Load();
            settings.PlayerVolume = Volume;
            settings.PlayerMuted = IsMuted;
            _settingsService.Save(settings);
            Volatile.Write(ref _savedVolumeRevision, revision);
        }
        catch { /* non-fatal — volume persistence is best-effort */ }
    }

    // The settled-input save. It runs on the UI thread while the player is open, so only the
    // snapshot is taken here; the disk write and its flush happen off the dispatcher. Until that
    // write has finished the revision still counts as pending, so close and shutdown save it
    // synchronously as before.
    private void SaveVolumeStateInBackground()
    {
        try { _volumeSaveTimer?.Stop(); } catch { /* Shutdown may run off the dispatcher. */ }
        try
        {
            var revision = Volatile.Read(ref _volumeSaveRevision);
            var settings = _settingsService.Load();
            settings.PlayerVolume = Volume;
            settings.PlayerMuted = IsMuted;
            _ = _settingsService.SaveInBackground(settings).ContinueWith(write =>
            {
                if (write.IsCompletedSuccessfully) MarkVolumeRevisionSaved(revision);
                else _ = write.Exception; // non-fatal — volume persistence is best-effort
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch { /* non-fatal — volume persistence is best-effort */ }
    }

    // Background writes can finish out of order; never move the saved mark backwards.
    private void MarkVolumeRevisionSaved(long revision)
    {
        long saved;
        while ((saved = Volatile.Read(ref _savedVolumeRevision)) < revision &&
               Interlocked.CompareExchange(ref _savedVolumeRevision, revision, saved) != saved) { }
    }

    private void FlushVolumeStateOnClose()
    {
        // A deferred explicit value (including zero/unmuted) is authoritative.
        // Native getters return default zero when the engine is unavailable.
        if (HasPendingVolumeSave)
        {
            SaveVolumeStateNow();
            return;
        }
        try
        {
            if (_mpv is not { } player) return;
            if (NativePlaybackBlocked)
            {
                // Never enter a stalled core during exit. An initial
                // observation may not have arrived yet on a newly warmed host.
                Volume = Math.Clamp(player.LastObservedVolume ?? Volume, 0, 100);
                IsMuted = player.LastObservedMute ?? IsMuted;
                SaveVolumeStateNow();
                return;
            }
            var volume = player.GetPropertyDouble("volume");
            var muted = player.GetMute();
            if (volume > 0 || muted)
            {
                Volume = Math.Clamp(volume, 0, 100);
                IsMuted = muted;
                SaveVolumeStateNow();
            }
        }
        catch { /* best-effort during teardown */ }
    }

    /// <summary>
    /// Initializes the hidden native mpv host while the user is browsing so a
    /// cold libmpv startup is not added to the first playback request. This is
    /// intentionally synchronous and must be invoked on the window dispatcher.
    /// A failed warm-up is non-fatal; PlayAsync will retry normal initialization.
    /// </summary>
    public void Prewarm()
    {
        if (_mpv != null)
            return;

        try
        {
            EnsureMpvInitialized();
            LogToFile("state_trace.txt", "Native player prewarm complete");
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Native player prewarm failed (will retry on play): {ex.Message}");
            ResetFailedMpvInitialization();
        }
    }

    /// <summary>
    /// Starts the watch-detail request while the user is deliberately hovering
    /// a playable card. PlayAsync consumes the same in-flight task, removing a
    /// serial network round trip from the common Home/Continue Watching path.
    /// The cache is small, short-lived, and profile-scoped so it cannot leak
    /// playback preferences between profiles or grow during long browsing.
    /// </summary>
    public void PrefetchWatchDetail(string? contentId, int? libraryId = null, int? fileId = null)
        => PrefetchWatchDetailCore(contentId, _localAuthority, libraryId, fileId);

    private void PrefetchWatchDetailCore(string? contentId, PlaybackAuthorityScope authority, int? libraryId = null, int? fileId = null,
        ApiRequestContext? expectedContext = null)
    {
        if (string.IsNullOrWhiteSpace(contentId) || _closing)
            return;

        var profileId = authority.Auth.SelectedProfileId;
        if (string.IsNullOrWhiteSpace(profileId))
            return;

        var cacheKey = WatchPreparationKey(contentId, libraryId, fileId);
        var task = _watchDetailPrefetches.GetOrAdd(
            cacheKey,
            WatchPrefetchAuthorityKey(authority, profileId),
            () => FetchWatchDetailAfterFinalSaveAsync(authority, contentId, libraryId, fileId, CancellationToken.None, expectedContext),
            DateTimeOffset.UtcNow,
            out var added);
        if (added)
            _ = ObserveWatchDetailPrefetchAsync(cacheKey, task);
    }

    /// <summary>
    /// Returns the same profile-scoped watch-detail task used by hover
    /// prefetching, or starts the request when no prefetch exists. Detail pages
    /// and the playback pipeline use this shared entry point so opening an item
    /// and immediately pressing Play never issue duplicate /watch requests.
    /// </summary>
    public async Task<WatchDetailResponse> GetOrFetchWatchDetailAsync(
        string contentId,
        CancellationToken ct = default,
        int? libraryId = null,
        int? fileId = null)
        => await GetOrFetchWatchDetailCoreAsync(contentId, consumePrefetch: false, ct: ct, libraryId: libraryId, fileId: fileId, authority: _localAuthority)
            .ConfigureAwait(false);

    // Every /watch result is revalidated before it becomes playback input: a
    // cached, in-flight or fresh response whose item changed after its read
    // began is evicted and read again.
    private Task<WatchDetailResponse> GetOrFetchWatchDetailCoreAsync(
        string contentId,
        bool consumePrefetch,
        CancellationToken ct,
        int? libraryId = null,
        int? fileId = null,
        PlaybackAuthorityScope? authority = null,
        ApiRequestContext? expectedContext = null,
        (ApiIdentityContext Owner, PlaybackStartRetryPolicy Retry)? start = null)
        => _watchDetailFreshness.GetCurrentAsync(
            token => GetOrFetchWatchDetailOnceAsync(contentId, consumePrefetch, token, libraryId, fileId, authority, expectedContext, start),
            _ => _watchDetailPrefetches.Invalidate(WatchPreparationKey(contentId, libraryId, fileId)),
            ct);

    private async Task<WatchDetailResponse> GetOrFetchWatchDetailOnceAsync(
        string contentId,
        bool consumePrefetch,
        CancellationToken ct,
        int? libraryId = null,
        int? fileId = null,
        PlaybackAuthorityScope? authority = null,
        ApiRequestContext? expectedContext = null,
        (ApiIdentityContext Owner, PlaybackStartRetryPolicy Retry)? start = null)
    {
        authority ??= _activeAuthority;
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);
        var context = expectedContext ?? authority.ApiClient.CaptureContext();
        EnsurePreparationAuthority();

        // Starting through the cache also coalesces callers that arrive before
        // a hover prefetch has fired (for example, Item Detail and Play racing
        // immediately after navigation). Scoped starts retain their captured
        // read owner through both the shared request and the transient retry.
        PrefetchWatchDetailCore(contentId, authority, libraryId, fileId, expectedContext);
        var prefetched = await TryGetPrefetchedWatchDetailAsync(contentId, consumePrefetch, ct, authority, libraryId, fileId)
            .ConfigureAwait(false);
        EnsurePreparationAuthority();
        if (prefetched != null)
            return prefetched;

        // Retry only the foreground read owned by Play, not hover or detail-page requests.
        Task<WatchDetailResponse> FetchAsync(CancellationToken token) =>
            FetchWatchDetailAfterFinalSaveAsync(authority, contentId, libraryId, fileId, token, context);
        Task<WatchDetailResponse> ReadAsync() => start is { } playback
            ? authority.PlaybackApi.RetryStartAsync(FetchAsync, playback.Owner, playback.Retry, ct, ct)
            : FetchAsync(ct);

        try
        {
            var detail = await ReadAsync().ConfigureAwait(false);
            EnsurePreparationAuthority();
            return detail;
        }
        catch (ApiException ex) when (ex.StatusCode == 400)
        {
            // A just-retired session can briefly hold server-side state used by
            // watch preparation. Match the playback startup retry without
            // imposing this delay on successful requests.
            await Task.Delay(300, ct).ConfigureAwait(false);
            EnsurePreparationAuthority();
            var detail = await ReadAsync().ConfigureAwait(false);
            EnsurePreparationAuthority();
            return detail;
        }

        void EnsurePreparationAuthority()
        {
            ct.ThrowIfCancellationRequested();
            if (!authority.ApiClient.IsCurrentContext(context))
                throw new OperationCanceledException("Watch preparation authority changed.", ct);
        }
    }

    /// <summary>
    /// Reads /watch after any pending final progress write (bounded), so a
    /// replay right after closing does not resume from the pre-close position,
    /// and stamps the response with the user-state revision of the read.
    /// </summary>
    private Task<WatchDetailResponse> FetchWatchDetailAfterFinalSaveAsync(
        PlaybackAuthorityScope authority, string contentId, int? libraryId, int? fileId, CancellationToken ct,
        ApiRequestContext? expectedContext = null)
        => _watchDetailFreshness.ReadAsync(contentId,
            token => authority.PlaybackApi.GetWatchDetailAsync(contentId, libraryId, fileId, token, expectedContext, WatchBackdropWidth), ct);

    /// <summary>True when no progress/watched mutation happened since this response's server read.</summary>
    private bool IsCurrentWatchDetail(WatchDetailResponse detail) => _watchDetailFreshness.IsCurrent(detail);

    private async Task ObserveWatchDetailPrefetchAsync(
        string contentId,
        Task<WatchDetailResponse> task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            _watchDetailPrefetches.Remove(contentId, task);
        }
    }

    private async Task<WatchDetailResponse?> TryGetPrefetchedWatchDetailAsync(
        string contentId,
        bool consume,
        CancellationToken ct,
        PlaybackAuthorityScope authority,
        int? libraryId = null,
        int? fileId = null)
    {
        var profileId = authority.Auth.SelectedProfileId;
        if (string.IsNullOrWhiteSpace(profileId))
            return null;

        try
        {
            var context = authority.ApiClient.CaptureContext();
            var authorityKey = WatchPrefetchAuthorityKey(authority, profileId);
            var cacheKey = WatchPreparationKey(contentId, libraryId, fileId);
            var watchDetail = consume
                ? await _watchDetailPrefetches.TryTakeAsync(
                    cacheKey, authorityKey, DateTimeOffset.UtcNow, ct).ConfigureAwait(false)
                : await _watchDetailPrefetches.TryGetAsync(
                    cacheKey, authorityKey, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            return authority.ApiClient.IsCurrentContext(context) && watchDetail != null &&
                string.Equals(watchDetail.ContentId, contentId, StringComparison.Ordinal)
                ? watchDetail
                : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string WatchPrefetchAuthorityKey(PlaybackAuthorityScope authority, string profileId)
    {
        var context = authority.ApiClient.CaptureContext();
        return string.Join('\n', authority.ScopeId, context.BaseUrl, context.AuthenticationGeneration,
            context.RequestContextGeneration, authority.ApiClient.LocalizedReads.Generation, profileId);
    }

    /// <summary>
    /// True when subtitles are hidden via the C keyboard shortcut. mpv
    /// internally tracks <c>sub-visibility</c>, but we mirror it here so
    /// the overlay can swap the Captions glyph.
    /// </summary>
    public bool SubtitlesHidden { get; private set; }

    /// <summary>
    /// C-key shortcut: flip <c>sub-visibility</c> on mpv. If subtitles
    /// are off entirely (sid=no), this is a no-op.
    /// </summary>
    public void ToggleSubtitleVisibility()
    {
        if (_mpv == null) return;
        SubtitlesHidden = !SubtitlesHidden;
        _mpv.SetProperty("sub-visibility", SubtitlesHidden ? "no" : "yes");
    }

    // ── Transport (used by WatchTogetherCoordinator for synced playback) ──

    public bool IsWatchTogetherPlayback { get; private set; }
    private (long Generation, object? Reservation) _roomPreparationOwner;
    public event Action<string, double, bool>? RoomTransportRequested;
    private string? _offeredRoomQuality;
    private string? _offeredFromQuality;
    private MpvPlayer? _roomInputPlayer;
    private bool _roomPreviousDefaultBindings;
    private string? _lastRoomSeekDisplay;
    private MpvPlayer? _roomSeekDisplayPlayer;
    private bool _roomPartyUpgrades;

    public void SetWatchTogetherPlayback(bool active)
    {
        var changed = active != IsWatchTogetherPlayback;
        var joining = active && !IsWatchTogetherPlayback;
        if (changed)
        {
            Interlocked.Increment(ref _roomPlaybackGeneration);
            CancelPendingSoloVersionSwitch();
        }
        IsWatchTogetherPlayback = active;
        if (joining)
        {
            // Room time advances at 1×; retain the viewer's separate saved
            // desire so drift correction never restores their solo rate.
            NativePlaybackRate = 1;
            SetPaused(true);
        }
        if (!active) _offeredRoomQuality = _offeredFromQuality = null;
        UpdateRoomInputBindings();
        UpdateRoomSeekDisplay();
        if (!active) RestoreVideoPlaybackRate();
        else PublishVideoPlaybackRateStatus();
        if (changed)
        {
            RetireNativeMenus();
            PublishNativeMenuScopes();
        }
    }

    private void UpdateRoomInputBindings()
    {
        if (_mpv == null) return;
        if (IsWatchTogetherPlayback)
        {
            if (!ReferenceEquals(_roomInputPlayer, _mpv))
            {
                _roomInputPlayer = _mpv;
                _roomPreviousDefaultBindings = _mpv.GetPropertyFlag("input-default-bindings");
            }
            // Built-in mpv seek/pause shortcuts bypass our permission-aware
            // script callbacks. Explicit OSC forced bindings remain enabled.
            _mpv.SetProperty("input-default-bindings", "no");
        }
        else if (ReferenceEquals(_roomInputPlayer, _mpv))
        {
            _mpv.SetProperty("input-default-bindings", _roomPreviousDefaultBindings ? "yes" : "no");
            _roomInputPlayer = null;
        }
    }

    /// <summary>Only viewer input enters this boundary. Server commands use SetPaused/SeekRoomTarget.</summary>
    public void RequestUserPauseToggle()
    {
        if (_live is { } live) { live.TogglePause(); return; }
        _stillWatching.RecordViewerInteraction();
        var paused = !(IsWatchTogetherPlayback ? IsPaused : _subtitleReplanPauseIntent ?? IsPaused);
        // A continuing reload's freeze is not the viewer's pause state.
        if (!IsWatchTogetherPlayback && !_subtitleReplanPauseIntent.HasValue && TransportReloadPauseIntent is bool pending)
            paused = !pending;
        // A room's transport shows the room state over that freeze; toggle the same value.
        else if (IsWatchTogetherPlayback && TransportReloadPauseIntent.HasValue)
            paused = !_roomPlaybackPaused;
        if (IsWatchTogetherPlayback)
            RoomTransportRequested?.Invoke(paused ? "pause" : "play", CurrentMediaPosition, paused);
        else SetPaused(paused);
    }

    public void RequestUserSeek(double seconds, bool forceResume = false)
        => RequestSeek(seconds, forceResume, PlaybackStartTrigger.Viewer);

    // Automatic marker skips share the transport-aware seek, but only a
    // viewer's own seek is evidence that someone is still watching.
    private void RequestSeek(double seconds, bool forceResume, PlaybackStartTrigger trigger, string? intent = null)
    {
        if (!double.IsFinite(seconds) || _live != null) return;
        Action<double?>? landing = null;
        if (trigger == PlaybackStartTrigger.Viewer)
        {
            _stillWatching.RecordViewerInteraction();
            landing = NoteCompanionSeek(seconds);
        }
        else if (trigger == PlaybackStartTrigger.Automatic && !IsWatchTogetherPlayback && _mpv is { } player)
        {
            // Take the unfinished scrub before SeekCore chooses a local seek,
            // deferred copy seek or reload. Both callbacks get the same frame or refusal.
            if (_nativeOutputOwner is { } output)
                landing = Interlocked.Exchange(ref output.CompanionLanding, null);
            // A fast marker seek can decode well before its target. Report the
            // actual frame from this seek (or its replacement load), not progress.
            landing += position =>
            {
                if (position is { } at)
                    player.SendScriptMessage("osc-marker-seek-landed",
                        seconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                        at.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            };
        }
        if (IsWatchTogetherPlayback)
        {
            if (trigger == PlaybackStartTrigger.Viewer || !_roomPartyUpgrades)
                RoomTransportRequested?.Invoke(intent ?? "seek", seconds, IsPaused);
        }
        else if (landing != null) SeekCore(seconds, fast: true, forceResume, landing);
        else SeekFastTo(seconds, forceResume);
    }

    /// <summary>The newest accepted room seek is the origin of a burst of relative skips.
    /// Native Position remains the actual media time used for progress and room reports.</summary>
    public Func<double?>? RoomSeekPosition { private get; set; }
    public Func<double?>? RoomPlaybackStartPosition { private get; set; }
    private bool _roomPlaybackPaused = true;
    private bool _transportHasFirstOutput;
    // First-output knowledge belongs to the accepted session, not the player lifetime.
    private Func<bool>? _framedSession;
    private bool _sessionHasFramed => _framedSession?.Invoke() == true;
    private sealed record NativeOutputOwner(Func<bool> SessionCurrent, long FileGeneration, string Url)
    {
        internal volatile PlaybackStartResponse? Session;
        internal PlaybackTransportPlan? Plan;
        internal bool InitializingCopy;
        internal (double MediaPosition, double Position, bool Fast, bool Resume)? PendingCopySeek;
        internal Action<double?>? CompanionLanding;
        internal volatile DirectAudioSource? DirectAudio;
        internal volatile bool FileLoaded;
        internal volatile bool EpisodeEndConsumed;
        // Protected by _playbackBusyLock; a replacement input inherits neither.
        internal int SubtitleReconciliations;
        internal EpisodeEnd? DeferredClose;
    }
    private NativeOutputOwner? _nativeOutputOwner;
    // The loaded file can outlive its server session, but never a replacement load.
    private DirectAudioSource? LoadedDirectAudio =>
        _activeTransportPlan?.TransportKind == PlaybackTransportKind.DirectProgressive &&
        _nativeOutputOwner is { DirectAudio: { } audio } owner &&
        owner.FileGeneration == Volatile.Read(ref _playbackFileGeneration) &&
        (_playbackManager?.CurrentSession is not { } session || session.MediaFileId == audio.Version.FileId)
            ? audio : null;
    private int ActiveAudioIndex => LoadedDirectAudio?.Index ?? _playbackManager?.CurrentSession?.AudioTrackIndex ?? -1;
    private bool OwnsNativeOutput(NativeOutputOwner owner) => ReferenceEquals(owner, _nativeOutputOwner) &&
        owner.FileGeneration == Volatile.Read(ref _playbackFileGeneration) && owner.SessionCurrent();
    // A continuing reload is busy from its server round trip, before any load
    // exists to show the spinner. Unframed sessions keep their opaque cover.
    private bool ShowTransportReloading(MpvPlayer mpv)
    {
        if (!_sessionHasFramed) return false;
        mpv.SendScriptMessage("osc-set-transport-reloading", "true");
        return true;
    }
    // A submitted load freezes mpv until FILE_LOADED. In a framed session the
    // state it will restore, not that freeze, is what the viewer sees and toggles.
    private bool? TransportReloadPauseIntent => !_switchingContent && !IsLoading ? null
        : _failedLoadPauseIntent ?? (_sessionHasFramed ? _restorePausedAfterLoad : null);
    // A framed load that fails before FILE_LOADED leaves its freeze on mpv.
    // Recovery keeps showing, toggling and restoring what that load would have.
    private bool? _failedLoadPauseIntent;
    private double? _transportStartPosition;
    private double PlaybackRecoveryPosition => _completedAudiobook?.Position ??
        (!_transportHasFirstOutput && _transportStartPosition is { } start ? start : CurrentMediaPosition);
    public double UserSeekPosition => IsWatchTogetherPlayback ? RoomSeekPosition?.Invoke() ?? Position : Position;

    public void UpdateRoomSeekDisplay()
    {
        NoteCompanionPosition();
        var target = IsWatchTogetherPlayback ? RoomSeekPosition?.Invoke() : null;
        var value = target?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "";
        if (ReferenceEquals(_roomSeekDisplayPlayer, _mpv) && value == _lastRoomSeekDisplay) return;
        _roomSeekDisplayPlayer = _mpv;
        _lastRoomSeekDisplay = value;
        _mpv?.SendScriptMessage("osc-room-seek-position", value);
    }

    public void RequestUserRelativeSeek(double seconds, bool forceResume = false)
    {
        if (!double.IsFinite(seconds)) return;
        if (IsWatchTogetherPlayback)
        {
            NoteCompanionSeek(UserSeekPosition + seconds);
            RoomTransportRequested?.Invoke("seek_relative", seconds, IsPaused);
        }
        else RequestUserSeek(Math.Clamp(CurrentMediaPosition + seconds, 0, Math.Max(Duration, CurrentMediaPosition)), forceResume);
    }

    public bool IsNativeSeeking => _mpv?.GetPropertyFlag("seeking") == true;
    public double NativePlaybackRate
    {
        get => _mpv?.GetPropertyDouble("speed") ?? 1;
        set => _mpv?.SetProperty("speed", value.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
    }

    private bool HasCopyAuthority(PlaybackTransportPlan plan)
    {
        var output = _nativeOutputOwner;
        return !ReferenceEquals(plan, _invalidatedCopyPlan) && _playbackManager is { } manager &&
            (output == null || ReferenceEquals(output.Plan, plan)) &&
            manager.CanUseCopyTransport(output == null ? manager.CurrentSession : output.Session);
    }

    private bool CanUseLoadedTransport(PlaybackTransportPlan? plan) =>
        plan?.TransportKind != PlaybackTransportKind.RemuxHls ||
        (!_switchingContent && !IsLoading && Volatile.Read(ref _seekRestartCts) == null &&
            Volatile.Read(ref _pendingPlanInvalidations) == 0 && _nativeOutputOwner?.FileLoaded != false && HasCopyAuthority(plan));

    public bool CanSeekRoomTargetLocally(double target)
    {
        var source = ToSessionPosition(target);
        var native = PlaybackTimeline.ToPlayerTime(source, _timelineOffsetSeconds);
        var plan = _activeTransportPlan;
        if (!double.IsFinite(native) || native < 0 || !CanUseLoadedTransport(plan)) return false;
        if (plan?.HasPlannedCopyWindow == true) return plan.ContainsPlannedCopyPosition(source);
        // On a growing playlist a guest can still correct a keyframe landing inside mpv's cache.
        return plan?.TransportKind == PlaybackTransportKind.DirectProgressive ||
            (plan?.IsHls == true && _canSeekAnywhere) || _mpv?.IsPositionCached(native) == true;
    }

    public bool IsRoomTargetBuffered(double target)
    {
        var plan = _activeTransportPlan;
        var source = ToSessionPosition(target);
        return CanUseLoadedTransport(plan) &&
            (plan?.HasPlannedCopyWindow != true || plan.ContainsPlannedCopyPosition(source)) &&
            _mpv?.IsPositionCached(PlaybackTimeline.ToPlayerTime(source, _timelineOffsetSeconds)) == true;
    }

    public bool IsRoomRangeBuffered(double from, double to)
    {
        var plan = _activeTransportPlan;
        var sourceFrom = ToSessionPosition(from);
        var sourceTo = ToSessionPosition(to);
        return CanUseLoadedTransport(plan) &&
            (plan?.HasPlannedCopyWindow != true ||
                (plan.ContainsPlannedCopyPosition(sourceFrom) && plan.ContainsPlannedCopyPosition(sourceTo))) &&
            _mpv?.IsRangeCached(PlaybackTimeline.ToPlayerTime(sourceFrom, _timelineOffsetSeconds),
                PlaybackTimeline.ToPlayerTime(sourceTo, _timelineOffsetSeconds)) == true;
    }

    public void SeekRoomTarget(double target)
    {
        // libmpv can accurately decode/discard up to a buffered keyframe-relative
        // target while paused. Never play muted at an artificial 4x browser rate.
        if (CanSeekRoomTargetLocally(target))
            _mpv?.Seek(PlaybackTimeline.ToPlayerTime(ToSessionPosition(target), _timelineOffsetSeconds));
        else SeekTo(target);
    }

    public void ShowWatchPartyNotice(string message) => ShowNotice(AppStrings.Get("web.player.room.noticeTitle", fallback: "Watch Party"), message, "info");

    public void OfferWatchPartyLowerQuality()
    {
        var next = _playbackManager?.GetLowerQualityOption(ActiveVersion?.Bitrate);
        if (next == null) return;
        _offeredRoomQuality = next.Label;
        _offeredFromQuality = ActiveQualityTier;
        _mpv?.SendScriptMessage("osc-room-quality-offer", next.Label);
        NativePartyStateChanged?.Invoke();
        ShowWatchPartyNotice("Playback has stalled repeatedly. Lower quality is available in the Watch Party panel.");
    }

    public async Task AcceptWatchPartyLowerQualityAsync()
    {
        var target = _offeredRoomQuality;
        _offeredRoomQuality = null;
        _mpv?.SendScriptMessage("osc-room-quality-offer", "");
        NativePartyStateChanged?.Invoke();
        if (!IsWatchTogetherPlayback || target == null || _offeredFromQuality != ActiveQualityTier) return;
        await SelectQualityAsync(target);
    }

    /// <summary>Pause / resume the local mpv player.</summary>
    public void SetPaused(bool paused)
    {
        if (_live is { } live) { live.SetPaused(paused); return; }
        var manager = _playbackManager;
        var sessionId = manager?.SessionId;
        if (!paused && manager?.CurrentSessionEnded == true) return;
        var wasAudiobookPaused = IsAudiobook && IsAudiobookPaused;
        lock (_playbackBusyLock) _audiobookSleepResumeRevision = paused ? -1 : _audiobookSleepRevision;
        // During a continuing reload the OSC shows this choice, not the load freeze.
        _mpv?.SendScriptMessage("osc-set-transport-reload-pause", paused ? "true" : "false");
        // A subtitle replan's temporary native pause is not viewer intent.
        lock (_playbackBusyLock)
        {
            if (_subtitleReplanPauseIntent.HasValue) _subtitleReplanPauseIntent = paused;
            // A finished switch's grant can still be awaiting repair after a pending replacement.
            if (_subtitlePreemption is { PauseIntent: not null } grant)
                grant.PauseIntent = paused;
        }
        lock (_liveSubtitleLock)
        {
            // Explicit viewer/room pause intent replaces the helper pause.
            if (_liveSubtitleResumeCts != null) _resumeAfterLiveSubtitleBuffer = !paused;
        }
        if (IsWatchTogetherPlayback)
        {
            _roomPlaybackPaused = paused;
            if (IsLoading || _switchingContent)
            {
                // A room play may initiate a reanchor. Carry its authority
                // into FileLoaded without releasing the outgoing stream.
                _restorePausedAfterLoad = paused;
                NotifyAudiobookPauseChange(wasAudiobookPaused);
                if (paused) _mpv?.Pause();
                return;
            }
        }
        if (_mpv == null) return;
        if (!paused) _completedAudiobook = null;
        if (!paused && !_closing && State != PlayerState.Idle) SetConnectionMediaActive(true);
        if (_idleRemuxResume.IsReopening)
        {
            _idleRemuxResume.SetPauseIntent(paused);
            _restorePausedAfterLoad = paused;
            NotifyAudiobookPauseChange(wasAudiobookPaused);
            if (paused) _mpv.Pause();
            return;
        }
        if (!paused && TryReopenIdleRemux()) return;
        if (_idleRemuxResume.IsReopening)
        {
            // A native callback may have won the resume race above.
            _idleRemuxResume.SetPauseIntent(paused);
            _restorePausedAfterLoad = paused;
            NotifyAudiobookPauseChange(wasAudiobookPaused);
            if (paused) _mpv.Pause();
            return;
        }
        // A rejected replan leaves this input playing without a FILE_LOADED
        // event, and its pause notifications are ignored while busy.
        _pausedBeforeEof = paused;
        _idleRemuxResume.ObservePause(paused, _switchingContent || IsLoading, DateTimeOffset.UtcNow);
        if (_switchingContent || IsLoading)
        {
            RecordTransportPauseIntent(paused);
            // Only a submitted load restores this at FILE_LOADED. Before one
            // exists the busy-scoped intent carries the choice into the load,
            // so a busy state that ends without one leaves nothing behind.
            if (_restorePausedAfterLoad.HasValue) _restorePausedAfterLoad = paused;
            if (_failedLoadPauseIntent.HasValue) _failedLoadPauseIntent = paused;
            NotifyAudiobookPauseChange(wasAudiobookPaused);
        }
        else ClearTransportPauseIntent();
        if (paused) _mpv.Pause();
        else
        {
            // Serialize the native write with an administrator stop, even if
            // the command arrived while we were processing the pause intent.
            lock (_playbackBusyLock)
            {
                if (!ReferenceEquals(manager, _playbackManager) || manager?.SessionId != sessionId ||
                    manager?.CurrentSessionEnded == true) return;
                _mpv?.Play();
            }
        }
        SynchronizeConnectionMediaActivity(paused);
    }

    private bool TryReopenIdleRemux()
    {
        if (_mpv == null || _activeTransportPlan == null || _playbackManager?.CurrentSession == null
            || _closing || _switchingContent || IsLoading || State == PlayerState.Idle
            || !_idleRemuxResume.TryBeginResume(_activeTransportPlan.TransportKind, _canSeekAnywhere,
                IsWatchTogetherPlayback, DateTimeOffset.UtcNow)) return false;
        var position = CurrentMediaPosition;
        LogToFile("state_trace.txt", $"Idle progressive remux resume: reanchor mediaPos={position:F3}");
        // Freeze the old forward-only response before its stale buffered tail
        // can drain and libavformat reconnects at the old plan's origin.
        _mpv.Pause();
        QueueTransportRestartForSeek(position, forceResume: true);
        return true;
    }

    /// <summary>Seek to an absolute position in media-time seconds.</summary>
    public void SeekTo(double positionSeconds)
    {
        SeekCore(positionSeconds, fast: false, forceResume: false);
    }

    /// <summary>
    /// Seek using a keyframe boundary when the active transport supports local
    /// seeking. Sequential remuxes and out-of-window copy HLS are restarted at
    /// the requested canonical media position.
    /// </summary>
    public void SeekFastTo(double positionSeconds, bool forceResume = false)
    {
        SeekCore(positionSeconds, fast: true, forceResume);
    }

    private void SeekCore(double positionSeconds, bool fast, bool forceResume, Action<double?>? landing = null)
    {
        // A channel can be gone back in and caught up with, never run ahead of. Every seek comes through here.
        if (_tvProgram is { } tv) positionSeconds = Math.Min(positionSeconds, tv.LivePosition);
        var mpv = _mpv;
        var plan = _activeTransportPlan;
        // A remux/HLS seek restart sets _switchingContent while it prepares
        // the new transport. Continue accepting seeks during that one kind of
        // switch so the cancellation generation below can make the latest
        // scrub position win. Real content/version/audio switches stay gated.
        // A position subscriber can scrub synchronously inside FILE_LOADED,
        // after the restart retired but before the load releases its busy claim.
        if (!_closing && plan?.HasPlannedCopyWindow == true && mpv != null &&
            _copyInvalidation == null && Volatile.Read(ref _seekRestartCts) == null &&
            _nativeOutputOwner is { } opening && ReferenceEquals(opening.Plan, plan) && HasCopyAuthority(plan) &&
            Volatile.Read(ref _playbackBusyRevision) == Volatile.Read(ref _mpvLoadBusyRevision))
        {
            lock (opening)
            {
                var source = ToSessionPosition(positionSeconds);
                if (opening.InitializingCopy && OwnsNativeOutput(opening) && plan.ContainsPlannedCopyPosition(source))
                {
                    opening.PendingCopySeek = (positionSeconds, PlaybackTimeline.ToPlayerTime(source, _timelineOffsetSeconds), fast, forceResume);
                    opening.CompanionLanding = landing;
                    return;
                }
            }
        }
        var seekRestartInProgress = Volatile.Read(ref _seekRestartCts) != null;
        if (mpv == null || plan == null ||
            (_switchingContent && !seekRestartInProgress) ||
            _closing)
        {
            landing?.Invoke(null);
            return;
        }

        var duration = CurrentMediaDuration;
        var mediaPosition = Math.Max(0, duration > 0
            ? Math.Min(positionSeconds, duration)
            : positionSeconds);
        if (IsAudiobook)
        {
            // Even a local seek moves away from a deferred part boundary.
            Interlocked.Increment(ref _audiobookSeekRevision);
            var targetPart = FindAudiobookPart(mediaPosition);
            var activeFileId = _playbackManager?.CurrentSession?.MediaFileId;
            if (targetPart.HasValue && targetPart.Value.Version.FileId != activeFileId &&
                !string.IsNullOrWhiteSpace(ContentId))
            {
                _ = PlayWithOwnerAsync(
                    ContentId, automaticContinuation: true,
                    fileId: targetPart.Value.Version.FileId,
                    startPositionOverride: mediaPosition,
                    libraryId: ActiveLibraryId, authority: _activeAuthority, cancellationToken: _authorityLifetimeCts.Token);
                return;
            }
        }

        var localMediaPosition = ToSessionPosition(mediaPosition);
        var transportPosition = PlaybackTimeline.ToPlayerTime(localMediaPosition, _timelineOffsetSeconds);
        var targetPrecedesTransportWindow = transportPosition < 0;
        var canSeekLocally = CanUseLoadedTransport(plan) &&
            (plan.TransportKind == PlaybackTransportKind.DirectProgressive ||
             plan.ContainsPlannedCopyPosition(localMediaPosition) ||
             (plan.IsHls && _canSeekAnywhere && !targetPrecedesTransportWindow));

        RetireEpisodeEnd(seeking: !canSeekLocally);
        if (canSeekLocally)
        {
            SeekLoadedTransport(mpv, mediaPosition, transportPosition, fast, forceResume, landing);
            return;
        }

        QueueTransportRestartForSeek(mediaPosition, forceResume, fast, landing);
    }

    private void SeekLoadedTransport(MpvPlayer mpv, double mediaPosition, double transportPosition, bool fast, bool forceResume, Action<double?>? landing = null)
    {
        _completedAudiobook = null;
        if (landing != null)
        {
            var output = _nativeOutputOwner;
            if (output != null) Volatile.Write(ref output.CompanionLanding, landing);
            TrackCompanionSeek(mpv, output, landing, transportPosition, fast);
        }
        else if (fast)
            mpv.SeekFast(transportPosition);
        else
            mpv.Seek(transportPosition);
        if (forceResume)
            mpv.Play();
        UpdatePlaybackManagerPosition(mediaPosition, forceResume ? false : IsPaused);
        _ = ReportSeekProgressAsync(mediaPosition, forceResume ? false : IsPaused);
    }

    private void QueueTransportRestartForSeek(double mediaPosition, bool forceResume, bool fast = false, Action<double?>? landing = null)
    {
        var playbackToken = _playbackCts?.Token ?? CancellationToken.None;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(playbackToken);
        var ct = cts.Token;
        // The prior owner may already have restored this copy while a successor waits for the gate.
        var pendingCopy = _activeTransportPlan;
        CancellationTokenSource? previous;
        long generation;
        lock (_playbackBusyLock)
        {
            previous = Interlocked.Exchange(ref _seekRestartCts, cts);
            generation = Interlocked.Increment(ref _seekRestartGeneration);
            // The successor inherits the live seek's revision while it waits for
            // the gate, even if an OSC dispatch temporarily owns the flags.
            if (_seekRestartBusyRevision.HasValue && _seekRestartBusyGeneration == generation - 1)
                _seekRestartBusyGeneration = generation;
        }
        previous?.Cancel();
        previous?.Dispose();
        _ = RestartTransportForSeekAsync(mediaPosition, forceResume, generation, cts, ct, pendingCopy, fast, landing);
    }

    private async Task RestartTransportForSeekAsync(
        double mediaPosition,
        bool forceResume,
        long generation,
        CancellationTokenSource ownerCts,
        CancellationToken ct,
        PlaybackTransportPlan? pendingCopy,
        bool fast,
        Action<double?>? landing)
    {
        var loadingOwner = _playbackCts;
        var gateEntered = false;
        var loadStarted = false;
        var reconcileSubtitles = false;
        var refusedSeek = false;
        // A refusal can release EOF before the deferred sidecar even starts reading.
        using var hold = HoldEpisodeClose();
        PlaybackManager? manager = null;
        PlaybackStartResponse? survivingSession = null;
        MpvPlayer? reloadingPlayer = null;
        try
        {
            // Wait outside the restart gate: a no-op invalidation may itself
            // reconcile subtitles. Superseding scrubs cancel this wait as usual.
            while (true)
            {
                await _transportRestartGate.WaitAsync(ct).ConfigureAwait(false);
                if (_copyInvalidation is not { } invalidation) break;
                _transportRestartGate.Release();
                pendingCopy = await invalidation.WaitAsync(ct).ConfigureAwait(false);
                if (pendingCopy == null || !ReferenceEquals(loadingOwner, _playbackCts)) return;
            }
            gateEntered = true;
            ct.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _seekRestartGeneration) || !ReferenceEquals(ownerCts, Volatile.Read(ref _seekRestartCts)))
                return;

            manager = _playbackManager
                ?? throw new InvalidOperationException("The playback session is no longer active.");
            var session = manager.CurrentSession
                ?? throw new InvalidOperationException("The playback session is no longer active.");
            survivingSession = session;
            var version = Versions.FirstOrDefault(v => v.FileId == session.MediaFileId)
                ?? throw new InvalidOperationException("The active media version is no longer available.");
            var loadedPlan = _activeTransportPlan
                ?? throw new InvalidOperationException("The active playback transport is unknown.");
            var mpv = _mpv
                ?? throw new InvalidOperationException("The player is no longer active.");
            // The previous seek may have retired during a confirmed refusal's retry
            // delay. Recheck its exact copy under the gate, before sending a new replan.
            var source = ToSessionPosition(mediaPosition);
            if (ReferenceEquals(pendingCopy, loadedPlan) && loadedPlan.ContainsPlannedCopyPosition(source) &&
                HasCopyAuthority(loadedPlan) &&
                _nativeOutputOwner is { } output && ReferenceEquals(output.Plan, loadedPlan) &&
                ReferenceEquals(output.Session, session) && OwnsNativeOutput(output))
            {
                var position = PlaybackTimeline.ToPlayerTime(source, _timelineOffsetSeconds);
                // Submission publishes a plan before mpv can seek it. Hand the target
                // to this exact load without retiring its busy claim or watchdog.
                lock (output)
                {
                    if (output.InitializingCopy || (!output.FileLoaded && Volatile.Read(ref _fileLoadTimeoutCts) != null))
                    {
                        output.PendingCopySeek = (mediaPosition, position, fast, forceResume);
                        output.CompanionLanding = landing;
                        landing = null;
                        _transportStartPosition = mediaPosition;
                        if (forceResume) _restorePausedAfterLoad = false;
                        return;
                    }
                }
                if (output.FileLoaded && mpv.IsCurrentInput(output.Url))
                {
                    if (ReleaseRefusedSeekBusy(generation) && loadingOwner != null)
                        App.MainWindowInstance?.HideLoadingOverlay(loadingOwner);
                    // A refused reanchor carried the old EOF forward. This local
                    // successor commits the seek without a new FILE_LOADED.
                    RetireEpisodeEnd();
                    SeekLoadedTransport(mpv, mediaPosition, position, fast, forceResume, landing);
                    landing = null;
                    reconcileSubtitles = true;
                    goto ReconcileAfterSeek;
                }
            }
            var wasPaused = CaptureUserPausedState();

            lock (_playbackBusyLock)
            {
                // A canceled play may already have abandoned its drain before we claim busy.
                if (generation != Volatile.Read(ref _seekRestartGeneration)) return;
                SetSwitchingContent(true);
                _qualitySwitchActive = false;
                IsLoading = true;
                _seekRestartBusyRevision = _playbackBusyRevision;
                _seekRestartBusyGeneration = generation;
            }
            // The replan round trip precedes the load; a framed session shows
            // its transparent spinner for the whole reload, not only the load.
            if (ShowTransportReloading(mpv))
                reloadingPlayer = mpv;
            else if (loadingOwner != null)
                App.MainWindowInstance?.ShowLoadingOverlay(loadingOwner);
            var seekPaused = forceResume ? false : wasPaused;
            void PublishSeek()
            {
                manager.UpdatePosition(source, seekPaused);
                _ = ReportSeekProgressAsync(mediaPosition, seekPaused);
            }
            // Normally report in parallel with the replan. A completed book
            // must keep its end until the seek actually replaces the input.
            var completedBook = _completedAudiobook;
            if (completedBook == null) PublishSeek();

            // A superseded request can still replace the server's unmarked HLS transport.
            // While holding the restart gate, only undo this request's own invalidation.
            var invalidatingCopy = loadedPlan.TransportKind == PlaybackTransportKind.RemuxHls &&
                !ReferenceEquals(_invalidatedCopyPlan, loadedPlan);
            if (invalidatingCopy) _invalidatedCopyPlan = loadedPlan;
            try
            {
                session = await manager.ReplanSeekAsync(source, ct).ConfigureAwait(false);
            }
            catch (PlaybackPlanTerminalException terminal) when (terminal.Reason == DirectMediaRouting.DirectOnlyUnavailableReason)
            {
                // A seek re-anchor cannot move a regular session onto Direct. Stop with the switch action
                // instead of resuming a path the viewer no longer allows after every refused seek.
                if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _seekRestartGeneration) &&
                    ReferenceEquals(manager, _playbackManager) && ReferenceEquals(session, manager.CurrentSession) &&
                    !manager.CurrentSessionEnded)
                    EnterPlaybackTerminalState(terminal, mediaPosition, "seek-reanchor", seekPaused, session);
                return;
            }
            catch (Exception refusal) when (invalidatingCopy && refusal is
                PlaybackPlanTerminalException { ReplanPreservedTransport: true } or ApiException { ReplanPreservedTransport: true } or
                OperationCanceledException { InnerException: ApiException { ReplanPreservedTransport: true } })
            {
                // A queued successor owns the same playback but cannot deliver until
                // this gate is released. Teardown or a different session cannot inherit it.
                var currentGeneration = !ct.IsCancellationRequested && generation == Volatile.Read(ref _seekRestartGeneration);
                var owner = Volatile.Read(ref _seekRestartCts);
                var canRestore = ReferenceEquals(owner, ownerCts)
                    ? currentGeneration
                    : owner is { IsCancellationRequested: false };
                if (canRestore && ReferenceEquals(loadingOwner, _playbackCts) &&
                    ReferenceEquals(manager, _playbackManager) && ReferenceEquals(session, manager.CurrentSession) &&
                    !manager.CurrentSessionMissing && !manager.CurrentSessionEnded &&
                    ReferenceEquals(loadedPlan, _activeTransportPlan))
                    _invalidatedCopyPlan = null;
                throw;
            }
            version = Versions.FirstOrDefault(v => v.FileId == session.MediaFileId)
                ?? version;
            var streamUrl = manager.StreamUrl
                ?? throw new InvalidOperationException("The replanned playback stream is unavailable.");
            var prepared = await PreparePlaybackTransportAsync(
                session,
                version,
                streamUrl,
                source,
                ct).ConfigureAwait(false);
            PlayMethod = session.PlayMethod;

            ct.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _seekRestartGeneration))
                return;

            ApplyPreparedTransport(prepared);
            BeginOwnedMpvLoad(prepared, restorePaused: _idleRemuxResume.IsReopening
                ? _idleRemuxResume.DesiredPaused : wasPaused && !forceResume, acceptLoad: null, landing: landing);
            loadStarted = true;
            if (completedBook != null)
            {
                if (ReferenceEquals(_completedAudiobook, completedBook)) _completedAudiobook = null;
                PublishSeek();
            }
            LogToFile("state_trace.txt", $"Seek restart: mediaPos={mediaPosition:F3} transport={prepared.Plan.TransportKind}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || generation != Volatile.Read(ref _seekRestartGeneration))
        {
            // Superseded by a newer seek or playback teardown.
        }
        catch (PlaybackSessionEndedException ended) when (manager?.CurrentSessionEnded == true)
        {
            // A seek (or the resume of an idle remux) whose replan learns the server ended the session: the player leaves
            // (OnPlaybackSessionEnded) instead of reporting a failed seek or recovering into a fresh attempt.
            LogToFile("state_trace.txt", $"Seek restart stopped: the server ended the session ({ended.Reason}).");
            _idleRemuxResume.Reset();
        }
        catch (Exception ex) when (
            (ex is PlaybackPlanTerminalException terminal && PlaybackFailureDescription.IsAccountLimitReason(terminal.Reason)) ||
            (ex is ApiException api && PlaybackFailureDescription.IsAccountLimitReason(api.ErrorCode)))
        {
            if (generation == Volatile.Read(ref _seekRestartGeneration))
            {
                LogToFile("player_seek_error.txt", ex.ToString());
                if (_idleRemuxResume.IsReopening)
                {
                    // The idle response is no longer usable, unlike a refused
                    // seek on a healthy stream. Keep the explicit retry surface.
                    EnterPlaybackTerminalState(ex, mediaPosition, "idle-remux-resume", _idleRemuxResume.DesiredPaused);
                }
                else
                {
                    refusedSeek = reconcileSubtitles = !loadStarted;
                    // A refused replan leaves the current transport and its
                    // pause state intact. Retrying the seek must not report
                    // that healthy plan as a playback failure.
                    if (ReleaseRefusedSeekBusy(generation) && loadingOwner != null)
                        App.MainWindowInstance?.HideLoadingOverlay(loadingOwner);
                    var (title, detail) = DescribePlaybackError(ex);
                    ErrorMessage = detail;
                    ShowNotice(title, detail, "error");
                }
            }
        }
        catch (Exception ex)
        {
            if (generation == Volatile.Read(ref _seekRestartGeneration))
            {
                var released = ReleaseRefusedSeekBusy(generation);
                LogToFile("player_seek_error.txt", ex.ToString());
                if (released && loadingOwner != null)
                    App.MainWindowInstance?.HideLoadingOverlay(loadingOwner);
                App.MainWindowInstance?.DispatcherQueue?.TryEnqueue(() =>
                    _mpv?.ShowOsdText("Seek failed", 2500));
                if (_idleRemuxResume.IsReopening)
                {
                    _recoveryPauseIntentOverride = _idleRemuxResume.DesiredPaused;
                    _ = RecoverInterruptedStreamAsync(mediaPosition, "idle-remux-resume");
                }
                else refusedSeek = reconcileSubtitles = !loadStarted;
            }
        }
        finally
        {
            // An exit that submitted no load retires its spinner before the
            // gate admits the next restart's claim.
            if (!loadStarted)
                reloadingPlayer?.SendScriptMessage("osc-set-transport-reloading", "false");
            if (gateEntered)
                _transportRestartGate.Release();
            if (ReferenceEquals(Interlocked.CompareExchange(ref _seekRestartCts, null, ownerCts), ownerCts))
                ownerCts.Dispose();
            if (!loadStarted) landing?.Invoke(null);
        }
        if (refusedSeek && !ct.IsCancellationRequested && generation == Volatile.Read(ref _seekRestartGeneration) &&
            manager != null && ReferenceEquals(manager, _playbackManager) && ReferenceEquals(survivingSession, manager.CurrentSession))
        {
            RestoreRefusedEpisodeEnd();
            ResumeInterruptedNextUpRead();
        }
        // Burn-in reconciliation can re-enter the restart gate and drain the
        // seek owner. Release both before consuming a choice with no load.
    ReconcileAfterSeek:
        if (reconcileSubtitles && !ct.IsCancellationRequested &&
            generation == Volatile.Read(ref _seekRestartGeneration) && manager != null)
            await ReconcileDeferredSubtitleSelectionAsync(manager, survivingSession);
    }

    private async Task ReportSeekProgressAsync(double mediaPosition, bool paused)
    {
        var manager = _playbackManager;
        if (manager?.SessionId == null)
            return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await manager.ReportProgressNowAsync(ToSessionPosition(mediaPosition), paused, cts.Token)
                .ConfigureAwait(false);
            if (IsAudiobook)
                await ReportAudiobookProgressAsync(mediaPosition, force: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Seek progress report failed: {ex.Message}");
        }
    }

    private void CancelPendingTransportRestarts()
    {
        _idleRemuxResume.Reset();
        CancellationTokenSource? cts;
        lock (_playbackBusyLock)
        {
            Interlocked.Increment(ref _seekRestartGeneration);
            cts = Interlocked.Exchange(ref _seekRestartCts, null);
        }
        if (cts == null) return;
        // A retired seek restart submits no load; its spinner retires with it.
        _mpv?.SendScriptMessage("osc-set-transport-reloading", "false");
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private void ReleaseAbandonedSeekBusy()
    {
        var wasAudiobookPaused = IsAudiobook && IsAudiobookPaused;
        lock (_playbackBusyLock)
        {
            // A submitted native load or another busy claim owns its own completion.
            if (_closing || _seekRestartBusyRevision != _playbackBusyRevision ||
                Volatile.Read(ref _seekRestartCts) != null) return;
            SetSwitchingContent(false);
            IsLoading = false;
            _seekRestartBusyRevision = null;
            if (_playbackCts is { } loadingOwner)
                App.MainWindowInstance?.HideLoadingOverlay(loadingOwner);
        }
        NotifyAudiobookPauseChange(wasAudiobookPaused);
    }

    private Task CancelAndDrainTransportRestartsAsync(CancellationToken ct = default)
    {
        CancelPendingTransportRestarts();
        return DrainTransportRestartsAsync(ct);
    }

    private async Task DrainTransportRestartsAsync(CancellationToken ct)
    {
        await _transportRestartGate.WaitAsync(ct).ConfigureAwait(false);
        _transportRestartGate.Release();
    }

    private void CancelPendingPlayRequest()
    {
        _livePlaybackSettings.Cancel();
        RetireNativeMenus();
        Interlocked.Increment(ref _playRequestGeneration);
        var cts = Interlocked.Exchange(ref _playRequestCts, null);
        if (cts == null)
            return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private async Task CancelAndDrainPlayRequestAsync()
    {
        CancelPendingPlayRequest();
        await _playRequestGate.WaitAsync().ConfigureAwait(false);
        _playRequestGate.Release();
    }

    // ── Subtitle appearance bridge (B55 follow-up) ──────────────────────

    /// <summary>
    /// Cached subtitle appearance settings. Applied to mpv on every fresh
    /// initialize (so the next file starts with the right styling) and
    /// pushed live by <see cref="ApplySubtitleAppearance"/> whenever the
    /// user saves on the SettingsPage.
    /// </summary>
    private Core.Models.Settings.SubtitleAppearance? _subtitleAppearance;

    /// <summary>
    /// Push the given subtitle appearance to mpv's sub-* properties. Safe
    /// to call at any time; if mpv isn't initialized yet the settings are
    /// cached and applied on the next initialization.
    /// </summary>
    public void ApplySubtitleAppearance(Core.Models.Settings.SubtitleAppearance appearance)
    {
        if (HasRemoteAuthority) return;
        ApplySubtitleAppearance(appearance, _localAuthority, _localAuthority.ApiClient.CaptureContext());
    }

    public void ApplySubtitleAppearance(Core.Models.Settings.SubtitleAppearance appearance,
        PlaybackAuthorityScope authority, ApiRequestContext context)
    {
        if (!ReferenceEquals(authority, _activeAuthority) || !authority.ApiClient.IsCurrentContext(context)) return;
        _subtitleAppearance = appearance.Clone();
        if (_mpv != null) PushSubtitleAppearanceToMpv(_subtitleAppearance);
    }

    private void PushSubtitleAppearanceToMpv(Core.Models.Settings.SubtitleAppearance a)
    {
        if (_mpv == null) return;
        try
        {
            // Font size — map the webui step names to mpv pixel sizes.
            // mpv's sub-font-size is a point value (~48 is typical default).
            int fontSize = a.FontSize switch
            {
                "small" => 36,
                "large" => 64,
                "xlarge" => 80,
                "xxlarge" => 96,
                _ => 48, // medium / unknown
            };
            _mpv.SetProperty("sub-font-size", fontSize.ToString());

            // Font family — map to mpv's font family names.
            string fontName = a.FontFamily switch
            {
                "serif" => "Serif",
                "monospace" => "Monospace",
                _ => "Sans",
            };
            _mpv.SetProperty("sub-font", fontName);

            // Font color — mpv accepts "#RRGGBB" (alpha defaults to FF).
            var textAlpha = (int)Math.Round(Math.Clamp(a.TextOpacity, 1, 100) * 2.55);
            _mpv.SetProperty("sub-color", DimSubtitleColor($"#{textAlpha:X2}{NormalizeHex(a.FontColor).TrimStart('#')}"));

            // Background color + opacity. mpv uses "#AARRGGBB" where AA is
            // hex alpha (0x00 = transparent, 0xFF = opaque).
            if (a.BackgroundStyle == "box")
            {
                int alpha = Math.Clamp((int)Math.Round(a.BackgroundOpacity * 2.55), 0, 255);
                string bgHex = NormalizeHex(a.BackgroundColor);
                // Strip leading "#" and prepend alpha.
                string argb = $"#{alpha:X2}{bgHex.TrimStart('#')}";
                _mpv.SetProperty("sub-back-color", DimSubtitleColor(argb));
                _mpv.SetProperty("sub-border-size", "0");
                _mpv.SetProperty("sub-shadow-offset", "0");
            }
            else if (a.BackgroundStyle == "outline")
            {
                // Fully transparent background, heavy border.
                _mpv.SetProperty("sub-back-color", "#00000000");
                _mpv.SetProperty("sub-border-size", "3");
                _mpv.SetProperty("sub-border-color", DimSubtitleColor($"#FF{NormalizeHex(a.TextOutlineColor).TrimStart('#')}"));
                _mpv.SetProperty("sub-shadow-offset", "0");
            }
            else if (a.BackgroundStyle == "shadow")
            {
                _mpv.SetProperty("sub-back-color", "#00000000");
                _mpv.SetProperty("sub-border-size", "0");
                _mpv.SetProperty("sub-shadow-offset", "2");
                _mpv.SetProperty("sub-shadow-color", DimSubtitleColor("#80000000"));
            }
            else // "none"
            {
                _mpv.SetProperty("sub-back-color", "#00000000");
                _mpv.SetProperty("sub-border-size", "0");
                _mpv.SetProperty("sub-shadow-offset", "0");
            }

            // Independent text outline that stacks with the background style.
            if (a.TextOutline)
            {
                _mpv.SetProperty("sub-border-size", "2");
                _mpv.SetProperty("sub-border-color", DimSubtitleColor($"#FF{NormalizeHex(a.TextOutlineColor).TrimStart('#')}"));
            }

            // Position (bottom / lower-third / top).
            _mpv.SetProperty("sub-align-y", a.Position == "top" ? "top" : "bottom");
            if (a.Position == "lower-third")
                _mpv.SetProperty("sub-margin-y", "160");
            else
                _mpv.SetProperty("sub-margin-y", "22");
        }
        catch (Exception ex) { LogToFile("state_trace.txt", $"ApplySubtitleAppearance error: {ex.Message}"); }
        PushImageSubtitlePeak(_mpv);
    }

    private static string NormalizeHex(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return "#FFFFFF";
        if (!hex.StartsWith("#")) hex = "#" + hex;
        return hex.ToUpperInvariant();
    }

    // ── Per-series subtitle / audio preference persistence ─────────────

    /// <summary>
    /// For series episodes the prefs key is the series_id; for movies it's
    /// the content_id. Matches the webui convention and what the server
    /// looks up on the next play.
    /// </summary>
    private string? GetPrefsKey()
    {
        // Watching a channel changes nothing the library remembers of a title.
        if (_tvProgram != null) return null;
        var wd = _playbackManager?.WatchDetail;
        if (wd == null) return ContentId;
        if (!string.IsNullOrEmpty(wd.SeriesId)) return wd.SeriesId;
        return ContentId;
    }

    /// <summary>
    /// Change the active subtitle track AND persist the user's choice so
    /// subsequent episodes / resumes default to the same language + mode.
    /// Pass <c>mpvTrackIndex=0</c> to disable subtitles entirely (mode=off).
    /// </summary>
    public async Task SetSubtitleTrackAndPersistAsync(int mpvTrackIndex, string? language)
        => await SetSubtitleTrackAndPersistAsync(mpvTrackIndex, language, null);

    /// <summary>
    /// Variant that carries the full <see cref="SubtitleTrackInfo"/> so the
    /// server can store a track signature (source/codec/label/forced/HI) —
    /// matches upstream <c>WatchPage.handleSubtitleChanged</c>. On the next
    /// play the server will re-resolve to the same subtitle even if indices
    /// shifted due to a remux/transcode swap.
    /// </summary>
    public async Task SetSubtitleTrackAndPersistAsync(int mpvTrackIndex, string? language, SubtitleTrackInfo? track)
        => await TrySetSubtitleTrackAndPersistAsync(mpvTrackIndex, language, track);

    private async Task<bool> TrySetSubtitleTrackAndPersistAsync(int mpvTrackIndex, string? language, SubtitleTrackInfo? track,
        bool claimActivation = true, Func<bool>? acceptActivation = null, SubtitleOperationOwner? currentOwner = null)
    {
        var mpv = _mpv;
        var manager = _playbackManager;
        var ownerToken = _authorityLifetimeCts.Token;
        if (mpv == null || _closing || currentOwner?.IsCurrent == false || currentOwner?.HasCurrentSubtitleChoice == false ||
            acceptActivation?.Invoke() == false) return false;
        // An open menu still belongs to the outgoing file until its inventory
        // is republished. Never interpret those indices in the replacement file.
        if (mpvTrackIndex > 0 && !IsSubtitleMenuCurrent())
        {
            ShowSubtitleSelectionUnavailable();
            return false;
        }
        if (mpvTrackIndex <= 0) track = null;
        if (track != null && _playbackManager?.CurrentSession?.SubtitleUrls.Contains(track) != true)
        {
            ShowSubtitleSelectionUnavailable();
            return false;
        }
        if (track?.Unplayable == true || track != null &&
            _playbackManager?.CurrentSession?.SubtitleUrls.Any(t => t.Index == track.Index && t.Unplayable) == true) return false;
        if (mpvTrackIndex > 0 && (track == null ||
            !_switchingContent && !IsLoading && !HasSubtitleSelectionRoute(track)))
        {
            ShowSubtitleSelectionUnavailable();
            return false;
        }
        // Retire the temporary helper pause before taking the selection locks.
        if (claimActivation) RetireLiveSubtitleBufferForManualSelection();
        var authority = _activeAuthority;
        var preferenceIdentity = authority.ApiClient.CaptureIdentityContext();
        var preference = new SubtitlePreferenceOwner(authority, authority.ApiClient.CaptureContext(), manager,
            manager?.CurrentSession?.MediaFileId, GetPrefsKey(), ownerToken) { OperationOwner = currentOwner, Identity = preferenceIdentity };
        var choice = BeginSubtitleSelection();
        using var preflight = new SubtitlePreflight(this, choice);
        choice.Context = preference.Context;
        choice.PreferenceOwner = preference;
        choice.RequestedTrack = track;
        choice.SourceFile = manager?.CurrentSession?.MediaFileId;
        choice.PlayRequest = Volatile.Read(ref _playRequestGeneration);
        choice.Content = ContentId;
        var selectionLoadGeneration = Volatile.Read(ref _loadedMediaInitGeneration);
        bool CurrentPreflightChoice() => IsCurrentSubtitleChoice(choice) && ReferenceEquals(mpv, _mpv) &&
            currentOwner?.IsCurrent != false && currentOwner?.HasCurrentSubtitleChoice != false &&
            (acceptActivation?.Invoke() ?? true);
        var deferLocalSelection = _switchingContent || IsLoading || _subtitleVersionSwitchActive;
        // Even a pick queued during a switch must verify text readiness before
        // it can retire the currently burned-in transport.
        if (track != null && (!deferLocalSelection || manager?.CurrentSession?.IsSubtitleBurnedIn == true))
        {
            while (true)
            {
                var readLoadGeneration = Volatile.Read(ref _loadedMediaInitGeneration);
                var readInitialization = Volatile.Read(ref _loadedMediaInitCts);
                var readSidecarGeneration = CurrentSubtitleSidecarGeneration();
                var readSession = manager?.CurrentSession;
                var readOutcome = await PrefetchSubtitleSidecarForSelectionAsync(track, CurrentPreflightChoice);
                if (!CurrentPreflightChoice()) return false;
                // FILE_LOADED releases the busy flags before it publishes its
                // initializer, so a waiting pick can resume inside that
                // generation and have this read retired by LoadSubtitles. That
                // cleanup is not a failed viewer choice here either.
                // LoadSubtitles cancels the read before it advances the sidecar
                // generation, and the initializer's own read of the grant it
                // reapplies replaces this one without advancing it at all.
                if (readLoadGeneration != Volatile.Read(ref _loadedMediaInitGeneration) ||
                    readInitialization != null && readSidecarGeneration != CurrentSubtitleSidecarGeneration() ||
                    readInitialization != null && readOutcome == SubtitlePrefetchOutcome.Retired ||
                    !ReferenceEquals(readSession, manager?.CurrentSession))
                {
                    // Cancel the old file/grant read, retaining the latest
                    // manual intent across a compatible quality/burn-in reload.
                    while (CurrentPreflightChoice() && (_switchingContent || IsLoading || Volatile.Read(ref _loadedMediaInitCts) != null))
                        await Task.Delay(50);
                    if (!CurrentPreflightChoice()) return false;
                    track = ResolveReloadSubtitleChoice(track, choice.SourceFile);
                    if (track == null || !HasSubtitleSelectionRoute(track))
                    {
                        ShowSubtitleSelectionUnavailable();
                        return false;
                    }
                    choice.RequestedTrack = track;
                    selectionLoadGeneration = Volatile.Read(ref _loadedMediaInitGeneration);
                    continue;
                }
                if (ResolveReloadSubtitleChoice(track, choice.SourceFile) == null)
                {
                    ShowSubtitleSelectionUnavailable();
                    return false;
                }
                if (IsSubtitleReadFailure(readOutcome) || readOutcome == SubtitlePrefetchOutcome.Retired)
                {
                    // This pre-acceptance pick may have retired a reload's
                    // unfinished selection. Reconcile its tentative highlight
                    // with the SID actually applied, without touching a newer pick.
                    if (!RestoreExecutedSubtitleSelection(reapply: false, currentSelection: CurrentPreflightChoice)) return false;
                    ShowSubtitleReadFailure(readOutcome == SubtitlePrefetchOutcome.Retired ? SubtitlePrefetchOutcome.Error : readOutcome);
                    return false;
                }
                break;
            }
        }
        if (!CurrentPreflightChoice()) return false;
        // A replan can replace the inventory while the sidecar read awaits.
        // Validate against the current grant before recording any intent.
        if (track != null)
        {
            track = ResolveReloadSubtitleChoice(track, choice.SourceFile);
            if (track == null || !_switchingContent && !IsLoading && !HasSubtitleSelectionRoute(track))
            {
                ShowSubtitleSelectionUnavailable();
                return false;
            }
        }
        var selectionSession = manager?.CurrentSession;
        var selectionFileId = selectionSession?.MediaFileId;
        var selectionIdentity = authority.ApiClient.CaptureIdentityContext();
        var selectionPlayGeneration = Volatile.Read(ref _playRequestGeneration);
        var selectionRoomGeneration = Volatile.Read(ref _roomPlaybackGeneration);
        object selectionActivationIntent;
        PlaybackManager.SubtitleSelectionIntent? admittedIntent = null;
        PlaybackStartResponse? admittedSession = null;
        var selectedSubtitleIndex = track?.Index ?? -1;
        var preferenceOwner = preference with { MediaFileId = selectionFileId };
        deferLocalSelection = _switchingContent || IsLoading || _subtitleVersionSwitchActive;
        SubtitleReadOperation? retiredRead;
        lock (_subtitleTrackStateLock)
        lock (manager?.SubtitleInventorySyncRoot ?? _subtitleTrackStateLock)
        {
            // A refresh can retire or reindex the clicked row while this call
            // waits for the lock. Refuse before changing intent or pending state.
            if (!CurrentPreflightChoice()) return false;
            if (!ReferenceEquals(manager, _playbackManager) ||
                !ReferenceEquals(selectionSession, manager?.CurrentSession) ||
                track != null && (track.Unplayable || selectionSession?.SubtitleUrls.Contains(track) != true))
            {
                ShowSubtitleSelectionUnavailable();
                return false;
            }
            // A refresh can reindex this exact row while admission waits.
            selectedSubtitleIndex = track?.Index ?? -1;
            retiredRead = Interlocked.Exchange(ref _subtitleReadOperation, null);
            _pendingLegacySubtitleSelection = null;
            Interlocked.Increment(ref _legacySubtitleChoiceVersion);
            if (currentOwner == null) Interlocked.Increment(ref _manualSubtitleChoiceVersion);
            if (claimActivation) Interlocked.Exchange(ref _subtitleActivationIntent, new object());
            selectionActivationIntent = Volatile.Read(ref _subtitleActivationIntent);
            preferenceOwner = preferenceOwner with
            {
                PreviousIntent = _pendingSubtitlePreferenceOwner?.PreviousIntent ??
                    CurrentInitialSubtitleOwner()?.PreviousIntent ?? manager?.CaptureLocalSubtitleIntent(),
                FollowsVersionSwitch = selectedSubtitleIndex < 0 && _subtitleVersionSwitchActive,
                RequestedTrack = track,
            };
            _pendingExplicitInitialSubtitleOwner = null;
            _pendingAutomaticSubtitleSelection = null;
            _pendingSubtitlePreferenceIndex = selectedSubtitleIndex;
            _pendingSubtitlePreferenceOwner = preferenceOwner;
            _pendingInitialSubtitleFileId = selectionFileId;
        }
        // Cancel only the operation detached by this accepted admission. A
        // later owner can install its own read while callbacks retire outside
        // the state lock; rejected old attachments never cancel that successor.
        retiredRead?.Cancel();
        bool CurrentReadChoice() => IsCurrentSubtitleChoice(choice) && !_closing && !ownerToken.IsCancellationRequested &&
            ReferenceEquals(preferenceOwner, _pendingSubtitlePreferenceOwner) && ReferenceEquals(authority, _activeAuthority) &&
            authority.ApiClient.IsCurrentContext(preferenceOwner.Context) && ReferenceEquals(manager, _playbackManager) && ReferenceEquals(mpv, _mpv) &&
            currentOwner?.IsCurrent != false && currentOwner?.HasCurrentSubtitleChoice != false &&
            (acceptActivation?.Invoke() ?? true);
        void RetireReadChoice()
        {
            lock (_subtitleTrackStateLock)
            {
                if (!ReferenceEquals(preferenceOwner, _pendingSubtitlePreferenceOwner)) return;
                _pendingSubtitlePreferenceOwner = null; _pendingSubtitlePreferenceIndex = null;
            }
        }
        // Pending text is a draft until readable. It cannot replace the applied
        // manager intent when a busy/error/profile-retired read never executes.
        if (track != null && !IsUnsupportedBitmapSubtitle(track) && !deferLocalSelection)
        {
            while (true)
            {
                var readGeneration = Volatile.Read(ref _loadedMediaInitGeneration);
                var readInitialization = Volatile.Read(ref _loadedMediaInitCts);
                var readSidecarGeneration = CurrentSubtitleSidecarGeneration();
                var readSession = manager?.CurrentSession;
                var readOutcome = await PrefetchSubtitleSidecarForSelectionAsync(track, CurrentReadChoice);
                if (!CurrentReadChoice()) { RetireReadChoice(); return false; }
                // LoadSubtitles also retires reads within an already published
                // initializer generation. That cleanup is not a failed viewer
                // choice: retain the draft until this file finishes initializing.
                // The same holds when that initializer retires the read without a
                // new sidecar generation, as its read of the prior grant does.
                if (readGeneration != Volatile.Read(ref _loadedMediaInitGeneration) ||
                    readInitialization != null && readSidecarGeneration != CurrentSubtitleSidecarGeneration() ||
                    readInitialization != null && readOutcome == SubtitlePrefetchOutcome.Retired ||
                    !ReferenceEquals(readSession, manager?.CurrentSession))
                {
                    while (CurrentReadChoice() && (_switchingContent || IsLoading || Volatile.Read(ref _loadedMediaInitCts) != null))
                        await Task.Delay(50);
                    if (!CurrentReadChoice()) { RetireReadChoice(); return false; }
                    var currentSession = manager?.CurrentSession;
                    if (currentSession?.MediaFileId != selectionFileId) { RetireReadChoice(); return false; }
                    track = ResolveCurrentSubtitleChoice(track, selectionFileId);
                    if (track == null || !HasSubtitleSelectionRoute(track)) { RetireReadChoice(); return false; }
                    selectedSubtitleIndex = track.Index;
                    selectionLoadGeneration = Volatile.Read(ref _loadedMediaInitGeneration);
                    continue;
                }
                if (readOutcome == SubtitlePrefetchOutcome.Retired)
                {
                    // Sync cleanup can retire the read without superseding the
                    // manual choice or loading a replacement file.
                    lock (_subtitleTrackStateLock)
                    {
                        if (!CurrentReadChoice()) { RetireReadChoice(); return false; }
                        RetireReadChoice();
                        ShowSubtitleReadFailure(SubtitlePrefetchOutcome.Error);
                    }
                    return false;
                }
                if (IsSubtitleReadFailure(readOutcome))
                {
                    lock (_subtitleTrackStateLock)
                    {
                        if (!CurrentReadChoice()) { RetireReadChoice(); return false; }
                        RetireReadChoice(); ShowSubtitleReadFailure(readOutcome);
                    }
                    return false;
                }
                break;
            }
        }
        if (!CurrentReadChoice()) { RetireReadChoice(); return false; }
        lock (_subtitleTrackStateLock)
        lock (manager?.SubtitleInventorySyncRoot ?? _subtitleTrackStateLock)
        {
            if (!CurrentReadChoice()) { RetireReadChoice(); return false; }
            selectionSession = manager?.CurrentSession;
            if (track != null)
            {
                track = ResolveCurrentSubtitleChoice(track, selectionFileId);
                if (track == null || !_switchingContent && !IsLoading && !HasSubtitleSelectionRoute(track))
                {
                    RetireReadChoice(); ShowSubtitleSelectionUnavailable(); return false;
                }
                selectedSubtitleIndex = track.Index;
                _pendingSubtitlePreferenceIndex = selectedSubtitleIndex;
            }
            if (manager != null && selectionSession != null &&
                (selectionSession.ProtocolVersion >= 3 || manager.CaptureLocalSubtitleIntent().HasSelection))
            {
                if (!manager!.TryRecordLocalSubtitleSelection(selectionSession, track))
                {
                    // A grant may reuse the index after this exact row was
                    // resolved. Admit the captured owner, never its ordinal.
                    RetireReadChoice(); ShowSubtitleSelectionUnavailable(); return false;
                }
                admittedIntent = manager.CaptureLocalSubtitleIntent();
                preferenceOwner = preferenceOwner with { RequestedIntent = admittedIntent, RequestedTrack = track };
                _pendingSubtitlePreferenceOwner = preferenceOwner;
                // PlaybackManager retains identity and rebinds it to each accepted
                // inventory. A raw pending index must not outrank that resolution.
                _pendingInitialServerSubtitleIndex = null;
            }
            else if (deferLocalSelection || _pendingInitialServerSubtitleIndex.HasValue)
                _pendingInitialServerSubtitleIndex = selectedSubtitleIndex;
            admittedSession = selectionSession;
            _activeSubtitleServerIndex = selectedSubtitleIndex;
            _pendingSubtitlePreferenceOwner = preferenceOwner;
            choice.PreferenceOwner = preferenceOwner;
            choice.RequestedTrack = track;
            choice.PreflightPending = false;
            choice.Accepted = true;
        }
        var wasPaused = CaptureUserPausedState();
        var position = CurrentMediaPosition;
        var transportReloadScheduled = false;
        var selectionExecuted = false;

        if (track == null && deferLocalSelection &&
            (manager?.CurrentSession?.IsSubtitleBurnedIn != true || _subtitleVersionSwitchActive))
        {
            // Off has no outgoing-file identity. A version replacement (or an
            // in-flight burn-in request) consumes the latest recorded intent.
            // An already accepted same-file burn-in plan must instead replan
            // now: clearing sid after its pending load cannot remove its pixels.
            MarkSubtitleSelectionDeferred(preferenceOwner);
            transportReloadScheduled = true;
        }
        else if (track != null && IsBurnedInSubtitle(manager?.CurrentSession, track))
        {
            // An accepted plan can composite text/ASS as well as bitmap tracks.
            selectionExecuted = true;
        }
        else if (track != null && IsUnsupportedBitmapSubtitle(track))
        {
            var result = await SetBitmapSubtitleBurnInAsync(track, expectedSession: admittedSession, currentOwner: currentOwner);
            if (result == SubtitleTransportResult.Superseded) return false;
            transportReloadScheduled = result == SubtitleTransportResult.ReloadScheduled;
        }
        else if (track != null)
        {
            // A text/PGS track cannot be layered over a stream that is
            // already burning a different bitmap track into the video. Replan
            // to the requested track and select it locally only
            // after the replacement file has loaded. Selecting it before
            // loadfile settles lets mpv discard the new sid and can briefly
            // resume stale frames from the outgoing transport.
            if (manager?.CurrentSession?.IsSubtitleBurnedIn == true)
            {
                var result = await SetBitmapSubtitleBurnInAsync(null, postLoadSubtitleIndex: track.Index,
                    expectedSession: admittedSession, postLoadTrack: track, currentOwner: currentOwner);
                if (result == SubtitleTransportResult.Superseded) return false;
                transportReloadScheduled = result == SubtitleTransportResult.ReloadScheduled;
            }
            else if (deferLocalSelection)
            {
                // The latest manual choice wins over an older pending choice,
                // but only FILE_LOADED may select or restore the new file.
                MarkSubtitleSelectionDeferred(preferenceOwner);
                transportReloadScheduled = true;
            }
            else
            {
                var sidecarGeneration = CurrentSubtitleSidecarGeneration();
                var loadedMediaGeneration = Volatile.Read(ref _loadedMediaInitGeneration);
                var readOutcome = await PrefetchSubtitleSidecarForSelectionAsync(track, CurrentReadChoice);
                // A newer selection owns the subtitle state and its preference.
                if (!CurrentReadChoice() ||
                    _activeSubtitleServerIndex != track.Index || !ReferenceEquals(manager, _playbackManager) ||
                    !ReferenceEquals(mpv, _mpv) || _closing || ownerToken.IsCancellationRequested ||
                    !ReferenceEquals(authority, _activeAuthority) ||
                    manager?.CurrentSession?.SubtitleUrls.Contains(track) != true) return false;
                if (CurrentSubtitleSidecarGeneration() != sidecarGeneration ||
                    Volatile.Read(ref _loadedMediaInitGeneration) != loadedMediaGeneration)
                {
                    // A file load replaced the subtitle tracks during the download. It
                    // applies the recorded selection and restores playback itself;
                    // its preference is saved only after that execution.
                    MarkSubtitleSelectionDeferred(preferenceOwner);
                    transportReloadScheduled = true;
                }
                else
                {
                    if (readOutcome == SubtitlePrefetchOutcome.Retired) return false;
                    if (IsSubtitleReadFailure(readOutcome))
                    {
                        lock (_subtitleTrackStateLock)
                        {
                            if (!CurrentReadChoice()) return false;
                            if (!RestoreExecutedSubtitleSelection(reapply: false, currentSelection: CurrentReadChoice)) return false;
                            ShowSubtitleReadFailure(readOutcome);
                        }
                        return false;
                    }
                    // The viewer may have paused or sought during the download.
                    wasPaused = CaptureUserPausedState();
                    position = CurrentMediaPosition;
                    selectionExecuted = SelectSubtitleTrackForOwner(track, CurrentReadChoice);
                }
            }
        }
        else if (manager?.CurrentSession?.IsSubtitleBurnedIn == true)
        {
            var result = await SetBitmapSubtitleBurnInAsync(null, expectedSession: admittedSession, currentOwner: currentOwner);
            if (result == SubtitleTransportResult.Superseded) return false;
            transportReloadScheduled = result == SubtitleTransportResult.ReloadScheduled;
        }
        else
        {
            if (deferLocalSelection)
            {
                MarkSubtitleSelectionDeferred(preferenceOwner);
                transportReloadScheduled = true;
            }
            else
            {
                lock (_subtitleTrackStateLock)
                {
                    if (!CurrentReadChoice()) return false;
                    mpv.SetSubtitleTrack(0);
                    selectionExecuted = mpv.GetPropertyDouble("sid") <= 0;
                }
            }
        }
        // BeginMpvLoad deliberately pauses the outgoing stream and FileLoaded
        // restores the captured user state. Never race that authority by
        // issuing Play/Pause while a replacement transport is still loading.
        if (transportReloadScheduled && admittedIntent != null)
        {
            lock (_subtitleTrackStateLock)
            {
                // Acceptance belongs to the retained logical choice, even when
                // its new file has another combined index. A newer manual/ABA
                // choice must never inherit this request's acknowledgement.
                if (!_closing && !ownerToken.IsCancellationRequested && _playbackTerminalState == null &&
                    ReferenceEquals(choice, Volatile.Read(ref _subtitleSelectionOperation)) && !choice.Token.IsCancellationRequested &&
                    ReferenceEquals(authority, _activeAuthority) && ReferenceEquals(manager, _playbackManager) &&
                    ReferenceEquals(mpv, _mpv) && manager?.CurrentSession != null &&
                    authority.ApiClient.IsCurrentIdentityContext(selectionIdentity) &&
                    selectionPlayGeneration == Volatile.Read(ref _playRequestGeneration) &&
                    selectionRoomGeneration == Volatile.Read(ref _roomPlaybackGeneration) &&
                    ReferenceEquals(selectionActivationIntent, Volatile.Read(ref _subtitleActivationIntent)) &&
                    manager?.CaptureLocalSubtitleIntent() == admittedIntent && (acceptActivation?.Invoke() ?? true))
                    return true;
            }
            return false;
        }
        if (_closing || _playbackTerminalState != null || ownerToken.IsCancellationRequested || !ReferenceEquals(authority, _activeAuthority) ||
            !ReferenceEquals(choice, Volatile.Read(ref _subtitleSelectionOperation)) || choice.Token.IsCancellationRequested ||
            !ReferenceEquals(manager, _playbackManager) || !ReferenceEquals(mpv, _mpv) ||
            !authority.ApiClient.IsCurrentIdentityContext(selectionIdentity) ||
            selectionPlayGeneration != Volatile.Read(ref _playRequestGeneration) ||
            selectionRoomGeneration != Volatile.Read(ref _roomPlaybackGeneration) ||
            !ReferenceEquals(selectionActivationIntent, Volatile.Read(ref _subtitleActivationIntent)) ||
            acceptActivation?.Invoke() == false ||
            (manager?.CurrentSession?.MediaFileId != selectionFileId && !preferenceOwner.FollowsVersionSwitch) ||
            _activeSubtitleServerIndex != (track?.Index ?? selectedSubtitleIndex)) return false;
        if (transportReloadScheduled || _switchingContent || IsLoading ||
            selectionLoadGeneration != Volatile.Read(ref _loadedMediaInitGeneration))
        {
            // The load worker consumes the recorded intent. It may already
            // have finished while prefetch was awaiting: do not refill its slot.
            return true;
        }
        lock (_subtitleTrackStateLock)
        {
            if (!CurrentReadChoice()) return false;
            if (!selectionExecuted)
            {
                RestoreExecutedSubtitleSelection(reapply: false);
                ShowSubtitleSelectionUnavailable();
                return false;
            }
            CommitExecutedSubtitleSelection(track);
            _pendingSubtitlePreferenceIndex = null;
            _pendingSubtitlePreferenceOwner = null;
        }
        RestorePlaybackStateAfterSubtitleChange(wasPaused, position, allowSeek: true);
        await CompleteExecutedSubtitleSelectionAsync(choice, track);
        CompleteStoredSubtitleReplacement(track);
        return true;
    }

    private readonly SemaphoreSlim _subtitlePreferenceSaveGate = new(1, 1);

    private bool MatchesSubtitlePreference(SubtitlePreferenceOwner owner, SubtitleTrackInfo? track)
        => ReferenceEquals(owner.Manager, _playbackManager) &&
           (owner.RequestedIntent is { } intent
               ? owner.Manager?.IsLocalSubtitleIntentSatisfied(intent, track) == true
               : ReferenceEquals(owner.RequestedTrack, track));

    // Called under the selection lock, only after execution. A grant that did
    // not satisfy the deferred pick retires it without saving an unrelated row.
    private SubtitlePreferenceOwner? ConsumeExecutedSubtitlePreference(SubtitleTrackInfo? track)
    {
        var owner = _pendingSubtitlePreferenceOwner;
        // A replacement initializer can execute the prior grant while a manual
        // draft is still awaiting readable bytes. It must leave that draft's
        // owner intact so its caller can re-resolve it after initialization.
        if (owner is { RequestedIntent: null, NeedsDeferredExecution: false, DeferredExecutionStarted: false } &&
            !MatchesSubtitlePreference(owner, track)) return null;
        _pendingSubtitlePreferenceIndex = null;
        _pendingSubtitlePreferenceOwner = null;
        return owner != null && MatchesSubtitlePreference(owner, track) ? owner : null;
    }

    private async Task<bool> SaveExecutedSubtitlePreferenceAsync(SubtitlePreferenceOwner? owner, SubtitleTrackInfo? track)
    {
        if (owner?.OperationOwner is {} operationOwner)
        {
            if (!operationOwner.IsCurrent) return false;
            var context = owner.Authority.ApiClient.CaptureContext();
            if (!operationOwner.IsCurrent) return false;
            owner = owner with { Context = context };
        }
        bool CurrentOwner() => owner != null && !string.IsNullOrEmpty(owner.Key) && !owner.Token.IsCancellationRequested &&
            ReferenceEquals(owner.Authority, _activeAuthority) && ReferenceEquals(owner.Manager, _playbackManager) &&
            owner.MediaFileId == _playbackManager?.CurrentSession?.MediaFileId &&
            owner.Authority.ApiClient.IsCurrentContext(owner.Context);
        if (owner == null || !CurrentOwner()) return false;
        using var saving = HoldEpisodeClose();
        var entered = false;
        try
        {
            // Once applied, a choice's save outlives newer pending picks. Keep
            // dispatched saves ordered so an older response cannot overwrite B.
            await _subtitlePreferenceSaveGate.WaitAsync(owner.Token);
            entered = true;
            if (!CurrentOwner()) return false;
            // Mirror derivePersistedSubtitleMode: index null ("Off") → "off";
            // any explicit track → "always". "auto" is never written here —
            // it's the default when no pref exists.
            bool off = track == null;
            var req = new SubtitlePreferenceRequest
            {
                SubtitleLanguage = (off ? "" : track?.Language) ?? "",
                SubtitleTrackIndex = track == null ? -1 : SubtitleAutoSelect.PlaybackPreferenceIndex(
                    track, owner.Manager?.CurrentSession, owner.Manager?.WatchDetail),
                SubtitleMode = off ? "off" : "always",
                TrackSignature = off || track == null ? null : new SubtitleTrackSignature
                {
                    Source = track.Source ?? "embedded",
                    Language = track.Language,
                    Codec = track.Codec,
                    Label = owner.Manager?.CurrentSession?.ProtocolVersion >= 3 ? track.NativeTitle : track.Label,
                    Forced = track.Forced,
                    HearingImpaired = track.HearingImpaired,
                },
            };
            await owner.Authority.PlaybackApi.SaveSubtitlePrefsAsync(owner.Context, owner.Key!, req, owner.Token);
            return true;
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"SaveSubtitlePrefs error: {ex.Message}");
            if (CurrentOwner() && ReferenceEquals(track, _executedSubtitleTrack))
                ShowNotice(AppStrings.Get("web.common.toast.subtitles.savePreferenceFailed", fallback: "Failed to save subtitle preference"),
                    "Captions are still applied, but your preference could not be saved. Select the subtitle again to retry.", "warning");
            return false;
        }
        finally { if (entered) _subtitlePreferenceSaveGate.Release(); }
    }

    private void RestorePlaybackStateAfterSubtitleChange(bool wasPaused, double position, bool allowSeek)
    {
        if (_mpv == null || _closing || _playbackManager?.CurrentSessionEnded == true || State == PlayerState.Idle) return;
        try
        {
            if (allowSeek && position > 0)
            {
                var current = CurrentMediaPosition;
                if (Math.Abs(current - position) > 2.5)
                {
                    var plan = _activeTransportPlan;
                    var sessionPosition = ToSessionPosition(position);
                    var inCopyWindow = plan?.ContainsPlannedCopyPosition(sessionPosition) == true;
                    var canCorrectLocally = CanUseLoadedTransport(plan) &&
                        (plan?.TransportKind == PlaybackTransportKind.DirectProgressive ||
                         (plan?.IsHls == true && _canSeekAnywhere) || inCopyWindow);
                    if (canCorrectLocally)
                    {
                        var playerPosition = PlaybackTimeline.ToPlayerTime(
                            sessionPosition,
                            _timelineOffsetSeconds);
                        if (playerPosition < 0)
                        {
                            QueueTransportRestartForSeek(position, forceResume: !wasPaused);
                            return;
                        }
                        // Restore the captured frame, not the preceding copy keyframe.
                        if (inCopyWindow) _mpv.Seek(playerPosition);
                        else _mpv.SeekFast(playerPosition);
                    }
                    else
                    {
                        // Sequential remux and incomplete copy-HLS timelines
                        // cannot seek in-place. Re-anchor only when subtitle
                        // attachment actually displaced playback, preserving
                        // the user's prior playing/paused state.
                        QueueTransportRestartForSeek(position, forceResume: !wasPaused);
                        return;
                    }
                }
            }

            if (wasPaused)
                _mpv.Pause();
            else
                _mpv.Play();

            IsPaused = wasPaused;
            UpdateDisplayWakeLock(!wasPaused && !_closing && State != PlayerState.Idle);
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Restore subtitle playback state failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Preserve viewer intent across buffering observations and transport changes.
    /// mpv reports cache waits separately: paused-for-cache can coexist with
    /// a viewer pause, but does not itself set the pause property.
    /// </summary>
    private bool CaptureUserPausedState()
    {
        // A switch queued during a subtitle replan must inherit the viewer's
        // intent even if the native player is still frozen by the old replan.
        if (_subtitleReplanPauseIntent is bool subtitlePause) return subtitlePause;
        lock (_liveSubtitleLock)
            if (_liveSubtitleResumeCts != null && _resumeAfterLiveSubtitleBuffer) return false;
        var mpv = _mpv;
        var paused = mpv?.IsPaused ?? IsPaused;
        // Native commands settle before their property events reach IsPaused.
        // Do not turn a completed helper pause into a new viewer pause intent.
        if (mpv != null && mpv.TryGetPropertyFlag("pause", out var nativePaused)) paused = nativePaused;
        // keep-open can set pause before either the EOF or pause notification
        // arrives. That pause must not follow a failed stream into its replacement.
        if (paused && mpv?.GetPropertyFlag("eof-reached") == true) return _pausedBeforeEof;
        return paused;
    }

    // ── State ────────────────────────────────────────────────────────────

    public PlayerState State { get; private set; } = PlayerState.Idle;

    public string? ContentId { get; private set; }
    public string Title { get; private set; } = "";
    public string? Subtitle { get; private set; }
    public double Position { get; private set; }
    public double Duration { get; private set; }
    public bool IsPaused { get; private set; } = true;
    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            lock (_playbackBusyLock)
            {
                if (value) ++_playbackBusyRevision;
                _isLoading = value;
            }
        }
    }
    public string? ErrorMessage { get; private set; }
    public string PlayMethod { get; private set; } = "";
    public string Resolution { get; private set; } = "";
    public double Volume { get; set; } = 100;
    public bool IsMuted { get; set; }
    public bool IsAudiobook { get; private set; }
    public string? AudiobookPosterUrl { get; private set; }
    public string? AudiobookAuthor { get; private set; }
    public string? AudiobookNarrator { get; private set; }

    public MpvPlayer? Mpv => _mpv;
    public PlaybackManager? Manager => _playbackManager;
    public WatchDetailResponse? WatchDetail => _playbackManager?.WatchDetail;
    public List<FileVersion> Versions { get; private set; } = [];
    public FileVersion? ActiveVersion => Versions.FirstOrDefault(v => v.FileId == (_playbackManager?.CurrentSession?.MediaFileId ?? 0));
    public IReadOnlyList<AudiobookChapterInfo> AudiobookChapters => BuildAudiobookChapters();
    public TimeRange? ActiveIntro => ActiveMarker("intro");
    public TimeRange? ActiveCredits => ActiveMarker("credits");
    public TimeRange? ActiveRecap => ActiveMarker("recap");
    public TimeRange? ActivePreview => ActiveMarker("preview");
    private TimeRange? ActiveMarker(string kind) => CurrentMarkerVersion?.MarkerSegments is { } segments
        ? PlaybackMarkerRanges.Active(segments, kind, Position, MarkerProvenanceFor(kind)) : MarkerTimingFor(kind);

    // ── Events ───────────────────────────────────────────────────────────

    public event Action<PlayerState>? StateChanged;
    public event Action? AudiobookPresentationChanged;
    public event Action<double>? AudiobookPlaybackRateChanged;
    public event Action? AudiobookSleepChanged;

    /// <summary>Fired after a new playback session is created on the server.
    /// Payload is the session UUID. Consumers like
    /// <see cref="WatchTogetherCoordinator"/> use this to attach the session
    /// to any active room so transport commands reach mpv.</summary>
    public event Action<string>? SessionStarted;
    private string? _announcedPlaybackSessionId;

    private void AnnouncePlaybackSession(string sessionId)
    {
        _announcedPlaybackSessionId = sessionId;
        InvokeSubscribersSafely(SessionStarted, sessionId, nameof(SessionStarted));
    }

    /// <summary>Raised when the native OSC Watch Party panel requests one of
    /// the same host actions exposed by the WebUI panel.</summary>
    public event Action<string>? WatchTogetherActionRequested;

    public void SetWatchTogetherOverlay(
        WatchTogetherRoomSnapshot? room,
        string connectionState = "disconnected",
        bool partyUpgrades = false)
    {
        _roomPartyUpgrades = room != null && partyUpgrades;
        SetCompanionRoom(room, connectionState);
        if (_mpv == null)
            return;
        UpdateRoomInputBindings();

        if (room == null || string.Equals(room.Phase, "ended", StringComparison.OrdinalIgnoreCase))
        {
            _mpv.SendScriptMessage("osc-native-party-scope", "");
            _mpv.SendScriptMessage("osc-set-watch-party", "null");
            return;
        }

        _mpv.SendScriptMessage("osc-native-party-scope", _nativeMenuOwner is { } nativeOwner && nativeOwner.IsCurrent() ? nativeOwner.Token : "");
        var payload = new
        {
            visible = true,
            code = room.Code,
            member_count = room.MemberCount,
            connection_state = connectionState,
            playback_state = room.PlaybackState,
            guest_control_policy = room.GuestControlPolicy,
            is_host = room.SelfCanManageRoom,
            can_control_transport = connectionState == "connected" && room.UpNext == null && !room.PreparationPending && room.SelfCanControlTransport,
            can_seek = connectionState == "connected" && room.CanSeek,
            guests_can_seek = room.GuestsCanSeek,
            party_upgrades = partyUpgrades,
            catching_up = room.SelfIgnoreWait || room.Members.Any(m => m.IsSelf && m.IsBuffering),
        };
        _mpv.SendScriptMessage("osc-set-watch-party", JsonSerializer.Serialize(payload));
    }

    /// <summary>Relays mpv's <c>paused-for-cache</c> state. Raised on the
    /// event-pump thread; overlay consumers must dispatch to UI. The overlay
    /// applies a 500ms debounce before showing any spinner so quick buffer
    /// recoveries don't flash chrome on screen.</summary>
    public event Action<bool>? BufferingChanged;

    public bool IsBufferingForCache => _mpv?.IsBufferingForCache ?? false;
    public bool IsPlaybackSurfaceForeground => _videoWindow?.IsForeground == true;
    public event Action<double>? PositionChanged;
    public event Action<double>? DurationChanged;
    public event Action<bool>? PauseChanged;
    public event Action? PlaybackEnded;
    private sealed record PlaybackProgressOwner(PlaybackManager Manager, ApiIdentityContext Identity,
        SettingsIdentityContext SettingsIdentity);
    private PlaybackProgressOwner? _playbackProgressOwner;
    private readonly object _progressSaveGate = new();
    private readonly List<(Task Save, ApiIdentityContext? Identity)> _profileProgressSaves = [];
    private Task _pendingProgressSave = Task.CompletedTask;
    /// <summary>Outstanding final writes belonging to the current local playback identity.</summary>
    public Task PendingProgressSave
    {
        get
        {
            lock (_progressSaveGate)
            {
                _profileProgressSaves.RemoveAll(entry => entry.Save.IsCompletedSuccessfully);
                return Task.WhenAll(_profileProgressSaves.Where(entry => entry.Identity is not { } owner
                    || _localAuthority.ApiClient.IsCurrentIdentityContext(owner)).Select(entry => entry.Save));
            }
        }
    }

    /// <summary>All final writes, including retired identities, required by a normal update close.</summary>
    internal Task AllPendingProgressSaves
    {
        // The last live session's stop is such a write too: without it its stream stays taken for a while.
        get { lock (_progressSaveGate) return Task.WhenAll(_pendingProgressSave, Volatile.Read(ref _liveStopping)); }
    }

    private ApiIdentityContext? ProgressIdentityFor(PlaybackManager? manager) =>
        _playbackProgressOwner is { } owner && ReferenceEquals(owner.Manager, manager) ? owner.Identity : null;

    private void TrackFinalProgressSave(Task save, ApiIdentityContext? identity, bool local)
    {
        lock (_progressSaveGate)
        {
            _pendingProgressSave = Task.WhenAll(_pendingProgressSave, save);
            _profileProgressSaves.RemoveAll(entry => entry.Save.IsCompleted);
            if (local) _profileProgressSaves.Add((save, identity));
        }
    }
    public event Action? ContentLoaded; // fired when file is loaded and decoding starts
    public event Action? MarkersChanged;
    public event Action? ChaptersChanged;
    /// <summary>
    /// Fired instead of <see cref="PlaybackEnded"/> when the current episode
    /// finishes AND a next episode is available (NextEpisode* fields are set).
    /// MainWindow uses this to show its "Up next" screen. If the user
    /// cancels, call <see cref="CancelPlayingNext"/>; if they accept, call
    /// <see cref="ContinuePlayingNextAsync"/>.
    /// </summary>
    public event Action<bool>? ShowPlayingNextRequested;
    public event Action? PostRollReturnRequested;

    public bool IsPostRollActive => _postRollActive;
    public bool IsPostRollVideoEnded => _postRollVideoEnded;
    public bool IsSwitchingContent => _playDrainPending || _switchingContent;

    // ── Next-episode metadata (set by ItemDetailPage before playback) ────

    private EpisodeNavigationSnapshot EpisodeNavigation => _episodeNavigation.Snapshot;
    public string? NextEpisodeContentId => IsShufflePlayback ? ShuffleNext?.ContentId : EpisodeNavigation.Next?.ContentId;
    public string? NextEpisodeTitle => IsShufflePlayback ? ShuffleNext?.Title : EpisodeNavigation.Next?.Title;
    public string? NextEpisodeSeriesTitle => IsShufflePlayback ? (ShuffleNext?.Type == "episode" ? ShuffleNext.SeriesTitle : ShuffleNext?.Title) : EpisodeNavigation.Next?.SeriesTitle;
    public string? NextEpisodePosterUrl => IsShufflePlayback ? (ShuffleNext?.Type == "episode" ? ShuffleNext.PosterUrl ?? ShuffleNext.BackdropUrl : ShuffleNext?.BackdropUrl) : EpisodeNavigation.Next?.PosterUrl;
    public string? NextEpisodeOverview => IsShufflePlayback ? ShuffleNext?.Overview : EpisodeNavigation.Next?.Overview;
    public string? NextEpisodeAirDate => IsShufflePlayback ? ShuffleNext?.AirDate ?? ShuffleNext?.ReleaseDate : EpisodeNavigation.Next?.AirDate;
    public string? NextEpisodeAirDateLabel => DateTimeDisplay.EpisodeAirDate(
        IsShufflePlayback ? ShuffleNext?.EpisodeLabels : EpisodeNavigation.Next?.EpisodeLabels, NextEpisodeAirDate);
    public string? NextEpisodeHeading => NextEpisodeAirDateLabel is not { } dateLabel
        ? NextEpisodeShownTitle
        : EpisodeLabels.WithTitle(dateLabel, IsShufflePlayback
            ? EpisodeLabels.OwnTitle(ShuffleNext?.EpisodeNumber, ShuffleNext?.Title)
            : EpisodeLabels.OwnTitle(EpisodeNavigation.Next?.EpisodeNumber, EpisodeNavigation.Next?.EpisodeTitle));
    /// <summary>The next title as the screen names it; <see cref="NextEpisodeTitle"/> stays as stored for a phone.</summary>
    private string? NextEpisodeShownTitle
    {
        get
        {
            if (IsShufflePlayback)
                return ShuffleNext is { } pick ? EpisodeLabels.DisplayTitle(pick.Type, pick.EpisodeNumber, pick.Title) : null;
            var next = EpisodeNavigation.Next;
            // The hint's label ends with the stored title; a placeholder "Episode N" is left off.
            return next is { SeasonNumber: { } season, EpisodeNumber: { } number, EpisodeTitle: { Length: > 0 } stored }
                && EpisodeLabels.OwnTitle(number, stored) is null ? $"S{season}:E{number}" : next?.Title;
        }
    }
    public int NextEpisodeRuntime => IsShufflePlayback ? Math.Clamp(ShuffleNext?.Runtime ?? 0, 0, int.MaxValue / 60) * 60 : EpisodeNavigation.Next?.RuntimeSeconds ?? 0;
    public bool? NextEpisodePlayed => IsShufflePlayback ? ShuffleNext?.UserState?.Played : EpisodeNavigation.Next?.Played;
    public bool? NextEpisodeIsInProgress => IsShufflePlayback ? ShuffleNext?.UserState?.IsInProgress : EpisodeNavigation.Next?.IsInProgress;
    public double? NextEpisodePositionSeconds => IsShufflePlayback ? ShuffleNext?.PositionSeconds : EpisodeNavigation.Next?.PositionSeconds;
    // Mirrors NextEpisodePosterUrl: a shuffle pick shown through its backdrop is protected by the backdrop's own flag.
    public bool? NextEpisodePosterIsEpisodeStill => IsShufflePlayback
        ? (ShuffleNext?.Type == "episode" && ShuffleNext.PosterUrl is not null ? ShuffleNext.PosterIsEpisodeStill : ShuffleNext?.BackdropIsEpisodeStill)
        : EpisodeNavigation.Next?.PosterIsEpisodeStill;
    public string? PreviousEpisodeContentId => EpisodeNavigation.PreviousContentId;

    public bool HasEpisodeNavigationForCurrentPlayback =>
        !IsShufflePlayback && IsCurrentPlaybackSeriesEpisode() &&
        _episodeNavigation.IsOwnedBy(ContentId);

    public bool HasNextEpisodeForCurrentPlayback =>
        IsShufflePlayback ? ShuffleNext != null : IsCurrentPlaybackSeriesEpisode() && _episodeNavigation.HasNextFor(ContentId);

    private bool IsCurrentPlaybackSeriesEpisode()
    {
        var detail = WatchDetail;
        return detail is not null && _tvProgram == null &&
               string.Equals(detail.Type, "episode", StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(detail.SeriesId) &&
               string.Equals(detail.ContentId, ContentId, StringComparison.Ordinal);
    }

    public void SetNextEpisodeHint(
        string ownerContentId,
        string nextContentId,
        string? title,
        string? seriesTitle,
        string? posterUrl,
        string? overview,
        string? airDate = null,
        int runtimeSeconds = 0,
        int? seasonNumber = null,
        int? episodeNumber = null,
        bool? played = null,
        bool? isInProgress = null,
        double? positionSeconds = null,
        bool? posterIsEpisodeStill = null,
        string? episodeLabels = null,
        string? episodeTitle = null)
    {
        _episodeNavigation.SetHint(
            ownerContentId,
            new EpisodeNavigationTarget(
                nextContentId,
                title,
                seriesTitle,
                posterUrl,
                overview,
                airDate,
                runtimeSeconds,
                seasonNumber,
                episodeNumber,
                played, isInProgress, positionSeconds, posterIsEpisodeStill, episodeLabels, episodeTitle));
    }

    // ── State transitions ────────────────────────────────────────────────

    public void SetAudiobookPresentation(MediaItemDetail item)
    {
        if (!item.Type.Equals("audiobook", StringComparison.OrdinalIgnoreCase))
            return;

        if (!ArtworkRungs.IsWider(item.PosterUrl, AudiobookPosterUrl))
            AudiobookPosterUrl = item.PosterUrl;
        AudiobookAuthor = JoinPeople(item.Audiobook?.Authors)
            ?? JoinCrew(item.Crew, "author");
        AudiobookNarrator = JoinPeople(item.Audiobook?.Narrators)
            ?? JoinCrew(item.Crew, "narrator");
        InvokeSubscribersSafely(AudiobookPresentationChanged, nameof(AudiobookPresentationChanged));
    }

    private async Task LoadAudiobookPresentationAsync(string contentId, CancellationToken ct)
    {
        try
        {
            var item = await _catalogApi.GetItemDetailAsync(contentId, ActiveLibraryId, ct, ArtworkSurface.AudiobookPlayer).ConfigureAwait(false);
            if (!ct.IsCancellationRequested && IsAudiobook &&
                string.Equals(ContentId, contentId, StringComparison.Ordinal))
            {
                SetAudiobookPresentation(item);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Audiobook presentation load failed: {ex.Message}");
        }
    }

    private static string? JoinPeople(IEnumerable<Core.Models.Home.AudiobookPerson>? people)
    {
        var names = people?
            .Select(person => person.Name?.Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return names?.Count > 0 ? string.Join(", ", names) : null;
    }

    private static string? JoinCrew(IEnumerable<CrewMember> crew, string job)
    {
        var names = crew
            .Where(member => member.Job.Equals(job, StringComparison.OrdinalIgnoreCase))
            .Select(member => member.Name?.Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return names.Count > 0 ? string.Join(", ", names) : null;
    }

    private IReadOnlyList<(FileVersion Version, double Start, double End)> BuildAudiobookParts()
    {
        var result = new List<(FileVersion Version, double Start, double End)>();
        var cursor = 0d;
        foreach (var version in Versions)
        {
            var duration = Math.Max(0, version.Duration);
            result.Add((version, cursor, cursor + duration));
            cursor += duration;
        }
        return result;
    }

    private (FileVersion Version, double Start, double End)? FindAudiobookPart(double absolutePosition, int? preferredFileId = null)
    {
        var parts = BuildAudiobookParts();
        if (parts.Count == 0) return null;
        if (preferredFileId.HasValue)
        {
            var preferred = parts.FirstOrDefault(part => part.Version.FileId == preferredFileId.Value);
            if (preferred.Version != null) return preferred;
        }

        var position = Math.Max(0, absolutePosition);
        return parts.FirstOrDefault(part => part.End > part.Start && position < part.End)
            is var match && match.Version != null
                ? match
                : parts[^1];
    }

    // Chapter rows are read once a second by the live audiobook surfaces and
    // twice per CurrentAudiobookChapter. Rebuild only when the parts change.
    private (List<FileVersion> Versions, IReadOnlyList<AudiobookChapterInfo> Chapters)? _audiobookChapterCache;

    private IReadOnlyList<AudiobookChapterInfo> BuildAudiobookChapters()
    {
        if (!IsAudiobook) return [];
        var versions = Versions;
        if (_audiobookChapterCache is { } cached && ReferenceEquals(cached.Versions, versions)) return cached.Chapters;
        var result = new List<AudiobookChapterInfo>();
        foreach (var part in BuildAudiobookParts())
        {
            if (part.Version.Chapters is { Count: > 0 })
            {
                foreach (var chapter in part.Version.Chapters.OrderBy(chapter => chapter.StartSeconds))
                {
                    var absoluteStart = part.Start + Math.Max(0, chapter.StartSeconds);
                    var absoluteEnd = part.Start + Math.Max(chapter.StartSeconds, chapter.EndSeconds);
                    result.Add(new AudiobookChapterInfo(
                        result.Count,
                        chapter.Title ?? "",
                        absoluteStart,
                        absoluteEnd > absoluteStart ? absoluteEnd : absoluteStart + 1,
                        part.Version.FileId));
                }
            }
        }
        _audiobookChapterCache = (versions, result);
        return result;
    }

    public AudiobookChapterInfo? CurrentAudiobookChapter =>
        AudiobookChapters.LastOrDefault(chapter => Position >= chapter.StartSeconds)
        ?? AudiobookChapters.FirstOrDefault();

    public void SeekToPreviousAudiobookChapter()
    {
        var chapters = AudiobookChapters;
        if (chapters.Count == 0) return;
        var currentIndex = -1;
        for (var index = chapters.Count - 1; index >= 0; index--)
        {
            if (Position >= chapters[index].StartSeconds)
            {
                currentIndex = index;
                break;
            }
        }
        if (currentIndex < 0) currentIndex = 0;
        var targetIndex = Position - chapters[currentIndex].StartSeconds > 3
            ? currentIndex
            : Math.Max(0, currentIndex - 1);
        SeekTo(chapters[targetIndex].StartSeconds);
    }

    public void SeekToNextAudiobookChapter()
    {
        var next = AudiobookChapters.FirstOrDefault(chapter => chapter.StartSeconds > Position + 0.5);
        if (next != null) SeekTo(next.StartSeconds);
    }

    // A continuing reload freezes mpv, but that isn't the listener's pause.
    public bool IsAudiobookPaused => TransportReloadPauseIntent ?? _mpv?.IsPaused ?? IsPaused;

    private void NotifyAudiobookPauseChange(bool wasPaused)
    {
        if (!IsAudiobook) return;
        // Changing intent while mpv is already frozen need not emit a native event.
        var paused = IsAudiobookPaused;
        if (paused != wasPaused) InvokeSubscribersSafely(PauseChanged, paused, nameof(PauseChanged));
    }

    public void ToggleAudiobookPlayback()
    {
        if (_mpv == null || _playbackManager?.CurrentSessionEnded == true) return;
        if (!IsAudiobookPaused)
        {
            SetPaused(true);
            return;
        }

        var settings = _settingsService.Load();
        if (settings.AudiobookSmartRewind && _audiobookPausedAt.HasValue)
        {
            var pausedFor = DateTimeOffset.UtcNow - _audiobookPausedAt.Value;
            var rewind = pausedFor.TotalSeconds switch
            {
                < 10 => 0,
                < 60 => 3,
                < 600 => 10,
                < 3600 => 20,
                _ => 30,
            };
            if (rewind > 0)
                SeekTo(Math.Max(0, Position - rewind));
        }
        _audiobookPausedAt = null;
        SetPaused(false);
    }

    public DateTimeOffset? AudiobookSleepDeadline { get; private set; }
    public double? AudiobookSleepAtPosition { get; private set; }

    public double AudiobookPlaybackRate => SettingsService.ClampAudiobookPlaybackRate(
        _mpv?.GetPropertyDouble("speed") ?? _settingsService.GetAudiobookPlaybackRate(ContentId));

    public double SetAudiobookPlaybackRate(double rate)
    {
        var clamped = IsAudiobook
            ? _settingsService.RememberAudiobookPlaybackRate(ContentId, rate)
            : SettingsService.ClampAudiobookPlaybackRate(rate);
        _mpv?.SetProperty("speed", clamped.ToString(System.Globalization.CultureInfo.InvariantCulture));
        InvokeSubscribersSafely(AudiobookPlaybackRateChanged, clamped, nameof(AudiobookPlaybackRateChanged));
        return clamped;
    }

    public TimeSpan? GetAudiobookSleepRemaining()
    {
        if (AudiobookSleepDeadline.HasValue)
            return TimeSpan.FromSeconds(Math.Max(0, (AudiobookSleepDeadline.Value - DateTimeOffset.UtcNow).TotalSeconds));
        if (AudiobookSleepAtPosition.HasValue)
        {
            var mediaSeconds = Math.Max(0, AudiobookSleepAtPosition.Value - CurrentMediaPosition);
            return TimeSpan.FromSeconds(mediaSeconds / Math.Max(SettingsService.AudiobookRateMinimum, AudiobookPlaybackRate));
        }
        return null;
    }

    public void SetAudiobookSleepTimer(TimeSpan? duration, double? atPosition)
    {
        AudiobookSleepDeadline = duration.HasValue ? DateTimeOffset.UtcNow + duration.Value : null;
        AudiobookSleepAtPosition = atPosition;
        _audiobookSleepTimer?.Dispose();
        _audiobookSleepTimer = new Timer(_ =>
        {
            // This runs on a pool thread: an exception here would end the process, and the player
            // can be retired (Pause then throws) between the null check and the call.
            try
            {
                var elapsed = AudiobookSleepDeadline.HasValue && DateTimeOffset.UtcNow >= AudiobookSleepDeadline.Value;
                var reached = AudiobookSleepAtPosition.HasValue && CurrentMediaPosition >= AudiobookSleepAtPosition.Value;
                if (!elapsed && !reached) return;
                try
                {
                    lock (_playbackBusyLock)
                    {
                        // Retire a deferred boundary and hold an already admitted
                        // part paused, even if its native load has not begun yet.
                        Interlocked.Increment(ref _audiobookSeekRevision);
                        ++_audiobookSleepRevision;
                        _mpv?.Pause();
                    }
                }
                finally { ClearAudiobookSleepTimer(); }
            }
            catch (Exception ex) { LogToFile("state_trace.txt", $"Audiobook sleep timer failed: {ex.GetType().Name}"); }
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        InvokeSubscribersSafely(AudiobookSleepChanged, nameof(AudiobookSleepChanged));
    }

    public void ClearAudiobookSleepTimer()
    {
        AudiobookSleepDeadline = null;
        AudiobookSleepAtPosition = null;
        Interlocked.Exchange(ref _audiobookSleepTimer, null)?.Dispose();
        InvokeSubscribersSafely(AudiobookSleepChanged, nameof(AudiobookSleepChanged));
    }

    private double ToSessionPosition(double absolutePosition) =>
        IsAudiobook ? Math.Max(0, absolutePosition - _audiobookPartOffsetSeconds) : absolutePosition;

    private void UpdatePlaybackManagerPosition(double absolutePosition, bool paused) =>
        _playbackManager?.UpdatePosition(ToSessionPosition(absolutePosition), paused);

    private async Task ReportAudiobookProgressAsync(double position, bool force = false)
    {
        if (!IsAudiobook || string.IsNullOrWhiteSpace(ContentId) || _audiobookTotalDurationSeconds <= 0)
            return;
        var now = DateTime.UtcNow.Ticks;
        var previous = Interlocked.Read(ref _lastAudiobookProgressReportTicks);
        if (!force && previous > 0 && now - previous < TimeSpan.FromSeconds(10).Ticks)
            return;
        Interlocked.Exchange(ref _lastAudiobookProgressReportTicks, now);
        try
        {
            // The book belongs to the profile that started it. A report left over after a switch is dropped, not saved to the next one.
            var owner = ProgressIdentityFor(_playbackManager) ?? _apiClient.CaptureIdentityContext();
            await _catalogApi.SyncProgressAsync(owner, AudiobookProgressSync.Create(
                ContentId, _completedAudiobook?.Position ?? position, _audiobookTotalDurationSeconds)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogToFile("progress_error.txt", $"Audiobook progress failed: {ex.Message}");
        }
    }

    public void SetState(PlayerState newState)
    {
        if (State != newState) RetireNativeMenus();
        var threadId = Environment.CurrentManagedThreadId;
        LogToFile("state_trace.txt", $"SetState: {State} -> {newState} (thread={threadId})");

        // PiP is implemented by a native topmost popup flag, independent of
        // this service's logical state. Clear that native flag before every
        // non-PiP layout transition. Otherwise Show() observes the stale flag
        // and immediately re-enters PiP, leaving the OSC state, fullscreen
        // state, and actual window geometry out of sync.
        if (newState != PlayerState.PictureInPicture)
            _videoWindow?.ExitPictureInPicture();

        // Even if the state hasn't changed, we MUST still ensure the video
        // popup is visible when entering Expanded — ContinuePlayingNextAsync
        // hides the popup for the UP NEXT cinematic but the state stays
        // Expanded throughout. Without this, Expanded → Expanded skips the
        // Show() call and the popup stays hidden.
        if (State == newState)
        {
            if (!IsAudiobook && (newState == PlayerState.Expanded || newState == PlayerState.Fullscreen))
            {
                _videoWindow?.Show();
                // Playing Next hides the Lua OSC while leaving the logical
                // player state Expanded. Autoplay therefore reaches this
                // same-state path when the successor file starts. Re-enable
                // the OSC explicitly; otherwise only a later state change
                // (most visibly a fullscreen double-click) makes controls
                // available again.
                _mpv?.SendScriptMessage("osc-set-visibility", "true");
            }
            else if (IsAudiobook)
                _videoWindow?.Hide();
            PublishNativeMenuScopes();
            PublishFullscreenVisualState(newState == PlayerState.Fullscreen);
            PublishPictureInPictureVisualState(newState == PlayerState.PictureInPicture);
            if (newState == PlayerState.Idle)
            {
                UpdateDisplayWakeLock(false);
                EndBufferingQuality();
            }
            return;
        }
        LiveDockChanging(newState);
        State = newState;

        // Fullscreen can be entered through the main Win32 window or through
        // the native mpv popup. Keep the Lua OSC driven by this authoritative
        // state transition instead of relying on individual click/keyboard
        // handlers to remember to update its icon. This covers Escape,
        // minimize, close, double-click, F, and the XAML fullscreen button.
        PublishFullscreenVisualState(newState == PlayerState.Fullscreen);
        PublishPictureInPictureVisualState(newState == PlayerState.PictureInPicture);
        if (newState == PlayerState.Idle)
        {
            UpdateDisplayWakeLock(false);
            EndBufferingQuality();
        }

        if (!IsAudiobook && (newState == PlayerState.Expanded || newState == PlayerState.Fullscreen))
        {
            _videoWindow?.Show();
            _mpv?.SendScriptMessage("osc-set-visibility", "true");
        }
        else if (newState == PlayerState.Minimized)
        {
            _mpv?.SendScriptMessage("osc-set-visibility", "false");
            if (IsAudiobook)
                _videoWindow?.Hide();
            else
                PositionVideoForMiniBar();
        }
        else if (newState == PlayerState.PictureInPicture)
        {
            _mpv?.SendScriptMessage("osc-set-visibility", "true");
            _videoWindow?.EnterPictureInPicture();
        }
        else
        {
            _mpv?.SendScriptMessage("osc-set-visibility", "false");
            _videoWindow?.Hide();
        }

        PublishNativeMenuScopes();
        InvokeSubscribersSafely(StateChanged, newState, nameof(StateChanged));
    }

    public void Minimize()
    {
        // A channel is docked above the page instead of going to the mini player.
        if (IsLiveTv) { DockLiveChannel(); return; }
        if (State == PlayerState.Expanded || State == PlayerState.Fullscreen)
        {
            if (State == PlayerState.Fullscreen)
                ExitAnyFullscreen();
            SetState(PlayerState.Minimized);
        }
    }

    public void Expand()
    {
        if (State is PlayerState.Minimized or PlayerState.PictureInPicture)
            SetState(PlayerState.Expanded);
    }

    public void EnterPictureInPicture()
    {
        if (State == PlayerState.Idle) return;
        if (State == PlayerState.Fullscreen) ExitAnyFullscreen();
        SetState(PlayerState.PictureInPicture);
    }

    // ── Fullscreen (native playback surface) ─────────────────────────────

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    public void EnterFullscreen()
    {
        if (State is not (PlayerState.Expanded or PlayerState.PictureInPicture) ||
            IsAudiobook ||
            _videoWindow == null)
            return;

        _videoWindow.EnterFullscreen();
        var entered = _videoWindow.SynchronizeFullscreenState();
        SetState(entered ? PlayerState.Fullscreen : PlayerState.Expanded);
    }

    public void ExitFullscreen()
    {
        if (State != PlayerState.Fullscreen && _videoWindow?.IsFullscreen != true)
            return;

        _videoWindow?.ExitFullscreen();
        SetState(PlayerState.Expanded);
    }

    public void ToggleFullscreen()
    {
        if (_videoWindow?.IsFullscreen == true || State == PlayerState.Fullscreen)
            ExitFullscreen();
        else if (State is PlayerState.Expanded or PlayerState.PictureInPicture)
            EnterFullscreen();
    }

    /// <summary>
    /// Exits the native popup's fullscreen mode. The WinUI shell deliberately
    /// stays at its existing geometry so its title bar and responsive layout
    /// cannot animate behind the already-resized video surface.
    /// </summary>
    private void ExitAnyFullscreen()
    {
        if (State != PlayerState.Fullscreen) return;
        ExitFullscreen();
    }

    // ── Playback ─────────────────────────────────────────────────────────

    /// <summary>
    /// Start playback for an item. Supports pre-play audio and subtitle selection.
    /// </summary>
    /// <param name="subtitleSelection">
    /// Pre-play subtitle choice. null = auto (let mpv pick default);
    /// -1 = off (no subtitles); 0+ = explicit embedded track index
    /// (0-based, will be translated to mpv's 1-based sid).
    /// </param>
    public Task PlayAsync(
        string contentId,
        bool fromStart = false,
        int? fileId = null,
        int? audioTrackIndex = null,
        int? subtitleSelection = null,
        double? startPositionOverride = null,
        WatchDetailResponse? prefetchedWatchDetail = null,
        SubtitleTrackSignature? subtitleTrackSignature = null,
        int? libraryId = null,
        string? shuffleId = null,
        PlaybackAuthorityScope? authority = null,
        CancellationToken cancellationToken = default,
        bool? sourceVersionPinned = null,
        ApiRequestContext? expectedContext = null,
        ApiIdentityContext? expectedIdentityContext = null,
        WatchPartyPreparation? watchPartyPreparation = null,
        bool roomPlayback = false)
        => PlayWithOwnerAsync(contentId, fromStart, fileId, audioTrackIndex, subtitleSelection,
            startPositionOverride, prefetchedWatchDetail, subtitleTrackSignature, libraryId, shuffleId,
            authority, cancellationToken, sourceVersionPinned, expectedContext, expectedIdentityContext,
            watchPartyPreparation: watchPartyPreparation, roomPlayback: roomPlayback);

    // Explicit primary actions need actionable feedback if their scoped intent
    // is retired; existing quick-play and ordinary restart policies stay intact.
    public Task PlayPrimaryAsync(string contentId, int libraryId, ApiRequestContext context,
        ApiIdentityContext identity, CancellationToken cancellationToken)
        => PlayWithOwnerAsync(contentId, libraryId: libraryId, expectedContext: context,
            expectedIdentityContext: identity, cancellationToken: cancellationToken, reportAbandonment: true);

    // Ordinary restarts keep their accepted identity without acquiring the
    // quick-play policy that supersedes preparation and requires no active room.
    public Task RestartAsync(string contentId, int? libraryId, ApiIdentityContext identity)
        => PlayWithOwnerAsync(contentId, fromStart: true, libraryId: libraryId, ordinaryIdentity: identity);

    private readonly record struct ViewerPlayOwner(ApiIdentityContext Identity, bool SupersedesPreparation, bool ReportAbandonment);

    private static void ReportAbandonedPlayback(ViewerPlayOwner? owner)
    {
        // Quick-play callers may retire silently; an explicit primary action
        // must give the user feedback when it never reaches media loading.
        if (owner is { ReportAbandonment: true })
            throw new InvalidOperationException("Playback was interrupted by another action. Wait for the player to finish closing or open the current Watch Party, then try again.");
    }

    // A pending viewer start takes precedence over EOF even before it reserves
    // playback. A declined or canceled start must not block later continuations.
    private sealed class PlayIntent : IDisposable
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion => _completion.Task;
        public long? AudiobookSleepRevision { get; set; }
        public void Dispose() => _completion.TrySetResult();
    }

    // Only an accepted successor can take the outgoing file. Do not wait on
    // the current session's own preparation (it may need Close to cancel it).
    private Task? PendingReplacement() => Volatile.Read(ref _viewerPlayReservation) is PlayIntent reservation &&
        !ReferenceEquals(reservation, _roomPreparationOwner.Reservation) && !reservation.Completion.IsCompleted
            ? reservation.Completion : null;

    // Order history reads and dialogs by invocation, without reserving playback or canceling a load.
    private PlayIntent BeginPlayIntent()
    {
        var intent = new PlayIntent();
        lock (_playIntentGate) _latestPlayIntent = intent;
        return intent;
    }

    internal Func<CancellationToken, Func<bool>, Task<bool>> ConfirmSoloPlayback { get; init; } = static (ct, current) =>
        App.MainWindowInstance != null && App.Services.GetService<WatchTogetherCoordinator>() is { } coordinator
            ? coordinator.ConfirmSoloPlaybackAsync(ct, current) : Task.FromResult(true);

    private async Task<bool> ConfirmSoloStartAsync(object intent, long closeGeneration, CancellationToken ct)
    {
        var client = _localAuthority.ApiClient;
        var identity = client.CaptureIdentityContext();
        bool Current() => ReferenceEquals(intent, Volatile.Read(ref _latestPlayIntent)) && !ct.IsCancellationRequested &&
            closeGeneration == Volatile.Read(ref _closeGeneration) && client.IsCurrentIdentityContext(identity);
        return Current() && await ConfirmSoloPlayback(ct, Current) && Current();
    }

    private async Task PlayWithOwnerAsync(
        string contentId,
        bool fromStart = false,
        int? fileId = null,
        int? audioTrackIndex = null,
        int? subtitleSelection = null,
        double? startPositionOverride = null,
        WatchDetailResponse? prefetchedWatchDetail = null,
        SubtitleTrackSignature? subtitleTrackSignature = null,
        int? libraryId = null,
        string? shuffleId = null,
        PlaybackAuthorityScope? authority = null,
        CancellationToken cancellationToken = default,
        bool? sourceVersionPinned = null,
        ApiRequestContext? expectedContext = null,
        ApiIdentityContext? expectedIdentityContext = null,
        ApiIdentityContext? ordinaryIdentity = null,
        bool reportAbandonment = false,
        WatchPartyPreparation? watchPartyPreparation = null,
        bool roomPlayback = false,
        bool automaticContinuation = false,
        PlayIntent? confirmedIntent = null,
        ShuffleStart? shuffleStart = null,
        bool committedShufflePick = false,
        Func<bool>? tryAdmitContinuation = null,
        TvProgram? tvProgram = null)
    {
        if (cancellationToken.IsCancellationRequested) return;
        PlayIntent intent;
        var background = committedShufflePick || (automaticContinuation && confirmedIntent == null);
        lock (_playIntentGate)
        {
            // Autoplay and already committed shuffle picks can proceed while the viewer
            // is still deciding, without invalidating the prompt or taking a reserved turn.
            if (background && PendingReplacement() != null) return;
            intent = confirmedIntent ?? (background ? new PlayIntent() : BeginPlayIntent());
        }
        // A preconfirmed shuffle or automatic part handoff owns its intent until it returns.
        using var admission = confirmedIntent == null ? intent : null;
        var closeGeneration = Volatile.Read(ref _closeGeneration);
        var nextAuthority = authority ?? _localAuthority;
        // Cards carry their original identity, not an access revision. Preserve
        // the strict entry check for callers supplying only a legacy read owner.
        ApiIdentityContext? expectedIdentity = expectedIdentityContext ?? (expectedContext.HasValue
            ? nextAuthority.ApiClient.CaptureIdentityContext() : ordinaryIdentity);
        ViewerPlayOwner? expectedOwner = expectedIdentity is { } identity
            ? new(identity, SupersedesPreparation: ordinaryIdentity == null, ReportAbandonment: reportAbandonment) : null;
        if (confirmedIntent == null && !roomPlayback && !automaticContinuation &&
            (authority == null || ReferenceEquals(authority, _localAuthority)) &&
            !await ConfirmSoloStartAsync(intent, closeGeneration, cancellationToken))
        {
            if (!cancellationToken.IsCancellationRequested && App.Services.GetService<WatchTogetherCoordinator>()?.ActiveRoom != null)
                ReportAbandonedPlayback(expectedOwner);
            return;
        }
        var supersedesPreparation = expectedOwner?.SupersedesPreparation == true;
        if (!expectedIdentityContext.HasValue && expectedContext is { } expected && !nextAuthority.ApiClient.IsCurrentContext(expected))
        { ReportAbandonedPlayback(expectedOwner); return; }
        bool IsCurrentOwner() => !cancellationToken.IsCancellationRequested &&
            (expectedOwner is not { } owner || IsCurrentViewerPlayOwner(nextAuthority, owner));
        // A scoped UI action may wait behind another authority switch. Do not
        // cancel current playback until that action still owns its request.
        if (expectedOwner.HasValue && !IsCurrentOwner())
        { ReportAbandonedPlayback(expectedOwner); return; }
        CancellationTokenSource? scopedIntent = null;
        // Accept newer viewer intent immediately, even when the earlier start
        // is still holding the authority gate. Queued requests never cancel
        // established playback merely by reserving their place.
        var reservedOutput = _nativeOutputOwner;
        var reservation = intent;
        CancellationTokenSource? previousIntent = null;
        lock (_playIntentGate)
        {
            if (background && (PendingReplacement() != null || cancellationToken.IsCancellationRequested)) return;
            if ((!background && !ReferenceEquals(intent, _latestPlayIntent)) || shuffleStart?.Current() == false) return;
            // Claim and consume together: no refused reservation may leave an
            // automatic title or a duplicate-boundary marker behind.
            if (tryAdmitContinuation?.Invoke() == false) return;
            if (!committedShufflePick) _stillWatching.ConsumeStart(contentId);
            Interlocked.Exchange(ref _viewerPlayReservation, reservation);
            if (supersedesPreparation)
            {
                scopedIntent = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cancellationToken = scopedIntent.Token;
                previousIntent = Interlocked.Exchange(ref _scopedViewerPlayCts, scopedIntent);
            }
        }
        try { previousIntent?.Cancel(); } catch (ObjectDisposedException) { }
        try
        {
            if (!supersedesPreparation)
            {
                _ = FlushSubtitleOffsetAsync();
                // Ordinary starts queue behind accepted still actions; only a
                // newer scoped viewer intent may supersede their preparation.
                // An ordinary reservation retires pending UI and subtitle work
                // immediately, even when the play gate is busy. A provisional
                // shuffle may still lose to a room and must preserve the live file.
                if (Volatile.Read(ref _scopedViewerPlayCts) == null &&
                    (shuffleStart == null || Volatile.Read(ref _playRequestCts) != null))
                    CancelPendingPlayRequest();
            }
            else if (IsCurrentOwner() && Volatile.Read(ref _playRequestCts) != null)
            {
                // A still click supersedes ordinary as well as scoped pending
                // starts before waiting for their authority gate. With no
                // preparation pending, leave established playback untouched.
                CancelPendingPlayRequest();
            }
            await _authoritySwitchGate.WaitAsync(cancellationToken);
            try
            {
                // Close retires queued still actions even after _closing resets.
                // Check before canceling playback or preparing the replacement;
                // an intentional authority-switch close below is not a queued wait.
                if (expectedOwner.HasValue && (!IsCurrentOwner() || (supersedesPreparation && closeGeneration != Volatile.Read(ref _closeGeneration))))
                { ReportAbandonedPlayback(expectedOwner); return; }
                if (supersedesPreparation)
                {
                    _ = FlushSubtitleOffsetAsync();
                    CancelPendingPlayRequest();
                }
                if (_closing)
                    await CloseAsync();
                cancellationToken.ThrowIfCancellationRequested();
                if (expectedOwner.HasValue && (!IsCurrentOwner() || (supersedesPreparation && closeGeneration != Volatile.Read(ref _closeGeneration))))
                { ReportAbandonedPlayback(expectedOwner); return; }
                // A live channel gives its stream and the player up before anything else starts, whoever asked for it.
                if (_channel != null && tvProgram == null) await CloseAsync();
                cancellationToken.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_activeAuthority, nextAuthority))
                {
                    await CloseAsync();
                    try { await _pendingProgressSave; } catch { /* The outgoing manager reports final-write failures. */ }
                    cancellationToken.ThrowIfCancellationRequested();
                    if (expectedOwner.HasValue && !IsCurrentOwner())
                    { ReportAbandonedPlayback(expectedOwner); return; }
                    _activeAuthority = nextAuthority;
                    _shuffleController = null;
                    _watchDetailPrefetches.Clear();
                    _subtitlePreferences = null;
                    _subtitleAppearance = null;
                    _seekContext = null;
                    Interlocked.Increment(ref _seekGeneration);
                }
                if (_authorityLifetimeCts.IsCancellationRequested)
                {
                    _authorityLifetimeCts.Dispose();
                    _authorityLifetimeCts = new();
                }
                await PlayRequestAsync(contentId, fromStart, fileId, audioTrackIndex,
                    subtitleSelection, startPositionOverride, HasRemoteAuthority ? null : prefetchedWatchDetail,
                    subtitleTrackSignature, libraryId, shuffleId, cancellationToken, sourceVersionPinned, expectedOwner,
                    watchPartyPreparation, shuffleStart, roomPlayback);
            }
            finally { _authoritySwitchGate.Release(); }
        }
        catch (OperationCanceledException) when (scopedIntent?.IsCancellationRequested == true)
        { ReportAbandonedPlayback(expectedOwner); }
        finally
        {
            try
            {
                // A reservation may be canceled at the gate or lose its owner
                // before core takes over. Wait for the retired start's cleanup,
                // then repair only the latest abandoned hand-off under the gate.
                // Close owns cleanup after retiring the authority lifetime; a
                // canceled queued request must not wait for that gate again.
                if (!_authorityLifetimeCts.IsCancellationRequested &&
                    ReferenceEquals(reservation, Volatile.Read(ref _viewerPlayReservation)))
                {
                    Task? reconcile = null;
                    await _authoritySwitchGate.WaitAsync();
                    try
                    {
                        if (ReferenceEquals(reservation, Interlocked.CompareExchange(ref _viewerPlayReservation, null, reservation)))
                        {
                            CompleteRetiredPlayHandoff();
                            if (reservedOutput is { FileLoaded: true } && OwnsNativeOutput(reservedOutput))
                            {
                                RestoreOscAfterAbandonedPlay();
                                // The canceled seek may have been the only executor.
                                // Claim its deferred choice before replaying EOF.
                                if (!IsSwitchingContent && Volatile.Read(ref _seekRestartCts) == null)
                                {
                                    if (_playbackManager is { } manager && reservedOutput.Session is { } session)
                                        reconcile = ReconcileDeferredSubtitleSelectionAsync(manager, session);
                                    RestoreRefusedEpisodeEnd();
                                }
                            }
                            ResumeInterruptedNextUpRead();
                        }
                    }
                    finally { _authoritySwitchGate.Release(); }
                    if (reconcile != null) await reconcile;
                }
            }
            finally
            {
                if (scopedIntent != null)
                {
                    Interlocked.CompareExchange(ref _scopedViewerPlayCts, null, scopedIntent);
                    scopedIntent.Dispose();
                }
            }
        }
    }

    // Called under _authoritySwitchGate; an entered successor clears this
    // marker before taking ownership of the retired content's state.
    private void CompleteRetiredPlayHandoff()
    {
        var retiredContentId = _retiredPlayContentId;
        _retiredPlayContentId = null;
        if (retiredContentId == null || ContentId != retiredContentId ||
            _playbackManager != null || _playbackCts != null) return;
        SetSwitchingContent(false);
        _activeTransportPlan = null;
        ContentId = null;
        ActiveLibraryId = null;
        // A channel stays, whatever becomes of one of its programs.
        if (_channel == null)
        {
            _videoWindow?.Hide();
            SetState(PlayerState.Idle);
        }
        SetConnectionMediaActive(false);
    }

    private bool IsCurrentViewerPlayOwner(PlaybackAuthorityScope authority, ViewerPlayOwner owner) =>
        authority.ApiClient.IsCurrentIdentityContext(owner.Identity) &&
        (!owner.SupersedesPreparation || App.Services.GetService<WatchTogetherCoordinator>()?.ActiveRoom == null);

    private async Task PlayRequestAsync(string contentId, bool fromStart, int? fileId,
        int? audioTrackIndex, int? subtitleSelection, double? startPositionOverride,
        WatchDetailResponse? prefetchedWatchDetail, SubtitleTrackSignature? subtitleTrackSignature,
        int? libraryId, string? shuffleId, CancellationToken cancellationToken, bool? sourceVersionPinned,
        ViewerPlayOwner? expectedOwner, WatchPartyPreparation? watchPartyPreparation, ShuffleStart? shuffleStart,
        bool roomPlayback)
    {
        if (_closing)
        { ReportAbandonedPlayback(expectedOwner); return; }

        App.Services.GetService<ThemeMusicService>()?.Interrupt();
        var connectionObserver = PlaybackConnectionService.For(_activeAuthority.PlaybackApi);
        var ownerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _authorityLifetimeCts.Token);
        // A successor can cancel and dispose the published source while this
        // request waits for the gate. Its token remains safe to observe.
        var ownerToken = ownerCts.Token;
        var previous = Interlocked.Exchange(ref _playRequestCts, ownerCts);
        try { previous?.Cancel(); }
        catch (ObjectDisposedException) { }
        previous?.Dispose();
        RetireNativeMenus();
        var generation = Volatile.Read(ref _playRequestGeneration);
        var gateEntered = false;

        try
        {
            await _playRequestGate.WaitAsync(ownerToken);
            gateEntered = true;
            if (expectedOwner is { } owner && !IsCurrentViewerPlayOwner(_activeAuthority, owner))
            { ReportAbandonedPlayback(expectedOwner); return; }
            ResetStartupTelemetry();
            SetConnectionMediaActive(true);
            ownerToken.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _playRequestGeneration))
            { ReportAbandonedPlayback(expectedOwner); return; }

            await PlayCoreAsync(
                contentId,
                fromStart,
                fileId,
                audioTrackIndex,
                subtitleSelection,
                subtitleTrackSignature,
                startPositionOverride,
                prefetchedWatchDetail,
                libraryId,
                shuffleId,
                ownerToken,
                sourceVersionPinned, expectedOwner, watchPartyPreparation, shuffleStart, roomPlayback);
        }
        catch (OperationCanceledException) when (ownerCts.IsCancellationRequested || shuffleStart?.Current() == false ||
            expectedOwner is { } owner && !IsCurrentViewerPlayOwner(_activeAuthority, owner))
        {
            LogToFile("state_trace.txt", $"Play request superseded: contentId={contentId}");
            ReportAbandonedPlayback(expectedOwner);
        }
        finally
        {
            if (ReferenceEquals(ownerCts, Volatile.Read(ref _playRequestCts)) && State == PlayerState.Idle)
            {
                connectionObserver.SetMediaActive(false);
                PlaybackConnectionService.For(_localAuthority.PlaybackApi).SetMediaActive(false);
                RefreshAfterPlayback();
            }
            if (gateEntered)
                _playRequestGate.Release();
            if (ReferenceEquals(Interlocked.CompareExchange(ref _playRequestCts, null, ownerCts), ownerCts))
                ownerCts.Dispose();
        }
    }

    private void PublishFullscreenVisualState(bool isFullscreen)
        => _mpv?.SendScriptMessage("osc-fullscreen-state", isFullscreen ? "true" : "false");

    private void PublishPictureInPictureVisualState(bool isPictureInPicture)
        => _mpv?.SendScriptMessage("osc-pip-state", isPictureInPicture ? "true" : "false");

    private async Task PlayCoreAsync(
        string contentId,
        bool fromStart,
        int? fileId,
        int? audioTrackIndex,
        int? subtitleSelection,
        SubtitleTrackSignature? subtitleTrackSignature,
        double? startPositionOverride,
        WatchDetailResponse? prefetchedWatchDetail,
        int? libraryId,
        string? shuffleId,
        CancellationToken requestToken,
        bool? sourceVersionPinned,
        ViewerPlayOwner? expectedOwner = null,
        WatchPartyPreparation? watchPartyPreparation = null,
        ShuffleStart? shuffleStart = null,
        bool roomPlayback = false)
    {
        // Any other start closes the channel first: while one has a program, this start is the program's.
        var tvProgram = _tvProgram;
        var authority = _activeAuthority;
        // A resume can land in another library. Read the same inventory when
        // advancing that edition, while keeping the original navigation scope.
        var watchLibraryId = libraryId;
        if (libraryId.HasValue && libraryId == ActiveLibraryId && ContentId == contentId &&
            fileId.HasValue && startPositionOverride == 0 && _playbackManager is { UsesMultipartTimeline: true } previous &&
            previous.WatchDetail?.PreparedLibraryId == null &&
            PlaybackPartSequence.NextFileId(previous.WatchDetail, previous.CurrentSession?.MediaFileId) == fileId)
            watchLibraryId = null;
        long requestGeneration;
        var scopedIntent = Volatile.Read(ref _scopedViewerPlayCts);
        var roomOwner = (Volatile.Read(ref _roomPlaybackGeneration), Volatile.Read(ref _viewerPlayReservation));
        PlaybackManager? requestManager = null;
        // Access revisions retire reads, not the accepted account/profile's
        // playback intent. Each preparation attempt captures a fresh read context.
        bool IsCurrentOwner() => expectedOwner is not { } owner || IsCurrentViewerPlayOwner(authority, owner);
        void EnsureCurrentOwner()
        {
            requestToken.ThrowIfCancellationRequested();
            if (_playDrainPending && shuffleStart?.Current() == false) throw new OperationCanceledException(requestToken);
            if (!IsCurrentOwner()) throw new OperationCanceledException("Playback request owner departed.", requestToken);
            // Progress starts at adoption, before the first transport or even a visible player.
            if (requestManager?.CurrentSessionEnded == true)
                throw new OperationCanceledException("Playback session ended during preparation.", requestToken);
        }
        var progressIdentity = expectedOwner?.Identity ?? authority.ApiClient.CaptureIdentityContext();
        async Task<T> PrepareReadAsync<T>(Func<ApiRequestContext?, Task<T>> prepare)
        {
            for (var attempt = 0; ; attempt++)
            {
                EnsureCurrentOwner();
                var context = authority.ApiClient.CaptureContext();
                EnsureCurrentOwner();
                if (!authority.ApiClient.IsCurrentIdentityContext(progressIdentity))
                    throw new OperationCanceledException("Playback owner changed.", requestToken);
                try
                {
                    var result = await prepare(context);
                    EnsureCurrentOwner();
                    return result;
                }
                catch (OperationCanceledException ex) when (!requestToken.IsCancellationRequested && IsCurrentOwner() &&
                    authority.ApiClient.IsCurrentIdentityContext(progressIdentity) && !authority.ApiClient.IsCurrentContext(context))
                {
                    // Retry retired reads once, never recapturing a departed
                    // account/profile. Session creation is outside this helper.
                    if (attempt != 0)
                        throw new InvalidOperationException("Your access changed while preparing playback. Please try again.", ex);
                }
            }
        }
        EnsureCurrentOwner();
        // Suppress outgoing EOF without taking the current load's busy revision
        // or pause intent. FILE_LOADED may still complete during this drain.
        var wasSubtitleMenuPending = _subtitleMenuPending;
        _subtitleMenuPending = true;
        _playDrainPending = true;
        try
        {
            await CancelAndDrainTransportRestartsAsync(requestToken);
            EnsureCurrentOwner();
            // A rejected shuffle must leave the outgoing load and its callbacks valid.
            shuffleStart?.Commit();
            requestGeneration = Interlocked.Increment(ref _playRequestGeneration);
            SetSwitchingContent(true);
        }
        catch
        {
            _subtitleMenuPending = wasSubtitleMenuPending;
            ReleaseAbandonedSeekBusy();
            throw;
        }
        finally { _playDrainPending = false; }
        _retiredPlayContentId = null;
        StopSubtitleSync();
        ClearLiveSubtitleTranslation(restorePreviousSubtitle: false);
        // Fetch the effective device/profile style in parallel with playback
        // preparation so fresh launches render the first subtitle correctly
        // without adding another serial request to startup time.
        ResetSubtitlePreferenceSession();
        _initialSubtitleProfile = null;
        ResetVideoPlaybackRateSession();
        var subtitleAppearanceTask = EnsureSubtitleAppearanceLoadedAsync(requestToken);
        _pendingSubtitleSelection = subtitleSelection;
        _pendingInitialServerSubtitleIndex = null;
        _pendingInitialSubtitleFileId = null;
        _subtitleMenuFileId = null;
        _subtitleVersionSwitchActive = false;
        _pendingAutomaticSubtitleSelection = null;
        _activeSubtitleServerIndex = -1;
        _executedSubtitleTrack = null;
        _executedSubtitleFileId = null;
        _executedSubtitleSessionId = null;
        _executedSubtitleContext = null;
        Interlocked.Exchange(ref _subtitleSelectionOperation, null)?.Cancel();
        _pendingExplicitInitialSubtitleOwner = null;
        _pendingSubtitlePreferenceIndex = null;
        _pendingSubtitlePreferenceOwner = null;
        LogToFile("state_trace.txt", $"PlayAsync called: contentId={contentId} fromStart={fromStart} audioTrackIndex={audioTrackIndex?.ToString() ?? "auto"} subtitleSelection={FormatSubtitleSelection(subtitleSelection)} State={State} IsLoading={IsLoading}");
        _framedSession = null;
        // Take ownership before clearing the outgoing episode hint. The old
        // file can publish one final position event at the Playing Next
        // countdown boundary; without this guard it can re-enter post-roll
        // while the successor is starting and disable the successor's OSC.
        SetSwitchingContent(true);
        PrepareEpisodeNavigationForContent(contentId);

        // The same guard must remain set before stopping the previous mpv
        // previous mpv session. Without it, _mpv?.Stop() fires end-file →
        // _mpvPlaybackEndedHandler runs the natural-end cleanup path
        // (CloseAsync), which races against the new-session setup below
        // and crashes the player. The flag causes the handler to short-circuit.
        CancelPendingFileLoadTimeout();
        Interlocked.Exchange(ref _consecutiveFileLoadTimeouts, 0);

        // Begin retiring the previous session, but do not hold the next-item
        // startup path behind the server's database/history/scrobble cleanup.
        // The stop endpoint releases the live session before that slower work;
        // if an account has a one-stream limit, the guarded retry below waits
        // for retirement only when the server actually reports that limit.
        Task<bool> retiringSessionTask = Task.FromResult(false);
        var retiringTranscode = _playbackManager?.CurrentSession?.PlayMethod == "transcode";
        if (_playbackManager != null)
        {
            lock (_bufferingGate) FlushBufferingSummaryCore();
            var retiringManager = _playbackManager;
            var unpublishedRoomPreparation = retiringManager.RoomPreparationPending;
            var retiringIdentity = ProgressIdentityFor(retiringManager);
            var multipartProgress = retiringManager.UsesMultipartTimeline;
            var canCompleteMultipartItem = retiringManager.IsFinalMultipartPart;
            var (finalPosition, retiringDuration) = ProgressSample(retiringManager,
                multipartProgress ? PlaybackRecoveryPosition : CurrentMediaPosition, CurrentMediaDuration);
            var retiringContentId = ContentId;
            _mpv?.Stop();
            RefreshAfterPlayback();
            retiringSessionTask = retiringManager.TryRetireSessionAsync(
                finalPosition > 0 ? ToSessionPosition(finalPosition) : null,
                isPaused: true);
            TrackFinalProgressSave(retiringSessionTask, retiringIdentity, local: !HasRemoteAuthority);
            // Switching straight to another item (next/previous episode, a new
            // title) retires this session without CloseCoreAsync; publish the
            // same invalidation so its prefetched detail/watch data is dropped.
            if (!HasRemoteAuthority && !unpublishedRoomPreparation && !string.IsNullOrEmpty(retiringContentId) &&
                (finalPosition > 0 || multipartProgress))
            {
                // Only a replay of this same item waits for this stop; the
                // next item's preparation proceeds immediately.
                if (retiringIdentity is not { } owner || _localAuthority.ApiClient.IsCurrentIdentityContext(owner))
                    _watchDetailFreshness.TrackFinalSave(retiringContentId, retiringSessionTask,
                        () => retiringIdentity is not { } identity || _localAuthority.ApiClient.IsCurrentIdentityContext(identity));
                try
                {
                    WeakReferenceMessenger.Default.Send(new PlaybackProgressUpdated(
                        retiringContentId, finalPosition, retiringDuration,
                        !multipartProgress && retiringDuration > 0 && finalPosition >= retiringDuration * 0.9)
                    {
                        Persisted = retiringSessionTask, SeriesId = retiringManager.WatchDetail?.SeriesId,
                        Identity = retiringIdentity, RefreshServerProgress = multipartProgress,
                        CanCompleteMultipartItem = canCompleteMultipartItem,
                    });
                }
                catch (Exception ex) { LogToFile("state_trace.txt", $"Publish progress event error: {ex.Message}"); }
            }
            retiringManager.ProgressReportingFailed -= OnProgressReportingFailed;
            retiringManager.SessionEnded -= OnPlaybackSessionEnded;
            WatchDirectTransport(null);
            _playbackManager = null;
            if (ReferenceEquals(_playbackProgressOwner?.Manager, retiringManager)) _playbackProgressOwner = null;
            _ = FinishClosingSessionAsync(retiringManager, retiringSessionTask);
        }

        ClearPlaybackTerminalState();
        ErrorMessage = null;
        IsLoading = true;
        // Every user-initiated play request starts a fresh logical watch, even
        // when it replays the same item. Transport reloads bypass PlayCoreAsync
        // and retain their current OSC auto-skip latches.
        _autoSkipMarkerIdentity.Clear();
        _completedAudiobook = null;
        ContentId = contentId;
        ActiveLibraryId = libraryId;
        BeginCompanionPlay(contentId, fileId);
        if (string.IsNullOrWhiteSpace(shuffleId)) _shuffleController?.Leave();
        else if (shuffleStart != null) _shuffleController = shuffleStart.Controller;
        else ShuffleController.Attach(shuffleId);
        _resumePosition = 0;
        _transportStartPosition = null;
        _activeTransportPlan = null;
        _timelineOffsetSeconds = 0;
        _transportDurationSeconds = null;
        _canSeekAnywhere = true;
        _activeQualityTier = "original";
        _roomPlaybackPaused = true;
        _requestedMediaFileId = null;
        _prematureEofRecoveryActive = false;
        _prematureEofRecoveryPosition = 0;
        _prematureEofLastAttemptMs = 0;
        _prematureEofStreak = 0;
        _recoveryPauseIntentOverride = null;
        _playingNextShown = false;
        _postRollActive = false;
        _postRollVideoEnded = false;
        ClearChapterThumbnailOverlayCache();
        RetireSeekPreviews();
        _playbackCts?.Cancel();
        _playbackCts?.Dispose();
        var playbackCts = new CancellationTokenSource();
        _playbackCts = playbackCts;
        _roomPreparationOwner = roomOwner;
        // Retire detached preview surfaces without exposing the desktop during fullscreen replacement.
        if (tvProgram == null && State is (PlayerState.Idle or PlayerState.Minimized or PlayerState.PictureInPicture))
            _videoWindow?.SuppressVisibility(playbackCts);

        var loadingWindow = App.MainWindowInstance;
        // Retain the same surface owner through preparation, native loading,
        // recovery, cancellation and close.
        var loadingOwner = playbackCts;
        // A program is covered by its channel, from the press to the first picture.
        if (tvProgram == null) loadingWindow?.ShowLoadingOverlay(loadingOwner);

        try
        {
            using var cancelPreparation = requestToken.Register(playbackCts.Cancel);
            var passthrough = _settingsService.Load().AudioBitstreamPassthrough
                ? new AudioPassthroughCapabilities
                {
                    PassthroughCodecs = ["ac3", "eac3", "dts", "truehd"],
                    SpatializerEnabled = true,
                    MaxChannels = 8,
                }
                : null;
            _playbackManager = requestManager = new PlaybackManager(_playbackApi, _catalogApi, _authService, _apiClient, passthrough)
            {
                ForChannel = tvProgram != null,
                IsMeteredConnection = () => PlaybackConnectionNetwork.CaptureForQuality().Metered,
                FlushPlanSummaryBeforeStart = FlushBufferingSummaryBeforeStart,
                // Direct connections belong to the signed-in desktop account only, never a SiloCast or room authority.
                DirectMedia = ReferenceEquals(authority, _localAuthority) ? this.DirectMedia : null,
            };
            _playbackProgressOwner = new(_playbackManager, progressIdentity, authority.SettingsApi.CaptureSettingsIdentityContext());
            _playbackManager.ProgressReportingFailed += OnProgressReportingFailed;
            _playbackManager.SessionEnded += OnPlaybackSessionEnded;
            FollowCompanionReports(_playbackManager);

            // Start the network request before initializing libmpv. The native
            // window remains hidden until SetState below, but first playback
            // no longer pays the watch-detail and mpv startup costs serially.
            // On deliberate hover the task is usually already complete, while
            // direct clicks still benefit from this overlap.
            var startRetry = new PlaybackStartRetryPolicy();
            Task<WatchDetailResponse> ReadStartWatchAsync(ApiRequestContext? context) =>
                GetOrFetchWatchDetailCoreAsync(contentId, consumePrefetch: true, ct: requestToken, libraryId: watchLibraryId,
                    fileId: fileId, authority: authority, expectedContext: context, start: (progressIdentity, startRetry));
            WatchDetailResponse watchDetail;
            // A page can hold its /watch snapshot across a Reset Progress or
            // watched toggle; only trust it when no mutation happened since.
            if (expectedOwner.HasValue)
            {
                EnsureMpvInitialized();
                watchDetail = await PrepareReadAsync(ReadStartWatchAsync);
            }
            else if (prefetchedWatchDetail != null &&
                string.Equals(prefetchedWatchDetail.ContentId, contentId, StringComparison.Ordinal) &&
                prefetchedWatchDetail.PreparedLibraryId == watchLibraryId &&
                (prefetchedWatchDetail.PreparedFileId == fileId || tvProgram?.ReadAhead == prefetchedWatchDetail) &&
                IsCurrentWatchDetail(prefetchedWatchDetail))
            {
                EnsureMpvInitialized();
                watchDetail = prefetchedWatchDetail;
            }
            else
            {
                // Prefetch owns and observes the network task. The shared core
                // call below consumes it after libmpv initialization finishes.
                PrefetchWatchDetailCore(contentId, _activeAuthority, watchLibraryId, fileId);
                EnsureMpvInitialized();
                watchDetail = await PrepareReadAsync(ReadStartWatchAsync);
            }
            EnsureCurrentOwner();
            _playbackManager.UseWatchDetail(watchDetail);
            if (tvProgram == null) SetTitleFromWatchDetail(watchDetail);
            else
            {
                // The player's title stays the channel's name.
                _hudEpisode = null;
                Subtitle = null;
            }
            var legacySubtitleProfile = subtitleSelection == null && subtitleTrackSignature == null &&
                !watchDetail.Type.Equals("audiobook", StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(watchDetail.EffectiveSubtitleMode) || !watchDetail.EffectiveShowForcedSubtitles.HasValue ||
                    watchDetail.EffectiveSubtitleLanguage == null && !string.IsNullOrWhiteSpace(authority.Auth.SelectedProfile?.SubtitleLanguage))
                ? authority.SettingsApi.TryGetPlaybackProfileAsync(authority.ApiClient.CaptureContext(), requestToken)
                : null;
            if (tvProgram == null && !watchDetail.Type.Equals("audiobook", StringComparison.OrdinalIgnoreCase))
                BeginLoadingCover(watchDetail, loadingOwner, playbackCts.Token);
            IsAudiobook = watchDetail.Type.Equals("audiobook", StringComparison.OrdinalIgnoreCase);
            if (IsAudiobook)
            {
                await RefreshSeekPreferencesAsync(requestToken);
                EnsureCurrentOwner();
                Versions = watchDetail.Versions?.ToList() ?? [];
                _audiobookTotalDurationSeconds = Versions.Sum(version => Math.Max(0, version.Duration));
                _ = LoadAudiobookPresentationAsync(contentId, requestToken);
            }
            else
            {
                _audiobookPartOffsetSeconds = 0;
                _audiobookTotalDurationSeconds = 0;
                AudiobookPosterUrl = null;
                AudiobookAuthor = null;
                AudiobookNarrator = null;
            }

            var absoluteStartPosition = startPositionOverride.HasValue
                // The channel has moved on while this was prepared.
                ? Math.Max(0, tvProgram?.LivePosition ?? startPositionOverride.Value)
                : DetermineStartPosition(watchDetail, fromStart);
            if (IsAudiobook && !fromStart && !startPositionOverride.HasValue &&
                absoluteStartPosition > 0 && _settingsService.Load().AudiobookSmartRewind)
            {
                absoluteStartPosition = Math.Max(0, absoluteStartPosition - 10);
            }
            var audiobookPart = IsAudiobook
                ? FindAudiobookPart(absoluteStartPosition, fileId)
                : null;
            if (audiobookPart.HasValue)
            {
                fileId = audiobookPart.Value.Version.FileId;
                _audiobookPartOffsetSeconds = audiobookPart.Value.Start;
            }

            SetConnectionMediaActive(true);
            _playbackManager.SourceVersionPinned = tvProgram == null && PlaybackSourceVersionPolicy.IsPinned(fileId, sourceVersionPinned,
                IsAudiobook, IsWatchTogetherPlayback, HasRemoteAuthority);
            _playbackManager.IgnoreConnectionMeasurements = HasRemoteAuthority;
            // A catalog effective/default track is a preview, not a fresh
            // viewer choice. Omit Auto so the server can honor remembered
            // tracks and refine compatibility on the source it actually plays.
            var selectedAudioTrackIndex = audioTrackIndex;
            var qualityPreferences = await PrepareReadAsync(context =>
                _playbackManager.ResolveQualityPreferencesAsync(requestToken, context, startRetry));
            EnsureCurrentOwner();
            var candidateVersion = SelectVersion(watchDetail, fileId, qualityPreferences.Quality)
                ?? throw new InvalidOperationException("No playable version found.");
            if (watchPartyPreparation != null && candidateVersion.FileId != fileId)
                throw new InvalidOperationException("The room's selected file is unavailable.");
            FileVersion? scheduledVersion = null;
            if (tvProgram != null)
            {
                var inventory = GetVideoVersions(watchDetail).ToArray();
                scheduledVersion = inventory.FirstOrDefault(version => version.FileId == fileId)
                    ?? throw new PlaybackPlanTerminalException("source_unavailable", null, retryable: false);
                tvProgram.ScheduledVersion = scheduledVersion;
                var channelVersions = DetailVersionRanking.ChannelVersions(scheduledVersion.FileId, watchDetail.Versions, watchDetail.PlaybackVariants);
                _playbackManager.SourceVersionPinned = channelVersions.All(version => version.FileId == scheduledVersion.FileId);
                candidateVersion = DetailVersionRanking.Rank(channelVersions, qualityPreferences.Quality) ?? scheduledVersion;
                var fourK = DetailVersionRanking.ResolutionScore("2160p");
                tvProgram.Only4K = inventory.All(version => DetailVersionRanking.ResolutionScore(version.Resolution) >= fourK);
                Versions = [candidateVersion];
            }
            Resolution = candidateVersion.Resolution;
            _requestedMediaFileId = candidateVersion.FileId;
            // paused_timeout_v1 only for a video watched here: official #5180 leaves it off Cast (a SiloCast receiver
            // plays for its sender), audiobooks and audio-only files, which the paused timeout never ends.
            _playbackManager.LeavesOnPausedTimeout = PlaybackSessionEndRules.AdvertisesPausedTimeout(IsAudiobook, HasRemoteAuthority,
                !string.IsNullOrWhiteSpace(candidateVersion.CodecVideo) || candidateVersion.VideoTracks is { Count: > 0 });
            var startPosition = IsAudiobook
                ? Math.Max(0, absoluteStartPosition - _audiobookPartOffsetSeconds)
                : absoluteStartPosition;
            VideoStartIntent? videoStartIntent = watchDetail.Type is ("movie" or "episode") &&
                !roomPlayback && !IsWatchTogetherPlayback && !HasRemoteAuthority && watchPartyPreparation == null
                ? VideoStartIntent.Resume : null;
            if (videoStartIntent.HasValue)
            {
                if (startPositionOverride.HasValue)
                    videoStartIntent = VideoStartIntent.FilePosition;
                else if (fromStart)
                    videoStartIntent = VideoStartIntent.FromStart;
            }

            // A canceled start may already have reached the server. Only the
            // API delivery layer may retry it, retaining the same attempt ID;
            // a retired read context must never create another start attempt.
            var scheduledStartPosition = startPosition;
            Task<PlaybackStartResponse> StartChosenFileAsync()
            {
                if (tvProgram != null)
                {
                    scheduledStartPosition = tvProgram.LivePosition;
                    startPosition = Math.Max(0, scheduledStartPosition + ScheduledVersionShift(candidateVersion, scheduledVersion));
                }
                return _playbackManager.StartSessionAsync(
                    candidateVersion.FileId,
                    startPosition,
                    forceStartPosition: IsAudiobook || fromStart || startPositionOverride.HasValue,
                    audioTrackIndex: selectedAudioTrackIndex,
                    forceDirectAudioSelection: selectedAudioTrackIndex.HasValue,
                    disableProgressPersistence: IsAudiobook,
                    ct: requestToken,
                    preferences: qualityPreferences,
                    expectedIdentityContext: progressIdentity,
                    watchPartyPreparation: watchPartyPreparation,
                    videoStartIntent: videoStartIntent);
            }

            Task<PlaybackStartResponse> StartPinnedProgramAsync(FileVersion scheduled)
            {
                EnsureCurrentOwner();
                _playbackManager.SourceVersionPinned = true;
                candidateVersion = scheduled;
                Resolution = candidateVersion.Resolution;
                _requestedMediaFileId = candidateVersion.FileId;
                Versions = [candidateVersion];
                return StartChosenFileAsync();
            }

            PlaybackStartResponse session;
            try
            {
                try { session = await StartChosenFileAsync(); }
                catch (Exception error) when (scheduledVersion != null && candidateVersion.FileId != scheduledVersion.FileId &&
                    error is ApiException { StatusCode: 404, ErrorCode: not "installation_changed" } or
                        PlaybackPlanTerminalException { Reason: "source_unavailable", Retryable: false })
                {
                    // A vanished candidate must not be picked again by the planner.
                    session = await StartPinnedProgramAsync(scheduledVersion);
                }
            }
            catch (Exception ex) when (
                ((ex is ApiException api && api.StatusCode == 429 &&
                    PlaybackFailureDescription.IsAccountLimitReason(api.ErrorCode, includeTranscode: retiringTranscode)) ||
                 (ex is PlaybackPlanTerminalException terminal && terminal.Retryable &&
                    PlaybackFailureDescription.IsAccountLimitReason(terminal.Reason, includeTranscode: retiringTranscode))))
            {
                var retired = await retiringSessionTask.WaitAsync(requestToken);
                EnsureCurrentOwner();
                if (!retired)
                    throw;
                LogToFile("state_trace.txt", "Next playback session reached an account limit; server confirmed retirement, retrying once.");
                session = await StartChosenFileAsync();
            }
            EnsureCurrentOwner();
            Exception? inventoryFailure = null;
            if ((_playbackManager.SupportsMultipartTimeline || tvProgram != null) &&
                !GetVideoVersions(watchDetail).Any(version => version.FileId == session.MediaFileId))
            {
                // The server can resume the saved part outside the requested
                // library when alternate versions are allowed.
                try
                {
                    watchDetail = await PrepareReadAsync(context =>
                    {
                        var readOwner = context ?? authority.ApiClient.CaptureContext();
                        if (!authority.ApiClient.IsCurrentIdentityContext(progressIdentity))
                            throw new OperationCanceledException("Playback owner changed.", requestToken);
                        return authority.PlaybackApi.GetWatchDetailAsync(contentId, libraryId: null, ct: requestToken,
                            expectedContext: readOwner, backdropWidth: WatchBackdropWidth);
                    });
                    if (!authority.ApiClient.IsCurrentIdentityContext(progressIdentity))
                        throw new OperationCanceledException("Playback owner changed.", requestToken);
                    _playbackManager.UseWatchDetail(watchDetail);
                }
                catch (Exception ex) when (ex is HttpRequestException or ApiException or System.Text.Json.JsonException)
                {
                    EnsureCurrentOwner();
                    if (!authority.ApiClient.IsCurrentIdentityContext(progressIdentity))
                        throw new OperationCanceledException("Playback owner changed.", requestToken);
                    LogToFile("state_trace.txt", "The accepted playback source inventory could not be refreshed.");
                    if (tvProgram != null && ScheduledChannel.FailureOf(ex) == ProgramFailure.Passing)
                        inventoryFailure = ex;
                }
            }
            if (scheduledVersion != null && DetailVersionRanking.ResolveChannelVersion(scheduledVersion, watchDetail, session) == null)
            {
                if (_playbackManager.SourceVersionPinned)
                    throw new PlaybackPlanTerminalException("source_unavailable", null, retryable: inventoryFailure != null);

                // This plan already owns a stream slot. Release it without reporting a picture we never showed.
                var released = await _playbackManager.TryRetireSessionAsync(finalPosition: double.NaN);
                EnsureCurrentOwner();
                if (!released) throw new PlaybackPlanTerminalException("source_unavailable", null, retryable: true);
                try { session = await StartPinnedProgramAsync(scheduledVersion); }
                catch (Exception error) when (inventoryFailure != null && ScheduledChannel.FailureOf(error) == ProgramFailure.Refused)
                {
                    // The original plan may still be playable once its inventory can be read.
                    throw new HttpRequestException("Could not verify the channel's alternate version.", inventoryFailure);
                }
                EnsureCurrentOwner();
            }
            RecordLimitedPlaybackConnection();
            var bestVersion = AdoptVideoSource(watchDetail, session);
            EnsureVideoPlaybackRateSession();
            Resolution = bestVersion.Resolution;
            if (legacySubtitleProfile != null && session.SubtitleUrls.Count != 0)
            {
                _initialSubtitleProfile = await legacySubtitleProfile;
                EnsureCurrentOwner();
            }
            ResolveInitialSubtitleSelection(
                watchDetail,
                bestVersion,
                session,
                selectedAudioTrackIndex,
                subtitleSelection is >= 0 && subtitleTrackSignature != null &&
                    !(fileId == session.MediaFileId || (fileId == null && watchDetail.Versions.Count == 1))
                    ? null : subtitleSelection,
                subtitleTrackSignature);
            session = await ReconcileInitialSubtitlePlanAsync(session, requestToken);
            EnsureCurrentOwner();
            bestVersion = AdoptVideoSource(watchDetail, session);
            if (tvProgram != null)
            {
                // The server may pick a different version or keep the requested starting second (older servers).
                // Anchor the edge to the accepted timeline, using the runtime shift when the plan corroborates it.
                var shifted = Math.Max(0, scheduledStartPosition + ScheduledVersionShift(bestVersion, scheduledVersion));
                var aligned = Math.Abs(shifted - session.Position) <= .25 ? shifted : session.Position;
                tvProgram.Channel.AlignProgramVersion(tvProgram.Attempt, aligned - scheduledStartPosition);
                // Quality and seek recovery can reopen the stream during this program. Keep its accepted version.
                _playbackManager.SourceVersionPinned = true;
            }
            Resolution = bestVersion.Resolution;
            PlayMethod = session.PlayMethod;
            if (session.ProtocolVersion >= 3)
                _activeQualityTier = session.ActiveQuality;
            AnnouncePlaybackSession(session.SessionId);

            if (Math.Abs(session.Position - startPosition) > 0.001)
            {
                LogToFile("state_trace.txt", $"Using authoritative server session position: local={startPosition:F3} server={session.Position:F3}");
            }
            startPosition = Math.Max(0, session.Position);

            PreparedPlaybackTransport prepared;
            try
            {
                var initialStreamUrl = _playbackManager.StreamUrl;
                if (string.IsNullOrEmpty(initialStreamUrl))
                    throw new InvalidOperationException("No stream URL available.");
                prepared = await PreparePlaybackTransportAsync(session, bestVersion, initialStreamUrl, startPosition, playbackCts.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (!_closing && !requestToken.IsCancellationRequested && IsCurrentOwner() &&
                    requestManager is { CurrentSessionEnded: false } && ReferenceEquals(_playbackManager, requestManager) &&
                    ReferenceEquals(requestManager.CurrentSession, session))
                    _ = requestManager.ReportRouteEventAsync(session, "plan_failed", failure: PlaybackRouteFailure.MediaLoad);
                throw;
            }

            EnsureCurrentOwner();
            if (_closing || !ReferenceEquals(_playbackManager?.CurrentSession, session))
            { ReportAbandonedPlayback(expectedOwner); return; }

            _mpv?.SetProperty(
                "speed",
                (IsAudiobook ? _settingsService.GetAudiobookPlaybackRate(ContentId) :
                    IsWatchTogetherPlayback ? 1 : DesiredVideoPlaybackRate)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (subtitleAppearanceTask.IsCompletedSuccessfully)
            {
                PushResolvedSubtitlePreferences();
            }
            else
            {
                _ = ApplySubtitleAppearanceWhenLoadedAsync(subtitleAppearanceTask, _activeAuthority, _apiClient.CaptureContext(), Volatile.Read(ref _playRequestGeneration));
            }

            _videoWindow?.ReleaseVisibility(playbackCts);
            // From program to program the player stays as it is, in fullscreen too.
            if (tvProgram == null) SetState(IsAudiobook ? PlayerState.Minimized : PlayerState.Expanded);
            ApplyPreparedTransport(prepared);

            LogToFile(
                "state_trace.txt",
                $"LoadFile: transport={prepared.Plan.TransportKind} url={PlaybackUrlRedactor.Redact(prepared.LocalUrl)}");

            // Phase 2b: apply pre-play subtitle selection by setting mpv's "sid"
            // property BEFORE loadfile so the initial state is the user's choice.
            // -1 = "no" (off), 0+ = 1-based mpv sid. null = don't touch, let mpv default.
            ApplyPendingSubtitleSelection();

            // Disconnect before checking: cancellation that already won takes the
            // cleanup path; later caller cancellation cannot retire mpv or its watchdog.
            cancelPreparation.Unregister();
            EnsureCurrentOwner();
            if (_closing || !ReferenceEquals(_playbackManager?.CurrentSession, session))
            { ReportAbandonedPlayback(expectedOwner); return; }
            // Room startup stays held through FileLoaded. Only a due room
            // command may release it after the media becomes playable.
            IsPaused = IsWatchTogetherPlayback;
            BeginMpvLoad(prepared, restorePaused: IsWatchTogetherPlayback);
            if (tvProgram != null) tvProgram.Submitted = true;
            LogToFile("state_trace.txt", "Play() called");

            _mpv?.SendScriptMessage("osc-set-play-method", session.PlayMethod ?? "direct");
        }
        catch (Exception) when (requestManager?.CurrentSessionEnded == true && ReferenceEquals(requestManager, _playbackManager) &&
            (_closing || !requestToken.IsCancellationRequested && IsCurrentOwner()))
        {
            // SessionEnded owns the notice and close. Keep its manager attached until
            // the queued handler runs, even if the initial subtitle replan failed first.
        }
        catch (Exception) when (requestToken.IsCancellationRequested || !IsCurrentOwner())
        {
            playbackCts.Cancel();
            if (ReferenceEquals(_playbackCts, playbackCts) && ReferenceEquals(_playbackManager, requestManager))
            {
                CancelPendingFileLoadTimeout();
                StopDirectStreamProxy();
                StopHlsProxy();
                WatchDirectTransport(null);
                _playbackManager = null;
                _playbackCts = null;
                IsLoading = false;
                // Preserve the EOF guard during a reserved hand-off, but leave
                // cleanup for the latest reservation if it never reaches core.
                var superseded = requestGeneration != Volatile.Read(ref _playRequestGeneration) ||
                    !ReferenceEquals(scopedIntent, Volatile.Read(ref _scopedViewerPlayCts));
                _retiredPlayContentId = contentId;
                if (!superseded)
                    CompleteRetiredPlayHandoff();
            }
            loadingWindow?.HideLoadingOverlay(loadingOwner);
            if (requestManager != null)
            {
                try { await requestManager.StopSessionAsync(); }
                catch (Exception stopEx) { LogToFile("state_trace.txt", $"Canceled start cleanup error: {stopEx.Message}"); }
                requestManager.ProgressReportingFailed -= OnProgressReportingFailed;
                requestManager.SessionEnded -= OnPlaybackSessionEnded;
                requestManager.Dispose();
            }
            playbackCts.Dispose();
            throw new OperationCanceledException("Playback request retired.", requestToken);
        }
        catch (Exception ex)
        {
            // Going idle below ends the room's playback flag; the fallback decision needs it as it was.
            var activeRoomPlayback = IsWatchTogetherPlayback;
            CancelPendingFileLoadTimeout();
            LogToFile("player_crash.txt", ex.ToString());
            if (ex is ApiException { StatusCode: 404 })
                _watchDetailPrefetches.Invalidate(WatchPreparationKey(contentId, libraryId, fileId));
            var (errTitle, errDetail) = DescribePlaybackError(ex);
            ErrorMessage = errDetail;
            IsLoading = false;
            SetSwitchingContent(false);

            _playbackCts?.Cancel();
            StopDirectStreamProxy();
            StopHlsProxy();
            if (tvProgram == null) _videoWindow?.Hide();
            if (_playbackManager != null)
            {
                try { await _playbackManager.StopSessionAsync(); } catch (Exception stopEx) { LogToFile("state_trace.txt", $"StopSession error: {stopEx.Message}"); }
                _playbackManager.ProgressReportingFailed -= OnProgressReportingFailed;
                _playbackManager.SessionEnded -= OnPlaybackSessionEnded;
                _playbackManager.Dispose();
                WatchDirectTransport(null);
                _playbackManager = null;
            }
            _playbackCts?.Dispose();
            _playbackCts = null;
            if (tvProgram != null)
            {
                // The channel says so, and tries again or waits for the next program.
                ContentId = null;
                ErrorMessage = null;
                FailTvProgram(tvProgram, ex);
                return;
            }
            SetState(PlayerState.Idle);
            if (watchPartyPreparation != null)
            {
                loadingWindow?.HideLoadingOverlay(loadingOwner);
                throw;
            }
            // A room member refused the room's file may be able to ask the room for another version.
            if (!TryBeginRoomSourceFallback(ex, activeRoomPlayback, contentId, loadingOwner, errTitle, errDetail))
                App.MainWindowInstance?.ShowPlaybackError(errTitle, errDetail);
        }
        finally
        {
            // Every exit retires this preparation's suppression, including
            // cancellation, failure and early return. Owner matching preserves
            // any successor's suppression; releasing does not show the window.
            _videoWindow?.ReleaseVisibility(playbackCts);
        }
    }

    // Mirrors webui describePlaybackSessionError (commit 8115bdb). Returns a
    // (title, detail) pair tuned to the failure mode so the user sees a useful
    // message instead of a raw exception string.
    private static (string Title, string Detail) DescribePlaybackError(Exception ex)
    {
        if (ex is PlaybackPlanTerminalException terminal)
        {
            var description = ForShellErrorSurface(PlaybackFailureDescription.Describe(terminal), terminal.Reason);
            return (description.Title, description.Message);
        }
        if (ex is ApiException api)
        {
            var transportDescription = PlaybackFailureDescription.DescribeTransport(api);
            if (transportDescription != null)
                return (transportDescription.Title, transportDescription.Message);
            return (PlaybackUnavailableTitle, ApiProblemText.Display(api, string.IsNullOrWhiteSpace(api.Message)
                ? AppStrings.Get("web.player.watch.startFailed", fallback: "Silo could not start playback.") : null));
        }
        if (ex is UserStateChangedException)
            return ("Progress changed", "This title's saved progress changed while playback was starting. Try again.");
        if (ex.Message == "No compatible file version found")
            return (AppStrings.Get("web.player.error.noPlayableVersion.title", fallback: "No playable version found"),
                AppStrings.Get("web.player.error.noPlayableVersion.message", fallback: "Silo couldn't find a way to play this file on this device. Try another version if one is available."));
        if (!string.IsNullOrWhiteSpace(ex.Message))
            return (PlaybackUnavailableTitle, ex.Message);
        return (PlaybackUnavailableTitle, AppStrings.Get("web.player.watch.startFailed", fallback: "Silo could not start playback."));
    }

    private static string PlaybackUnavailableTitle => AppStrings.Get("web.player.watch.playbackUnavailable", fallback: "Playback unavailable");

    // The session this player already left for a server end, so a second answer for it shows nothing more.
    private string? _serverEndedSessionLeft;
    private TaskCompletionSource? _serverEndNoticeKey;

    /// <summary>
    /// Handles <see cref="PlaybackManager.SessionEnded"/>: the server ended this session for good (official #5180 and
    /// #5225), either with a paused timeout or without a specific reason. The player stops
    /// at once, shows one notice and leaves from every state (full, fullscreen, mini player, picture in picture), and
    /// closing retires its retry, reconnect and recovery. The server kept the resume position, so playing again continues
    /// from the same spot. An answer for a session this player no longer plays (it was replaced) is ignored.
    /// </summary>
    private void OnPlaybackSessionEnded(string sessionId, PlaybackSessionEndReason reason)
    {
        LogToFile("state_trace.txt", $"PlaybackSessionEnded: session={sessionId} reason={reason}");
        var dispatcher = App.MainWindowInstance?.DispatcherQueue;
        if (dispatcher == null || !dispatcher.TryEnqueue(() => LeaveServerEndedSession(sessionId, reason)))
            LeaveServerEndedSession(sessionId, reason);
    }

    /// <summary>The control socket's paused-timeout mint: the manager ends the same session, which leaves through <see cref="OnPlaybackSessionEnded"/>.</summary>
    private void OnControlSessionEnded(string sessionId, PlaybackSessionEndReason reason) => _playbackManager?.ReportServerEnd(sessionId, reason);

    private void LeaveServerEndedSession(string sessionId, PlaybackSessionEndReason reason)
    {
        var manager = _playbackManager;
        if (_closing || manager == null ||
            (State == PlayerState.Idle && _playbackCts is not { IsCancellationRequested: false }) ||
            !string.Equals(manager.SessionId, sessionId, StringComparison.Ordinal))
        {
            LogToFile("state_trace.txt", $"Session end for {sessionId} ignored: this player no longer plays it.");
            return;
        }
        if (string.Equals(_serverEndedSessionLeft, sessionId, StringComparison.Ordinal)) return;
        _serverEndedSessionLeft = sessionId;
        // Before the first load there is no transition back to Idle to detach
        // the room. A newer room start can already have reserved its turn.
        if (State == PlayerState.Idle && IsWatchTogetherPlayback &&
            ReferenceEquals(_roomPreparationOwner.Reservation, Volatile.Read(ref _viewerPlayReservation)))
        {
            var coordinator = App.Services.GetService<WatchTogetherCoordinator>();
            // Joining a matching room can attach this very session during a solo start.
            if (_roomPreparationOwner.Generation == Volatile.Read(ref _roomPlaybackGeneration) ||
                coordinator?.IsAttachedTo(sessionId) == true)
            {
                if (coordinator != null) coordinator.NotifyPlaybackEnded();
                else SetWatchTogetherPlayback(false);
            }
        }
        // The toast stays on the page the viewer lands on. Closing first keeps the pause below from reporting
        // to the ended session.
        _serverEndNoticeKey = reason is PlaybackSessionEndReason.Administrator or PlaybackSessionEndReason.Ended
            ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        App.Services.GetRequiredService<ToastService>().PlaybackEnded(PlaybackSessionEndRules.Notice(reason), _serverEndNoticeKey);
        if (_serverEndNoticeKey is { } notice && _webSocket is { } socket && socket.SessionId == sessionId)
        {
            // Close media now. Only the ended session's socket may outlive close,
            // and only to enrich the already-keyed notice, never to control playback.
            _webSocket = null;
            _ = DrainTerminalCommandAsync(socket, notice.Task);
        }
        _ = CloseEndedPlaybackAsync(sessionId);
        _mpv?.Pause();
    }

    private async Task CloseEndedPlaybackAsync(string sessionId)
    {
        // Close cancels the entire request lane. Let an accepted play retire
        // the ended manager itself, or close it here if the play is abandoned.
        while (PendingReplacement() is { } replacement)
        {
            await replacement;
            if (_closing || _playbackManager?.SessionId != sessionId) return;
        }
        await CloseAsync();
    }

    private async Task DrainTerminalCommandAsync(PlaybackWebSocket socket, Task noticeDismissed)
    {
        var received = socket.RestrictToTerminalCommands();
        socket.EventReceived -= HandleWebSocketEvent;
        socket.SessionEnded -= OnControlSessionEnded;
        await Task.WhenAny(received, noticeDismissed).ConfigureAwait(false);
        socket.CommandReceived -= HandleWebSocketCommand;
        socket.Disconnect();
    }

    /// <summary>
    /// Handles <see cref="PlaybackManager.ProgressReportingFailed"/>. A short
    /// CDN, Wi-Fi, or server interruption must not immediately throw the user
    /// out of a healthy local decode. Recreate the server session at the
    /// current media position; if that restart fails, the player remains open
    /// with explicit Retry and Exit actions.
    /// </summary>
    private void OnProgressReportingFailed(string message)
    {
        LogToFile("state_trace.txt", $"ProgressReportingFailed: {message}");
        var dispatcher = App.MainWindowInstance?.DispatcherQueue;
        // A media failure's recovery may replace this session before the queued handler runs; that replacement stands.
        var failedSessionId = _playbackManager?.SessionId;
        Action handle = () =>
        {
            if (_closing || State == PlayerState.Idle || _playbackTerminalState != null || _playbackManager?.CurrentSession == null ||
                !string.Equals(_playbackManager.SessionId, failedSessionId, StringComparison.Ordinal))
                return;

            ErrorMessage = message;
            ShowNotice(
                "Reconnecting playback",
                "The server connection was interrupted. Resuming from your current position…",
                "warning");
            _ = RecoverInterruptedStreamAsync(ProgressSample(_playbackManager, CurrentMediaPosition).Position, "progress-reporting-failed");
        };
        if (dispatcher != null)
            dispatcher.TryEnqueue(() => handle());
        else
            handle();
    }

    private void StartPlaybackStallWatchdog()
    {
        _stallDetector.Reset(CurrentMediaPosition, DateTimeOffset.UtcNow);
        _stallRecoveryLastAttemptMs = 0;
        var timer = new Timer(_ => CheckPlaybackStall(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        Interlocked.Exchange(ref _stallWatchdogTimer, timer)?.Dispose();
    }

    private void BeginMpvLoad(PreparedPlaybackTransport prepared, bool restorePaused)
        => BeginOwnedMpvLoad(prepared, restorePaused, null);

    private void BeginOwnedMpvLoad(PreparedPlaybackTransport prepared, bool restorePaused, Action<long>? acceptLoad,
        Action<PlaybackBusyOwner>? acceptBusy = null, Action<double?>? landing = null)
    {
        // Hand this attempt's exact identity to the initiating operation before
        // any preparation/native call can fail. A different load invalidates it.
        var fileOwner = Interlocked.Increment(ref _playbackFileGeneration);
        acceptLoad?.Invoke(fileOwner);
        if (!_sessionHasFramed) RetireNativeMenus();
        EnsureVideoPlaybackRateSession();
        RecordLimitedPlaybackConnection();
        AdoptBufferingQualityPlan();
        StartPlaybackStallWatchdog();
        _idleRemuxResume.ResetPauseClock();
        var mpv = _mpv ?? throw new InvalidOperationException("The native player is unavailable.");
        var manager = _playbackManager ?? throw new InvalidOperationException("The playback session is unavailable.");
        var sessionId = manager.SessionId
            ?? throw new InvalidOperationException("The playback session ended before media loading began.");
        var loadingOwner = _playbackCts;
        PrepareAppliedSubtitleFileForReload();
        RetireForeignSubtitleSelections();
        var wasAudiobookPaused = IsAudiobook && IsAudiobookPaused;
        bool? pendingViewerPause;
        PlaybackBusyOwner loadBusyOwner;
        lock (_playbackBusyLock)
        {
            pendingViewerPause = TakeTransportPauseIntent();
            loadBusyOwner = BeginMpvLoadBusy();
        }
        var busyTransferred = false;
        CancellationTokenSource ownerCts;
        long generation;
        try
        {
            acceptBusy?.Invoke(loadBusyOwner);
            busyTransferred = acceptBusy != null;
            // Cancellation can synchronously resume the outgoing subtitle
            // choice. Publish the replacement's loading owner first so that
            // choice waits for this file's initialization before applying.
            // The current initiating owner supplies nullable explicit pause intent.
            CancelPendingLoadedMediaInitialization();
            CancelPendingFileLoadTimeout();
            var playbackToken = _playbackCts?.Token ?? CancellationToken.None;
            ownerCts = CancellationTokenSource.CreateLinkedTokenSource(playbackToken);
            generation = Interlocked.Increment(ref _fileLoadGeneration);
            RetireEpisodeEnd();
            Volatile.Write(ref _nextUpPromptSeconds, NextUpPromptUnloaded);
            lock (_liveSubtitleLock)
                TryRetainLiveSubtitleTranslationLocked(_liveSubtitleJobId);
            _fileLoadTimeoutCts = ownerCts;
            // A viewer choice made during cancellation belongs to the new load revision.
            lock (_playbackBusyLock)
                _restorePausedAfterLoad = IsWatchTogetherPlayback ? _roomPlaybackPaused : (TakeTransportPauseIntent(loadBusyOwner.Revision) ?? pendingViewerPause ?? restorePaused);
            NotifyAudiobookPauseChange(wasAudiobookPaused);
            _transportHasFirstOutput = false;
            _transportStartPosition = Math.Max(0, PlaybackTimeline.ToMediaTime(
                prepared.ResumeAfterLoadSeconds > 0 ? prepared.ResumeAfterLoadSeconds : prepared.MpvLoadStartSeconds,
                prepared.TimelineOffsetSeconds)) + _audiobookPartOffsetSeconds;
            SetConnectionMediaActive(true);
            // A program loads under its channel's cover, and one that is on again shows its last picture: never the library's.
            if (_sessionHasFramed || _tvProgram != null)
            {
                mpv.SendScriptMessage("osc-set-transport-reloading", "true");
                // The freeze below is not a viewer pause; publish what this load restores.
                mpv.SendScriptMessage("osc-set-transport-reload-pause", _restorePausedAfterLoad == true ? "true" : "false");
            }
            else
            {
                if (loadingOwner != null)
                    App.MainWindowInstance?.ShowLoadingOverlay(loadingOwner);
                mpv.SendScriptMessage("osc-set-loading", "true");
            }
            PublishPlaybackHudPreferences(mpv);

            ConfigureAudioOutput(mpv);
            var bufferProfile = prepared.Plan.IsHls
                ? MpvNetworkBufferSizing.Default
                : MpvNetworkBufferSizing.ForBitrateKbps(ActiveVersion?.Bitrate ?? 0);
            mpv.ConfigureNetworkBuffer(
                bufferProfile.MaxMiB,
                bufferProfile.BackMiB,
                bufferProfile.ReadAheadSeconds,
                bufferProfile.StreamMiB);

            // Freeze the outgoing transport before replacing it. Resuming mpv
            // immediately after an asynchronous loadfile command can expose a
            // few seconds from the old stream (or the pre-seek HLS fragment)
            // before the new file's start position is applied, which looks
            // exactly like the opening transcode segment replaying once.
            // FileLoaded is the single authority that restores play/pause.
            mpv.Pause();
            // Do not carry an original file's aid into a single-track remux/HLS load.
            mpv.SetProperty("aid", "auto");
            // Only a verified native/sidecar selection may enable captions on
            // the new file; mpv's default track is not the server's choice.
            mpv.SetSubtitleTrack(0);
            Volatile.Write(ref _mpvLoadingOverlayOwner, loadingOwner);
            var authority = _activeAuthority;
            var identity = authority.ApiClient.CaptureIdentityContext();
            // A play reservation can be abandoned without retiring this native load.
            bool SessionCurrent() => !_closing && !manager.CurrentSessionEnded && ReferenceEquals(mpv, _mpv) &&
                ReferenceEquals(manager, _playbackManager) && manager.SessionId == sessionId &&
                ReferenceEquals(loadingOwner, _playbackCts) && loadingOwner?.IsCancellationRequested != true &&
                ReferenceEquals(authority, _activeAuthority) && authority.ApiClient.IsCurrentIdentityContext(identity);
            var output = new NativeOutputOwner(SessionCurrent, fileOwner, prepared.LocalUrl) { Session = manager.CurrentSession };
            output.Plan = prepared.Plan;
            if (landing == null && _nativeOutputOwner is { Session: { } prior } previous && prior.MediaFileId == output.Session?.MediaFileId)
                landing = Volatile.Read(ref previous.CompanionLanding);
            output.CompanionLanding = landing;
            _nativeOutputOwner = output;
            // From this load on mpv's events are the program's.
            GiveMpvToTvProgram();
            WatchDirectTransport(prepared.DirectTransport);
            try
            {
                // Signed files use the captured server origin even when there is no gateway handler.
                if (MpvPlayer.CanOpenSignedDirectStream(prepared.LocalUrl))
                {
                    Uri.TryCreate(identity.BaseUrl, UriKind.Absolute, out var serverOrigin);
                    mpv.LoadFileWithMediaHandler(prepared.LocalUrl, prepared.MpvLoadStartSeconds, fileOwner,
                        prepared.DirectTransport is { } directTransport ? () => CreateDirectReaderHandler(directTransport) : null,
                        serverOrigin);
                }
                else
                    mpv.LoadFile(prepared.LocalUrl, null, prepared.MpvLoadStartSeconds, fileGeneration: fileOwner);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ReportNativePlanFailure(PlaybackRouteFailure.MediaLoad, output);
                throw;
            }
            // A replan replay can now replace the session as well as its media.
            if (_announcedPlaybackSessionId != sessionId && SessionCurrent())
                AnnouncePlaybackSession(sessionId);
        }
        catch
        {
            void ClearFailedLoad()
            {
                mpv.SendScriptMessage("osc-set-loading", "false");
                mpv.SendScriptMessage("osc-set-transport-reloading", "false");
                mpv.SendScriptMessage("osc-set-buffering", "false");
                CancelPendingFileLoadTimeout();
            }
            // A track/version operation that accepted the claim owns its
            // failure recovery and release. Do not retire that caller's claim
            // before its catch can report or reconcile the failed load.
            if (!busyTransferred) ReleasePlaybackBusy(loadBusyOwner, ClearFailedLoad);
            else
            {
                var pausedBeforeFailure = IsAudiobook && IsAudiobookPaused;
                lock (_playbackBusyLock)
                    if (OwnsPlaybackBusy(loadBusyOwner)) ClearFailedLoad();
                NotifyAudiobookPauseChange(pausedBeforeFailure);
            }
            throw;
        }

        _ = MonitorFileLoadAsync(
            generation,
            ownerCts,
            manager,
            sessionId,
            ContentId,
            prepared.Plan.TransportKind == PlaybackTransportKind.DirectProgressive
                ? TimeSpan.FromSeconds(15)
                : TimeSpan.FromSeconds(30));
    }

    private void ConfigureAudioOutput(MpvPlayer mpv)
    {
        var bitstream = _settingsService.Load().AudioBitstreamPassthrough;
        mpv.SetProperty("audio-spdif", bitstream ? "ac3,eac3,dts-hd,truehd" : "");
        mpv.SetProperty("audio-exclusive", bitstream ? "yes" : "no");
        mpv.SetProperty("audio-channels", bitstream ? "auto" : "auto-safe");
        // The video renderer is an owned popup whose presentation cadence can
        // be throttled by DWM when focus moves to another application. Always
        // keep audio as the master clock; otherwise display-resample can burst
        // queued video frames after deactivation while audio stays at 1x.
        // Audio ownership is also required for compressed HDMI passthrough.
        mpv.SetProperty("video-sync", "audio");
    }

    private void UpdateDisplayWakeLock(bool active)
    {
        var dispatcher = App.MainWindowInstance?.DispatcherQueue;
        if (dispatcher == null)
        {
            LogToFile("state_trace.txt", $"Display wake lock skipped (no UI dispatcher), requested={active}");
            return;
        }

        if (!dispatcher.HasThreadAccess)
        {
            if (!dispatcher.TryEnqueue(() => UpdateDisplayWakeLock(active)))
                LogToFile("state_trace.txt", $"Display wake lock dispatch failed, requested={active}");
            return;
        }

        try
        {
            if (active && !_displayRequestActive)
            {
                if (SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired) == 0)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                _displayRequestActive = true;
                LogToFile("state_trace.txt", "Display wake lock acquired");
            }
            else if (!active && _displayRequestActive)
            {
                if (SetThreadExecutionState(EsContinuous) == 0)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                _displayRequestActive = false;
                LogToFile("state_trace.txt", "Display wake lock released");
            }
        }
        catch (Exception ex)
        {
            _displayRequestActive = false;
            LogToFile("state_trace.txt", $"Display wake lock update failed: {ex.Message}");
        }
    }

    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;
    private const uint EsContinuous = 0x80000000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint executionState);

    private async Task MonitorFileLoadAsync(
        long generation,
        CancellationTokenSource ownerCts,
        PlaybackManager expectedManager,
        string expectedSessionId,
        string? expectedContentId,
        TimeSpan loadDeadline)
    {
        var output = _nativeOutputOwner;
        try
        {
            await Task.Delay(loadDeadline, ownerCts.Token).ConfigureAwait(false);

            if (!ReferenceEquals(
                    Interlocked.CompareExchange(ref _fileLoadTimeoutCts, null, ownerCts),
                    ownerCts))
                return;

            if (generation != Volatile.Read(ref _fileLoadGeneration) ||
                _closing ||
                !_switchingContent ||
                !IsLoading ||
                !ReferenceEquals(_playbackManager, expectedManager) ||
                !string.Equals(expectedManager.SessionId, expectedSessionId, StringComparison.Ordinal) ||
                !string.Equals(ContentId, expectedContentId, StringComparison.Ordinal))
                return;

            var attempt = Interlocked.Increment(ref _consecutiveFileLoadTimeouts);
            if (TryHandleStartupTimeout(output)) return;
            var mediaPosition = PlaybackRecoveryPosition;
            LogToFile(
                "state_trace.txt",
                $"File load timed out: attempt={attempt} " +
                $"mediaPos={mediaPosition:F1} transport={_activeTransportPlan?.TransportKind}");

            if (attempt == 1)
            {
                await RecoverInterruptedStreamAsync(mediaPosition, "file-load-timeout")
                    .ConfigureAwait(false);
                return;
            }

            if (_tvProgram is { } tv)
            {
                tv.Channel.OnProgramFailed(tv.Attempt, ProgramFailure.Passing);
                return;
            }
            const string detail = "The media stream did not become ready after two attempts.";
            ErrorMessage = detail;
            var dispatcher = App.MainWindowInstance?.DispatcherQueue;
            if (dispatcher != null)
            {
                dispatcher.TryEnqueue(async () =>
                {
                    await CloseAsync();
                    App.MainWindowInstance?.ShowPlaybackError("Playback timed out", detail);
                });
            }
            else
            {
                await CloseAsync();
            }
        }
        catch (OperationCanceledException) when (ownerCts.IsCancellationRequested)
        {
            // The expected file loaded, playback changed, or teardown began.
        }
        catch (Exception ex)
        {
            LogToFile("player_recovery_error.txt", $"File-load watchdog failed: {ex}");
        }
        finally
        {
            Interlocked.CompareExchange(ref _fileLoadTimeoutCts, null, ownerCts);
            ownerCts.Dispose();
        }
    }

    private void CancelPendingFileLoadTimeout()
    {
        _livePlaybackSettings.Cancel();
        Interlocked.Increment(ref _fileLoadGeneration);
        lock (_playbackBusyLock) _suppressedEpisodeEnd = null;
        var cts = Interlocked.Exchange(ref _fileLoadTimeoutCts, null);
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        cts?.Dispose();
        _restorePausedAfterLoad = null;
        _failedLoadPauseIntent = null;
    }

    private void StartLoadedMediaInitialization()
    {
        CancelPendingLoadedMediaInitialization();
        var playbackToken = _playbackCts?.Token ?? CancellationToken.None;
        var ownerCts = CancellationTokenSource.CreateLinkedTokenSource(playbackToken);
        _loadedMediaInitCts = ownerCts;
        // Publish the cancellation owner before its generation, so a manual
        // read cannot capture a new generation with no initializer owner.
        var generation = Interlocked.Increment(ref _loadedMediaInitGeneration);

        // Always enter the worker, even if cancellation wins immediately, so
        // the owner CTS is deterministically retired in its finally block.
        _ = Task.Run(() => InitializeLoadedMediaAsync(generation, ownerCts));
    }

    private async Task InitializeLoadedMediaAsync(
        long generation,
        CancellationTokenSource ownerCts)
    {
        var ct = ownerCts.Token;
        try
        {
            if (!IsLoadedMediaInitializationCurrent(generation, ownerCts)) return;
            RetireForeignSubtitleSelections();
            var subtitleFailureSession = _playbackManager?.CurrentSession;
            if (subtitleFailureSession is { SubtitleReconciliationFailed: true, IsSubtitleBurnedIn: true })
            {
                lock (_subtitleTrackStateLock)
                {
                    // The manager kept the playable burn-in grant after rejection.
                    // Do not let an outgoing initial slot reissue the failed pick,
                    // or persist a deferred preference that was never executed.
                    // A newer manager-owned choice still wins over that grant.
                    _pendingInitialServerSubtitleIndex = null;
                    _pendingAutomaticSubtitleSelection = null;
                    // Execution below consumes preferences by retained identity;
                    // an outgoing index cannot attest whether the grant fulfilled it.
                }
            }
            // Clearing/replacing the initial choice also retires its automatic
            // refinement; it must not overwrite a newer manager-owned choice.
            if (!_pendingInitialServerSubtitleIndex.HasValue) _pendingAutomaticSubtitleSelection = null;
            SendTitleToOsc();
            SendMediaInfoToOsc();
            SendAudioTrackListToOsc();
            SendChapterListToOsc();
            SyncSeekPreviews();
            LoadSubtitles();
            SendSubtitleListToOsc();
            SendQualityInfoToOsc();
            // Do not let settings from the previous file/profile act during
            // the short asynchronous refresh window for this media load.
            ResetAutoSkipSettings();
            SendMarkersToOsc();

            // Settings and subtitle execution must not wait on each other:
            // either the profile read or a complete sidecar download can be slow.
            if (!IsLoadedMediaInitializationCurrent(generation, ownerCts)) return;
            var settingsTask = SendAutoSkipSettingsToOscAsync(ct);
            try
            {
                var applyInitialSubtitleSelection = !TryApplyLegacyInitialSubtitleSelection();
                var subtitleManager = _playbackManager;
                if (_pendingAutomaticSubtitleSelection is { } automatic && subtitleManager?.CurrentSession is { } session)
                {
                    // Only the loaded file can attest native identity. Re-resolve the
                    // automatic choice over executable routes, retaining candidate priority.
                    if (!IsLoadedMediaInitializationCurrent(generation, ownerCts)) return;
                    lock (_subtitleTrackStateLock)
                    lock (subtitleManager.SubtitleInventorySyncRoot)
                    {
                        applyInitialSubtitleSelection = ReferenceEquals(_pendingAutomaticSubtitleSelection, automatic);
                        if (applyInitialSubtitleSelection)
                        {
                            var routes = CaptureSubtitleSelectionRoutes(session.SubtitleUrls);
                            var automaticIndex = SubtitleAutoSelect.Resolve(automatic with
                            {
                                Tracks = SubtitleAutoSelect.BuildCandidates(session.SubtitleUrls,
                                    Versions.FirstOrDefault(v => v.FileId == session.MediaFileId)?.SubtitleTracks,
                                    t => HasSubtitleSelectionRoute(t, routes)),
                                CurrentTrackIndex = SubtitleAutoSelect.GrantedIndex(session),
                            });
                            _pendingAutomaticSubtitleSelection = null;
                            _pendingInitialServerSubtitleIndex = automaticIndex ?? -1;
                            if (session.ProtocolVersion >= 3)
                            {
                                var automaticTrack = automaticIndex.HasValue
                                    ? session.SubtitleUrls.FirstOrDefault(track => track.Index == automaticIndex) : null;
                                if (automaticIndex.HasValue && automaticTrack == null ||
                                    !subtitleManager.TryRecordLocalSubtitleSelection(session, automaticTrack, isAutomatic: true))
                                    applyInitialSubtitleSelection = false;
                            }
                        }
                    }
                }
                var requestedSubtitleExecutedLocally = false;
                if (!IsLoadedMediaInitializationCurrent(generation, ownerCts)) return;
                if (TryApplyLegacyInitialSubtitleChoice(generation, ownerCts)) applyInitialSubtitleSelection = false;
                if (applyInitialSubtitleSelection)
                {
                    var resolvedSubtitleIndex = _pendingInitialServerSubtitleIndex ??
                        (_playbackManager is { } loadManager &&
                            (loadManager.CurrentSession?.ProtocolVersion >= 3 || loadManager.CaptureLocalSubtitleIntent().HasSelection)
                            ? loadManager.SubtitleSelectionForLoad : (int?)null);
                    // Legacy immediate/native picks need not create manager
                    // intent. Re-resolve their executed identity after a direct
                    // reopen cleared sid, but never across file/session/profile
                    // boundaries or ahead of a newer pending choice.
                    if (!resolvedSubtitleIndex.HasValue &&
                        _playbackManager?.CurrentSession is { ProtocolVersion: < 3 } legacySession &&
                        legacySession.MediaFileId == _executedSubtitleFileId &&
                        legacySession.SessionId == _executedSubtitleSessionId &&
                        _executedSubtitleContext is { } executedContext &&
                        _activeAuthority.ApiClient.IsCurrentContext(executedContext) &&
                        _executedSubtitleTrack is { } executedTrack)
                        resolvedSubtitleIndex = ResolveReloadSubtitleChoice(executedTrack, _executedSubtitleFileId)?.Index;
                    var manualChoice = Volatile.Read(ref _subtitleSelectionOperation);
                    if (manualChoice is { Accepted: true } && IsCurrentSubtitleChoice(manualChoice) &&
                        Volatile.Read(ref manualChoice.PreferenceClaimed) == 0)
                    {
                        var mapped = manualChoice.RequestedTrack == null ? null :
                            ResolveReloadSubtitleChoice(manualChoice.RequestedTrack, manualChoice.SourceFile);
                        if (manualChoice.RequestedTrack != null && mapped == null)
                        {
                            RestoreExecutedSubtitleSelection(reapply: true);
                            ShowSubtitleSelectionUnavailable();
                            // The pick is handled; finish the loaded file's initialization.
                            resolvedSubtitleIndex = null;
                        }
                        else
                            resolvedSubtitleIndex = mapped?.Index ?? -1;
                    }
                    if (resolvedSubtitleIndex is int initialSubtitleIndex)
                    {
                        _pendingInitialServerSubtitleIndex = null;
                        if (!IsLoadedMediaInitializationCurrent(generation, ownerCts)) return;
                        var subtitleIntent = _playbackManager?.CaptureLocalSubtitleIntent();
                        var selectionExecuted = await SelectSubtitleByServerIndexAsync(initialSubtitleIndex, persist: false);
                        // A rejected server refinement need not prevent local execution.
                        // Off only satisfies the request when it was really Off, not
                        // when an unmatched subtitle identity resolved to -1.
                        requestedSubtitleExecutedLocally = selectionExecuted &&
                            subtitleFailureSession is { IsSubtitleBurnedIn: false } &&
                            _executedSubtitleFileId == subtitleFailureSession.MediaFileId &&
                            (_executedSubtitleTrack?.Index ?? -1) == initialSubtitleIndex &&
                            (initialSubtitleIndex >= 0 || subtitleIntent?.Track == null) &&
                            _playbackManager?.IsRetainedSubtitleUnavailable != true;
                    }
                }
                if (!IsLoadedMediaInitializationCurrent(generation, ownerCts)) return;
                if (subtitleFailureSession?.SubtitleReconciliationFailed == true &&
                    ReferenceEquals(subtitleFailureSession, _playbackManager?.CurrentSession))
                {
                    subtitleFailureSession.SubtitleReconciliationFailed = false;
                    if (!requestedSubtitleExecutedLocally) ShowSubtitleSelectionUnavailable();
                }
            }
            finally
            {
                // Observe settings even if subtitle work fails or this load retires,
                // before the outer finally disposes their shared owner CTS.
                await settingsTask;
            }

            if (!IsLoadedMediaInitializationCurrent(generation, ownerCts)) return;
            await SendSubtitleAiAvailabilityToOscAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A newer load, playback switch, or close owns the player now.
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Loaded-media initialization failed: {ex}");
        }
        finally
        {
            Interlocked.CompareExchange(ref _loadedMediaInitCts, null, ownerCts);
            ownerCts.Dispose();
        }
    }

    private bool IsLoadedMediaInitializationCurrent(
        long generation,
        CancellationTokenSource ownerCts) =>
        !ownerCts.IsCancellationRequested &&
        generation == Volatile.Read(ref _loadedMediaInitGeneration) &&
        ReferenceEquals(Volatile.Read(ref _loadedMediaInitCts), ownerCts) &&
        !_closing &&
        State != PlayerState.Idle;

    private void CancelPendingLoadedMediaInitialization()
    {
        // Cancellation can synchronously resume an OSC selection's await.
        // Retire its load generation before any read continuation observes it.
        Interlocked.Increment(ref _loadedMediaInitGeneration);
        CancelSubtitleSelectionRead();
        var cts = Interlocked.Exchange(ref _loadedMediaInitCts, null);
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        // The worker owns disposal so cancellation cannot race its token reads.
    }

    private void StopPlaybackStallWatchdog()
    {
        Interlocked.Exchange(ref _stallWatchdogTimer, null)?.Dispose();
        _stallDetector.Reset();
        _stallRecoveryLastAttemptMs = 0;
    }

    private void CheckPlaybackStall()
    {
        if (_live != null) return;
        // Timer callbacks may overlap when a native read outlasts the period.
        // Own the whole callback, including detector/recovery bookkeeping after
        // the buffering sample, without making UI callers wait for the owner.
        if (Interlocked.CompareExchange(ref _stallWatchdogChecking, 1, 0) != 0) return;
        try
        {
            ObserveBufferingQuality();
            if (Volatile.Read(ref _bufferingActionRunning) != 0) return;
            var mpv = _mpv;
            var manager = _playbackManager;
            var output = _nativeOutputOwner;
            var recoveryInProgress = _closing ||
                State == PlayerState.Idle ||
                _switchingContent ||
                _qualitySwitchActive ||
                Volatile.Read(ref _pendingPlanInvalidations) != 0 ||
                _prematureEofRecoveryActive ||
                _playbackTerminalState != null ||
                manager?.SessionRetirementPending == true ||
                manager?.CurrentSession == null;

            if (mpv == null)
                return;

            var now = DateTimeOffset.UtcNow;
            var mediaPosition = CurrentMediaPosition;
            var mediaDuration = CurrentMediaDuration;

            // A cache wait sets paused-for-cache alone. Both flags are set
            // when the viewer pauses during an underrun to let it load, and
            // that viewer is not stalled: reloading would drop what has
            // loaded and start playing again.
            var decision = _stallDetector.Observe(
                mediaPosition,
                mediaDuration,
                mpv.IsPaused,
                mpv.IsBufferingForCache && !mpv.IsPaused,
                recoveryInProgress,
                now);

            if (!decision.ShouldRecover)
                return;

            // The loopback direct relay owns transient byte-range reconnects.
            // Do not replace a recoverable direct route with remux while that
            // reconnect is active, but cap the deferral so a hung upstream
            // request cannot suppress the player's route recovery forever.
            if (DirectPlaybackRecoveryPolicy.ShouldDeferRouteEscalation(
                    _directStreamProxy?.RecoveryElapsed))
            {
                return;
            }

            var nowMs = Environment.TickCount64;
            if (_stallRecoveryLastAttemptMs > 0 && nowMs - _stallRecoveryLastAttemptMs < 30_000)
                return;

            if (output is { FileLoaded: true } && TryHandleStartupTimeout(output)) return;
            _stallRecoveryLastAttemptMs = nowMs;
            LogToFile("state_trace.txt",
                $"Playback stall detected: reason={decision.Reason} mediaPos={decision.Position:F1} " +
                $"mediaDur={mediaDuration:F1} paused={mpv.IsPaused} " +
                $"buffering={mpv.IsBufferingForCache}. Restarting stream...");
            _ = RecoverInterruptedStreamAsync(decision.Position, decision.Reason);
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Playback stall watchdog error: {ex.Message}");
        }
        finally { Volatile.Write(ref _stallWatchdogChecking, 0); }
    }

    private Task RecoverInterruptedStreamAsync(double currentPosition, string reason, PlaybackStartResponse? restartSession = null)
        => RunStreamRecoveryAsync(currentPosition, reason, null, null, default, restartSession);

    private async Task RunStreamRecoveryAsync(double currentPosition, string reason,
        PlaybackManager? queuedOwner, bool? pauseIntent, CancellationToken ownerToken,
        PlaybackStartResponse? restartSession = null)
    {
        // Keep recovery decisions in the same bounded timeline as the reader and
        // decoder. Only fixed classifications belong here, never error messages.
        var diagnosticReason = reason switch
        {
            "progress-reporting-failed" or "file-load-timeout" or "buffering-stalled" or
            "position-stalled" or "direct-transport-error" or "file-load-error" or
            "playback-error" or DirectPathUnavailableRecoveryReason => reason,
            _ => "other-playback-recovery"
        };
        _mpv?.Diagnostics?.Record("recovery_requested", new { reason = diagnosticReason, position = currentPosition });
        _mpv?.Diagnostics?.Incident(diagnosticReason);
        var retryOwner = restartSession != null ? _playbackManager : null;
        var retryTerminal = restartSession != null ? _playbackTerminalState : null;
        var waitToken = restartSession != null ? _playbackCts?.Token ?? CancellationToken.None : ownerToken;
        if (queuedOwner != null || restartSession != null)
        {
            // A viewer retry must not disappear if the previous recovery is
            // still unwinding after publishing its terminal state.
            try { await _streamRecoveryGate.WaitAsync(waitToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (waitToken.IsCancellationRequested) { return; }
        }
        else if (!await _streamRecoveryGate.WaitAsync(0).ConfigureAwait(false))
        {
            LogToFile("state_trace.txt", $"Stream recovery skipped ({reason}): another recovery is active");
            return;
        }

        var outagePlayer = _mpv;
        var outageContent = ContentId;
        var recoveryManager = _playbackManager;
        var recoveryLifetime = _playbackCts;
        // A queued play request can be canceled without replacing established playback.
        bool SamePlayback() => ReferenceEquals(recoveryManager, _playbackManager) && ReferenceEquals(recoveryLifetime, _playbackCts);
        // A manager missing from the outset is a terminal setup failure. Close or
        // replacement of a captured manager instead retires this recovery.
        bool OwnsPlayback() => !_closing && State != PlayerState.Idle && SamePlayback() &&
            recoveryManager?.CurrentSessionEnded != true && recoveryLifetime?.IsCancellationRequested != true;
        try
        {
            if (recoveryManager?.CurrentSessionEnded == true) return;
            if (restartSession != null && (_closing || waitToken.IsCancellationRequested || State == PlayerState.Idle ||
                !ReferenceEquals(retryOwner, _playbackManager) ||
                !ReferenceEquals(retryTerminal, _playbackTerminalState))) return;
            if (queuedOwner != null)
            {
                if (_closing || ownerToken.IsCancellationRequested || State == PlayerState.Idle ||
                    !ReferenceEquals(queuedOwner, _playbackManager)) return;
                // Do not let an earlier recovery consume this switch's pause intent.
                _recoveryPauseIntentOverride = pauseIntent;
                currentPosition = CurrentMediaPosition;
            }
            if (diagnosticReason != "other-playback-recovery") SetPlaybackOutage(true);
            await RecoverInterruptedStreamCoreAsync(currentPosition, reason, restartSession, OwnsPlayback).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PlaybackSessionEndedException || ownerToken.IsCancellationRequested || !OwnsPlayback())
        {
            LogToFile("state_trace.txt", $"Stream recovery canceled before restart ({reason})");
        }
        catch (Exception ex)
        {
            LogToFile("player_recovery_error.txt", $"Recovery setup failed ({reason}): {ex}");
            EnterPlaybackTerminalState(
                ex,
                Math.Max(0, currentPosition),
                reason,
                CaptureUserPausedState(),
                restartSession);
        }
        finally
        {
            if (ReferenceEquals(outagePlayer, _mpv) && outageContent == ContentId && SamePlayback())
                SetPlaybackOutage(false);
            _streamRecoveryGate.Release();
        }
    }

    private async Task RecoverInterruptedStreamCoreAsync(double currentPosition, string reason, PlaybackStartResponse? restartSession,
        Func<bool> ownsPlayback)
    {
        await CancelAndDrainTransportRestartsAsync();
        if (!ownsPlayback()) return;
        var manager = _playbackManager;
        var session = manager?.CurrentSession ?? restartSession;
        if (_mpv == null || manager == null || session == null)
            throw new PlaybackPlanTerminalException("session_expired",
                "The playback session is no longer available. Exit the player and start this item again.", retryable: false);
        var multipartTimeline = manager.UsesMultipartTimeline;
        var fileId = multipartTimeline || manager.CurrentSession == null || manager.SessionRetirementPending
            ? session.MediaFileId
            : _requestedMediaFileId ?? session.MediaFileId;
        int? audioTrackIndex = session.AudioTrackIndex >= 0 ? session.AudioTrackIndex : null;
        var previousPlan = _activeTransportPlan;
        // A framed load still pending here never reached FILE_LOADED: its freeze,
        // not the viewer, holds mpv paused. Recovery restores what it would have.
        _failedLoadPauseIntent = _sessionHasFramed ? _failedLoadPauseIntent ?? _restorePausedAfterLoad : null;
        if (!IsWatchTogetherPlayback) _recoveryPauseIntentOverride ??= _failedLoadPauseIntent;
        // A keepalive or transport failure can interrupt a viewer pause
        // even while mpv is also waiting for its cache.
        var restorePaused = _recoveryPauseIntentOverride ?? CaptureUserPausedState();
        _recoveryPauseIntentOverride = null;
        // The spinner, the toggle and the recovered load then share one value.
        if (_failedLoadPauseIntent.HasValue)
            _failedLoadPauseIntent = IsWatchTogetherPlayback ? _roomPlaybackPaused : restorePaused;
        var roomStartupPosition = IsWatchTogetherPlayback && !_transportHasFirstOutput
            ? RoomPlaybackStartPosition?.Invoke() : null;
        var completedBook = _completedAudiobook;
        var hadOutput = _transportHasFirstOutput && _nativeOutputOwner?.Session?.SessionId == session.SessionId;
        var resumePosition = roomStartupPosition ?? completedBook?.ReloadPosition
            ?? Math.Max(0, currentPosition - (hadOutput ? 2 : 0));
        // Player state uses whole-book time; session requests and native loads use the current part's clock.
        var sessionPosition = ToSessionPosition(resumePosition);
        var loadingOwner = _playbackCts;
        var ct = loadingOwner?.Token ?? CancellationToken.None;

        _prematureEofRecoveryActive = true;
        _prematureEofRecoveryPosition = resumePosition;
        SetSwitchingContent(true);
        IsLoading = true;
        if (restartSession != null)
            ClearPlaybackTerminalState();

        // A framed session keeps its picture while recovery replans; any load
        // submitted from here inherits the spinner this claims.
        var reloadingPlayer = ShowTransportReloading(_mpv) ? _mpv : null;
        // A failed load's freeze still holds mpv paused; show what recovery restores.
        if (_failedLoadPauseIntent is bool presented)
            reloadingPlayer?.SendScriptMessage("osc-set-transport-reload-pause", presented ? "true" : "false");
        var reloadingFile = Volatile.Read(ref _playbackFileGeneration);
        if (reloadingPlayer == null && loadingOwner != null)
            App.MainWindowInstance?.ShowLoadingOverlay(loadingOwner);

        // The owned control check (official #5512): a 404 on the recovery replan, or on the progress post before a reopen,
        // means this attempt is gone. The replacement below then starts once, instead of reopening its URL. A late
        // answer for an attempt another operation has already replaced decides nothing.
        var sessionMissing = false;
        bool AcceptMissingSession(PlaybackManager owner, PlaybackSessionMissingException missing)
        {
            var current = owner.CurrentSessionMissing && ReferenceEquals(owner.CurrentSession, session) &&
                string.Equals(owner.SessionId, missing.SessionId, StringComparison.Ordinal);
            LogToFile("state_trace.txt", current
                ? $"Stream recovery ({reason}): the server no longer has session {missing.SessionId}; starting a replacement."
                : $"Stream recovery ({reason}) stopped: session {missing.SessionId} was already replaced.");
            return sessionMissing = current;
        }

        try
        {
            PlaybackStartResponse? replannedSession = null;
            // App rule 6, whatever noticed it first: a lost direct path is never reopened or retried. automatic replans once
            // on the regular path; direct_only throws the typed terminal, shown below as "Direct connection unavailable".
            // A viewer retry instead starts a fresh attempt below, which asks for direct again when the path is back.
            var directPathLost = IsDirectPathLost(session) && !string.Equals(reason, "viewer-retry", StringComparison.Ordinal);
            if (reason == DirectPathUnavailableRecoveryReason && !directPathLost && manager.CurrentSession != null &&
                !manager.SessionRetirementPending)
            {
                // The accepted plan had already left the path that was lost, but its own load never happened. It did not
                // fail: open it.
                replannedSession = session;
            }
            else if (manager.CurrentSession != null && !manager.SessionRetirementPending &&
                (directPathLost ||
                 session.ProtocolVersion >= 3 &&
                 !string.Equals(reason, "progress-reporting-failed", StringComparison.Ordinal) &&
                 !string.Equals(reason, "viewer-retry", StringComparison.Ordinal)))
            {
                var classification = reason switch
                {
                    "file-load-timeout" => "startup_timeout",
                    "playback-error" => "decoder_or_transport_error",
                    _ => "playback_interrupted",
                };
                try
                {
                    replannedSession = directPathLost
                        ? await manager.ReplanRegularAfterDirectLossAsync(sessionPosition, session, ct).ConfigureAwait(false)
                        : await manager.RecoverPlaybackFailureAsync(
                            sessionPosition,
                            classification,
                            reason,
                            ct).ConfigureAwait(false);
                    // Reopening the same direct stream asks the server nothing; ask once first (official protocol v3 §6.3).
                    if (ReferenceEquals(session, replannedSession))
                        replannedSession = await manager.ConfirmSessionAsync(ct, sessionPosition).ConfigureAwait(false) ?? session;
                }
                catch (PlaybackSessionMissingException missing)
                {
                    if (!AcceptMissingSession(manager, missing)) return;
                }
                catch (OperationCanceledException) when (!ReferenceEquals(manager.CurrentSession, session))
                {
                    // A competing operation owns playback now; recovery must not fail its plan.
                    return;
                }
            }
            else if (!string.Equals(reason, "progress-reporting-failed", StringComparison.Ordinal))
            {
                // A keepalive failure already asked three times. Other restarts must check first;
                // a prepared session can return a fresh grant instead of posting progress.
                try { replannedSession = await manager.ConfirmSessionAsync(ct).ConfigureAwait(false); }
                catch (PlaybackSessionMissingException missing)
                {
                    if (!AcceptMissingSession(manager, missing)) return;
                }
                catch (OperationCanceledException) when (!ReferenceEquals(manager.CurrentSession, session)) { return; }
            }
            if (replannedSession != null && !sessionMissing)
            {
                if (!ownsPlayback() || !ReferenceEquals(manager.CurrentSession, replannedSession)) return;
                var replannedVersion = Versions.FirstOrDefault(v => v.FileId == replannedSession.MediaFileId)
                    ?? throw new InvalidOperationException("The replanned media version is unavailable.");
                var replannedStreamUrl = manager.StreamUrl
                    ?? throw new InvalidOperationException("No stream URL was returned by playback recovery.");
                var replannedTransport = await PreparePlaybackTransportAsync(
                    replannedSession,
                    replannedVersion,
                    replannedStreamUrl,
                    sessionPosition,
                    ct).ConfigureAwait(false);
                if (!ownsPlayback() || !ReferenceEquals(manager.CurrentSession, replannedSession))
                    return;
                PlayMethod = replannedSession.PlayMethod;
                _activeQualityTier = replannedSession.ActiveQuality;
                ApplyPreparedTransport(replannedTransport);
                BeginMpvLoad(replannedTransport, restorePaused);
                IsPaused = restorePaused;
                _mpv.SendScriptMessage("osc-set-play-method", PlayMethod ?? "direct");
                LogToFile(
                    "state_trace.txt",
                    $"Stream recovery ({reason}) {(ReferenceEquals(session, replannedSession) ? "reopened existing direct" : "adopted replacement")} protocol-v3 plan {replannedSession.PlanId} " +
                    $"at mediaPos={resumePosition:F1}");
                return;
            }

            if (!sessionMissing && manager.CurrentSession != null && !manager.SessionRetirementPending &&
                previousPlan != null && !IsDirectPathLost(session) &&
                PlaybackRecoveryPolicy.CanReloadCurrentDirectSession(
                    previousPlan.TransportKind,
                    reason))
            {
                var currentStreamUrl = manager.StreamUrl;
                if (!string.IsNullOrWhiteSpace(currentStreamUrl))
                {
                    var currentVersion = Versions.FirstOrDefault(v => v.FileId == fileId)
                        ?? throw new InvalidOperationException(
                            "The active media version is no longer available.");
                    var reloaded = await PreparePlaybackTransportAsync(
                        session,
                        currentVersion,
                        currentStreamUrl,
                        sessionPosition,
                        ct).ConfigureAwait(false);

                    if (!ownsPlayback()) return;

                    ApplyPreparedTransport(reloaded);
                    BeginMpvLoad(reloaded, restorePaused);
                    IsPaused = restorePaused;
                    _mpv.SendScriptMessage("osc-set-play-method", PlayMethod ?? "direct");
                    LogToFile(
                        "state_trace.txt",
                        $"Stream recovery ({reason}) reopened the existing direct session " +
                        $"at mediaPos={resumePosition:F1}");
                    return;
                }
            }

            LogToFile("state_trace.txt", $"Stream recovery ({reason}): restarting session fileId={fileId} pos={resumePosition:F1} audioTrack={audioTrackIndex?.ToString() ?? "auto"}");
            _framedSession = null;

            var newSession = await manager.StartReplacementSessionAsync(
                fileId,
                sessionPosition,
                forceStartPosition: true,
                audioTrackIndex: audioTrackIndex,
                forceDirectAudioSelection:
                    previousPlan?.TransportKind == PlaybackTransportKind.DirectProgressive,
                previousFinalPosition: completedBook == null ? sessionPosition : ToSessionPosition(completedBook.Position),
                qualityPreference: manager.QualityPreference,
                ct: ct);
            if (!ownsPlayback()) return;
            AnnouncePlaybackSession(newSession.SessionId);
            PlayMethod = newSession.PlayMethod;

            var streamUrl = manager.StreamUrl;
            if (string.IsNullOrEmpty(streamUrl))
                throw new InvalidOperationException("No stream URL returned during premature EOF recovery.");

            var version = Versions.FirstOrDefault(v => v.FileId == (multipartTimeline ? newSession.MediaFileId : fileId))
                ?? throw new InvalidOperationException("The active media version is no longer available.");
            var prepared = await PreparePlaybackTransportAsync(
                newSession,
                version,
                streamUrl,
                multipartTimeline ? newSession.Position : sessionPosition,
                ct);

            if (!ownsPlayback()) return;

            ApplyPreparedTransport(prepared);
            BeginMpvLoad(prepared, restorePaused);
            IsPaused = restorePaused;
            _mpv.SendScriptMessage("osc-set-play-method", PlayMethod ?? "direct");
            LogToFile("state_trace.txt", $"Stream recovery ({reason}) LoadFile issued at mediaPos={resumePosition:F1} transport={prepared.Plan.TransportKind}");
        }
        catch (Exception ex) when (ex is PlaybackSessionEndedException || !ownsPlayback())
        {
            // Shutdown owns cleanup. A late refinement failure must not cancel a successor's load timer.
            LogToFile("state_trace.txt", $"Stream recovery ({reason}) canceled");
        }
        catch (Exception ex)
        {
            LogToFile("player_recovery_error.txt", ex.ToString());
            EnterPlaybackTerminalState(ex, resumePosition, reason, restorePaused, manager.CurrentSession ?? session);
        }
        finally
        {
            // An exit that submitted no load retires the spinner it claimed.
            if (reloadingFile == Volatile.Read(ref _playbackFileGeneration))
            {
                reloadingPlayer?.SendScriptMessage("osc-set-transport-reloading", "false");
                var wasAudiobookPaused = IsAudiobook && IsAudiobookPaused;
                _failedLoadPauseIntent = null;
                NotifyAudiobookPauseChange(wasAudiobookPaused);
            }
        }
    }

    private void EnterPlaybackTerminalState(
        Exception error,
        double position,
        string trigger,
        bool wasPaused,
        PlaybackStartResponse? restartSession = null)
    {
        if (_tvProgram is { } tv)
        {
            // The channel brings it back, from where it is by then: no card of the library's ends one.
            FailTvProgram(tv, error);
            return;
        }
        // Retiring a playing intent exposes the load freeze as a real pause.
        // mpv may already be paused and never send another property change.
        var wasAudiobookPaused = IsAudiobook && IsAudiobookPaused;
        RetireNativeMenus();
        var loadingOwner = _playbackCts;
        if (_idleRemuxResume.IsReopening) wasPaused = _idleRemuxResume.DesiredPaused;
        _idleRemuxResume.Reset();
        CancelPendingFileLoadTimeout();
        StopPlaybackStallWatchdog();
        _prematureEofRecoveryActive = false;
        _prematureEofRecoveryPosition = 0;
        SetSwitchingContent(false);
        _qualitySwitchActive = false;
        IsLoading = false;
        RefusePendingSubtitleSelectionWithoutLoad();

        var terminal = error as PlaybackPlanTerminalException;
        // Re-described when the interface language changes while the panel shows.
        PlaybackFailurePresentation Describe() => terminal != null
            ? PlaybackFailureDescription.Describe(terminal)
            : error is ApiException api && PlaybackFailureDescription.DescribeTransport(api) is { } transport
                ? transport
                // Desktop recovery wording: no catalog equivalent (native-only English).
                : new PlaybackFailurePresentation(
                    "Playback interrupted",
                    string.IsNullOrWhiteSpace(error.Message)
                        ? "Playback could not continue. Try reconnecting or exit the player."
                        : error.Message,
                    CanRetry: true);
        var description = Describe();
        _playbackFailureText = Describe;
        var retainedSession = _playbackManager?.CurrentSession ?? restartSession;
        if (retainedSession == null || _playbackManager == null || _mpv == null)
            description = description with { CanRetry = false };
        ErrorMessage = description.Message;
        // Before first output mpv has no usable video/ASS surface. Sending an
        // OSC error to that surface leaves a blank native popup over the shell.
        // Retire the failed session and use the existing XAML startup error.
        if (!_transportHasFirstOutput && !IsAudiobook)
        {
            ShowStartupPlaybackFailure(ForShellErrorSurface(description, terminal?.Reason));
            return;
        }
        // A direct_only stop also offers "Switch to Automatic", which changes the setting and then retries the same way.
        var switchToAutomatic = DirectConnectionPresentation.OffersSwitchToAutomatic(terminal?.Reason, description.CanRetry);
        _playbackTerminalState = new PlaybackTerminalState(
            Math.Max(0, position),
            // A direct_only stop retries as a fresh attempt too: its own direct path is gone for good, a new start may have one.
            terminal?.Reason is "direct_recovery_exhausted" or DirectMediaRouting.DirectOnlyUnavailableReason ? "viewer-retry" : trigger,
            wasPaused,
            description.CanRetry,
            retainedSession,
            switchToAutomatic);
        SyncCompanion();
        SetConnectionMediaActive(false);

        _mpv?.Pause();
        _mpv?.SendScriptMessage("osc-set-loading", "false");
        _mpv?.SendScriptMessage("osc-set-transport-reloading", "false");
        _mpv?.SendScriptMessage("osc-set-buffering", "false");
        _mpv?.SendScriptMessage(
            "osc-show-playback-failure",
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["title"] = description.Title,
                ["message"] = description.Message,
                ["can_retry"] = description.CanRetry,
                ["switch_automatic"] = switchToAutomatic,
            }));

        if (loadingOwner != null)
            App.MainWindowInstance?.HideLoadingOverlay(loadingOwner);
        NotifyAudiobookPauseChange(wasAudiobookPaused);
        LogToFile(
            "state_trace.txt",
            $"Playback terminal state: trigger={trigger} position={position:F1} " +
            $"reason={terminal?.Reason ?? error.GetType().Name} retryable={description.CanRetry}");
    }

    private void ShowStartupPlaybackFailure(PlaybackFailurePresentation description)
    {
        var manager = _playbackManager;
        var generation = Volatile.Read(ref _fileLoadGeneration);
        var window = App.MainWindowInstance;
        window?.DispatcherQueue.TryEnqueue(async () =>
        {
            // A queued failure must never close a newer play request.
            if (_closing || State == PlayerState.Idle ||
                generation != Volatile.Read(ref _fileLoadGeneration) ||
                !ReferenceEquals(manager, _playbackManager)) return;
            LogToFile("state_trace.txt", "Startup playback failed before first output; returning to shell error surface.");
            try
            {
                await CloseAsync();
                if (State == PlayerState.Idle && _playbackManager == null && !_switchingContent)
                    window.ShowPlaybackError(description.Title, description.Message);
            }
            catch (Exception ex)
            {
                LogToFile("state_trace.txt", $"Startup failure cleanup error: {ex.GetType().Name}");
                _videoWindow?.Hide();
                SetState(PlayerState.Idle);
                window.ShowPlaybackError(description.Title, description.Message);
            }
        });
    }

    private void ClearPlaybackTerminalState()
    {
        _playbackTerminalState = null;
        _playbackFailureText = null;
        _mpv?.SendScriptMessage("osc-clear-playback-failure");
    }

    private async Task RetryPlaybackFromTerminalAsync()
    {
        var terminal = _playbackTerminalState;
        if (terminal == null || !terminal.CanRetry || _closing || State == PlayerState.Idle)
            return;

        _recoveryPauseIntentOverride = terminal.WasPaused;
        ShowNotice(
            "Reconnecting playback",
            "Reopening playback from your current position…",
            "warning");
        LogToFile(
            "state_trace.txt",
            $"Viewer requested playback retry after trigger={terminal.Trigger}");
        await RecoverInterruptedStreamAsync(terminal.Position, terminal.Trigger, terminal.RestartSession)
            .ConfigureAwait(false);
    }

    private double _resumePosition;

    public enum PlayingNextResult { Withheld, Admitted, ShuffleFailed }

    /// <summary>
    /// Phase 3b — start playback of the queued next episode after the user
    /// approved the Playing Next prompt (or the countdown expired).
    /// Clears the next-episode state so the new session has no stale hint.
    /// </summary>
    /// <returns>Admission status, distinguishing a failed shuffle mutation from a temporary refusal.</returns>
    public async Task<PlayingNextResult> ContinuePlayingNextAsync(PlaybackStartTrigger trigger = PlaybackStartTrigger.Viewer)
    {
        // The room owns advancement in a Watch Party; nothing advances or counts locally.
        if (IsWatchTogetherPlayback) return PlayingNextResult.Withheld;
        if (trigger == PlaybackStartTrigger.Viewer) _stillWatching.RecordViewerInteraction();
        if (IsShufflePlayback) return await ContinueShuffleAsync(trigger);
        if (trigger == PlaybackStartTrigger.Automatic && !NextUpAllowed) return PlayingNextResult.Withheld;
        var sourceId = ContentId;
        var sourceGeneration = Volatile.Read(ref _playRequestGeneration);
        var nextId = HasNextEpisodeForCurrentPlayback
            ? NextEpisodeContentId
            : null;
        var restoreFullscreen = _restoreFullscreenAfterPostRollContinue
            || State == PlayerState.Fullscreen
            || _videoWindow?.IsFullscreen == true;
        if (string.IsNullOrEmpty(nextId)) return PlayingNextResult.Withheld;
        // Credits and the ended countdown are both unattended boundaries of
        // this title. Past the still-watching limit, or after one of them has
        // already advanced, a late or duplicate callback must not start anything.
        var admitted = false;
        bool TryAdmit()
        {
            if (trigger == PlaybackStartTrigger.Automatic && (ContentId != sourceId || sourceGeneration != Volatile.Read(ref _playRequestGeneration) ||
                !_stillWatching.TryBeginAutomaticAdvance(sourceId ?? "", nextId, StillWatchingThresholdSetting, IsWatchTogetherPlayback)))
                return false;
            admitted = true;
            return true;
        }
        var authority = _activeAuthority;
        var ownerToken = _authorityLifetimeCts.Token;

        // PlayAsync handles old-session cleanup internally with
        // _switchingContent = true set BEFORE _mpv.Stop(), which suppresses
        // the end-file handler. Calling CloseAsync here would over-kill
        // the teardown and break transcode sessions (the proxy + manifest
        // get torn down before the new session can start).
        try
        {
            await PlayWithOwnerAsync(nextId, libraryId: ActiveLibraryId, authority: authority, cancellationToken: ownerToken,
                automaticContinuation: trigger == PlaybackStartTrigger.Automatic, tryAdmitContinuation: TryAdmit);
            if (admitted && restoreFullscreen && !ownerToken.IsCancellationRequested && ReferenceEquals(authority, _activeAuthority))
                RestoreFullscreenAfterPostRollContinue();
            return admitted ? PlayingNextResult.Admitted : PlayingNextResult.Withheld;
        }
        finally
        {
            if (admitted) _restoreFullscreenAfterPostRollContinue = false;
        }
    }

    public Task PlayPreviousEpisodeAsync()
    {
        if (IsWatchTogetherPlayback || IsShufflePlayback) return Task.CompletedTask;
        var previousId = HasEpisodeNavigationForCurrentPlayback
            ? PreviousEpisodeContentId
            : null;
        return string.IsNullOrEmpty(previousId) ? Task.CompletedTask : PlayAsync(previousId, libraryId: ActiveLibraryId, authority: _activeAuthority, cancellationToken: _authorityLifetimeCts.Token);
    }

    /// <summary>
    /// Phase 3b — user dismissed the Playing Next prompt. Clears the next
    /// episode state and fully tears down the player (same cleanup as a
    /// natural end-of-file without a queued next episode).
    /// </summary>
    public void CancelPlayingNext()
    {
        _shuffleController?.Leave();
        _postRollActive = false;
        _postRollVideoEnded = false;
        _restoreFullscreenAfterPostRollContinue = false;
        ClearNextEpisodeHint();
        InvokeSubscribersSafely(PlaybackEnded, nameof(PlaybackEnded));
        var dispatcher = App.MainWindowInstance?.DispatcherQueue;
        if (dispatcher != null)
            dispatcher.TryEnqueue(() => _ = CloseAsync());
        else
            _ = CloseAsync();
    }

    /// <summary>Reset all next-episode fields to their default null state.</summary>
    private void ClearNextEpisodeHint()
    {
        _playingNextShown = false;
        _postRollActive = false;
        _postRollVideoEnded = false;
        _restoreFullscreenAfterPostRollContinue = false;
        RetireCreditsStill();
        _episodeNavigation.Clear();
        // Also tell the OSC to drop episode navigation and its credits action.
        _mpv?.SendScriptMessage("osc-set-post-roll", "false");
        _mpv?.SendScriptMessage("osc-set-episode-navigation", "false", "false", "false");
        _mpv?.SendScriptMessage("osc-set-next-episode", "false");
        _mpv?.SendScriptMessage("osc-set-next-episode-detail", "null");
    }

    private void PrepareEpisodeNavigationForContent(string contentId)
    {
        _playingNextShown = false;
        _postRollActive = false;
        _postRollVideoEnded = false;
        _restoreFullscreenAfterPostRollContinue = false;
        RetireCreditsStill();
        _episodeNavigation.PrepareFor(contentId);

        // The mpv instance and Lua OSC are reused between files. Clear the
        // previous file's visual/navigation state synchronously before Stop()
        // or LoadFile can emit another event. The current episode lookup will
        // republish the correct state after FILE_LOADED.
        _mpv?.SendScriptMessage("osc-set-post-roll", "false");
        _mpv?.SendScriptMessage("osc-set-episode-navigation", "false", "false", "false");
        _mpv?.SendScriptMessage("osc-set-next-episode", "false");
        _mpv?.SendScriptMessage("osc-set-next-episode-detail", "null");
    }

    private void PrefetchQueuedEpisodeWatchDetail()
    {
        if (!HasNextEpisodeForCurrentPlayback ||
            string.IsNullOrWhiteSpace(NextEpisodeContentId))
            return;

        PrefetchWatchDetailCore(NextEpisodeContentId, _activeAuthority, ActiveLibraryId);
        LogToFile(
            "state_trace.txt",
            $"Prefetching queued episode watch detail: {NextEpisodeContentId}");
    }

    /// <summary>
    /// Auto-compute the next-episode hint for a series episode that's just
    /// started playing. Runs in the background so it doesn't block
    /// FileLoaded. Mirrors the WebUI player hook by fetching the current
    /// season and, when present, the next season so cross-season autoplay
    /// works. Set on <see cref="NextEpisodeContentId"/> so the end-of-file
    /// handler can fire the Playing Next cinematic.
    ///
    /// Called from the FileLoaded handler when no caller pre-set a hint.
    /// This makes the Playing Next flow work for playback launched from
    /// anywhere — home sections, cards, swipe decks, ItemDetailPage —
    /// without each launch site having to compute next manually.
    /// </summary>
    private async Task AutoDetectNextEpisodeAsync(CancellationToken ct)
    {
        if (IsShufflePlayback || _tvProgram != null) return;
        try
        {
            var ownerManager = _playbackManager;
            var wd = ownerManager?.WatchDetail;
            if (wd == null) return;
            if (string.IsNullOrEmpty(wd.SeriesId)) return;
            if (!wd.SeasonNumber.HasValue || !wd.EpisodeNumber.HasValue) return;
            var ownerContentId = wd.ContentId;
            if (string.IsNullOrWhiteSpace(ownerContentId) ||
                !IsEpisodeNavigationLookupCurrent(ownerManager, ownerContentId, ct))
                return;

            var seasonNumbers = new SortedSet<int> { wd.SeasonNumber.Value };
            try
            {
                var seasons = await _catalogApi.GetSeasonsAsync(wd.SeriesId, ActiveLibraryId, ct);
                if (!IsEpisodeNavigationLookupCurrent(ownerManager, ownerContentId, ct)) return;
                if (seasons.Seasons.Any(s => s.SeasonNumber == wd.SeasonNumber.Value + 1))
                    seasonNumbers.Add(wd.SeasonNumber.Value + 1);
                if (seasons.Seasons.Any(s => s.SeasonNumber == wd.SeasonNumber.Value - 1))
                    seasonNumbers.Add(wd.SeasonNumber.Value - 1);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogToFile("state_trace.txt", $"AutoDetectNextEpisode: seasons lookup failed: {ex.Message}");
            }

            // Current, previous, and next-season episode lists are independent.
            // Fetch them together so the OSC's previous/next buttons and the
            // post-roll metadata do not wait on up to three serial round trips.
            var episodeTasks = seasonNumbers
                .Select(seasonNumber => _catalogApi.GetEpisodesAsync(wd.SeriesId, seasonNumber, ActiveLibraryId, ct, ArtworkSurface.UpNext))
                .ToArray();
            var episodeResponses = await Task.WhenAll(episodeTasks);
            if (!IsEpisodeNavigationLookupCurrent(ownerManager, ownerContentId, ct)) return;
            var allEpisodes = episodeResponses
                .SelectMany(response => response.Episodes ?? [])
                .ToList();

            if (allEpisodes.Count == 0) return;

            var orderedEpisodes = allEpisodes.OrderBy(ep => ep.SeasonNumber).ThenBy(ep => ep.EpisodeNumber).ToList();
            var currentIndex = EpisodeRange.IndexOfRow(orderedEpisodes, wd.ContentId, wd.SeasonNumber, wd.EpisodeNumber);
            var previousContentId = currentIndex > 0 ? orderedEpisodes[currentIndex - 1].ContentId : null;

            int currentNumber = wd.EpisodeNumber.Value;
            var next = NextEpisodeResolver.FindNextEpisode(
                orderedEpisodes,
                wd.SeasonNumber.Value,
                currentNumber,
                wd.ContentId);
            var nextTarget = next == null
                ? null
                : new EpisodeNavigationTarget(
                    next.ContentId,
                    string.IsNullOrEmpty(next.Title)
                        ? $"S{next.SeasonNumber}:E{next.EpisodeNumber}"
                        : $"S{next.SeasonNumber}:E{next.EpisodeNumber} \u2014 {next.Title}",
                    wd.SeriesTitle,
                    next.StillUrl,
                    next.Overview,
                    next.AirDate,
                    Math.Clamp(next.Runtime, 0, int.MaxValue / 60) * 60,
                    next.SeasonNumber,
                    next.EpisodeNumber,
                    next.UserData?.Played,
                    next.UserData?.IsInProgress,
                    next.UserData?.PositionSeconds,
                    next.StillIsEpisodeStill,
                    wd.EpisodeLabels,
                    next.Title);

            if (!IsEpisodeNavigationLookupCurrent(ownerManager, ownerContentId, ct) ||
                !_episodeNavigation.TrySetResolved(ownerContentId, previousContentId, nextTarget))
            {
                LogToFile(
                    "state_trace.txt",
                    $"AutoDetectNextEpisode: discarded stale result for {ownerContentId}");
                return;
            }

            _mpv?.SendScriptMessage(
                "osc-set-episode-navigation",
                "true",
                previousContentId != null ? "true" : "false",
                next != null ? "true" : "false");
            if (next == null)
            {
                _mpv?.SendScriptMessage("osc-set-next-episode-detail", "null");
                _mpv?.SendScriptMessage("osc-set-next-episode", "false");
                LogToFile("state_trace.txt", $"AutoDetectNextEpisode: no next episode after S{wd.SeasonNumber} E{currentNumber}");
                return;
            }

            LogToFile("state_trace.txt", $"AutoDetectNextEpisode: next={next.ContentId} ({NextEpisodeTitle})");

            PublishCreditsEpisodeDetailCore(artworkOnly: false, rawEpisodeTitle: next.Title ?? "");
            _mpv?.SendScriptMessage("osc-set-next-episode", "true");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { LogToFile("state_trace.txt", $"AutoDetectNextEpisode error: {ex.Message}"); }
    }

    private bool IsEpisodeNavigationLookupCurrent(
        PlaybackManager? ownerManager,
        string ownerContentId,
        CancellationToken ct)
        => !ct.IsCancellationRequested &&
           !_closing &&
           ReferenceEquals(_playbackManager, ownerManager) &&
           string.Equals(ContentId, ownerContentId, StringComparison.Ordinal) &&
           string.Equals(ownerManager?.WatchDetail?.ContentId, ownerContentId, StringComparison.Ordinal);

    private void ResolveInitialSubtitleSelection(
        WatchDetailResponse watchDetail,
        FileVersion version,
        PlaybackStartResponse session,
        int? selectedAudioTrackIndex,
        int? explicitSelection,
        SubtitleTrackSignature? explicitSignature)
    {
        var legacyManager = _playbackManager;
        var legacyAuthority = _activeAuthority;
        var legacyIdentity = legacyAuthority.ApiClient.CaptureIdentityContext();
        var legacyPlayGeneration = Volatile.Read(ref _playRequestGeneration);
        var legacyContent = ContentId;
        var legacySelection = Volatile.Read(ref _subtitleSelectionOperation);
        bool LegacyPublisherCurrent() => ReferenceEquals(legacyManager, _playbackManager) &&
            ReferenceEquals(legacyManager?.CurrentSession, session) && ReferenceEquals(legacyAuthority, _activeAuthority) &&
            legacyAuthority.ApiClient.IsCurrentIdentityContext(legacyIdentity) &&
            legacyPlayGeneration == Volatile.Read(ref _playRequestGeneration) && legacyContent == ContentId &&
            ReferenceEquals(legacySelection, Volatile.Read(ref _subtitleSelectionOperation));
        lock (_subtitleTrackStateLock)
        {
            if (!LegacyPublisherCurrent()) return;
            _legacySubtitleChoice = null;
        }
        SubtitleTrackInfo? selectedTrack = null;
        _pendingInitialSubtitleFileId = session.MediaFileId;
        _pendingAutomaticSubtitleSelection = null;
        _pendingLegacySubtitleSelection = null;
        _pendingExplicitInitialSubtitleOwner = null;
        lock (_subtitleTrackStateLock)
        {
            _legacySubtitleChoice = null;
            Interlocked.Increment(ref _legacySubtitleChoiceVersion);
        }

        // Some legacy responses omit both subtitle inventories. Only that
        // metadata-free contract retains its explicit embedded ordinal; never
        // substitute an ordinal for a missing identity in a populated inventory.
        if (explicitSignature == null && explicitSelection is >= 0 && session.ProtocolVersion < 3 &&
            version.FileId == session.MediaFileId &&
            version.SubtitleTracks is not { Count: > 0 } && session.SubtitleUrls.Count == 0 &&
            !session.IsSubtitleBurnedIn && _playbackManager is { } ordinalManager)
        {
            _pendingSubtitleSelection = explicitSelection;
            _pendingInitialServerSubtitleIndex = null;
            _pendingLegacySubtitleSelection = new(explicitSelection.Value, _activeAuthority,
                _activeAuthority.ApiClient.CaptureIdentityContext(), ordinalManager, session,
                Volatile.Read(ref _playRequestGeneration), _playbackCts?.Token ?? CancellationToken.None);
            return;
        }

        if (explicitSignature != null)
        {
            selectedTrack = SubtitleAutoSelect.ResolveExplicit(version, session, explicitSelection, explicitSignature);
        }
        else if (explicitSelection is >= 0)
        {
            var requested = version.SubtitleTracks?.ElementAtOrDefault(explicitSelection.Value);
            if (requested != null)
            {
                // Watch-detail positions and combined playback indices are
                // different namespaces. Use an embedded stream identity when
                // supplied, otherwise require a unique source/signature match.
                var requestedSource = requested.External == true ? "external" : "embedded";
                var sourceInventory = session.SubtitleUrls.Where(track =>
                    string.Equals(track.Source, requestedSource, StringComparison.OrdinalIgnoreCase)).ToArray();
                var identities = requested.External != true && requested.Index is int streamIndex
                    ? sourceInventory.Where(track => track.StreamIndex == streamIndex).Take(2).ToArray()
                    : [];
                if (identities.Length > 0 || (version.FileId == session.MediaFileId && requested.External != true &&
                    requested.Index.HasValue && sourceInventory.Any(track => track.StreamIndex.HasValue)))
                {
                    // An unavailable or ambiguous identity cannot be replaced
                    // with a different row that happens to share its metadata.
                    if (identities.Length == 1 && !identities[0].Unplayable) selectedTrack = identities[0];
                }
                else
                {
                    var title = string.IsNullOrWhiteSpace(requested.Title) ? requested.EmbeddedTitle : requested.Title;
                    var matches = sourceInventory.Where(track => !track.Unplayable &&
                        string.Equals(SubtitleAutoSelect.PreferenceLanguage(track.Language),
                            SubtitleAutoSelect.PreferenceLanguage(requested.Language), StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(track.Codec, requested.Codec, StringComparison.OrdinalIgnoreCase) &&
                        (string.IsNullOrWhiteSpace(title) ||
                            string.Equals(track.NativeTitle ?? track.Label, title, StringComparison.OrdinalIgnoreCase)) &&
                        track.Forced == (requested.Forced == true) &&
                        track.HearingImpaired == (requested.HearingImpaired == true)).Take(2).ToArray();
                    if (matches.Length == 1) selectedTrack = matches[0];
                }
            }
        }
        else if (explicitSelection == null)
        {
            var automatic = AutomaticSubtitleOptions(watchDetail, version, session, selectedAudioTrackIndex);
            _pendingAutomaticSubtitleSelection = automatic;
            var selectedIndex = SubtitleAutoSelect.Resolve(automatic);
            if (selectedIndex is int index)
                selectedTrack = session.SubtitleUrls.FirstOrDefault(track => track.Index == index);
        }

        var isExplicitTrack = explicitSelection is >= 0 || explicitSignature != null;
        // Native-only rows cannot attest their route until FILE_LOADED. Keep a
        // rollback owner for that deferred check; sidecar-only rows can refuse now.
        if (isExplicitTrack && selectedTrack != null &&
            !string.Equals(selectedTrack.Source, "embedded", StringComparison.OrdinalIgnoreCase) &&
            !HasSubtitleSelectionRoute(selectedTrack)) selectedTrack = null;
        if (selectedTrack == null && isExplicitTrack)
        {
            // Older servers may provide no playback inventory at all. Retain
            // the embedded row's metadata, never its ordinal as a native SID.
            if (explicitSelection is >= 0 && explicitSignature == null && session.ProtocolVersion < 3 &&
                version.FileId == session.MediaFileId &&
                version.SubtitleTracks?.ElementAtOrDefault(explicitSelection.Value) is { External: not true } legacyTrack &&
                session.SubtitleUrls.Count == 0 && !session.IsSubtitleBurnedIn && legacyManager != null)
            {
                lock (_subtitleTrackStateLock)
                lock (legacyManager.SubtitleInventorySyncRoot)
                {
                    if (ReferenceEquals(legacyManager.CurrentSession, session) && session.SubtitleUrls.Count == 0)
                    {
                        var authority = _activeAuthority;
                        var title = string.IsNullOrWhiteSpace(legacyTrack.Title) ? legacyTrack.EmbeddedTitle : legacyTrack.Title;
                        var legacyTrackInfo = new SubtitleTrackInfo
                        {
                            Index = explicitSelection.Value, MediaFileId = session.MediaFileId, Source = "embedded",
                            Language = legacyTrack.Language ?? "", Codec = legacyTrack.Codec, Label = title ?? "", NativeTitle = title,
                            Forced = legacyTrack.Forced == true, HearingImpaired = legacyTrack.HearingImpaired == true,
                        };
                        _legacySubtitleChoice = new(legacyTrackInfo, authority,
                            authority.ApiClient.CaptureIdentityContext(), legacyManager, session,
                            Volatile.Read(ref _playRequestGeneration), ContentId,
                            Volatile.Read(ref _legacySubtitleChoiceVersion), _authorityLifetimeCts.Token);
                        _pendingSubtitleSelection = explicitSelection;
                        _pendingInitialServerSubtitleIndex = null;
                        return;
                    }
                }
            }
            // Refusing a missing/unavailable pre-play choice is not an explicit
            // viewer Off. Retain the accepted plan and its automatic provenance.
            _pendingSubtitleSelection = null;
            _pendingInitialServerSubtitleIndex = null;
            ShowSubtitleSelectionUnavailable();
            return;
        }

        if (explicitSelection == -1 || selectedTrack == null || selectedTrack.Unplayable)
        {
            if ((session.ProtocolVersion >= 3 || _playbackManager?.CaptureLocalSubtitleIntent().HasSelection == true) &&
                _playbackManager?.TryRecordLocalSubtitleSelection(session, null,
                isAutomatic: explicitSelection == null && explicitSignature == null) != true) return;
            _pendingSubtitleSelection = -1;
            _pendingInitialServerSubtitleIndex = -1;
            return;
        }

        if (_playbackManager is { } manager &&
            (session.ProtocolVersion >= 3 || isExplicitTrack || manager.CaptureLocalSubtitleIntent().HasSelection))
        {
            lock (_subtitleTrackStateLock)
            {
                var previous = manager.CaptureLocalSubtitleIntent();
                if (!manager.TryRecordLocalSubtitleSelection(session, selectedTrack,
                    isAutomatic: explicitSelection == null && explicitSignature == null)) return;
                if (isExplicitTrack)
                    _pendingExplicitInitialSubtitleOwner = new(_activeAuthority,
                        _activeAuthority.ApiClient.CaptureIdentityContext(), manager, session.MediaFileId,
                        Volatile.Read(ref _playRequestGeneration), _authorityLifetimeCts.Token,
                        previous, manager.CaptureLocalSubtitleIntent());
            }
        }
        _pendingInitialServerSubtitleIndex = selectedTrack.Index;
        if (string.Equals(selectedTrack.Source, "embedded", StringComparison.OrdinalIgnoreCase))
        {
            var embedded = session.SubtitleUrls
                .Where(track => string.Equals(track.Source, "embedded", StringComparison.OrdinalIgnoreCase))
                .OrderBy(track => track.Index)
                .ToList();
            var ordinal = embedded.FindIndex(track => track.Index == selectedTrack.Index);
            _pendingSubtitleSelection = ordinal >= 0 ? ordinal : null;
        }
        else
        {
            // Sidecars are added by URL once FileLoaded fires.
            _pendingSubtitleSelection = null;
        }
    }

    private SubtitleAutoSelect.Options AutomaticSubtitleOptions(WatchDetailResponse watchDetail,
        FileVersion version, PlaybackStartResponse session, int? selectedAudioTrackIndex = null)
    {
        var showForced = watchDetail.EffectiveShowForcedSubtitles;
        var defaults = _initialSubtitleProfile ?? _authService.SelectedProfile;
        if (defaults is { } profile) showForced ??= profile.ShowForcedSubtitles;
        return SubtitleAutoSelect.ForPlayback(watchDetail, version, session, defaults, showForced ?? true, selectedAudioTrackIndex);
    }

    private async Task<PlaybackStartResponse> ReconcileInitialSubtitlePlanAsync(
        PlaybackStartResponse session, CancellationToken ct)
    {
        var manager = _playbackManager;
        if (manager == null || !ReferenceEquals(manager.CurrentSession, session) ||
            !session.IsSubtitleBurnedIn || _pendingInitialServerSubtitleIndex is not int requested)
            return session;
        var granted = session.SubtitleUrls.FirstOrDefault(t =>
            !string.IsNullOrWhiteSpace(session.SelectedSubtitleTrackId)
                ? t.TrackId == session.SelectedSubtitleTrackId : t.Index == session.SelectedSubtitleTrackIndex);
        if (requested >= 0 && granted?.Index == requested) return session;

        // A local sid cannot remove server-composited pixels. Resolve pre-play
        // choices using the accepted inventory, and replan before the first load.
        var initialIntent = manager.CaptureLocalSubtitleIntent();
        PlaybackStartResponse replacement;
        try
        {
            replacement = await manager.ReplanSubtitleAsync(requested < 0 ? null : requested, session.Position, ct,
                isAutomatic: _pendingAutomaticSubtitleSelection != null);
        }
        catch (Exception ex) when (ex is not PlaybackSessionEndedException && !manager.CurrentSessionEnded && !ct.IsCancellationRequested &&
            ReferenceEquals(manager, _playbackManager) && ReferenceEquals(manager.CurrentSession, session))
        {
            // The subtitle request failed before adoption, not the playable start.
            // Drop its tentative intent and load the accepted automatic grant.
            LogToFile("player_subtitle_error.txt", ex.ToString());
            lock (_subtitleTrackStateLock)
            {
                // A newer viewer choice owns its own execution and feedback.
                if (manager.CaptureLocalSubtitleIntent() != initialIntent) return session;
                manager.RestoreLocalSubtitleIntent(new(false, null, session.MediaFileId, true));
                _pendingExplicitInitialSubtitleOwner = null;
                _pendingSubtitleSelection = null;
                _pendingAutomaticSubtitleSelection = null;
                _pendingInitialServerSubtitleIndex = manager.SubtitleSelectionForLoad;
                _activeSubtitleServerIndex = manager.SubtitleSelectionForLoad;
                ShowSubtitleSelectionUnavailable();
            }
            return session;
        }
        ct.ThrowIfCancellationRequested();
        if (ReferenceEquals(manager, _playbackManager) && ReferenceEquals(manager.CurrentSession, replacement))
        {
            _pendingInitialServerSubtitleIndex = manager.SubtitleSelectionForLoad;
            _pendingInitialSubtitleFileId = replacement.MediaFileId;
            _subtitleReplanAttempt = new(replacement, manager.SubtitleSelectionForLoad);
        }
        return replacement;
    }

    /// <summary>Moves the still-playing episode into the WebUI-sized post-roll preview.</summary>
    public void EnterPostRollPreview()
    {
        if (IsAudiobook || _videoWindow == null || _postRollVideoEnded)
            return;

        SyncCompanion();
        if (State == PlayerState.Fullscreen || _videoWindow.IsFullscreen)
        {
            _restoreFullscreenAfterPostRollContinue = true;
            _videoWindow.ExitFullscreen();
            SetState(PlayerState.Expanded);
        }

        _videoWindow.SetCursorVisible(true);
        _mpv?.SendScriptMessage("osc-set-post-roll", "true");
        _mpv?.SendScriptMessage("osc-set-visibility", "false");
        _videoWindow.EnterPostRollPreview();
    }

    /// <summary>Hides the preview after true EOF while the post-roll screen remains.</summary>
    public void FinishPostRollPreview()
    {
        _postRollVideoEnded = true;
        if (_videoWindow?.IsFullscreen == true || State == PlayerState.Fullscreen)
        {
            _restoreFullscreenAfterPostRollContinue = true;
            _videoWindow?.ExitFullscreen();
            SetState(PlayerState.Expanded);
        }
        _videoWindow?.SetCursorVisible(true);
        _videoWindow?.Hide();
    }

    private void RestoreFullscreenAfterPostRollContinue()
    {
        if (IsAudiobook || _videoWindow == null || State == PlayerState.Idle)
            return;

        void Restore()
        {
            if (IsAudiobook || _videoWindow == null || State == PlayerState.Idle)
                return;

            _videoWindow.SetCursorVisible(true);
            _videoWindow.EnterFullscreen(activate: false);
            var restored = _videoWindow.SynchronizeFullscreenState();
            SetState(restored ? PlayerState.Fullscreen : PlayerState.Expanded);
            PublishFullscreenVisualState(restored);
            LogToFile(
                "state_trace.txt",
                restored
                    ? "Restored fullscreen after Playing Next transition"
                    : "Fullscreen restore did not reach the monitor bounds; controls synchronized to windowed state");
        }

        var dispatcher = App.MainWindowInstance?.DispatcherQueue;
        if (dispatcher?.HasThreadAccess == true)
            Restore();
        else if (dispatcher != null)
            dispatcher.TryEnqueue(Restore);
        else
            Restore();
    }

    private void ReturnFromPostRollPreview()
    {
        if (!_postRollActive || _postRollVideoEnded)
            return;

        _postRollActive = false;
        RestoreVideoAfterPostRoll();
        InvokeSubscribersSafely(PostRollReturnRequested, nameof(PostRollReturnRequested));
    }

    private void RestoreVideoAfterPostRoll()
    {
        if (State == PlayerState.Minimized) PositionVideoForMiniBar();
        else if (State == PlayerState.PictureInPicture) _videoWindow?.EnterPictureInPicture();
        else _videoWindow?.Show();
        _mpv?.SendScriptMessage("osc-set-post-roll", "false");
        _mpv?.SendScriptMessage("osc-set-visibility", State == PlayerState.Minimized ? "false" : "true");
        PublishNativeMenuScopes();
    }

    /// <summary>
    /// Suppress unverified native subtitles before loading. FILE_LOADED applies
    /// the server choice against the actual inventory of the replacement file.
    /// </summary>
    private void ApplyPendingSubtitleSelection()
    {
        if (_mpv == null) return;
        var sel = _pendingSubtitleSelection;
        if (sel == null) return;              // Auto — let mpv pick default
        try
        {
            if (sel.Value == -1)
            {
                _mpv.SetProperty("sid", "no");
            }
            else if (sel.Value >= 0)
            {
                // Server/UI ordinals do not identify a demuxed subtitle. Keep
                // the outgoing/default subtitle off until FILE_LOADED resolves
                // the requested track against that file's actual inventory.
                _mpv.SetProperty("sid", "no");
            }
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"ApplyPendingSubtitleSelection failed: {ex.Message}");
        }
    }

    private bool TryApplyLegacyInitialSubtitleSelection()
    {
        var request = Interlocked.Exchange(ref _pendingLegacySubtitleSelection, null);
        if (request == null) return false;
        _pendingSubtitleSelection = null;
        if (request.Token.IsCancellationRequested || _closing ||
            !ReferenceEquals(request.Authority, _activeAuthority) ||
            !request.Authority.ApiClient.IsCurrentIdentityContext(request.Context) ||
            !ReferenceEquals(request.Manager, _playbackManager) ||
            !ReferenceEquals(request.Session, request.Manager.CurrentSession) ||
            request.PlayGeneration != Volatile.Read(ref _playRequestGeneration) ||
            _pendingInitialSubtitleFileId != request.Session.MediaFileId ||
            request.Session.SubtitleUrls.Count != 0 || request.Session.IsSubtitleBurnedIn || _mpv == null)
            return false;
        var embedded = _mpv.GetEmbeddedSubtitleTracks();
        if (request.Ordinal >= embedded.Count)
        {
            ShowSubtitleSelectionUnavailable();
            return true;
        }
        // Actual IDs need not equal ordinal+1. Read the loaded file and avoid
        // recording a server index or preference that this response cannot attest.
        _mpv.SetSubtitleTrack(embedded[request.Ordinal].Id);
        if (_mpv.GetPropertyDouble("sid") != embedded[request.Ordinal].Id)
            ShowSubtitleSelectionUnavailable();
        return true;
    }

    private static string FormatSubtitleSelection(int? sel)
    {
        if (sel == null) return "auto";
        if (sel.Value == -1) return "off";
        return $"track#{sel.Value}";
    }

    private void SetTitleFromWatchDetail(WatchDetailResponse watchDetail)
    {
        if (watchDetail.SeasonNumber.HasValue && watchDetail.EpisodeNumber.HasValue)
        {
            // Match VideoPlayer.tsx's HUD copy exactly: series title on the
            // primary line, followed by "S2 · E10 — Episode title". The
            // previous native-only "Series - S02E10" title made the same
            // episode visibly disagree between WebUI and desktop.
            _hudEpisode = (watchDetail.SeasonNumber.Value, watchDetail.EpisodeNumber.Value, watchDetail.Title,
                watchDetail.EpisodeLabels, watchDetail.AirDate, watchDetail.SeriesTitle);
            UpdateHudEpisodeText();
        }
        else
        {
            _hudEpisode = null;
            Title = watchDetail.Title;
            Subtitle = watchDetail.Year > 0 ? watchDetail.Year.ToString() : null;
        }
    }

    private FileVersion? SelectVersion(WatchDetailResponse watchDetail, int? fileId, string qualityPreference)
    {
        Versions = watchDetail.Versions?.ToList() ?? [];
        var versions = watchDetail.Versions ?? new List<FileVersion>();

        FileVersion? bestVersion = null;
        fileId ??= watchDetail.PreparedFileId;
        if (fileId.HasValue)
            bestVersion = versions.FirstOrDefault(v => v.FileId == fileId.Value)
                ?? watchDetail.PlaybackVariants.SelectMany(variant => variant.Parts).SelectMany(part => part.Versions).FirstOrDefault(version => version.FileId == fileId.Value);
        bestVersion ??= _playbackManager!.SelectBestVariantVersion(
            versions,
            watchDetail.PlaybackVariants,
            qualityPreference: qualityPreference,
            userData: watchDetail.UserData,
            preferredEditionKey: watchDetail.EffectiveVersionEditionKey);
        return bestVersion;
    }

    private static IEnumerable<FileVersion> GetVideoVersions(WatchDetailResponse detail) =>
        detail.Versions.Concat(detail.PlaybackVariants.SelectMany(variant => variant.Parts)
            .SelectMany(part => part.Versions)).DistinctBy(version => version.FileId);

    private FileVersion AdoptVideoSource(WatchDetailResponse detail, PlaybackStartResponse session)
    {
        if (_tvProgram is { } program)
        {
            // Reject before loading; the failed-start path retires the allocated session.
            if (program.ScheduledVersion is not { } scheduled ||
                DetailVersionRanking.ResolveChannelVersion(scheduled, detail, session) is not { } aired)
                throw new PlaybackPlanTerminalException("source_unavailable", null, retryable: false);
            _requestedMediaFileId = aired.FileId;
            Versions = [aired];
            return aired;
        }
        if (_playbackManager is { SupportsMultipartTimeline: true } manager &&
            (manager.UsesMultipartTimeline || !Versions.Any(version => version.FileId == session.MediaFileId)))
        {
            // Recovery must reopen the playing part even when START named
            // another part or a copy with a different runtime.
            _requestedMediaFileId = session.MediaFileId;
            Versions = GetVideoVersions(detail).ToList();
            if (!Versions.Any(version => version.FileId == session.MediaFileId))
                Versions.Add(new FileVersion
                {
                    FileId = session.MediaFileId, Duration = session.DurationSeconds.GetValueOrDefault(),
                    CodecVideo = session.PlaybackInfo?.VideoCodec ?? "", CodecAudio = session.PlaybackInfo?.AudioCodec ?? "",
                });
        }
        return Versions.FirstOrDefault(version => version.FileId == session.MediaFileId)
            ?? throw new InvalidOperationException("The accepted playback source is missing from the version inventory.");
    }

    private double DetermineStartPosition(WatchDetailResponse watchDetail, bool fromStart)
    {
        double startPosition = 0;
        // A completed item's watched flag remains latched while a rewatch is in progress.
        // Match the WebUI: any nonzero position is an active resume point, even when
        // Played is still true. Only an explicit "play from beginning" may discard it.
        if (!fromStart && watchDetail.UserData?.PositionSeconds > 0)
            startPosition = watchDetail.UserData.PositionSeconds!.Value;
        LogToFile("state_trace.txt", $"Resume logic: fromStart={fromStart} userPos={watchDetail.UserData?.PositionSeconds} played={watchDetail.UserData?.Played} → startPosition={startPosition}");
        return startPosition;
    }

    private sealed record PreparedPlaybackTransport(
        PlaybackTransportPlan Plan,
        string LocalUrl,
        double MpvLoadStartSeconds,
        double ResumeAfterLoadSeconds,
        double TimelineOffsetSeconds,
        double? DurationSeconds,
        bool CanSeekAnywhere)
    {
        // Not a constructor parameter: the native regression fixtures build this record by reflection with the seven
        // positional values above.
        public DirectMediaSessionTransport? DirectTransport { get; init; }
    }

    /// <summary>
    /// Converts the semantic playback decision returned by /playback/start into
    /// the concrete transport mpv must open. A remux can be either a sequential
    /// progressive stream or HLS, so play_method alone is never treated as the
    /// transport decision.
    /// </summary>
    private Task<PreparedPlaybackTransport> PreparePlaybackTransportAsync(
        PlaybackStartResponse session,
        FileVersion version,
        string remoteStreamUrl,
        double mediaStartSeconds,
        CancellationToken ct = default)
    {
        var plan = PlaybackTransportPlanner.Plan(session);
        var knownDuration = GetKnownDuration(session, version);
        mediaStartSeconds = Math.Max(0, mediaStartSeconds);

        // A plan that answered direct carries its media through the direct-connection gateway; every other plan is
        // prepared exactly as before (app rule 5).
        var directTransport = session.DirectTransport;
        var localUrl = plan.IsHls
            ? PrepareHlsStreamForMpv(NormalizePlaybackUrl(remoteStreamUrl), directTransport)
            : PrepareDirectStreamForMpv(
                remoteStreamUrl,
                session.PlayMethod,
                supportsRanges: session.CanSeekAnywhere,
                directTransport);
        return Task.FromResult(new PreparedPlaybackTransport(
            plan,
            localUrl,
            MpvLoadStartSeconds: plan.TransportKind == PlaybackTransportKind.DirectProgressive
                ? Math.Max(0, PlaybackTimeline.ToPlayerTime(mediaStartSeconds, session.TimelineOffsetSeconds))
                : Math.Max(0, session.PlayerStartSeconds),
            ResumeAfterLoadSeconds: 0,
            TimelineOffsetSeconds: Math.Max(0, session.TimelineOffsetSeconds),
            DurationSeconds: knownDuration,
            CanSeekAnywhere: session.CanSeekAnywhere)
        {
            DirectTransport = directTransport,
        });
    }

    private static double? GetKnownDuration(PlaybackStartResponse session, FileVersion version)
    {
        if (session.DurationSeconds is > 0)
            return session.DurationSeconds;
        if (version.Duration > 0)
            return version.Duration;
        return null;
    }

    private string NormalizePlaybackUrl(string pathOrUrl)
        => PlaybackDeliveryUrl.Resolve(_apiClient.BaseUrl, pathOrUrl);

    private void ApplyPreparedTransport(PreparedPlaybackTransport prepared)
    {
        _activeTransportPlan = prepared.Plan;
        _timelineOffsetSeconds = prepared.TimelineOffsetSeconds;
        _transportDurationSeconds = prepared.DurationSeconds;
        _canSeekAnywhere = prepared.CanSeekAnywhere;
        _resumePosition = prepared.ResumeAfterLoadSeconds;

        var effectiveVersion = ActiveVersion;
        if (effectiveVersion != null)
            Resolution = effectiveVersion.Resolution;

        _mpv?.SendScriptMessage(
            "osc-set-timeline",
            _timelineOffsetSeconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            (_transportDurationSeconds ?? 0).ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            _canSeekAnywhere ? "true" : "false");
    }

    // A replacement starts reporting before subtitle reconciliation and native load.
    // Until then both mpv's clock and its duration belong to the outgoing file.
    private (double Position, double Duration) ProgressSample(PlaybackManager? manager, double position, double duration = 0)
    {
        // Without mpv, keep the caller's sample without checking ownership only if no native output was ever submitted.
        if ((_mpv == null && _nativeOutputOwner == null) || manager?.CurrentSession is not { } session ||
            _nativeOutputOwner?.Session?.SessionId == session.SessionId)
            return (position, duration);
        return IsAudiobook
            ? (_audiobookPartOffsetSeconds + session.Position, duration)
            : (session.Position, session.DurationSeconds ?? 0);
    }

    private double CurrentMediaPosition
        => _completedAudiobook?.Position ?? (_mpv != null
            ? PlaybackTimeline.ToMediaTime(_mpv.Position, _timelineOffsetSeconds) +
                (IsAudiobook ? _audiobookPartOffsetSeconds : 0)
            : Position);

    private double CurrentMediaDuration
    {
        get
        {
            if (IsAudiobook && _audiobookTotalDurationSeconds > 0)
                return _audiobookTotalDurationSeconds;
            if (_mpv == null)
                return Duration;
            var rawDuration = _mpv.Duration;
            return PlaybackTimeline.ResolveMediaDuration(
                rawDuration,
                _timelineOffsetSeconds,
                _transportDurationSeconds);
        }
    }

    private string PrepareDirectStreamForMpv(string remoteStreamUrl, string? playMethod, bool supportsRanges,
        DirectMediaSessionTransport? directTransport = null)
    {
        if (string.IsNullOrWhiteSpace(remoteStreamUrl))
            throw new InvalidOperationException("No direct stream URL available.");

        RetireDirectStreamProxy();
        StopHlsProxy();

        if (supportsRanges && string.Equals(playMethod, "direct", StringComparison.OrdinalIgnoreCase) &&
            MpvPlayer.CanOpenSignedDirectStream(remoteStreamUrl))
        {
            // mpv receives a per-load silo-direct key, never this URL; the in-process reader fetches it (through the
            // direct session's handler when there is one, see BeginMpvLoad).
            LogToFile("state_trace.txt", "Direct stream via native mpv HTTP: bounded ranges, no local relay");
            return remoteStreamUrl;
        }

        var streamingApi = _apiClient;
        var identity = streamingApi.CaptureIdentityContext();
        // A direct session's media goes through its gateway handler; without one the proxy uses its own client.
        _directStreamProxy = new DirectStreamProxy(remoteStreamUrl, new Uri(identity.BaseUrl),
            () => streamingApi.GetAccessTokenForIdentity(identity), supportsRanges: supportsRanges,
            mediaHandler: directTransport?.CreateHandler(CreateRegularMediaHandler()));
        var localUrl = _directStreamProxy.Start();
        LogToFile(
            "state_trace.txt",
            $"Direct/remux stream via local proxy: method={playMethod ?? "direct"} " +
            $"ranges={supportsRanges} local={PlaybackUrlRedactor.Redact(localUrl)}");
        return localUrl;
    }

    private string PrepareHlsStreamForMpv(string remoteManifestUrl,
        DirectMediaSessionTransport? directTransport = null)
    {
        if (string.IsNullOrWhiteSpace(remoteManifestUrl))
            throw new InvalidOperationException("No HLS manifest URL available.");

        RetireDirectStreamProxy();
        StopHlsProxy();
        var streamingApi = _apiClient;
        var identity = streamingApi.CaptureIdentityContext();
        _hlsProxy = directTransport == null
            ? new HlsProxy(remoteManifestUrl, new Uri(identity.BaseUrl),
                () => streamingApi.GetAccessTokenForIdentity(identity))
            : new HlsProxy(remoteManifestUrl, new Uri(identity.BaseUrl),
                () => streamingApi.GetAccessTokenForIdentity(identity),
                directTransport.CreateHandler(CreateRegularMediaHandler()));
        var localUrl = _hlsProxy.Start();
        LogToFile("state_trace.txt", $"HLS stream via local proxy: local={PlaybackUrlRedactor.Redact(localUrl)}");
        return localUrl;
    }

    private void StopHlsProxy()
    {
        try
        {
            _hlsProxy?.Dispose();
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"HLS proxy stop error: {ex.Message}");
        }
        finally
        {
            _hlsProxy = null;
        }
    }

    private void RetireDirectStreamProxy()
    {
        // Preparing a successor does not replace mpv's input yet. Closing the
        // outgoing relay here can emit END_FILE(error) against the new plan.
        // Keep it alive until FILE_LOADED proves mpv has left the old input.
        if (Interlocked.Exchange(ref _directStreamProxy, null) is { } proxy)
            _retiredDirectStreamProxies.Enqueue(proxy);
    }

    private void StopRetiredDirectStreamProxies()
    {
        while (_retiredDirectStreamProxies.TryDequeue(out var proxy))
        {
            try { proxy.Dispose(); }
            catch (Exception ex)
            {
                LogToFile("state_trace.txt", $"Direct stream proxy stop error: {ex.Message}");
            }
        }
    }

    private void StopDirectStreamProxy()
    {
        RetireDirectStreamProxy();
        StopRetiredDirectStreamProxies();
    }

    private void EnsureMpvInitialized()
    {
        ObjectDisposedException.ThrowIf(NativePlaybackBlocked, this);
        var upscalingMode = _initializedUpscalingMode;
        if (_mpv == null || State == PlayerState.Idle)
        {
            var settings = _settingsService.Load();
            upscalingMode = VideoUpscalingPolicy.ResolveMode(settings.VideoUpscalingMode, settings.NvidiaVideoUpscaling);
            // The DXGI adapter is an mpv initialization option. Rebuild the
            // warm host while idle if that option changed since last use.
            if (_mpv != null && upscalingMode != _initializedUpscalingMode)
                ResetFailedMpvInitialization();
        }
        if (_mpv != null)
        {
            SendThemeToOsc();
            return;
        }

        var mainWindow = App.MainWindowInstance;
        var parentHwnd = WinRT.Interop.WindowNative.GetWindowHandle(mainWindow);

        MpvVideoWindow video;
        MpvPlayer player;
        lock (_mpvLifecycleGate)
        {
            ObjectDisposedException.ThrowIf(NativePlaybackBlocked, this);
            if (_mpv != null) return;
            _videoWindow = video = new MpvVideoWindow();
            _mpv = player = new MpvPlayer();
        }
        try
        {
            video.Create(parentHwnd);
            App.Services.GetRequiredService<ToastService>().SetPlaybackSurface(video);
            if (_playbackCts is { } preparationOwner)
                video.SuppressVisibility(preparationOwner);
            WireVideoWindowEvents();

            player.UpscalingStatusChanged += status => LogToFile("upscaling_log.txt", status);
            player.InitializeWithWindow(video.Hwnd, upscalingMode: upscalingMode);
            _initializedUpscalingMode = upscalingMode;
            video.SetMpv(player);
            WireMpvEvents();
            SendThemeToOsc();
            PublishOscTextWeight(player);
        }
        catch
        {
            // A half-built player would satisfy the "_mpv != null" check above on every later
            // request, so nothing could play until the app restarted. Drop it; the next request rebuilds.
            ResetFailedMpvInitialization();
            throw;
        }

        // Restore the persisted volume + mute on this fresh mpv instance so
        // the first track obeys the saved level instead of mpv's default.
        try
        {
            player.SetVolume(Volume);
            if (IsMuted) player.SetMute(true);
        }
        catch { /* non-fatal */ }

        // Apply cached subtitle appearance settings (B55 follow-up) so the
        // first track starts with the user's saved sub styling instead of
        // mpv's defaults. If nothing has been cached yet, mpv uses defaults
        // and gets updated on the next SettingsPage save.
        PushResolvedSubtitlePreferences();
    }

    private void SendThemeToOsc()
    {
        if (_mpv == null)
            return;

        try
        {
            Windows.UI.Color? accent = null;
            if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("AccentColor", out var colorValue) &&
                colorValue is Windows.UI.Color color)
            {
                accent = color;
            }
            else if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("AccentBrush", out var brushValue) &&
                     brushValue is Microsoft.UI.Xaml.Media.SolidColorBrush brush)
            {
                accent = brush.Color;
            }

            if (accent is { } resolved)
            {
                _mpv.SendScriptMessage(
                    "osc-set-theme",
                    $"{resolved.R:X2}{resolved.G:X2}{resolved.B:X2}");
            }
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Send player theme failed: {ex.Message}");
        }
    }

    private void ResetFailedMpvInitialization()
    {
        RetireMpv();
    }

    private void RetireMpv()
    {
        MpvPlayer? player;
        Retirement retirement;
        lock (_mpvLifecycleGate)
        {
            player = _mpv;
            if (player == null && _videoWindow == null) return;
            try { UnwireMpvEvents(); } catch { }
            retirement = new(player?.NativeCleanupCompletion ?? Task.CompletedTask, _videoWindow);
            _retirements.Add(retirement);
            _mpv = null;
            _videoWindow = null;
        }
        player?.Dispose();
        _ = DisposeRetiredMpvAsync(retirement);
        RetireNativeMenus();
    }

    private async Task DisposeRetiredMpvAsync(Retirement retirement)
    {
        try
        {
            var video = retirement.Video;
            var dispatcher = video?.Dispatcher ?? _nativeMenuDispatcher;
            if (video != null)
            {
                if (dispatcher?.HasThreadAccess == true) video.HideForRetirement();
                else if (dispatcher?.TryEnqueue(video.HideForRetirement) != true)
                    LogToFile("state_trace.txt", "Retired window hide deferred to shutdown");
            }
            await retirement.Cleanup.ConfigureAwait(false);
            if (video == null || dispatcher?.HasThreadAccess == true) FinishRetirement(retirement);
            else if (dispatcher?.TryEnqueue(() => FinishRetirement(retirement)) != true)
                LogToFile("state_trace.txt", "Retired window disposal deferred to shutdown");
        }
        catch (Exception ex) { LogToFile("state_trace.txt", $"Retired player cleanup failed: {ex.Message}"); }
    }

    private void FinishRetirement(Retirement retirement)
    {
        retirement.Video?.Dispose();
        lock (_mpvLifecycleGate) _retirements.Remove(retirement);
    }

    internal void BeginNativeShutdown() => RetirePlaybackForExit(permanent: true);

    // A failed update can leave the shell open. Allow a fresh renderer on the
    // next play without reviving the retired one or undoing a permanent shutdown.
    internal void BeginUpdateExit() => RetirePlaybackForExit(permanent: false);
    internal void CancelUpdateExit() => _updateExitPending = false;

    private void RetirePlaybackForExit(bool permanent)
    {
        lock (_mpvLifecycleGate)
        {
            if (permanent) _nativeShutdown = true;
            else _updateExitPending = true;
            // Preserve the managed clock for the final progress save after detaching mpv.
            if (_mpv != null)
                (Position, Duration) = ProgressSample(_playbackManager, PlaybackRecoveryPosition, CurrentMediaDuration);
        }
        // Close and Dispose both reset subtitles, which can synchronously enter a stalled core.
        FlushVolumeStateOnClose();
        RetireMpv();
    }

    // Called on the owner dispatcher before WinUI destroys the main HWND. Sweep
    // even accepted but not yet executed callbacks, and any rejected submissions.
    internal async Task ShutdownNativePlaybackAsync(TimeSpan timeout)
    {
        BeginNativeShutdown();
        Retirement[] pending;
        lock (_mpvLifecycleGate) pending = _retirements.ToArray();
        try { await Task.WhenAll(pending.Select(item => item.Cleanup)).WaitAsync(timeout); }
        catch (Exception ex) { LogToFile("state_trace.txt", $"Native shutdown incomplete: {ex.Message}"); }
        foreach (var item in pending)
        {
            if (item.Cleanup.IsCompletedSuccessfully) FinishRetirement(item);
            else item.Video?.DetachRetiredOwner();
        }
    }

    private void UnwireMpvEvents()
    {
        if (_mpv == null) return;
        if (_mpvPositionHandler != null) _mpv.PositionChanged -= _mpvPositionHandler;
        if (_mpvDurationHandler != null) _mpv.DurationChanged -= _mpvDurationHandler;
        if (_mpvPauseHandler != null) _mpv.PauseChanged -= _mpvPauseHandler;
        if (_mpvBufferingHandler != null) _mpv.BufferingChanged -= _mpvBufferingHandler;
        if (_mpvFileLoadedHandler != null) _mpv.FileLoaded -= _mpvFileLoadedHandler;
        if (_mpvPlaybackRestartedHandler != null) _mpv.PlaybackRestarted -= _mpvPlaybackRestartedHandler;
        if (_mpvShutdownHandler != null) _mpv.Shutdown -= _mpvShutdownHandler;
        if (_mpvEofReachedHandler != null) _mpv.EofReached -= _mpvEofReachedHandler;
        if (_mpvPlaybackEndedHandler != null) _mpv.PlaybackEnded -= _mpvPlaybackEndedHandler;
        if (_mpvPlaybackErrorHandler != null) _mpv.PlaybackError -= _mpvPlaybackErrorHandler;
        if (_mpvDirectStreamErrorHandler != null) _mpv.DirectStreamError -= _mpvDirectStreamErrorHandler;
        _mpv.OwnedInputFailed -= ReportOwnedInputFailure;
        if (_mpvErrorHandler != null) _mpv.Error -= _mpvErrorHandler;
        _mpv.ScriptMessageReceived -= OnScriptMessage;
        UnwireSubtitleDynamicRange();
    }

    private async Task EnsureSubtitleAppearanceLoadedAsync(CancellationToken ct)
    {
        var authority = _activeAuthority;
        var context = authority.ApiClient.CaptureContext();
        var generation = Volatile.Read(ref _playRequestGeneration);
        await _subtitleAppearanceLoadGate.WaitAsync(ct);
        try
        {
            if (!ReferenceEquals(authority, _activeAuthority) || !authority.ApiClient.IsCurrentContext(context)
                || generation != Volatile.Read(ref _playRequestGeneration)) return;
            var revision = Volatile.Read(ref _subtitlePreferenceReadRevision);
            var state = await authority.SettingsApi.Subtitles.LoadAsync(context, ct);
            lock (_subtitlePreferenceStateGate)
            {
                if (revision != _subtitlePreferenceReadRevision || !ReferenceEquals(authority, _activeAuthority)
                    || !authority.ApiClient.IsCurrentContext(context) || generation != Volatile.Read(ref _playRequestGeneration)) return;
                AcceptSubtitlePreferences(authority, state);
                PublishSubtitlePreferenceStatus();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !ReferenceEquals(authority, _activeAuthority)
            || !authority.ApiClient.IsCurrentContext(context) || generation != Volatile.Read(ref _playRequestGeneration)) { }
        catch (Exception)
        {
            if (ReferenceEquals(authority, _activeAuthority) && authority.ApiClient.IsCurrentContext(context)
                && generation == Volatile.Read(ref _playRequestGeneration))
            { SubtitlePreferenceError = "Subtitle preferences could not load. Reopen playback to retry."; PublishSubtitlePreferenceStatus(); }
        }
        finally { _subtitleAppearanceLoadGate.Release(); }
    }

    private async Task ApplySubtitleAppearanceWhenLoadedAsync(Task loadTask, PlaybackAuthorityScope authority,
        ApiRequestContext context, long generation)
    {
        try
        {
            await loadTask;
            if (ReferenceEquals(authority, _activeAuthority) && authority.ApiClient.IsCurrentContext(context)
                && generation == Volatile.Read(ref _playRequestGeneration) && !_closing) PushResolvedSubtitlePreferences();
        }
        catch (OperationCanceledException) { }
    }

    private void HandleMpvEndSignal(string trigger)
        => ProcessMpvEndSignal(trigger, null);

    private EpisodeEnd? TryClaimMpvEndSignal(string trigger, EpisodeEnd? suppressed)
    {
        LogToFile("state_trace.txt", $"{trigger} fired: _switchingContent={_switchingContent} _qualitySwitchActive={_qualitySwitchActive} _prematureEofRecoveryActive={_prematureEofRecoveryActive} _closing={_closing} nextEpisode={NextEpisodeContentId ?? "none"} State={State} thread={Environment.CurrentManagedThreadId}");
        lock (_playbackBusyLock)
        {
            if (suppressed != null && (!ReferenceEquals(suppressed, _suppressedEpisodeEnd) || !Current(suppressed))) return null;
            if (_nativeOutputOwner?.EpisodeEndConsumed == true) return null;
            var invalidating = Volatile.Read(ref _pendingPlanInvalidations) != 0;
            if (IsSwitchingContent || _qualitySwitchActive || invalidating ||
                _prematureEofRecoveryActive || _playbackTerminalState != null)
            {
                if (suppressed == null && (IsSwitchingContent || invalidating) && _nativeOutputOwner is { FileLoaded: true } loaded &&
                    loaded.FileGeneration == Volatile.Read(ref _playbackFileGeneration) &&
                    !_closing && !_prematureEofRecoveryActive && _playbackTerminalState == null)
                    _suppressedEpisodeEnd = CaptureEpisodeEnd(trigger);
                LogToFile("state_trace.txt", $"  -> Suppressed {trigger} (switching content or terminal failure)");
                return null;
            }
            var end = suppressed ?? CaptureEpisodeEnd(trigger);
            _suppressedEpisodeEnd = null;
            if (CurrentEpisodeBoundary(end) && IsCurrentPlaybackSeriesEpisode() && !IsAudiobook &&
                !PlaybackPartSequence.HasLaterPart(WatchDetail, ActiveMediaFileId))
            {
                // A seek can start before we sample mpv. Carry an ordinary signal
                // as unverified so refusal still checks for a genuine media end.
                if (suppressed == null) _suppressedEpisodeEnd = end;
                else lock (_nextUpPromptGate) _interruptedEpisodeEnd = end;
            }
            return end;
        }
    }

    private void ProcessMpvEndSignal(string trigger, EpisodeEnd? suppressed)
    {
        var end = TryClaimMpvEndSignal(trigger, suppressed);
        if (end == null) return;

        if (_playDrainPending || _closing || State == PlayerState.Idle)
        {
            LogToFile("state_trace.txt", $"  -> Suppressed {trigger} (draining, closing or idle)");
            return;
        }

        var pos = CurrentMediaPosition;
        var dur = CurrentMediaDuration;
        ProcessClaimedMpvEnd(end, pos, dur);
    }

    private bool HasConfirmedHlsMediaEnd(double position) =>
        position >= 0 &&
        _nativeOutputOwner is { FileLoaded: true, Plan.TransportKind: PlaybackTransportKind.TranscodeHls } output &&
        _hlsProxy?.HasConfirmedEndAt(output.Url, PlaybackTimeline.ToPlayerTime(position, _timelineOffsetSeconds)) == true;

    private bool IsPrematureEnd(double pos, double dur, bool mediaEndConfirmed) =>
        PlaybackTimeline.IsPrematureEnd(pos, dur, scheduled: _tvProgram != null, mediaEndConfirmed);

    private void ProcessClaimedMpvEnd(EpisodeEnd end, double pos, double dur)
    {
        var trigger = end.Trigger;
        bool mediaEndConfirmed;
        bool premature;
        lock (_playbackBusyLock)
        {
            if (end.Load != Volatile.Read(ref _fileLoadGeneration) || end.Seek != Volatile.Read(ref _episodeSeek)) return;
            mediaEndConfirmed = HasConfirmedHlsMediaEnd(pos);
            premature = IsPrematureEnd(pos, dur, mediaEndConfirmed);
            if (ReferenceEquals(end, _suppressedEpisodeEnd))
            {
                _suppressedEpisodeEnd = null;
                if (!premature)
                    lock (_nextUpPromptGate) _interruptedEpisodeEnd = end;
            }
        }
        if (IsAudiobook)
        {
            FlushEndedBufferingSummary();
            var activeFileId = _playbackManager?.CurrentSession?.MediaFileId;
            var parts = BuildAudiobookParts();
            var activeIndex = -1;
            for (var index = 0; index < parts.Count; index++)
            {
                if (parts[index].Version.FileId == activeFileId)
                {
                    activeIndex = index;
                    break;
                }
            }

            if (activeIndex >= 0 && activeIndex + 1 < parts.Count && !string.IsNullOrWhiteSpace(ContentId))
            {
                var next = parts[activeIndex + 1];
                LogToFile("state_trace.txt", $"  -> Audiobook part {activeIndex + 1} complete; continuing file {next.Version.FileId}");
                _ = ContinueAudiobookPartAsync(ContentId, next.Version.FileId, next.Start);
                return;
            }

            // Accepting the final part as complete also commits its pause,
            // even when the catalog duration exceeds the decoded audio.
            _pausedBeforeEof = true;
            var completion = _completedAudiobook ??= new(dur > 0 ? dur : pos, Math.Max(_audiobookPartOffsetSeconds, pos - 2));
            Position = completion.Position;
            IsPaused = true;
            _mpv?.Pause();
            UpdatePlaybackManagerPosition(Position, true);
            _ = ReportAudiobookProgressAsync(Position, force: true);
            InvokeSubscribersSafely(PositionChanged, Position, nameof(PositionChanged));
            InvokeSubscribersSafely(PauseChanged, true, nameof(PauseChanged));
            LogToFile("state_trace.txt", "  -> Audiobook complete; retaining the listening surface at the end");
            return;
        }

        // A direct stream can be interrupted during its opening seconds just
        // as easily as later in the movie. The old ten-second floor treated
        // those early EOFs as natural completion and closed the player. The
        // same bounded recovery/streak guard is safe from position zero.
        if (premature)
        {
            var nowMs = Environment.TickCount64;
            var sinceLastAttempt = nowMs - _prematureEofLastAttemptMs;

            if (_prematureEofLastAttemptMs > 0 && sinceLastAttempt < 1500)
            {
                LogToFile("state_trace.txt", $"  -> Premature {trigger} at pos={pos:F1} - retry in progress ({sinceLastAttempt}ms since last), ignoring");
                return;
            }

            _prematureEofStreak = (_prematureEofLastAttemptMs > 0 && sinceLastAttempt < 5000)
                ? _prematureEofStreak + 1
                : 1;

            if (_prematureEofStreak >= 3)
            {
                if (_nativeOutputOwner is { } output && _mpv?.IsCurrentInput(output.Url) == true)
                    ReportNativePlanFailure(PlaybackRouteFailure.MediaLoad, output);
                LogToFile("state_trace.txt", $"  -> Premature {trigger} stuck at pos={pos:F1} (streak={_prematureEofStreak}). Waiting for viewer action.");
                _prematureEofStreak = 0;
                _prematureEofLastAttemptMs = 0;
                EnterPlaybackTerminalState(
                    new InvalidOperationException(
                        "Playback stalled and couldn't resume. The stream may be unavailable at this position."),
                    pos,
                    trigger,
                    CaptureUserPausedState());
                return;
            }
            else
            {
                _prematureEofLastAttemptMs = nowMs;
                LogToFile("state_trace.txt", $"  -> Premature {trigger} detected (pos={pos:F1} dur={dur:F1}, {(1 - pos / dur) * 100:F0}% remaining, streak={_prematureEofStreak}). Restarting stream...");
                try
                {
                    _ = RecoverInterruptedStreamAsync(pos, trigger);
                }
                catch (Exception ex)
                {
                    LogToFile("state_trace.txt", $"  -> Premature {trigger} recovery dispatch failed: {ex.Message}");
                }
                return;
            }
        }

        FlushEndedBufferingSummary();
        StopPlaybackStallWatchdog();

        if (_tvProgram is { } tv)
        {
            // What follows is the schedule's to say. Until then the last picture stands.
            tv.Channel.OnProgramEnded(tv.Attempt, new(pos, dur, Playing: false), mediaEndConfirmed);
            return;
        }
        if (IsWatchTogetherPlayback)
        {
            // Room lifecycle owns completion. Keep reporting the final position
            // until the room snapshot returns to the lobby; no local episode autoplay.
            SetPaused(true);
            return;
        }
        if (ContentId != null && PlaybackPartSequence.NextFileId(WatchDetail, ActiveMediaFileId) is int nextPartFileId)
        {
            _ = ContinueVideoPartAsync(ContentId, nextPartFileId);
            return;
        }
        if (PlaybackPartSequence.HasLaterPart(WatchDetail, ActiveMediaFileId))
        {
            SetPaused(true);
            ShowNotice("Next part unavailable", "The next part of this title is not available in this library.", "warning");
            return;
        }
        if (IsShufflePlayback)
        {
            bool alreadyShown;
            lock (_nextUpPromptGate)
                if (!TryCommitEndedNextUp(out alreadyShown)) return;
            ShowEndedNextUp(trigger, alreadyShown);
            return;
        }
        HandleTitleEnd(end);
    }

    private void HandleTitleEnd(EpisodeEnd end)
    {
        if (!string.IsNullOrWhiteSpace(WatchDetail?.SeriesId))
        {
            HandleSeriesEnd(end);
            return;
        }

        lock (_playbackBusyLock)
        {
            if (!Current(end) || _nativeOutputOwner?.EpisodeEndConsumed == true) return;
            if (IsSwitchingContent)
            {
                _suppressedEpisodeEnd = end;
                return;
            }
            // Closing cancels the authority token used by the accepted subtitle write.
            if (_nativeOutputOwner is { SubtitleReconciliations: > 0 } saving)
            {
                saving.DeferredClose = end;
                return;
            }
            if (_nativeOutputOwner is { } output) output.EpisodeEndConsumed = true;
        }
        // Standalone playback exits directly back to the detail surface.
        LogToFile("state_trace.txt", $"  -> Standalone playback completed ({end.Trigger}); closing player");
        InvokeSubscribersSafely(PlaybackEnded, nameof(PlaybackEnded));
        var dispatcher = App.MainWindowInstance?.DispatcherQueue;
        if (dispatcher != null)
            dispatcher.TryEnqueue(() => _ = CloseAsync());
        else
            _ = CloseAsync();
    }

    // Called under _nextUpPromptGate. Publish outside the locks so the UI can
    // enter post-roll without blocking transport or settings callbacks.
    private bool TryCommitEndedNextUp(out bool alreadyShown)
    {
        _interruptedEpisodeEnd = null;
        alreadyShown = _playingNextShown;
        if (alreadyShown && _postRollVideoEnded) return false;
        _playingNextShown = _postRollActive = _postRollVideoEnded = true;
        return true;
    }

    private void ShowEndedNextUp(string trigger, bool alreadyShown)
    {
        if (alreadyShown) LogToFile("state_trace.txt", "  -> Early post-roll reached true media end");
        else
        {
            LogToFile("state_trace.txt", $"  -> Series post-roll requested at media end ({trigger})");
            RetireNativeMenus();
            PrefetchQueuedEpisodeWatchDetail();
        }
        InvokeSubscribersSafely(ShowPlayingNextRequested, true, nameof(ShowPlayingNextRequested));
    }

    private async Task ContinueAudiobookPartAsync(string contentId, int fileId, double absoluteStart)
    {
        var claim = BeginPlaybackBusy(loading: false) with { FollowFile = true };
        var identity = claim.Authority.ApiClient.CaptureIdentityContext();
        var seek = Volatile.Read(ref _audiobookSeekRevision);
        var libraryId = ActiveLibraryId;
        var ownerToken = _authorityLifetimeCts.Token;
        async Task AdvanceAsync(object preceding)
        {
            PlayIntent continuation;
            while (true)
            {
                if (preceding is PlayIntent intent) await intent.Completion.ConfigureAwait(false);
                Task? replacement;
                lock (_playbackBusyLock)
                lock (_playIntentGate)
                {
                    if (!OwnsPlaybackBusy(claim) || claim.Manager?.CurrentSessionEnded == true || ownerToken.IsCancellationRequested ||
                        !claim.Authority.ApiClient.IsCurrentIdentityContext(identity) || seek != Volatile.Read(ref _audiobookSeekRevision) ||
                        ContentId != contentId) return;
                    if (!ReferenceEquals(preceding, _latestPlayIntent))
                    {
                        preceding = _latestPlayIntent;
                        continue;
                    }
                    // A later declined prompt does not release an earlier accepted
                    // start. Wait for its commit or cancellation before claiming EOF.
                    replacement = PendingReplacement();
                    if (replacement == null)
                    {
                        continuation = BeginPlayIntent();
                        continuation.AudiobookSleepRevision = _audiobookSleepRevision;
                        break;
                    }
                }
                await replacement.ConfigureAwait(false);
            }
            using (continuation)
            {
                _stillWatching.ExpectAutomaticStart(contentId);
                await PlayWithOwnerAsync(contentId, automaticContinuation: true, fileId: fileId, startPositionOverride: absoluteStart,
                    libraryId: libraryId, authority: claim.Authority, cancellationToken: ownerToken, confirmedIntent: continuation).ConfigureAwait(false);
            }
        }
        try
        {
            await ReportAudiobookProgressAsync(absoluteStart, force: true).ConfigureAwait(false);
            var preceding = Volatile.Read(ref _latestPlayIntent);
            // Do not keep the player busy during a confirmation. The revision
            // still identifies this boundary until a newer claim replaces it.
            if (preceding is PlayIntent { Completion.IsCompleted: false } || PendingReplacement() != null) _ = AdvanceAsync(preceding);
            else await AdvanceAsync(preceding).ConfigureAwait(false);
        }
        finally
        {
            // A declined or canceled viewer intent can leave this same part in place.
            lock (_playbackBusyLock)
                if (claim.Revision == _playbackBusyRevision) SetSwitchingContent(false);
        }
    }

    private void WireMpvEvents()
    {
        if (_mpv == null) return;
        UnwireMpvEvents();

        var player = _mpv;
        var dispatcher = App.MainWindowInstance?.DispatcherQueue ??
            Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _mpvShutdownHandler = () => dispatcher?.TryEnqueue(async () =>
        {
            if (!ReferenceEquals(player, _mpv)) return;
            LogToFile("state_trace.txt", "Native player shut down unexpectedly");
            if (State == PlayerState.Fullscreen) ExitAnyFullscreen();
            ResetFailedMpvInitialization();
            if (State != PlayerState.Idle || _playbackCts != null)
            {
                try { await CloseAsync(); }
                catch (Exception ex) { LogToFile("state_trace.txt", $"Native shutdown cleanup failed: {ex.Message}"); }
            }
        });
        player.Shutdown += _mpvShutdownHandler;

        _mpvPositionHandler = (pos) =>
        {
            if (_live != null) return;
            if (IsSwitchingContent || _completedAudiobook != null)
                return;

            var mediaPosition = PlaybackTimeline.ToMediaTime(pos, _timelineOffsetSeconds) +
                (IsAudiobook ? _audiobookPartOffsetSeconds : 0);
            Position = mediaPosition;
            UpdatePlaybackManagerPosition(mediaPosition, IsPaused);
            InvokeSubscribersSafely(PositionChanged, mediaPosition, nameof(PositionChanged));
            NoteCompanionPosition();
            if (IsAudiobook)
                _ = ReportAudiobookProgressAsync(mediaPosition);

            // Next Up opens the viewer's Show Next Up lead time before the end of the
            // file (0 = only when playback ends), and waits for an item's last part.
            if (!_playingNextShown && _tvProgram == null &&
                !IsWatchTogetherPlayback &&
                !_closing &&
                !IsSwitchingContent &&
                Volatile.Read(ref _pendingPlanInvalidations) == 0 &&
                !IsAudiobook &&
                (!string.IsNullOrWhiteSpace(WatchDetail?.SeriesId) || IsShufflePlayback) &&
                IsNextUpPromptDue(mediaPosition))
            {
                _playingNextShown = true;
                RetireNativeMenus();
                _postRollActive = true;
                _postRollVideoEnded = false;
                PrefetchQueuedEpisodeWatchDetail();
                LogToFile("state_trace.txt", $"Entering early series post-roll at {mediaPosition:F1}/{CurrentMediaDuration:F1}");
                InvokeSubscribersSafely(ShowPlayingNextRequested, false, nameof(ShowPlayingNextRequested));
            }

            if (_prematureEofRecoveryPosition > 0 && mediaPosition > _prematureEofRecoveryPosition + 30)
            {
                LogToFile("state_trace.txt", $"Stream recovery confirmed: advanced from {_prematureEofRecoveryPosition:F1} to {mediaPosition:F1}");
                _prematureEofRecoveryPosition = 0;
                _prematureEofLastAttemptMs = 0;
                _prematureEofStreak = 0;
            }
        };
        _mpv.PositionChanged += _mpvPositionHandler;

        _mpvDurationHandler = (dur) =>
        {
            if (_live != null) return;
            if (_switchingContent)
                return;

            var mediaDuration = IsAudiobook && _audiobookTotalDurationSeconds > 0
                ? _audiobookTotalDurationSeconds
                : PlaybackTimeline.ResolveMediaDuration(
                    dur,
                    _timelineOffsetSeconds,
                    _transportDurationSeconds);
            Duration = mediaDuration;
            InvokeSubscribersSafely(DurationChanged, mediaDuration, nameof(DurationChanged));
        };
        _mpv.DurationChanged += _mpvDurationHandler;

        _mpvPauseHandler = (paused) =>
        {
            if (_live != null) { OnLivePauseChanged(paused); return; }
            if (!_idleRemuxResume.IsReopening && !paused && TryReopenIdleRemux()) return;
            _idleRemuxResume.ObservePause(paused, _switchingContent || IsLoading, DateTimeOffset.UtcNow);
            IsPaused = paused;
            if (!_switchingContent && !IsLoading && ReferenceEquals(player, _mpv) &&
                (!paused || !player.GetPropertyFlag("eof-reached")))
            {
                _pausedBeforeEof = paused;
                if (!paused) _completedAudiobook = null;
                if (_bufferingManager?.SupportsConnectionRecovery == true)
                    lock (_bufferingGate)
                        _bufferingController?.SetRecoveryPaused(paused, Environment.TickCount64);
            }
            SynchronizeConnectionMediaActivity(paused);
            UpdateDisplayWakeLock(!paused && !_closing && State != PlayerState.Idle);
            if (IsAudiobook)
                _audiobookPausedAt = paused ? DateTimeOffset.UtcNow : null;
            var mediaPosition = ProgressSample(_playbackManager, PlaybackRecoveryPosition).Position;
            UpdatePlaybackManagerPosition(mediaPosition, paused);
            if (!_closing && !_switchingContent && State != PlayerState.Idle)
                _ = ReportSeekProgressAsync(mediaPosition, paused);
            SyncCompanion();
            InvokeSubscribersSafely(PauseChanged, paused, nameof(PauseChanged));
        };
        _mpv.PauseChanged += _mpvPauseHandler;

        _mpvBufferingHandler = (buffering) =>
        {
            if (_live is { } live) { live.OnBuffering(buffering); return; }
            if (ReferenceEquals(player, _mpv)) ObserveBufferingQualityCore(buffering);
            SynchronizeConnectionMediaActivity(buffering: buffering);
            LogToFile("state_trace.txt", $"BufferingForCache changed: {buffering} pos={_mpv?.Position:F1} paused={_mpv?.IsPaused}");
            _mpv?.SendScriptMessage("osc-set-buffering", buffering ? "true" : "false");
            InvokeSubscribersSafely(BufferingChanged, buffering, nameof(BufferingChanged));
        };
        _mpv.BufferingChanged += _mpvBufferingHandler;

        _mpvFileLoadedHandler = () =>
        {
            if (_live is { } live) { live.OnFileLoaded(); return; }
            var output = _nativeOutputOwner;
            (double MediaPosition, double Position, bool Fast, bool Resume)? copySeek = null;
            Action<double?>? landing = null;
            if (output != null)
            {
                if (!OwnsNativeOutput(output) || _mpv?.IsCurrentInput(output.Url) != true) return;
                lock (output)
                {
                    output.InitializingCopy = output.Plan?.HasPlannedCopyWindow == true;
                    output.FileLoaded = true;
                    copySeek = output.PendingCopySeek;
                    landing = output.CompanionLanding;
                    output.PendingCopySeek = null;
                }
            }
            StopRetiredDirectStreamProxies();
            var loadBusyRevision = Volatile.Read(ref _mpvLoadBusyRevision);
            var wasPrematureEofRecovery = _prematureEofRecoveryActive;
            var restorePaused = IsWatchTogetherPlayback ? _roomPlaybackPaused : _restorePausedAfterLoad == true;
            // Apply the latest direct choice before unpausing or publishing it.
            // Packaged streams already carry the server's choice.
            try
            {
                if (_mpv is { } mpv && _playbackManager?.CurrentSession is { } session &&
                    _activeTransportPlan is { } plan)
                {
                    var audioIds = mpv.GetAudioTrackIds();
                    var sourceIndex = plan.TransportKind == PlaybackTransportKind.DirectProgressive
                        ? _playbackManager.AudioSelectionForLoad : session.AudioTrackIndex;
                    var direct = NativeAudioSelection.Apply(plan.TransportKind, sourceIndex,
                        audioIds, mpv.SetAudioTrack, () => (int)mpv.GetPropertyDouble("aid"), ActiveVersion);
                    if (output != null) output.DirectAudio = direct;
                    LogToFile("state_trace.txt", $"Audio selection verified: sourceIndex={sourceIndex} " +
                        $"mpvAid={mpv.GetPropertyDouble("aid")} transport={plan.TransportKind} audioTracks={audioIds.Count}");
                }
            }
            catch (Exception ex)
            {
                if (output != null) lock (output) output.InitializingCopy = false;
                ReportNativePlanFailure(PlaybackRouteFailure.MediaLoad, output);
                EnterPlaybackTerminalState(ex, CurrentMediaPosition, "audio-selection-failed", restorePaused);
                return;
            }
            ClearPlaybackTerminalState();
            var wasAudiobookPaused = IsAudiobook && IsAudiobookPaused;
            CancelPendingFileLoadTimeout();
            Interlocked.Exchange(ref _consecutiveFileLoadTimeouts, 0);
            var returnPreview = _postRollActive && !_postRollVideoEnded;
            _playingNextShown = false;
            _postRollActive = false;
            _postRollVideoEnded = false;
            ReconcilePlaybackSurfaceStateAfterLoad(returnPreview);
            _prematureEofRecoveryActive = false;
            if (!wasPrematureEofRecovery)
            {
                _prematureEofStreak = 0;
                _prematureEofLastAttemptMs = 0;
                _prematureEofRecoveryPosition = 0;
            }
            LogToFile("state_trace.txt", wasPrematureEofRecovery
                ? "FileLoaded fired (premature EOF recovery)"
                : "FileLoaded fired");

            // Seek to resume position FIRST — before subtitles block the thread
            if (landing != null && output != null)
            {
                if (copySeek.HasValue) RetireEpisodeEnd();
                var to = copySeek?.Position ?? (_resumePosition > 0 ? _resumePosition : (double?)null);
                TrackCompanionSeek(player, output, landing, to, copySeek?.Fast == true);
                _resumePosition = 0;
            }
            else if (copySeek is { } target)
            {
                RetireEpisodeEnd();
                if (target.Fast) _mpv?.SeekFast(target.Position);
                else _mpv?.Seek(target.Position);
                _resumePosition = 0;
            }
            else if (_resumePosition > 0)
            {
                LogToFile("state_trace.txt", $"Seeking to resume position: {_resumePosition:F1}");
                _mpv?.Seek(_resumePosition);
                _resumePosition = 0;
            }
            else
            {
                LogToFile("state_trace.txt", "No resume position (starting from beginning)");
            }

            lock (_playbackBusyLock)
            {
                if (_playbackManager?.CurrentSessionEnded == true || output != null && !OwnsNativeOutput(output)) return;
                restorePaused = _idleRemuxResume.Complete() ?? restorePaused;
                // PlayCore captured this load's reservation, not a later viewer
                // request. Only the automatic part's first load inherits expiry.
                if (_roomPreparationOwner.Reservation is PlayIntent { AudiobookSleepRevision: long sleep } part)
                {
                    part.AudiobookSleepRevision = null;
                    if (sleep != _audiobookSleepRevision && _audiobookSleepResumeRevision != _audiobookSleepRevision)
                        restorePaused = true;
                }
                // A replacement loaded paused need not emit a pause change.
                _pausedBeforeEof = restorePaused;
                if (restorePaused)
                    _mpv?.Pause();
                else
                    _mpv?.Play();
            }

            // Also seed ordinary seek/quality reloads which intentionally
            // finish paused, even when mpv emits no pause transition.
            _idleRemuxResume.ObservePause(restorePaused, false, DateTimeOffset.UtcNow);

            IsPaused = restorePaused;
            UpdateDisplayWakeLock(!restorePaused && !_closing && State != PlayerState.Idle);
            var mediaPosition = copySeek?.MediaPosition ?? CurrentMediaPosition;
            var mediaDuration = CurrentMediaDuration;
            Position = mediaPosition;
            Duration = mediaDuration;
            UpdatePlaybackManagerPosition(mediaPosition, restorePaused);
            if (copySeek.HasValue) _ = ReportSeekProgressAsync(mediaPosition, restorePaused);
            InvokeSubscribersSafely(PositionChanged, mediaPosition, nameof(PositionChanged));
            InvokeSubscribersSafely(DurationChanged, mediaDuration, nameof(DurationChanged));

            // A seek queued while this callback was restoring the old position wins.
            // Keep the handoff open through position callbacks, even after the watchdog retires.
            if (output?.InitializingCopy == true)
            {
                lock (_playbackBusyLock)
                lock (output)
                {
                    if (!OwnsNativeOutput(output) || !player.IsCurrentInput(output.Url)) return;
                    if (output.PendingCopySeek is { } latest)
                    {
                        output.PendingCopySeek = null;
                        RetireEpisodeEnd();
                        SeekLoadedTransport(player, latest.MediaPosition, latest.Position, latest.Fast, latest.Resume, output.CompanionLanding);
                    }
                    output.InitializingCopy = false;
                }
            }

            // Publish readiness only after pause and position settle: the UI
            // room timer must not release play ahead of this load callback.
            CompleteMpvLoadBusy(loadBusyRevision);
            // A queued Play can still look frozen until the native pause event.
            if (restorePaused != wasAudiobookPaused) NotifyAudiobookPauseChange(wasAudiobookPaused);
            SynchronizeConnectionMediaActivity(restorePaused);
            RestoreVideoPlaybackRate();
            StartPlaybackStallWatchdog();
            InvokeSubscribersSafely(ContentLoaded, nameof(ContentLoaded));

            // Repeated FILE_LOADED events are expected after quality, audio,
            // subtitle burn-in, and recovery reloads. Only the newest load may
            // publish track/marker state or apply the initial subtitle choice.
            StartLoadedMediaInitialization();

            // Auto-compute next-episode hint if no caller already set one.
            // This fires for every playback session — including ones launched
            // directly from a card (LandscapeCard, PosterCard) that bypass
            // ItemDetailPage.SetNextEpisodeHintIfApplicable.
            _ = AutoDetectNextEpisodeAsync(_playbackCts?.Token ?? CancellationToken.None);

            // Connect WebSocket for real-time admin control
            try { ConnectWebSocket(); }
            catch (Exception ex) { LogToFile("state_trace.txt", $"WebSocket connect failed: {ex.Message}"); }
        };
        _mpv.FileLoaded += _mpvFileLoadedHandler;
        WireSubtitleDynamicRange(_mpv);

        _mpvPlaybackRestartedHandler = () =>
        {
            if (_live is { } live) { live.OnPictureShown(); return; }
            var restartedAt = Environment.TickCount64;
            var output = _nativeOutputOwner;
            // Native events order FILE_LOADED before PLAYBACK_RESTART. An old
            // restart cannot frame a submitted load that has not loaded yet.
            if (output == null || !output.FileLoaded || !ReferenceEquals(player, _mpv) ||
                output.FileGeneration != Volatile.Read(ref _playbackFileGeneration) || !player.IsCurrentInput(output.Url)) return;
            // A canceled play reservation can retire the request generation
            // without replacing this input. Only rearming EOF is file-scoped.
            if (output.EpisodeEndConsumed && !player.GetPropertyFlag("eof-reached"))
                output.EpisodeEndConsumed = false;
            if (!OwnsNativeOutput(output)) return;
            var loadingOwner = Volatile.Read(ref _mpvLoadingOverlayOwner);
            _transportHasFirstOutput = true;
            SetPlaybackOutage(false);
            if (!IsPaused && _restorePausedAfterLoad != true)
            {
                lock (_bufferingGate)
                    if (ReferenceEquals(output, _nativeOutputOwner))
                        _bufferingController?.SetRecoveryPlaying(restartedAt);
            }
            RetireLoadingCover();
            _framedSession = output.SessionCurrent;

            // MPV_EVENT_PLAYBACK_RESTART is the first-frame-ready boundary for
            // an initial load and fires again after seeks/cache recovery. Keep
            // the opaque startup surface visible through FILE_LOADED so the
            // user never sees an unlabelled black-frame gap.
            _mpv?.SendScriptMessage("osc-set-loading", "false");
            _mpv?.SendScriptMessage("osc-set-transport-reloading", "false");
            if (loadingOwner != null)
                App.MainWindowInstance?.HideLoadingOverlay(loadingOwner);
            LogToFile("state_trace.txt", "PlaybackRestarted fired (video output ready)");
            ReportFirstOutput();
            if (_tvProgram is { } tv) tv.Channel.OnProgramShown(tv.Attempt);
        };
        _mpv.PlaybackRestarted += _mpvPlaybackRestartedHandler;

        _mpvPlaybackEndedHandler = () =>
        {
            if (_live is { } live) { live.OnEnded(); return; }
            HandleMpvEndSignal("end-file");
        };
        _mpv.PlaybackEnded += _mpvPlaybackEndedHandler;

        _mpvEofReachedHandler = () =>
        {
            // A live stream's end is told by the end of its file.
            if (_live != null) return;
            HandleMpvEndSignal("eof-reached");
        };
        _mpv.EofReached += _mpvEofReachedHandler;

        _mpvPlaybackErrorHandler = HandleMpvPlaybackError;
        _mpv.PlaybackError += _mpvPlaybackErrorHandler;
        _mpvDirectStreamErrorHandler = message => HandleMpvFailure(message, directTransport: true);
        _mpv.DirectStreamError += _mpvDirectStreamErrorHandler;
        _mpv.OwnedInputFailed += ReportOwnedInputFailure;

        _mpv.ScriptMessageReceived += OnScriptMessage;
        _mpvErrorHandler = (msg) => LogToFile("mpv_error.txt", msg);
        _mpv.Error += _mpvErrorHandler;
    }

    private void ReconcilePlaybackSurfaceStateAfterLoad(bool returnPreview)
    {
        var dispatcher = App.MainWindowInstance?.DispatcherQueue;
        var playback = _playbackCts;
        void Reconcile()
        {
            if (_closing || State == PlayerState.Idle)
                return;

            // A second reload can replace the output before this UI turn. The
            // preview belongs to the playback, not to either native load.
            if (returnPreview && !_postRollActive && ReferenceEquals(playback, _playbackCts))
            {
                RestoreVideoAfterPostRoll();
                InvokeSubscribersSafely(PostRollReturnRequested, nameof(PostRollReturnRequested));
            }

            if (State is PlayerState.Expanded or PlayerState.Fullscreen or PlayerState.PictureInPicture)
                _mpv?.SendScriptMessage("osc-set-visibility", "true");

            var videoWindow = _videoWindow;
            if (videoWindow == null)
                return;
            var confirmedFullscreen = videoWindow.SynchronizeFullscreenState();
            PublishFullscreenVisualState(confirmedFullscreen);
            if (confirmedFullscreen == (State == PlayerState.Fullscreen))
                return;

            SetState(confirmedFullscreen ? PlayerState.Fullscreen : PlayerState.Expanded);
        }

        if (dispatcher?.HasThreadAccess == true)
            Reconcile();
        else if (dispatcher != null)
            dispatcher.TryEnqueue(Reconcile);
        else
            Reconcile();
    }

    private void HandleMpvPlaybackError(string message)
        => HandleMpvFailure(message, directTransport: false);

    private void HandleMpvFailure(string message, bool directTransport)
    {
        // A live channel hears of its own load's failure alone (ReportOwnedInputFailure).
        if (_live != null) return;
        LogToFile(
            "state_trace.txt",
            $"PlaybackError: {message} _switchingContent={_switchingContent} " +
            $"_prematureEofRecoveryActive={_prematureEofRecoveryActive}");

        if (_closing || State == PlayerState.Idle || _playbackTerminalState != null)
            return;

        // A switch can adopt its replacement while mpv still reads the retired input.
        // Let the switch load the new session rather than retrying the old input's failure.
        if (_switchingContent && _nativeOutputOwner?.Session is { } loaded &&
            _playbackManager?.CurrentSession is { } current && loaded.SessionId != current.SessionId)
            return;

        var mediaPosition = PlaybackRecoveryPosition;
        var mediaDuration = CurrentMediaDuration;
        var transportPosition = !_transportHasFirstOutput && _transportStartPosition is { } start ? start : mediaPosition;
        // A completed book reloads inside decoded audio, so a failure before
        // first output belongs to the load, not to the end of the book.
        if (!directTransport && !(_completedAudiobook != null && !_transportHasFirstOutput) && PlaybackTimeline.IsAtMediaEnd(transportPosition, mediaDuration))
            return;

        if (_switchingContent)
        {
            // Transfer the intent to recovery or terminal cleanup without
            // publishing the freeze while the failed load is retired.
            var failedLoadPaused = TransportReloadPauseIntent;
            CancelPendingFileLoadTimeout();
            _failedLoadPauseIntent = failedLoadPaused;
            var attempt = Interlocked.Increment(ref _consecutiveFileLoadTimeouts);
            LogToFile(
                "state_trace.txt",
                $"File load failed: attempt={attempt} mediaPos={mediaPosition:F1} message={message}");

            if (attempt == 1)
            {
                _qualitySwitchActive = false;
                _prematureEofRecoveryActive = true;
                _prematureEofRecoveryPosition = mediaPosition;
                IsLoading = true;
                ShowNotice(
                    "Reconnecting playback",
                    "The media stream was interrupted. Resuming from your current position…",
                    "warning");
                _ = RecoverInterruptedStreamAsync(mediaPosition, directTransport ? "direct-transport-error" : "file-load-error");
                return;
            }

            var detail = message.Contains("loading failed", StringComparison.OrdinalIgnoreCase)
                ? "The media stream could not be loaded after a retry. It may be unavailable or the server may be experiencing issues."
                : $"The media stream could not resume after a retry: {message}";
            ErrorMessage = detail;
            EnterPlaybackTerminalState(
                new InvalidOperationException(detail),
                mediaPosition,
                directTransport ? "direct-transport-error" : "file-load-error",
                CaptureUserPausedState());
            return;
        }

        if (_prematureEofRecoveryActive)
            return;

        // Mark recovery synchronously so a following END_FILE signal is
        // suppressed, then rebuild the transport at canonical media time.
        _prematureEofRecoveryActive = true;
        SetSwitchingContent(true);
        _ = RecoverInterruptedStreamAsync(mediaPosition, directTransport ? "direct-transport-error" : "playback-error");
    }

    // ── Content switching (version/audio) ────────────────────────────────

    public Task SwitchVersionAsync(FileVersion version) => SwitchVersionCoreAsync(version);

    private async Task SwitchVersionCoreAsync(FileVersion version, Func<bool>? acceptSelection = null)
    {
        if (_playbackTerminalState != null) return;
        if (acceptSelection != null && !acceptSelection()) return;
        if (IsWatchTogetherPlayback)
        {
            ShowWatchPartyNotice(AppStrings.Get("web.player.quality.watchPartyVersionLocked",
                fallback: "Watch Party keeps everyone on the same version. You can adjust your streaming quality below."));
            return;
        }
        if (_mpv == null || _playbackManager == null) return;
        var roomGeneration = Volatile.Read(ref _roomPlaybackGeneration);
        var authority = _activeAuthority;
        var context = authority.ApiClient.CaptureIdentityContext();
        var manager = _playbackManager;
        var mpv = _mpv;
        var content = ContentId;
        var playGeneration = Volatile.Read(ref _playRequestGeneration);
        var admitted = false;
        var fileGeneration = Volatile.Read(ref _playbackFileGeneration);
        using var switchCts = CancellationTokenSource.CreateLinkedTokenSource(
            _playbackCts?.Token ?? CancellationToken.None, _authorityLifetimeCts.Token);
        var ct = switchCts.Token;
        var previousSwitch = Interlocked.Exchange(ref _soloVersionSwitchCts, switchCts);
        try { previousSwitch?.Cancel(); } catch (ObjectDisposedException) { }
        try
        {
            bool CurrentSwitch() => !ct.IsCancellationRequested && !_closing && !manager.CurrentSessionEnded &&
                _playbackTerminalState == null && !IsWatchTogetherPlayback &&
                roomGeneration == Volatile.Read(ref _roomPlaybackGeneration) &&
                ReferenceEquals(authority, _activeAuthority) && authority.ApiClient.IsCurrentIdentityContext(context) &&
                ReferenceEquals(manager, _playbackManager) && ReferenceEquals(mpv, _mpv) && content == ContentId &&
                (admitted || playGeneration == Volatile.Read(ref _playRequestGeneration)) &&
                fileGeneration == Volatile.Read(ref _playbackFileGeneration);
            await using var drain = BeginPlaybackSwitchDrain(preemptSubtitleReplan: false);
            if (!await DrainBeforePlaybackSwitchAsync(ct, drain) ||
                !CurrentSwitch() || (acceptSelection != null && !acceptSelection()) ||
                IsWatchTogetherPlayback || (acceptSelection != null && !Versions.Contains(version))) return;
            var inheritedGrant = acceptSelection != null ? PendingSubtitleGrant(null) : null;
            var wasPaused = inheritedGrant?.PauseIntent ?? CaptureUserPausedState();
            bool PauseIntent() { lock (_playbackBusyLock) return inheritedGrant?.PauseIntent ?? wasPaused; }
            var currentPos = ProgressSample(manager, CurrentMediaPosition).Position;
            var previousSession = manager.CurrentSession;
            var multipartTimeline = manager.SupportsMultipartTimeline &&
                (manager.UsesMultipartTimeline || PlaybackPartSequence.IsMultipart(WatchDetail, version.FileId));
            var (replacementFile, replacementPosition) = multipartTimeline && WatchDetail is { } detail &&
                previousSession is { } previous
                ? PlaybackPartSequence.ResolveVersionSwitch(detail, previous.MediaFileId, version, currentPos)
                : (version, currentPos);
            var replacementAccepted = false;
            var survivingSession = manager.CurrentSession;
            var reconcileSubtitles = false;
            CloseNativeActionMenuForPlaybackSwitch();
            admitted = true;
            using var hold = HoldEpisodeClose();
            var busyOwner = BeginPlaybackBusy(loading: false, claimState: () =>
            {
                _qualitySwitchActive = false;
                _subtitleVersionSwitchActive = true;
                if (inheritedGrant != null) inheritedGrant.Revision = _playbackBusyRevision;
            }) with { FollowFile = true };
            CancelPendingLoadedMediaInitialization();
            // Don't call _mpv.Stop() — let current stream keep playing while we set up the new one

            try
            {
                manager.SourceVersionPinned = true;
                var session = await manager.StartOwnedReplacementSessionAsync(
                    replacementFile.FileId,
                    replacementPosition,
                    adopted =>
                    {
                        // This request owns this response even if a subsequent
                        // subtitle refinement is canceled before the await returns.
                        if (inheritedGrant != null)
                            lock (_playbackBusyLock) inheritedGrant.AdoptedSession = adopted;
                        busyOwner = busyOwner with { Session = adopted };
                        replacementAccepted = true;
                        if (CurrentSwitch() && OwnsPlaybackBusy(busyOwner))
                            _requestedMediaFileId = multipartTimeline ? adopted.MediaFileId : version.FileId;
                    },
                    forceStartPosition: true,
                    previousFinalPosition: currentPos,
                    ct: ct);
                if (!CurrentSwitch() || !ResumePlaybackBusy(busyOwner)) return;
                AnnouncePlaybackSession(session.SessionId);
                var effectiveVersion = multipartTimeline && WatchDetail is { } acceptedDetail
                    ? AdoptVideoSource(acceptedDetail, session)
                    : version;
                var streamUrl = manager.StreamUrl;
                if (string.IsNullOrWhiteSpace(streamUrl))
                    throw new InvalidOperationException("No stream URL for selected version.");

                var prepared = await PreparePlaybackTransportAsync(
                    session,
                    effectiveVersion,
                    streamUrl,
                    multipartTimeline ? session.Position : currentPos,
                    ct);

                ct.ThrowIfCancellationRequested();
                if (!CurrentSwitch() || !ResumePlaybackBusy(busyOwner) ||
                    !ReferenceEquals(manager.CurrentSession, session))
                    return;

                PlayMethod = session.PlayMethod;
                Resolution = effectiveVersion.Resolution;
                ApplyPreparedTransport(prepared);
                if (previousSession?.MediaFileId != session.MediaFileId && manager.WatchDetail is { } watch)
                {
                    lock (_subtitleTrackStateLock)
                    lock (manager.SubtitleInventorySyncRoot)
                    {
                        // FILE_LOADED can verify native routes unavailable at plan time.
                        if (manager.CaptureLocalSubtitleIntent() is { IsAutomatic: true, HasSelection: true } intent &&
                            intent.MediaFileId == session.MediaFileId && ReferenceEquals(manager.CurrentSession, session))
                        {
                            _pendingInitialSubtitleFileId = session.MediaFileId;
                            _pendingInitialServerSubtitleIndex = manager.SubtitleSelectionForLoad;
                            _pendingAutomaticSubtitleSelection = AutomaticSubtitleOptions(watch, ActiveVersion ?? effectiveVersion, session);
                        }
                    }
                }
                BeginOwnedMpvLoad(prepared, restorePaused: PauseIntent(),
                    acceptLoad: generation =>
                    {
                        fileGeneration = generation;
                        busyOwner = busyOwner with { FileGeneration = generation };
                    },
                    acceptBusy: owner => busyOwner = owner);
                if (!CurrentSwitch()) return;
                SendQualityInfoToOsc();
                SendMediaInfoToOsc();
                _mpv?.SendScriptMessage("osc-set-active-quality", SelectedQualityMenuId, PlaybackQualityPreferences.Normalize(SelectedQualityIntent));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                LogToFile("state_trace.txt", "Version switch canceled");
            }
            catch (Exception ex)
            {
                if (!CurrentSwitch()) return;
                if (ReferenceEquals(manager, _playbackManager))
                    busyOwner = busyOwner with { Session = manager.CurrentSession };
                var released = ReleasePlaybackBusy(busyOwner, () => _subtitleVersionSwitchActive = false,
                    rejectedSwitch: !replacementAccepted && survivingSession != null &&
                        ReferenceEquals(survivingSession, manager.CurrentSession) && !manager.SessionRetirementPending &&
                        !manager.CurrentSessionEnded && !_prematureEofRecoveryActive);
                if (released == null) return;
                wasPaused = released.PauseIntent ?? wasPaused;
                RunIfBusyReleaseCurrent(released, () =>
                {
                    if (!CurrentSwitch()) return;
                    LogToFile("player_quality_switch_error.txt", ex.ToString());
                    ErrorMessage = $"Failed to switch quality: {ex.Message}";
                    var active = manager.CurrentSession;
                    var adopted = replacementAccepted || !ReferenceEquals(active, survivingSession) ? active : null;
                    if (active == null || manager.SessionRetirementPending)
                    {
                        // Retirement is the point of no return: the old transport may
                        // no longer run, even when the replacement was never accepted.
                        EnterPlaybackTerminalState(ex, adopted?.Position ?? currentPos,
                            "version-switch-failed", PauseIntent(), active ?? previousSession);
                    }
                    else if (adopted != null && !_closing && ReferenceEquals(_playbackManager, manager))
                    {
                        _prematureEofRecoveryActive = true;
                        SetSwitchingContent(true);
                        IsLoading = true;
                        ShowNotice(
                            "Reconnecting playback",
                            "The version switch was interrupted. Restoring playback from your current position…",
                            "warning");
                        _ = RecoverInterruptedStreamAsync(adopted.Position, "version-switch-failed");
                    }
                    else
                    {
                        var (title, detail) = DescribePlaybackError(ex);
                        ShowNotice(title, detail, "error");
                        PublishNativeMenuScopes();
                        reconcileSubtitles = true;
                    }
                });

            }
            finally
            {
                if (!CurrentSwitch())
                {
                    // Cancellation can follow adoption inside the replacement's
                    // subtitle reconcile, or retirement during a slot-limit retry.
                    // The busy revision still protects any successor's flags.
                    if (ReferenceEquals(manager, _playbackManager))
                        busyOwner = busyOwner with { Session = manager.CurrentSession };
                    ReleasePlaybackBusy(busyOwner, () => _subtitleVersionSwitchActive = false);
                }
                if (reconcileSubtitles && CurrentSwitch())
                    await ReconcileDeferredSubtitleSelectionAsync(manager, survivingSession);
            }
        }
        finally { Interlocked.CompareExchange(ref _soloVersionSwitchCts, null, switchCts); }
    }

    public Task SwitchAudioTrackAsync(int trackIndex) => SwitchAudioTrackCoreAsync(trackIndex);

    private async Task SwitchAudioTrackCoreAsync(int trackIndex, Func<bool>? acceptSelection = null)
    {
        if (_playbackTerminalState != null) return;
        if (acceptSelection != null && !acceptSelection()) return;
        var authority = _activeAuthority;
        var manager = _playbackManager;
        if (_mpv == null || manager == null) return;
        // The menu hands off a selection, not permission to complete it after
        // a newer profile/file/load replaces the initiating playback.
        var selectionContext = authority.ApiClient.CaptureIdentityContext();
        var selectionVersion = ActiveVersion;
        var selectionTracks = selectionVersion?.AudioTracks?.ToArray();
        PlaybackStartResponse? acceptedSelectionSession = null;
        var selectionContent = ContentId;
        var selectionMpv = _mpv;
        var selectionVideo = _videoWindow;
        var selectionPlayGeneration = Volatile.Read(ref _playRequestGeneration);
        var admitted = false;
        var selectionFileGeneration = Volatile.Read(ref _playbackFileGeneration);
        bool CurrentSelection() => acceptSelection == null ||
            (authority.ApiClient.IsCurrentIdentityContext(selectionContext) && selectionContent == ContentId &&
            // The accepted plan may choose another effective version. Keep
            // validating the source inventory, not its old ActiveVersion link.
            (acceptedSelectionSession == null ? ReferenceEquals(selectionVersion, ActiveVersion) :
                ReferenceEquals(acceptedSelectionSession, manager.CurrentSession)) &&
            (selectionTracks == null || selectionVersion?.AudioTracks is { } tracks && tracks.SequenceEqual(selectionTracks)) &&
            ReferenceEquals(selectionMpv, _mpv) && ReferenceEquals(selectionVideo, _videoWindow) &&
            (admitted || selectionPlayGeneration == Volatile.Read(ref _playRequestGeneration)) &&
            selectionFileGeneration == Volatile.Read(ref _playbackFileGeneration));
        var audioPreference = CaptureAudioPreference(trackIndex);
        using var switchCts = CancellationTokenSource.CreateLinkedTokenSource(_playbackCts?.Token ?? CancellationToken.None, _authorityLifetimeCts.Token);
        var ct = switchCts.Token;
        bool CurrentSwitch() => !ct.IsCancellationRequested && !_closing && !manager.CurrentSessionEnded && _playbackTerminalState == null &&
            ReferenceEquals(authority, _activeAuthority) && authority.ApiClient.IsCurrentIdentityContext(selectionContext) &&
            ReferenceEquals(manager, _playbackManager) && ReferenceEquals(selectionMpv, _mpv) && selectionContent == ContentId &&
            (admitted || selectionPlayGeneration == Volatile.Read(ref _playRequestGeneration)) &&
            selectionFileGeneration == Volatile.Read(ref _playbackFileGeneration) && CurrentSelection();
        await using var drain = BeginPlaybackSwitchDrain(preemptSubtitleReplan: true);
        if (!await DrainBeforePlaybackSwitchAsync(ct, drain) ||
            !CurrentSwitch() || (acceptSelection != null && !acceptSelection())) return;
        var inheritedGrant = PendingSubtitleGrant(drain?.Preemption);
        var wasPaused = inheritedGrant?.PauseIntent ?? CaptureUserPausedState();
        bool PauseIntent() { lock (_playbackBusyLock) return inheritedGrant?.PauseIntent ?? wasPaused; }
        var currentPos = CurrentMediaPosition;
        if (manager.CurrentSession is { } survivingSession)
        {
            CloseNativeActionMenuForPlaybackSwitch();
            // The admitted switch belongs to the file until a new busy claim or load replaces it.
            admitted = true;
            using var hold = HoldEpisodeClose();
            var busyOwner = BeginPlaybackBusy(claimState: () =>
            {
                _qualitySwitchActive = false;
                if (inheritedGrant != null) inheritedGrant.Revision = _playbackBusyRevision;
            }) with { FollowFile = true };
            var reconcileSubtitles = false;
            var ownsAudioTransport = true;
            Interlocked.Increment(ref _audioSwitchOperations);
            try
            {
                var session = await manager.ReplanAudioAsync(trackIndex, currentPos, ct).ConfigureAwait(false);
                if (inheritedGrant != null)
                    lock (_playbackBusyLock) inheritedGrant.AdoptedSession = session;
                acceptedSelectionSession = session;
                busyOwner = busyOwner with { Session = session };
                if (!CurrentSwitch() || !ResumePlaybackBusy(busyOwner)) return;
                var version = Versions.FirstOrDefault(v => v.FileId == session.MediaFileId)
                    ?? throw new InvalidOperationException("No active version is available for the audio switch.");
                var streamUrl = manager.StreamUrl
                    ?? throw new InvalidOperationException("No stream URL was returned for the audio switch.");
                var prepared = await PreparePlaybackTransportAsync(
                    session,
                    version,
                    streamUrl,
                    currentPos,
                    ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!CurrentSwitch() || !ResumePlaybackBusy(busyOwner) ||
                    !ReferenceEquals(manager.CurrentSession, session))
                    return;
                PlayMethod = session.PlayMethod;
                ApplyPreparedTransport(prepared);
                // The callback adopts only this attempt, including an owned
                // load failure. Never borrow a later global generation.
                BeginOwnedMpvLoad(prepared, restorePaused: PauseIntent(),
                    acceptLoad: generation =>
                    {
                        selectionFileGeneration = generation;
                        busyOwner = busyOwner with { FileGeneration = generation };
                    },
                    acceptBusy: owner => busyOwner = owner);
                ownsAudioTransport = false;
                Interlocked.Decrement(ref _audioSwitchOperations);
                if (!CurrentSwitch()) return;
                await PersistAudioPreferenceAsync(audioPreference);
                if (!CurrentSwitch()) return;
                SendAudioTrackListToOsc();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                LogToFile("state_trace.txt", "Protocol-v3 audio switch canceled");
            }
            catch (Exception ex)
            {
                if (!CurrentSwitch()) return;
                ReleasePlaybackBusy(busyOwner, () =>
                {
                    if (!CurrentSwitch()) return;
                    LogToFile("player_audio_switch_error.txt", ex.ToString());
                    var (title, detail) = DescribePlaybackError(ex);
                    ErrorMessage = detail;
                    ShowNotice(title, detail, "error");
                    SendAudioTrackListToOsc();
                    reconcileSubtitles = true;
                }, rejectedSwitch: ReferenceEquals(survivingSession, manager.CurrentSession));
            }
            finally
            {
                if (!CurrentSwitch()) ReleasePlaybackBusy(busyOwner);
                if (ownsAudioTransport) Interlocked.Decrement(ref _audioSwitchOperations);
            }
            if (reconcileSubtitles && CurrentSwitch())
                await ReconcileDeferredSubtitleSelectionAsync(manager, survivingSession);
            return;
        }

        if (_activeTransportPlan?.TransportKind == PlaybackTransportKind.DirectProgressive)
        {
            // The server session ended, but mpv still owns the original file.
            var output = _nativeOutputOwner;
            if (output == null || LoadedDirectAudio is not { } previous) return;
            try
            {
                var selected = NativeAudioSelection.Apply(PlaybackTransportKind.DirectProgressive, trackIndex,
                    selectionMpv.GetAudioTrackIds(), selectionMpv.SetAudioTrack,
                    () => (int)selectionMpv.GetPropertyDouble("aid"), previous.Version);
                if (!CurrentSwitch() || !ReferenceEquals(output, _nativeOutputOwner)) return;
                if (selected == null) return;
                output.DirectAudio = selected;
            }
            catch (InvalidOperationException ex)
            {
                if (!CurrentSwitch()) return;
                LogToFile("player_audio_switch_error.txt", ex.ToString());
                SendAudioTrackListToOsc();
                ShowNotice("Audio unavailable", "Please try selecting the track again.", "error");
                return;
            }
            SendMediaInfoToOsc();
            SendAudioTrackListToOsc();
            await PersistAudioPreferenceAsync(audioPreference);
            return;
        }

        // Changing a server transport's audio needs the session, which ended.
        var ended = new InvalidOperationException("The playback session is no longer active.");
        LogToFile("player_audio_switch_error.txt", ended.ToString());
        var (endedTitle, endedDetail) = DescribePlaybackError(ended);
        ErrorMessage = endedDetail;
        ShowNotice(endedTitle, endedDetail, "error");
        SendAudioTrackListToOsc();
    }

    // ── Subtitles ────────────────────────────────────────────────────────

    // ── Subtitle sidecars ────────────────────────────────────────────────
    //
    // mpv fetches a sidecar URL once. The server extracts an embedded text
    // track as a bounded window only when position/duration are explicit;
    // without them the URL describes the complete track ("native players fetch
    // once and must retain cues beyond ten minutes and before a resumed
    // playback position"). Every sidecar therefore requests the whole track and
    // is loaded at most once per file, keyed by its server track index.

    private readonly object _subtitleTrackStateLock = new();
    private long _manualSubtitleChoiceVersion;
    private readonly object _subtitleAddGate = new();
    private readonly Dictionary<int, int> _loadedExternalSubtitleSids = [];
    // Native URL reads are ready but unselected until their picker commits.
    // Keep the applied mapping intact, including a timing-stale retained SID.
    private readonly Dictionary<int, (int Sid, long FileGeneration)> _prefetchedSubtitleSids = [];
    // A timing change may leave the applied SID visible until fresh cues are
    // ready, but that retained SID must never satisfy another selection.
    private readonly HashSet<int> _staleExternalSubtitleIndices = [];
    // Remote sidecars downloaded for this file, keyed by server track
    // index. The files are deleted with the subtitle-sync files.
    private readonly Dictionary<int, string> _prefetchedSubtitleFiles = [];
    // Choice guard while probing; null after a completed probe (including busy/timeout).
    private readonly Dictionary<SubtitleTrackInfo, Func<bool>?> _directionalSubtitleAttempts = [];
    private long _subtitleSidecarGeneration;

    private void LoadSubtitles()
    {
        CancelSubtitleSelectionRead();
        if (_playbackManager?.CurrentSession == null || _mpv == null) return;

        lock (_subtitleSyncGate)
        lock (_subtitleTrackStateLock)
        {
            _loadedExternalSubtitleSids.Clear();
            _prefetchedSubtitleSids.Clear();
            _directionalSubtitleAttempts.Clear();
            _staleExternalSubtitleIndices.Clear();
            // The session's attached fonts stay for its reloads; another session's folder is gone.
            if (_attachedSubtitleFonts != null) _attachedSubtitleFonts.Load++;
            _mpv.SetSubtitleFontsDirectory(_attachedSubtitleFonts is { Applied: true } fonts ? fonts.Folder.FolderPath : null);
            var preparedSubtitle = TakePreparedSubtitleReload();
            if (Volatile.Read(ref _loadedMediaInitCts) != null && _playbackManager?.CurrentSession is { } loadedSession)
            {
                // The replacement file has loaded. Before an asynchronous
                // sidecar succeeds its actual native captions are Off; burned
                // pixels already belong to the newly granted transport.
                _mpv.SetSubtitleTrack(0);
                _activeSubtitleServerIndex = loadedSession.IsSubtitleBurnedIn
                    ? loadedSession.SubtitleUrls.FirstOrDefault(t => t.TrackId == loadedSession.SelectedSubtitleTrackId)?.Index ?? -1 : -1;
            }
            if (preparedSubtitle != null)
            {
                // Protect the one-use, same-session carry while ensuring its
                // sync lifecycle, then re-register it for this loaded file.
                _subtitleSyncFiles.Remove(preparedSubtitle.Path);
                EnsureSubtitleSync();
                _subtitleSyncFiles.Add(preparedSubtitle.Path);
            }
            // Same-session reloads keep the subtitle-sync lifecycle alive, so
            // remove this file's downloads here instead of accumulating them.
            foreach (var path in _prefetchedSubtitleFiles.Values)
            {
                if (path == preparedSubtitle?.Path) continue;
                _subtitleSyncFiles.Remove(path);
                try { File.Delete(path); } catch { }
            }
            _prefetchedSubtitleFiles.Clear();
            if (preparedSubtitle != null) _prefetchedSubtitleFiles[preparedSubtitle.Index] = preparedSubtitle.Path;
            _subtitleSidecarGeneration++;
        }

        // Do not eagerly sub-add every server subtitle URL. mpv already sees
        // embedded text tracks on direct/remux playback, and adding all VTT
        // URLs upfront can fan out dozens of HTTP/ffmpeg subtitle fetches
        // during 4K startup. External/downloaded tracks are loaded on demand
        // when the user selects one, matching the WebUI's active-track model.
    }

    private static bool IsBurnedInSubtitle(PlaybackStartResponse? session, SubtitleTrackInfo track)
        => session?.IsSubtitleBurnedIn == true &&
           (!string.IsNullOrWhiteSpace(session.SelectedSubtitleTrackId)
               ? !string.IsNullOrWhiteSpace(track.TrackId) &&
                 string.Equals(session.SelectedSubtitleTrackId, track.TrackId, StringComparison.Ordinal)
               : session.SelectedSubtitleTrackIndex is int index && track.Index == index);

    private static bool IsUnsupportedBitmapSubtitle(SubtitleTrackInfo track)
    {
        if (string.Equals(track.Delivery, "burn_in_only", StringComparison.OrdinalIgnoreCase))
            return true;
        var codec = track.Codec?.ToLowerInvariant() ?? "";
        return codec is "dvdsub" or "dvd_subtitle" or "vobsub" or "dvbsub" or "dvb_subtitle";
    }

    private static bool IsTranslatableSubtitleSource(SubtitleTrackInfo track)
    {
        var codec = track.Codec?.Trim().ToLowerInvariant() ?? "";
        if (string.Equals(track.Source, "embedded", StringComparison.OrdinalIgnoreCase))
        {
            return codec is not (
                "pgs" or "hdmv_pgs_subtitle" or "sup" or
                "dvdsub" or "dvd_subtitle" or "vobsub" or
                "dvbsub" or "dvb_subtitle");
        }

        return codec is "srt" or "subrip" or "vtt" or "webvtt";
    }

    private bool CanUseNativeEmbeddedSubtitleTrack()
        => _activeTransportPlan?.TransportKind == PlaybackTransportKind.DirectProgressive;

    private enum SubtitleTransportResult { Failed, Superseded, ReloadScheduled }
    private sealed record SubtitleReplanAttempt(PlaybackStartResponse Session, int SelectionIndex);
    private volatile SubtitleReplanAttempt? _subtitleReplanAttempt;

    /// <summary>
    /// DVD/VOBSUB and DVB bitmap tracks have no usable sidecar representation.
    /// Restart the current session as HLS with server-side burn-in, preserving
    /// canonical position and pause state. PGS deliberately does not use this
    /// path because libmpv can render the server's .sup sidecar directly.
    /// </summary>
    /// <returns>Distinguishes a retired owner from failure and an accepted reload.</returns>
    private async Task<SubtitleTransportResult> SetBitmapSubtitleBurnInAsync(
        SubtitleTrackInfo? track,
        int? postLoadSubtitleIndex = null,
        PlaybackStartResponse? expectedSession = null,
        SubtitleTrackInfo? postLoadTrack = null,
        SubtitleOperationOwner? currentOwner = null)
    {
        var manager = _playbackManager;
        var mpv = _mpv;
        if (mpv == null || manager?.CurrentSession is not { } session) return SubtitleTransportResult.Superseded;
        if (expectedSession != null && !ReferenceEquals(expectedSession, session)) return SubtitleTransportResult.Superseded;
        var authority = _activeAuthority;
        var authorityToken = _authorityLifetimeCts.Token;
        var identity = authority.ApiClient.CaptureIdentityContext();
        var video = _videoWindow;
        var content = ContentId;
        var playGeneration = Volatile.Read(ref _playRequestGeneration);
        var fileGeneration = Volatile.Read(ref _playbackFileGeneration);
        var roomGeneration = Volatile.Read(ref _roomPlaybackGeneration);
        var loadingOwner = _playbackCts;
        var ct = loadingOwner?.Token ?? CancellationToken.None;
        using var replanCts = CancellationTokenSource.CreateLinkedTokenSource(ct, authorityToken);
        var replanToken = replanCts.Token;
        bool CurrentFile(bool matchFileGeneration = true) => !_closing && !replanToken.IsCancellationRequested &&
            !manager.CurrentSessionEnded &&
            ReferenceEquals(authority, _activeAuthority) && authority.ApiClient.IsCurrentIdentityContext(identity) &&
            ReferenceEquals(manager, _playbackManager) && ReferenceEquals(mpv, _mpv) && ReferenceEquals(video, _videoWindow) &&
            ReferenceEquals(loadingOwner, _playbackCts) &&
            content == ContentId &&
            (!matchFileGeneration || fileGeneration == Volatile.Read(ref _playbackFileGeneration)) &&
            roomGeneration == Volatile.Read(ref _roomPlaybackGeneration) && _playbackTerminalState == null;
        bool CurrentPlayback(bool matchFileGeneration = true) => CurrentFile(matchFileGeneration) &&
            playGeneration == Volatile.Read(ref _playRequestGeneration);
        bool CurrentOwner(bool matchFileGeneration = true) => CurrentPlayback(matchFileGeneration) &&
            currentOwner?.IsCurrent != false;
        if (!CurrentOwner()) return SubtitleTransportResult.Superseded;
        // Capture this pick before draining: a newer deferred choice can arrive
        // while the canceled seek is still releasing the restart gate.
        var selectionIntent = manager.CaptureLocalSubtitleIntent();
        var preferenceOwner = _pendingSubtitlePreferenceOwner;
        var choiceVersion = Volatile.Read(ref _legacySubtitleChoiceVersion);
        var manualChoice = Volatile.Read(ref _subtitleSelectionOperation);
        var entryBusyRevision = Volatile.Read(ref _playbackBusyRevision);
        try
        {
            await CancelAndDrainTransportRestartsAsync(replanToken);
            if (!CurrentOwner()) return SubtitleTransportResult.Superseded;
            await _transportRestartGate.WaitAsync(replanToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (replanToken.IsCancellationRequested) { return SubtitleTransportResult.Superseded; }
        int? requestedIndex = track?.Index ?? postLoadSubtitleIndex;
        var transportMutationAttempted = false;
        var transportPreparationAttempted = false;
        var subtitlePlanAdopted = false;
        var loadStarted = false;
        var recoveryScheduled = false;
        var reconcileDeferredSelection = false;
        var pausedForReplan = false;
        var position = 0d;
        object? overlayOwner = null;
        PlaybackBusyOwner? busyOwner = null;
        var replanSession = session;
        // BeginMpvLoad freezes the outgoing stream. A subtitle replan during
        // that load must retain its viewer intent, not the temporary freeze.
        var wasPaused = false;
        bool PauseIntent() => IsWatchTogetherPlayback ? _roomPlaybackPaused : _subtitleReplanPauseIntent ?? wasPaused;
        // Only a live operation or submitted load owns transient state. The
        // seek just drained above may have left flags, but has no successor.
        bool HasOtherTransportOwner() => Volatile.Read(ref _fileLoadTimeoutCts) != null ||
            _prematureEofRecoveryActive || _qualitySwitchActive || _subtitleVersionSwitchActive ||
            Volatile.Read(ref _audioSwitchOperations) > 0;
        bool OwnsReplanRevision() => Volatile.Read(ref _playbackBusyRevision) == (busyOwner?.Revision ?? entryBusyRevision);
        bool PriorOwnerSubmittedLoad() => busyOwner == null &&
            Volatile.Read(ref _mpvLoadParentBusyRevision) == entryBusyRevision &&
            Volatile.Read(ref _playbackBusyRevision) == Volatile.Read(ref _mpvLoadBusyRevision);
        bool OwnsSubtitleChoice() => ReferenceEquals(manualChoice, Volatile.Read(ref _subtitleSelectionOperation)) &&
            choiceVersion == Volatile.Read(ref _legacySubtitleChoiceVersion);
        bool MayFollowNewerChoice() => Volatile.Read(ref _subtitleSelectionOperation) is { Accepted: true } latest &&
            IsCurrentSubtitleChoice(latest) && ReferenceEquals(latest.PreferenceOwner, _pendingSubtitlePreferenceOwner);
        bool FollowNewerChoice()
        {
            if (!MayFollowNewerChoice())
            {
                reconcileDeferredSelection = true;
                return false;
            }
            // The intermediate grant may carry a new file's inventory. Only
            // the newly accepted choice can continue into another replan/load.
            manualChoice = Volatile.Read(ref _subtitleSelectionOperation);
            choiceVersion = Volatile.Read(ref _legacySubtitleChoiceVersion);
            currentOwner = null;
            if (busyOwner != null) busyOwner = BeginPlaybackBusy();
            return true;
        }
        // The manager calls these under its inventory lock. Taking the player
        // busy or subtitle lock here would invert the final-load lock order.
        // A submitted load retires this revision for both request and adoption.
        bool CanUseReplanSession(PlaybackStartResponse candidate) =>
            CurrentPlayback() && OwnsReplanRevision() &&
            ReferenceEquals(candidate, manager.CurrentSession) && (OwnsSubtitleChoice() || MayFollowNewerChoice()) &&
            (currentOwner?.CanUseSession(candidate) ?? (busyOwner == null || ReferenceEquals(candidate, replanSession)));
        bool TryAdoptReplanSession(PlaybackStartResponse previous, PlaybackStartResponse replacement)
        {
            if (!OwnsReplanRevision() || !CurrentPlayback() ||
                (!OwnsSubtitleChoice() && !MayFollowNewerChoice()) ||
                currentOwner?.TryAdoptSession(previous, replacement) == false) return false;
            replanSession = replacement;
            if (busyOwner != null) busyOwner = busyOwner with { Session = replacement };
            subtitlePlanAdopted = true;
            return true;
        }
        void RefuseTentativeSubtitleSelection(bool showNotice)
        {
            lock (_subtitleTrackStateLock)
            {
                if (ReferenceEquals(preferenceOwner, _pendingSubtitlePreferenceOwner) &&
                    manager.CaptureLocalSubtitleIntent() == selectionIntent && OwnsSubtitleChoice())
                {
                    var previousIntent = preferenceOwner?.PreviousIntent ?? CurrentInitialSubtitleOwner()?.PreviousIntent;
                    RestoreExecutedSubtitleSelection(reapply: false);
                    // No prior viewer selection is file-independent. The
                    // generic rollback only restores a matching file, so an
                    // interrupted first pick otherwise leaks into quality/audio.
                    if (previousIntent is { HasSelection: false })
                        manager.RestoreLocalSubtitleIntent(previousIntent);
                    else if (previousIntent == null)
                        manager.RestoreLocalSubtitleIntent(new(true, _executedSubtitleTrack,
                            session.MediaFileId, selectionIntent.IsAutomatic));
                    _pendingAutomaticSubtitleSelection = null;
                    if (showNotice) ShowSubtitleSelectionUnavailable();
                }
                else
                {
                    // A newer deferred pick still needs an executor, but must
                    // not be rolled back with the rejected request.
                    reconcileDeferredSelection = true;
                }
            }
        }
        SubtitleTransportResult RefuseOrRecoverSubtitleSelection(SubtitleTransportResult refusal)
        {
            // A prior retry may have adopted a plan without loading it, or
            // preparation may already have stopped the outgoing stream's proxies.
            // Only an unchanged, unprepared transport is safe to resume.
            // A concurrent quality/audio grant can replace CurrentSession while
            // this request is rejected before adoption. Its pending native load
            // owns recovery and pause; only our own accepted plan requires repair.
            var recoverTransport = transportPreparationAttempted || subtitlePlanAdopted;
            RefuseTentativeSubtitleSelection(showNotice: true);
            if (!recoverTransport) return refusal;
            recoveryScheduled = true;
            _prematureEofRecoveryActive = true;
            SetSwitchingContent(true);
            IsLoading = true;
            ShowNotice(
                "Reconnecting playback",
                "The subtitle transport switch was interrupted. Restoring playback from your current position…",
                "warning");
            // A concurrent recovery may own the gate. Queue this viewer
            // change with its lifetime and pause intent instead of dropping it.
            _ = RunStreamRecoveryAsync(CurrentMediaPosition, "subtitle-switch-failed", manager, PauseIntent(), ct);
            // Recovery now owns the transport; callers must not restore
            // the outgoing stream's position or pause state.
            return SubtitleTransportResult.ReloadScheduled;
        }
        try
        {
            // A newer manual pick owns the choice before its prefetch accepts
            // an index or manager intent. Do not start an older queued replan.
            if (!CurrentOwner() || !OwnsReplanRevision() || manager.CurrentSession != session)
                return SubtitleTransportResult.Superseded;
            if (!ReferenceEquals(manualChoice, Volatile.Read(ref _subtitleSelectionOperation)))
            {
                // Draining a seek can leave loading flags without a successor
                // FILE_LOADED. Give a newer accepted deferred pick its executor,
                // but never roll back or publish over a still-reading preflight.
                bool hasDeferredChoice;
                lock (_subtitleTrackStateLock)
                    hasDeferredChoice = Volatile.Read(ref _subtitleSelectionOperation) is { Accepted: true } latest &&
                        IsCurrentSubtitleChoice(latest) &&
                        _pendingSubtitlePreferenceOwner is { NeedsDeferredExecution: true } deferred &&
                        ReferenceEquals(latest.PreferenceOwner, deferred) && !ReferenceEquals(deferred, preferenceOwner);
                if (hasDeferredChoice)
                {
                    lock (_playbackBusyLock)
                    {
                        if (!CurrentOwner() || !OwnsReplanRevision()) return SubtitleTransportResult.Superseded;
                        if (!HasOtherTransportOwner() && (_switchingContent || IsLoading))
                            busyOwner = BeginPlaybackBusy();
                        reconcileDeferredSelection = true;
                    }
                }
                return SubtitleTransportResult.Superseded;
            }
            var version = Versions.FirstOrDefault(v => v.FileId == session.MediaFileId)
                ?? Versions.FirstOrDefault(v => v.FileId == (_requestedMediaFileId ?? 0))
                ?? throw new InvalidOperationException("The subtitle source version is unavailable.");
            lock (_playbackBusyLock)
            lock (_subtitleTrackStateLock)
            {
                if (!CurrentOwner() || !OwnsReplanRevision() || manager.CurrentSession != session)
                    return SubtitleTransportResult.Superseded;
                // A newer text draft retires this worker before it has readable
                // bytes, so the active index alone cannot attest ownership.
                if (!ReferenceEquals(manualChoice, Volatile.Read(ref _subtitleSelectionOperation)))
                    return SubtitleTransportResult.Superseded;
                if (choiceVersion != Volatile.Read(ref _legacySubtitleChoiceVersion) ||
                    _activeSubtitleServerIndex != (requestedIndex ?? -1) ||
                    track != null && !session.SubtitleUrls.Contains(track))
                    return RefuseOrRecoverSubtitleSelection(SubtitleTransportResult.Superseded);
                var requestedTrack = track ?? postLoadTrack ?? (requestedIndex.HasValue
                    ? session.SubtitleUrls.FirstOrDefault(candidate => candidate.Index == requestedIndex) : null);
                // Admit the initial file-local choice exactly once. Subsequent
                // grants can change files and must reuse this retained identity.
                if (requestedIndex.HasValue && requestedTrack == null ||
                    !manager.TryRecordLocalSubtitleSelection(session, requestedTrack, manager.IsSubtitleSelectionAutomatic))
                    return SubtitleTransportResult.Superseded;
                position = CurrentMediaPosition;
                wasPaused = (_switchingContent || IsLoading) && _restorePausedAfterLoad is bool pendingPause
                    ? pendingPause : CaptureUserPausedState();
                transportMutationAttempted = true;
                _subtitleReplanPauseIntent = PauseIntent();
                // A previous load keeps its own busy flags and freeze until
                // this replan actually has an accepted replacement to submit.
                if (!HasOtherTransportOwner())
                {
                    busyOwner = BeginPlaybackBusy();
                    pausedForReplan = true;
                    mpv.Pause();
                    if (!_sessionHasFramed && loadingOwner != null && App.MainWindowInstance is { } window)
                        window.ShowLoadingOverlay(overlayOwner = new object());
                }
            }

            while (true)
            {
                lock (_playbackBusyLock)
                lock (_subtitleTrackStateLock)
                {
                    if (!CurrentOwner() || !OwnsReplanRevision()) return SubtitleTransportResult.Superseded;
                    if (!OwnsSubtitleChoice() && !FollowNewerChoice()) return SubtitleTransportResult.Superseded;
                    selectionIntent = manager.CaptureLocalSubtitleIntent();
                    preferenceOwner = _pendingSubtitlePreferenceOwner;
                }
                // An unmatched newer choice must refuse/recover, not reload
                // the previously granted (but still unloaded) burn-in plan.
                var replanned = await manager.ReplanCurrentSubtitleForOwnerAsync(position, CanUseReplanSession,
                    TryAdoptReplanSession, replanToken).ConfigureAwait(false);
                replanToken.ThrowIfCancellationRequested();
                Task<PreparedPlaybackTransport> preparation;
                lock (_playbackBusyLock)
                lock (_subtitleTrackStateLock)
                {
                    if (!CurrentOwner() || !OwnsReplanRevision() || manager.CurrentSession != replanSession)
                        return SubtitleTransportResult.Superseded;
                    if (!OwnsSubtitleChoice())
                    {
                        if (FollowNewerChoice()) continue;
                        return SubtitleTransportResult.Superseded;
                    }
                    if (replanned == null)
                    {
                        if (manager.CaptureLocalSubtitleIntent() != selectionIntent) continue;
                        return RefuseOrRecoverSubtitleSelection(SubtitleTransportResult.Superseded);
                    }
                    // Bound retries against the accepted inventory, not the
                    // outgoing file's combined index.
                    _subtitleReplanAttempt = new(replanned, manager.SubtitleSelectionForLoad);
                    if (manager.CaptureLocalSubtitleIntent() != selectionIntent) continue;
                    if (busyOwner != null && !ResumePlaybackBusy(busyOwner)) return SubtitleTransportResult.Superseded;
                    var replannedVersion = Versions.FirstOrDefault(v => v.FileId == replanned.MediaFileId) ?? version;
                    var streamUrl = manager.StreamUrl
                        ?? throw new InvalidOperationException("No stream URL was returned for the subtitle switch.");
                    transportPreparationAttempted = true;
                    preparation = PreparePlaybackTransportAsync(replanned, replannedVersion, streamUrl, position, replanToken);
                }
                var prepared = await preparation.ConfigureAwait(false);
                replanToken.ThrowIfCancellationRequested();
                lock (_playbackBusyLock)
                lock (_subtitleTrackStateLock)
                {
                    if (!CurrentOwner() || !OwnsReplanRevision() || manager.CurrentSession != replanned)
                        return SubtitleTransportResult.Superseded;
                    var newerChoice = !OwnsSubtitleChoice();
                    if (newerChoice && !FollowNewerChoice()) return SubtitleTransportResult.Superseded;
                    if (newerChoice || manager.CaptureLocalSubtitleIntent() != selectionIntent)
                    {
                        StopDirectStreamProxy(); StopHlsProxy();
                        continue;
                    }
                    busyOwner ??= BeginPlaybackBusy();
                    if (!ResumePlaybackBusy(busyOwner)) return SubtitleTransportResult.Superseded;
                    var resolvedIndex = manager.SubtitleSelectionForLoad;
                    var resolvedTracks = replanned.SubtitleUrls.Where(t => !t.Unplayable && t.Index == resolvedIndex).Take(2).ToArray();
                    var pendingOwner = _pendingSubtitlePreferenceOwner;
                    // Transfer only a still-live save claim for this exact
                    // retained choice. Exhausted reads never gain one again.
                    if (pendingOwner != null && !pendingOwner.Token.IsCancellationRequested &&
                        ReferenceEquals(pendingOwner.Authority, authority) && ReferenceEquals(pendingOwner.Manager, manager) &&
                        authority.ApiClient.IsCurrentContext(pendingOwner.Context) &&
                        pendingOwner.MediaFileId == selectionIntent.MediaFileId &&
                        _pendingSubtitlePreferenceIndex == (selectionIntent.Track?.Index ?? -1) &&
                        (selectionIntent.Track == null ? resolvedIndex < 0 : resolvedTracks.Length == 1))
                    {
                        _pendingSubtitlePreferenceOwner = pendingOwner with { MediaFileId = replanned.MediaFileId };
                        preferenceOwner = _pendingSubtitlePreferenceOwner;
                        _pendingSubtitlePreferenceIndex = resolvedIndex;
                    }
                    _activeSubtitleServerIndex = resolvedIndex;
                    _pendingInitialServerSubtitleIndex = resolvedIndex;
                    _pendingInitialSubtitleFileId = replanned.MediaFileId;
                    ApplyPreparedTransport(prepared);
                    PlayMethod = replanned.PlayMethod;
                    PrepareSubtitleFileForReload(session, replanned, resolvedIndex);
                    BeginOwnedMpvLoad(prepared, restorePaused: PauseIntent(),
                        acceptLoad: generation =>
                        {
                            fileGeneration = generation;
                            busyOwner = busyOwner! with { FileGeneration = generation };
                        },
                        acceptBusy: owner => busyOwner = owner);
                    loadStarted = true;
                    if (!CurrentOwner() || !OwnsReplanRevision() || !OwnsSubtitleChoice())
                        return SubtitleTransportResult.Superseded;
                    var finalTrack = replanned.SubtitleUrls.FirstOrDefault(candidate => candidate.Index == resolvedIndex);
                    if (replanned.IsSubtitleBurnedIn && finalTrack != null &&
                        (!string.IsNullOrWhiteSpace(replanned.SelectedSubtitleTrackId)
                            ? finalTrack.TrackId == replanned.SelectedSubtitleTrackId
                            : finalTrack.Index == replanned.SelectedSubtitleTrackIndex))
                        mpv.ShowOsdText($"{finalTrack.Label} · burned in", 2500);
                    else if (!replanned.IsSubtitleBurnedIn && (finalTrack == null || !IsUnsupportedBitmapSubtitle(finalTrack)))
                        mpv.ShowOsdText("Bitmap subtitles off", 2500);
                    SendQualityInfoToOsc();
                    return SubtitleTransportResult.ReloadScheduled;
                }
            }
        }
        catch (Exception ex)
        {
            lock (_playbackBusyLock)
            lock (_subtitleTrackStateLock)
            {
                if (!CurrentOwner() || !OwnsReplanRevision() || !OwnsSubtitleChoice())
                {
                    if (CurrentOwner() && OwnsReplanRevision())
                        reconcileDeferredSelection = true;
                    return SubtitleTransportResult.Superseded;
                }
                if (loadStarted) return SubtitleTransportResult.ReloadScheduled;
                LogToFile("player_subtitle_error.txt", ex.ToString());
                if (transportMutationAttempted)
                    return RefuseOrRecoverSubtitleSelection(SubtitleTransportResult.Failed);
                ShowNotice("Subtitle switch failed", ex.Message, "error");
                RefusePendingSubtitleSelectionWithoutLoad();
            }
        }
        finally
        {
            long? interruptedRevision = null;
            SubtitlePreemption? queuedSwitch = null;
            var handOff = false;
            var restoreEpisodeEnd = false;
            var reconcileNewerChoice = false;
            NativeOutputOwner? reconciling = null;
            try
            {
                lock (_playbackBusyLock)
                {
                    var retireTentativeChoice = false;
                    var priorLoadPending = PriorOwnerSubmittedLoad() && Volatile.Read(ref _fileLoadTimeoutCts) != null;
                    var sameRequest = playGeneration == Volatile.Read(ref _playRequestGeneration);
                    var ownsReplan = OwnsReplanRevision();
                    var preempted = !ownsReplan && _subtitlePreemption?.Revision == _playbackBusyRevision;
                    var ownsPause = ownsReplan || preempted;
                    if (!loadStarted && !recoveryScheduled)
                    {
                        // A play waiting on this gate can retire the choice without replacing
                        // the file. Once we published a grant, the old input is unsafe to thaw.
                        if ((!sameRequest || preempted) && (subtitlePlanAdopted || transportPreparationAttempted) &&
                            ownsPause && CurrentFile() &&
                            ReferenceEquals(manager.CurrentSession, replanSession))
                        {
                            wasPaused = PauseIntent();
                            interruptedRevision = _playbackBusyRevision;
                            if (preempted)
                            {
                                queuedSwitch = _subtitlePreemption!;
                                queuedSwitch.PauseIntent = wasPaused;
                                handOff = sameRequest;
                            }
                        }
                        else
                        {
                            // Cleanup belongs to the surviving input, not permission to publish this choice.
                            if (busyOwner != null) busyOwner = busyOwner with { FollowFile = true };
                            retireTentativeChoice = transportMutationAttempted && !OwnsReplanRevision() &&
                                CurrentOwner(matchFileGeneration: false) &&
                                (fileGeneration == Volatile.Read(ref _playbackFileGeneration) || priorLoadPending) &&
                                manager.CurrentSession?.MediaFileId == session.MediaFileId;
                            // A drain may already own busy, but cannot inherit a retired
                            // bitmap pick. Roll back only this exact choice and session.
                            if (transportMutationAttempted && playGeneration != Volatile.Read(ref _playRequestGeneration) &&
                                CurrentFile() && ReferenceEquals(manager.CurrentSession, session) && OwnsSubtitleChoice())
                                retireTentativeChoice = true;
                            // Releasing busy can itself dispatch a pending Off. Reserve the
                            // file's close before release, without keeping the transport busy.
                            if (busyOwner != null && OwnsReplanRevision() && CurrentFile() &&
                                ReferenceEquals(manager.CurrentSession, session) && _nativeOutputOwner is { } output)
                            {
                                // A canceled reservation retires the bitmap request, not a
                                // newer accepted preference on the unchanged input.
                                lock (_subtitleTrackStateLock)
                                    reconcileNewerChoice = !OwnsSubtitleChoice() &&
                                        _pendingSubtitlePreferenceOwner is { NeedsDeferredExecution: true } deferred &&
                                        !ReferenceEquals(deferred, preferenceOwner) &&
                                        _subtitleSelectionOperation is { Accepted: true } latest && !latest.Token.IsCancellationRequested &&
                                        ReferenceEquals(latest.PreferenceOwner, deferred);
                                if (reconcileNewerChoice || (reconcileDeferredSelection && CurrentOwner()))
                                {
                                    reconciling = output;
                                    ++output.SubtitleReconciliations;
                                }
                            }
                            if (busyOwner != null && ReleasePlaybackBusy(busyOwner with { MatchSession = false }) != null)
                            {
                                // Even a drain-only claim can inherit EOF from the canceled seek.
                                restoreEpisodeEnd = true;
                                if (pausedForReplan) _restorePausedAfterLoad = null;
                            }
                            // A queued switch can take the busy flags before it
                            // enters the restart gate. This worker still owns its
                            // native pause until a different file/load replaces it.
                            if (pausedForReplan && !manager.CurrentSessionEnded && !ct.IsCancellationRequested && !_closing && _playbackTerminalState == null &&
                                ReferenceEquals(authority, _activeAuthority) && ReferenceEquals(manager, _playbackManager) &&
                                ReferenceEquals(mpv, _mpv) && ReferenceEquals(video, _videoWindow) &&
                                ReferenceEquals(loadingOwner, _playbackCts) && content == ContentId &&
                                fileGeneration == Volatile.Read(ref _playbackFileGeneration) &&
                                roomGeneration == Volatile.Read(ref _roomPlaybackGeneration))
                                RestorePlaybackStateAfterSubtitleChange(PauseIntent(), position, allowSeek: false);
                        }
                    }
                    if (transportMutationAttempted) _subtitleReplanPauseIntent = null;
                    if (overlayOwner != null) App.MainWindowInstance?.HideLoadingOverlay(overlayOwner);
                    if (retireTentativeChoice) RefuseTentativeSubtitleSelection(showNotice: priorLoadPending);
                }
            }
            finally { _transportRestartGate.Release(); }
            if (interruptedRevision is long interrupted)
            {
                // A queued switch owns the freeze even if no replacement has
                // arrived yet. Let the subtitle caller finish in that case.
                var repair = RepairUnsubmittedGrantAsync(interrupted);
                if (!handOff) await repair.ConfigureAwait(false);
            }
            async Task RepairUnsubmittedGrantAsync(long interruptedAt)
            {
                if (queuedSwitch != null) await queuedSwitch.Finished.Task.ConfigureAwait(false);
                while (true)
                {
                    Task? replacement;
                    lock (_playbackBusyLock)
                    {
                        if (((queuedSwitch?.Revision ?? interruptedAt) != _playbackBusyRevision &&
                                queuedSwitch?.ReleasedRevision != _playbackBusyRevision) ||
                            ct.IsCancellationRequested || authorityToken.IsCancellationRequested || !CurrentFile() ||
                            manager.CurrentSession is not { } currentSession ||
                            (!ReferenceEquals(currentSession, replanSession) &&
                             !ReferenceEquals(currentSession, queuedSwitch?.AdoptedSession))) break;
                        replacement = PendingReplacement();
                        if (replacement == null)
                        {
                            wasPaused = queuedSwitch?.PauseIntent ?? wasPaused;
                            RefuseOrRecoverSubtitleSelection(SubtitleTransportResult.Superseded);
                            break;
                        }
                    }
                    await replacement.ConfigureAwait(false);
                }
            }
            try
            {
                // Retain EOF before awaiting: a canceled play can retire this request mid-save.
                if (restoreEpisodeEnd && CurrentFile() && ReferenceEquals(manager.CurrentSession, session))
                    RestoreRefusedEpisodeEnd();
                if (reconcileDeferredSelection && CurrentOwner())
                    await ReconcileDeferredSubtitleSelectionAsync(manager, session);
                else if (reconcileNewerChoice && CurrentFile() && ReferenceEquals(manager.CurrentSession, session))
                    await ReconcileDeferredSubtitleSelectionAsync(manager, session);
            }
            finally
            {
                if (reconciling != null) FinishSubtitleReconciliation(reconciling);
            }
        }
        return SubtitleTransportResult.Failed;
    }

    private void MarkSubtitleSelectionDeferred(SubtitlePreferenceOwner owner)
    {
        lock (_subtitleTrackStateLock)
        {
            if (ReferenceEquals(owner, _pendingSubtitlePreferenceOwner) && !owner.DeferredExecutionStarted)
                owner.NeedsDeferredExecution = true;
        }
    }

    private async Task ReconcileDeferredSubtitleSelectionAsync(PlaybackManager manager, PlaybackStartResponse? survivingSession)
    {
        SubtitlePreferenceOwner? owner;
        long busyRevision;
        SubtitleSelectionOperation? choice;
        SubtitleTrackInfo? requestedTrack;
        int requested;
        long initialization;
        var file = Volatile.Read(ref _playbackFileGeneration);
        using var hold = HoldEpisodeClose();
        lock (_subtitleTrackStateLock)
        {
            busyRevision = Volatile.Read(ref _playbackBusyRevision);
            owner = _pendingSubtitlePreferenceOwner;
            if (_closing || _switchingContent || IsLoading || !ReferenceEquals(manager, _playbackManager) ||
                survivingSession == null ||
                owner == null || !owner.NeedsDeferredExecution || owner.DeferredExecutionStarted ||
                owner.Token.IsCancellationRequested || !ReferenceEquals(owner.Authority, _activeAuthority) ||
                !ReferenceEquals(owner.Manager, manager) || owner.MediaFileId != survivingSession.MediaFileId ||
                _pendingSubtitlePreferenceIndex is not int pending) return;
            requested = pending;
            choice = _subtitleSelectionOperation;
            var client = owner.Authority.ApiClient;
            if (!client.IsCurrentContext(owner.Context))
            {
                // An access refresh can retire a read while a refused seek owns
                // the transport. Rebind only the accepted pick on the same profile.
                var renewed = client.CaptureContext();
                if (!client.IsCurrentIdentityContext(owner.Identity) || !client.IsCurrentContext(renewed) ||
                    choice is not { Accepted: true } || choice.Token.IsCancellationRequested ||
                    !ReferenceEquals(choice.PreferenceOwner, owner) || choice.Content != ContentId) return;
                owner = owner with { Context = renewed };
                _pendingSubtitlePreferenceOwner = owner;
                choice.Context = renewed;
                choice.PreferenceOwner = owner;
            }

            if (!ReferenceEquals(manager.CurrentSession, survivingSession))
            {
                // A plan was adopted but its transport never loaded. In particular,
                // a burn-in grant is not proof that the surviving video contains it.
                // Roll back the unexecuted choice rather than save a false success
                // or strand intent for an unrelated future reload.
                RestoreExecutedSubtitleSelection(reapply: false);
                ShowSubtitleSelectionUnavailable();
                return;
            }
            // No FILE_LOADED will consume this slot after a rejected/no-op replan.
            requestedTrack = survivingSession.SubtitleUrls.FirstOrDefault(track => track.Index == requested);
            initialization = Volatile.Read(ref _loadedMediaInitGeneration);
            owner.NeedsDeferredExecution = false;
            owner.DeferredExecutionStarted = true;
            _pendingInitialServerSubtitleIndex = null;
            _pendingAutomaticSubtitleSelection = null;
        }
        // Remember a busy observation even if the successor releases between
        // the prefetch retiring its bytes and this continuation running.
        var interrupted = false;
        bool ReadCurrent()
        {
            if (!ReferenceEquals(choice, _subtitleSelectionOperation) || choice?.Token.IsCancellationRequested == true ||
                file != Volatile.Read(ref _playbackFileGeneration)) return false;
            if (_switchingContent || IsLoading) interrupted = true;
            return !interrupted;
        }
        if (await SelectSubtitleByServerIndexCoreAsync(requested, persist: false, ReadCurrent)) return;
        lock (_playbackBusyLock)
        lock (_subtitleTrackStateLock)
        {
            if (_closing || _playbackTerminalState != null || file != Volatile.Read(ref _playbackFileGeneration) ||
                !ReferenceEquals(choice, _subtitleSelectionOperation) || choice?.Token.IsCancellationRequested == true ||
                !ReferenceEquals(manager, _playbackManager) || !ReferenceEquals(owner, _pendingSubtitlePreferenceOwner) ||
                _pendingSubtitlePreferenceIndex != (requestedTrack?.Index ?? requested) ||
                requestedTrack != null && !survivingSession.SubtitleUrls.Contains(requestedTrack) ||
                owner.Token.IsCancellationRequested || !ReferenceEquals(owner.Authority, _activeAuthority) ||
                !owner.Authority.ApiClient.IsCurrentIdentityContext(owner.Identity)) return;
            if (!owner.Authority.ApiClient.IsCurrentContext(owner.Context))
            {
                // A second invalidation during execution cannot leave a started
                // preference waiting for a load that will never arrive.
                RestoreExecutedSubtitleSelection(reapply: false);
                ShowSubtitleSelectionUnavailable();
                return;
            }
            // A refused version switch can cancel the read and finish before its
            // continuation observes busy. A retained row may also have moved.
            if (interrupted || _switchingContent || IsLoading || initialization != Volatile.Read(ref _loadedMediaInitGeneration) ||
                busyRevision != Volatile.Read(ref _playbackBusyRevision))
            {
                if (!ReferenceEquals(survivingSession, manager.CurrentSession) || choice is not { Accepted: true } ||
                    !ReferenceEquals(choice.PreferenceOwner, owner) || choice.Content != ContentId ||
                    owner.MediaFileId != survivingSession.MediaFileId) return;
                // A canceled Play can retire the request generation without
                // changing this file, session or accepted subtitle selection.
                // Re-arm before the successor can release busy and check this
                // slot. A submitting load still owns its own initialization.
                owner.DeferredExecutionStarted = false;
                owner.NeedsDeferredExecution = true;
                if (_switchingContent || IsLoading) return;
            }
            else
            {
                if (!ReferenceEquals(survivingSession, manager.CurrentSession)) return;
                RestoreExecutedSubtitleSelection(reapply: false);
                ShowSubtitleSelectionUnavailable();
                return;
            }
        }
        // Its refusal already ran while we owned the slot. Keep the close
        // hold until this executor or a newer claim has picked it up.
        await ReconcileDeferredSubtitleSelectionAsync(manager, survivingSession);
    }

    private async Task<bool> SelectSubtitleByServerIndexAsync(int serverTrackIndex, bool persist = true)
        => await SelectSubtitleByServerIndexCoreAsync(serverTrackIndex, persist, null);

    private async Task<bool> SelectSubtitleByServerIndexCoreAsync(int serverTrackIndex, bool persist, Func<bool>? readCurrent)
    {
        _pendingLegacySubtitleSelection = null;
        var mpv = _mpv;
        if (mpv == null || _closing) return false;
        if (persist && serverTrackIndex >= 0 && !IsSubtitleMenuCurrent())
        {
            ShowSubtitleSelectionUnavailable();
            return false;
        }
        var manager = _playbackManager;
        var manualChoice = Volatile.Read(ref _subtitleSelectionOperation);
        var ownerToken = _authorityLifetimeCts.Token;
        var session = manager?.CurrentSession;
        var track = session?.SubtitleUrls.FirstOrDefault(t => t.Index == serverTrackIndex);
        var initialOwner = CurrentInitialSubtitleOwner();
        var showUnavailable = persist || _pendingSubtitlePreferenceIndex == serverTrackIndex ||
            initialOwner != null && ReferenceEquals(initialOwner.Manager, manager) &&
            initialOwner.MediaFileId == session?.MediaFileId;
        var authority = _activeAuthority;
        var context = authority.ApiClient.CaptureContext();
        var sidecarGeneration = CurrentSubtitleSidecarGeneration();
        var loadedMediaGeneration = Volatile.Read(ref _loadedMediaInitGeneration);
        var choiceVersion = Volatile.Read(ref _legacySubtitleChoiceVersion);
        bool CurrentSelectionOwner()
        {
            lock (_subtitleTrackStateLock)
                return !_closing && (readCurrent?.Invoke() ?? (!_switchingContent && !IsLoading)) && !ownerToken.IsCancellationRequested &&
                    ReferenceEquals(mpv, _mpv) && ReferenceEquals(manager, _playbackManager) &&
                    ReferenceEquals(session, manager?.CurrentSession) &&
                    (track == null || !track.Unplayable && session?.SubtitleUrls.Contains(track) == true) &&
                    ReferenceEquals(authority, _activeAuthority) && authority.ApiClient.IsCurrentContext(context) &&
                    ReferenceEquals(manualChoice, Volatile.Read(ref _subtitleSelectionOperation)) &&
                    _activeSubtitleServerIndex == (track?.Index ?? serverTrackIndex) &&
                    Volatile.Read(ref _loadedMediaInitGeneration) == loadedMediaGeneration &&
                    (persist || choiceVersion == Volatile.Read(ref _legacySubtitleChoiceVersion));
        }
        bool CurrentSelection()
        {
            lock (_subtitleTrackStateLock)
                return CurrentSelectionOwner() && CurrentSubtitleSidecarGeneration() == sidecarGeneration;
        }
        if (!persist)
        {
            lock (_subtitleTrackStateLock)
            {
                // Even a newer pick of the same row owns a different preference.
                if (choiceVersion != Volatile.Read(ref _legacySubtitleChoiceVersion) || readCurrent?.Invoke() == false) return false;
                _activeSubtitleServerIndex = serverTrackIndex;
                if (CurrentSelection() && _pendingSubtitlePreferenceIndex == serverTrackIndex &&
                    _pendingSubtitlePreferenceOwner is { } pendingOwner)
                {
                    // FILE_LOADED (or the one rescue executor) now owns this
                    // read. A late picker cannot re-arm it while prefetch waits.
                    pendingOwner.NeedsDeferredExecution = false;
                    pendingOwner.DeferredExecutionStarted = true;
                }
            }
        }
        if (serverTrackIndex >= 0 && (track == null || track.Unplayable ||
            (!persist || !_switchingContent && !IsLoading) && !HasSubtitleSelectionRoute(track)))
        {
            if (!persist)
            {
                if (!CurrentSelection()) return false;
                if (!RestoreExecutedSubtitleSelection(reapply: true, failedTrack: track, currentSelection: CurrentSelection)) return false;
            }
            ShowSubtitleSelectionUnavailable(showUnavailable);
            return false;
        }
        if (persist)
        {
            // This is an enabled server choice, not an mpv SID.
            if (!await TrySetSubtitleTrackAndPersistAsync(serverTrackIndex < 0 ? 0 : 1, track?.Language, track))
                return false;
        }
        else
        {
            if (!CurrentSelection()) return false;
            var burnedTrack = session?.IsSubtitleBurnedIn == true ? session.SubtitleUrls.FirstOrDefault(t =>
                !string.IsNullOrWhiteSpace(session.SelectedSubtitleTrackId)
                    ? t.TrackId == session.SelectedSubtitleTrackId : t.Index == session.SelectedSubtitleTrackIndex) : null;
            // A playable reply may decline the requested burn-in change. The
            // resulting load must not automatically send that same request again.
            // A new viewer pick still goes through the persistent path and may retry.
            var attempt = _subtitleReplanAttempt;
            var alreadyReplanned = ReferenceEquals(attempt?.Session, session) &&
                attempt?.SelectionIndex == serverTrackIndex;
            if (session?.IsSubtitleBurnedIn == true && (track == null || track.Index != burnedTrack?.Index))
            {
                var result = alreadyReplanned ? SubtitleTransportResult.Failed :
                    await SetBitmapSubtitleBurnInAsync(null, postLoadSubtitleIndex: track?.Index,
                        expectedSession: session, postLoadTrack: track);
                if (result == SubtitleTransportResult.ReloadScheduled) return true;
                if (result == SubtitleTransportResult.Superseded || !CurrentSelection()) return false;
                if (!RestoreExecutedSubtitleSelection(reapply: false, currentSelection: CurrentSelection)) return false;
                ShowSubtitleSelectionUnavailable(showUnavailable);
                return false;
            }
            if (track != null)
            {
                var nativeFile = Volatile.Read(ref _fileLoadGeneration);
                var viewerChoice = Volatile.Read(ref _manualSubtitleChoiceVersion);
                var readOutcome = await PrefetchSubtitleSidecarForSelectionAsync(track, CurrentSelection);
                // A subtitle_ready replan during the font wait can remap the cached sidecar
                // or discard it when its route changes. Retry only on an applied inventory.
                var retries = SubtitleInventoryApplicationRetries;
                var initialFontSelection = readCurrent == null && SubtitleFontBundle.IsOffered(track);
                while (initialFontSelection && manager != null && session != null &&
                    readOutcome is SubtitlePrefetchOutcome.Ready or SubtitlePrefetchOutcome.Retired &&
                    !ReferenceEquals(session, manager.CurrentSession))
                {
                    if (!ReferenceEquals(manager.CurrentSession, _appliedSubtitleInventory) &&
                        AwaitsSubtitleInventoryApplication(manager, session))
                    {
                        // Publication precedes cache remapping. Never wait under the player or inventory locks.
                        try { await _subtitleReadyGuard.WaitAsync(ownerToken); }
                        catch (OperationCanceledException) when (ownerToken.IsCancellationRequested) { return false; }
                        _subtitleReadyGuard.Release();
                    }
                    lock (_subtitleTrackStateLock)
                    lock (manager.SubtitleInventorySyncRoot)
                    {
                        if (ReferenceEquals(manager, _playbackManager) && manager.CurrentSession is { } applied &&
                            ReferenceEquals(applied, _appliedSubtitleInventory) && !manager.CurrentSessionEnded &&
                            applied.SessionId == session.SessionId && applied.MediaFileId == session.MediaFileId &&
                            nativeFile == Volatile.Read(ref _fileLoadGeneration) && !applied.IsSubtitleBurnedIn &&
                            viewerChoice == Volatile.Read(ref _manualSubtitleChoiceVersion) &&
                            ResolveCurrentSubtitleChoice(track, session.MediaFileId) is { } rebound &&
                            HasSameSubtitleReloadIdentity(track.TrackId, track.SyncKey, track.Id, rebound) &&
                            rebound.Source == track.Source && rebound.Codec == track.Codec)
                        {
                            var carried = rebound.Url == track.Url && rebound.Delivery == track.Delivery &&
                                _prefetchedSubtitleFiles.ContainsKey(rebound.Index);
                            session = applied;
                            track = rebound;
                            if (!CurrentSelection()) break;
                            if (carried)
                            {
                                readOutcome = SubtitlePrefetchOutcome.Ready;
                                break;
                            }
                            if (retries-- == 0)
                            {
                                readOutcome = SubtitlePrefetchOutcome.Error;
                                break;
                            }
                        }
                        else break;
                    }
                    readOutcome = await PrefetchSubtitleSidecarForSelectionAsync(track, CurrentSelection);
                }
                if (!CurrentSelection())
                {
                    // Timing invalidation retires the bytes, not this choice's
                    // executor. If only that cache generation changed, reconcile
                    // the tentative row with actual captions and offer a retry.
                    // A newer choice/file/authority owns its own completion.
                    if (CurrentSelectionOwner() &&
                        RestoreExecutedSubtitleSelection(reapply: false, currentSelection: CurrentSelectionOwner))
                        ShowSubtitleReadFailure(SubtitlePrefetchOutcome.Error);
                    return false;
                }
                if (IsSubtitleReadFailure(readOutcome) || readOutcome == SubtitlePrefetchOutcome.Retired)
                {
                    if (!RestoreExecutedSubtitleSelection(reapply: false, currentSelection: CurrentSelection)) return false;
                    ShowSubtitleReadFailure(readOutcome == SubtitlePrefetchOutcome.Retired ? SubtitlePrefetchOutcome.Error : readOutcome);
                    return false;
                }
                if (IsUnsupportedBitmapSubtitle(track) && !IsBurnedInSubtitle(session, track))
                {
                    var result = alreadyReplanned ? SubtitleTransportResult.Failed :
                        await SetBitmapSubtitleBurnInAsync(track, expectedSession: session);
                    // An accepted reload owns its pending index, possibly reconciled
                    // to a newer pick. A retired worker must not overwrite it.
                    if (result == SubtitleTransportResult.ReloadScheduled) return true;
                    if (result == SubtitleTransportResult.Superseded || !CurrentSelection()) return false;
                }
                else
                {
                    var executed = SelectSubtitleTrackForOwner(track, CurrentSelection);
                    if (!CurrentSelection()) return false;
                    if (!executed)
                    {
                        if (!RestoreExecutedSubtitleSelection(reapply: true, failedTrack: track, currentSelection: CurrentSelection)) return false;
                        ShowSubtitleSelectionUnavailable(showUnavailable);
                        return false;
                    }
                    SubtitlePreferenceOwner? preferenceOwner;
                    lock (_subtitleTrackStateLock)
                    {
                        if (!CurrentSelection()) return false;
                        CommitExecutedSubtitleSelection(track);
                        preferenceOwner = ConsumeExecutedSubtitlePreference(track);
                    }
                    if (manualChoice is { Accepted: true } && IsCurrentSubtitleChoice(manualChoice))
                    {
                        // Execution consumes the pending slot, but a failed save
                        // retains its retry authority on the manual choice.
                        if (preferenceOwner != null) manualChoice.PreferenceOwner = preferenceOwner;
                        await CompleteExecutedSubtitleSelectionAsync(manualChoice, track);
                    }
                    else await SaveExecutedSubtitlePreferenceAsync(preferenceOwner, track);
                    if (CurrentSelection()) mpv.SendScriptMessage("osc-set-active-subtitle", track.Index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    CompleteStoredSubtitleReplacement(track);
                    return true;
                }
                if (!RestoreExecutedSubtitleSelection(reapply: true, failedTrack: track, currentSelection: CurrentSelection)) return false;
                ShowSubtitleSelectionUnavailable(showUnavailable);
                return false;
            }
            SubtitlePreferenceOwner? offPreferenceOwner;
            lock (_subtitleTrackStateLock)
            {
                if (!CurrentSelection()) return false;
                mpv.SetSubtitleTrack(0);
                if (mpv.GetPropertyDouble("sid") > 0) return false;
                CommitExecutedSubtitleSelection(null);
                offPreferenceOwner = ConsumeExecutedSubtitlePreference(null);
            }
            if (manualChoice is { Accepted: true } && IsCurrentSubtitleChoice(manualChoice))
            {
                if (offPreferenceOwner != null) manualChoice.PreferenceOwner = offPreferenceOwner;
                await CompleteExecutedSubtitleSelectionAsync(manualChoice, null);
            }
            else await SaveExecutedSubtitlePreferenceAsync(offPreferenceOwner, null);
        }
        // A persistent request can be accepted while loading; only the owner
        // that actually executes it may publish the resulting highlight.
        if (CurrentSelection()) mpv.SendScriptMessage("osc-set-active-subtitle", (track?.Index ?? serverTrackIndex).ToString(System.Globalization.CultureInfo.InvariantCulture));
        return true;
    }

    /// <summary>The selected server subtitle-track index, or -1 when subtitles are off.</summary>
    public int ActiveSubtitleServerIndex => _activeSubtitleServerIndex;

    private void CycleSubtitle(bool forward)
    {
        // Only loaded SIDs participate, without changing the saved preference.
        // Like a menu choice, a native SID can receive a direction fix later.
        if (_mpv == null || _playbackManager?.CurrentSession == null || _closing || _switchingContent || IsLoading ||
            !IsSubtitleMenuCurrent() || _playbackManager.CurrentSession.IsSubtitleBurnedIn) return;
        RetireLiveSubtitleBufferForManualSelection();
        lock (_subtitleTrackStateLock)
        {
            var mpv = _mpv;
            var manager = _playbackManager;
            var session = manager?.CurrentSession;
            if (mpv == null || session == null || _closing || _switchingContent || IsLoading ||
                !IsSubtitleMenuCurrent() || session.IsSubtitleBurnedIn) return;
            var generation = Volatile.Read(ref _loadedMediaInitGeneration);
            var externalIds = mpv.GetSubtitleTrackIds(externalOnly: true).ToHashSet();
            var routes = CaptureSubtitleSelectionRoutes();
            var choices = new List<(SubtitleTrackInfo? Track, int Sid)> { (null, 0) };
            foreach (var track in session.SubtitleUrls.Where(t => !t.Unplayable && !IsUnsupportedBitmapSubtitle(t)))
            {
                var sid = !_staleExternalSubtitleIndices.Contains(track.Index) &&
                    _loadedExternalSubtitleSids.TryGetValue(track.Index, out var cached) && externalIds.Contains(cached)
                    ? cached : string.Equals(track.Source, "embedded", StringComparison.OrdinalIgnoreCase)
                        ? ResolveNativeEmbeddedSidFromSnapshot(track, routes) : 0;
                if (sid > 0) choices.Add((track, sid));
            }
            if (_closing || _switchingContent || IsLoading || !IsSubtitleMenuCurrent() ||
                !ReferenceEquals(mpv, _mpv) || !ReferenceEquals(manager, _playbackManager) ||
                !ReferenceEquals(session, manager?.CurrentSession) ||
                generation != Volatile.Read(ref _loadedMediaInitGeneration)) return;
            var current = choices.FindIndex(choice => (choice.Track?.Index ?? -1) == _activeSubtitleServerIndex);
            var selected = choices[forward ? (current + 1) % choices.Count : current > 0 ? current - 1 : choices.Count - 1];
            var previousSid = mpv.GetPropertyDouble("sid");
            mpv.SetSubtitleTrack(selected.Sid);
            var actualSid = mpv.GetPropertyDouble("sid");
            if (selected.Sid == 0 ? actualSid > 0 : (int)Math.Round(actualSid) != selected.Sid) return;
            if ((session.ProtocolVersion >= 3 || manager!.CaptureLocalSubtitleIntent().HasSelection) &&
                !manager!.TryRecordLocalSubtitleSelection(session, selected.Track,
                isAutomatic: false))
            {
                // The service lock still owns this native file. A newly
                // published grant cannot lend this gesture its reused index.
                mpv.SetSubtitleTrack(previousSid > 0 ? (int)Math.Round(previousSid) : 0);
                return;
            }
            Interlocked.Exchange(ref _subtitleActivationIntent, new object());
            Interlocked.Increment(ref _legacySubtitleChoiceVersion);
            Interlocked.Increment(ref _manualSubtitleChoiceVersion);
            Interlocked.Exchange(ref _subtitleSelectionOperation, null)?.Cancel();
            CancelSubtitleSelectionRead();
            _pendingAutomaticSubtitleSelection = null;
            _pendingInitialServerSubtitleIndex = null;
            _pendingSubtitlePreferenceIndex = null;
            _pendingSubtitlePreferenceOwner = null;
            _pendingExplicitInitialSubtitleOwner = null;
            _activeSubtitleServerIndex = selected.Track?.Index ?? -1;
            CommitExecutedSubtitleSelection(selected.Track);
            mpv.SendScriptMessage("osc-set-active-subtitle", _activeSubtitleServerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    private SubtitleTrackInfo? ResolveCurrentSubtitleChoice(SubtitleTrackInfo requested, int? sourceFile)
    {
        var session = _playbackManager?.CurrentSession;
        if (session == null || session.MediaFileId != sourceFile) return null;
        var matches = session.SubtitleUrls.Where(candidate =>
            !string.IsNullOrWhiteSpace(requested.TrackId) ? candidate.TrackId == requested.TrackId :
                requested.Id is > 0 ? candidate.Id == requested.Id :
                !candidate.Unplayable && candidate.Index == requested.Index && candidate.Source == requested.Source && candidate.Codec == requested.Codec &&
                MediaLanguageCatalog.Normalize(candidate.Language) == MediaLanguageCatalog.Normalize(requested.Language) &&
                candidate.Label == requested.Label && candidate.Forced == requested.Forced &&
                candidate.HearingImpaired == requested.HearingImpaired).Take(2).ToArray();
        // Unavailable rows still attest a strong identity; excluding them
        // before counting can make a duplicate ID look uniquely executable.
        return matches.Length == 1 && !matches[0].Unplayable ? matches[0] : null;
    }

    private InitialSubtitleOwner? CurrentInitialSubtitleOwner()
    {
        var owner = _pendingExplicitInitialSubtitleOwner;
        return owner != null && !owner.Token.IsCancellationRequested && !_closing &&
            ReferenceEquals(owner.Authority, _activeAuthority) &&
            owner.Authority.ApiClient.IsCurrentIdentityContext(owner.Context) &&
            ReferenceEquals(owner.Manager, _playbackManager) &&
            owner.MediaFileId == owner.Manager.CurrentSession?.MediaFileId &&
            owner.PlayGeneration == Volatile.Read(ref _playRequestGeneration) &&
            owner.Manager.CaptureLocalSubtitleIntent() == owner.RequestedIntent ? owner : null;
    }

    private sealed record SubtitleRouteSnapshot(IReadOnlyList<NativeSubtitleTrack> EmbeddedTracks,
        bool TrustworthyStreamIndex, bool TrustworthyContainerTrackId, bool LegacyTitles, HashSet<int> SidecarIndices,
        PlaybackStartResponse? Session);

    private SubtitleRouteSnapshot CaptureSubtitleSelectionRoutes(IEnumerable<SubtitleTrackInfo>? inventory = null)
    {
        var mpv = _mpv;
        var manager = _playbackManager;
        if (manager == null) return new([], false, false, false, [], null);
        lock (manager.SubtitleInventorySyncRoot)
        {
            var native = mpv != null && CanUseNativeEmbeddedSubtitleTrack();
            return new(native ? mpv!.GetEmbeddedSubtitleTracks() : [],
                native && mpv!.HasFfmpegTrackIndices(), native && mpv!.HasContainerTrackIds(),
                manager.CurrentSession?.ProtocolVersion < 3,
                manager.GetSubtitleUrls(inventory).Where(pair =>
                    Uri.TryCreate(pair.FullUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
                    .Select(pair => pair.Track.Index).ToHashSet(), manager.CurrentSession);
        }
    }

    internal sealed record SubtitleMenuSnapshot(PlaybackStartResponse Session,
        IReadOnlyList<(SubtitleTrackInfo Track, bool CanSelect)> Entries,
        IReadOnlyList<SubtitleTrackInfo> SidecarTracks);

    internal SubtitleMenuSnapshot? CaptureSubtitleMenuSnapshot()
    {
        var manager = _playbackManager;
        if (manager == null) return null;
        // Observe the service caches before taking the manager's inventory gate.
        lock (_subtitleTrackStateLock)
        lock (manager.SubtitleInventorySyncRoot)
        {
            if (!ReferenceEquals(manager, _playbackManager) || manager.CurrentSession is not { } session) return null;
            var tracks = session.SubtitleUrls.ToArray();
            var routes = CaptureSubtitleSelectionRoutes(tracks);
            routes.SidecarIndices.UnionWith(CachedSubtitleSidecarIndices());
            return new(session, tracks.Select(track => (track, HasSubtitleSelectionRoute(track, routes))).ToArray(),
                manager.GetSubtitleUrls(tracks).Select(pair => pair.Track).ToArray());
        }
    }

    private bool HasSubtitleSelectionRoute(SubtitleTrackInfo track)
    {
        var manager = _playbackManager;
        if (manager == null) return false;
        // Observe the service caches before taking the manager's inventory gate.
        lock (_subtitleTrackStateLock)
            if (!track.Unplayable && CachedSubtitleSidecarIndices().Contains(track.Index)) return true;
        lock (manager.SubtitleInventorySyncRoot)
            return HasSubtitleSelectionRoute(track, CaptureSubtitleSelectionRoutes());
    }

    // Called under the subtitle state lock. A stored-list refresh can blank an
    // uncertain positional URL while keeping the row for the SID or bytes it
    // already loaded. Those caches remain its route, without another download.
    private HashSet<int> CachedSubtitleSidecarIndices()
    {
        var fileLoadGeneration = Volatile.Read(ref _fileLoadGeneration);
        return _loadedExternalSubtitleSids.Keys.Where(index => !_staleExternalSubtitleIndices.Contains(index))
            .Concat(_prefetchedSubtitleFiles.Keys)
            .Concat(_prefetchedSubtitleSids.Where(pair => pair.Value.FileGeneration == fileLoadGeneration).Select(pair => pair.Key))
            .ToHashSet();
    }

    private static bool HasSubtitleSelectionRoute(SubtitleTrackInfo track, SubtitleRouteSnapshot routes)
    {
        if (track.Unplayable) return false;
        if (IsBurnedInSubtitle(routes.Session, track) || IsUnsupportedBitmapSubtitle(track)) return true;
        if (string.Equals(track.Source, "embedded", StringComparison.OrdinalIgnoreCase) &&
            ResolveNativeEmbeddedSidFromSnapshot(track, routes) > 0) return true;
        return routes.SidecarIndices.Contains(track.Index);
    }

    private void CommitExecutedSubtitleSelection(SubtitleTrackInfo? track)
    {
        _executedSubtitleTrack = track;
        _executedSubtitleFileId = _playbackManager?.CurrentSession?.MediaFileId;
        _executedSubtitleSessionId = _playbackManager?.CurrentSession?.SessionId;
        _executedSubtitleContext = _activeAuthority.ApiClient.CaptureContext();
        _pendingExplicitInitialSubtitleOwner = null;
        if (track != null) RequestDirectionalSubtitleUpgrade(track);
    }

    private bool RestoreExecutedSubtitleSelection(bool reapply, SubtitleTrackInfo? failedTrack = null, Func<bool>? currentSelection = null)
    {
        PlaybackStartResponse? session;
        PlaybackManager.SubtitleSelectionIntent? previousIntent;
        SubtitleTrackInfo? retained;
        Func<bool> restoreOwner;
        InitialSubtitleOwner? initialOwner;
        lock (_subtitleTrackStateLock)
        {
            if (currentSelection?.Invoke() == false) return false;
            var mpv = _mpv;
            var manager = _playbackManager;
            session = manager?.CurrentSession;
            initialOwner = CurrentInitialSubtitleOwner();
            var preferenceOwner = _pendingSubtitlePreferenceOwner;
            var activeIndex = _activeSubtitleServerIndex;
            var loadGeneration = Volatile.Read(ref _loadedMediaInitGeneration);
            var sidecarGeneration = CurrentSubtitleSidecarGeneration();
            previousIntent = preferenceOwner?.PreviousIntent ??
                (initialOwner != null && ReferenceEquals(initialOwner.Manager, manager) &&
                    initialOwner.MediaFileId == session?.MediaFileId ? initialOwner.PreviousIntent : null);
            var previous = _executedSubtitleTrack;
            retained = previous != null && session != null && session.MediaFileId == _executedSubtitleFileId
                ? session.SubtitleUrls.FirstOrDefault(t => !t.Unplayable &&
                    (!string.IsNullOrWhiteSpace(previous.TrackId) ? t.TrackId == previous.TrackId :
                        t.Index == previous.Index && t.Source == previous.Source && t.Codec == previous.Codec &&
                        MediaLanguageCatalog.Normalize(t.Language) == MediaLanguageCatalog.Normalize(previous.Language) &&
                        t.Forced == previous.Forced && t.HearingImpaired == previous.HearingImpaired))
                : null;
            // A retained server burn-in is already rendered before any local SID.
            if (retained == null && previousIntent?.Track is { } granted && session?.MediaFileId == previousIntent.MediaFileId &&
                IsBurnedInSubtitle(session, granted))
                retained = session.SubtitleUrls.FirstOrDefault(t => t.Index == granted.Index && IsBurnedInSubtitle(session, t));
            // Observe the service state before taking the manager's inventory gate.
            if (retained != null && !HasSubtitleSelectionRoute(retained)) retained = null;
            bool CurrentRestore()
            {
                lock (_subtitleTrackStateLock)
                    return currentSelection?.Invoke() != false && ReferenceEquals(mpv, _mpv) &&
                        ReferenceEquals(manager, _playbackManager) && ReferenceEquals(session, manager?.CurrentSession) &&
                        ReferenceEquals(preferenceOwner, _pendingSubtitlePreferenceOwner) &&
                        ReferenceEquals(initialOwner, CurrentInitialSubtitleOwner()) &&
                        ReferenceEquals(previous, _executedSubtitleTrack) && activeIndex == _activeSubtitleServerIndex &&
                        loadGeneration == Volatile.Read(ref _loadedMediaInitGeneration) &&
                        sidecarGeneration == CurrentSubtitleSidecarGeneration();
            }
            restoreOwner = CurrentRestore;
        }
        // A retained sidecar can block in sub-add. Do not hold the state lock
        // (or invert state -> add) while a newer picker needs to execute.
        if (retained != null && reapply &&
            (retained.Index == failedTrack?.Index || !SelectSubtitleTrackForOwner(retained, restoreOwner))) retained = null;
        lock (_subtitleTrackStateLock)
        {
            if (!restoreOwner()) return false;
            if (Volatile.Read(ref _subtitleSelectionOperation) is { } refused) refused.Accepted = false;
            if (!reapply && retained != null && Volatile.Read(ref _fileLoadTimeoutCts) == null && !IsBurnedInSubtitle(session, retained))
            {
                // Once the file is loaded, a route or an old executed row is
                // not proof of execution. Before FILE_LOADED, another load
                // still owns the cleared SID and will reapply its retained choice.
                // A stored-list refresh may already hold the inventory gate.
                // Use the published live selection without taking the live lock here.
                var liveSelection = Volatile.Read(ref _liveSubtitleSelection);
                var mpv = _mpv;
                var sid = (int)Math.Round(mpv?.GetPropertyDouble("sid") ?? 0);
                // Only live captions from this native load can cover the executed choice.
                if (liveSelection != null && sid == liveSelection.Sid && liveSelection.MediaFileId == session?.MediaFileId &&
                    liveSelection.FileLoadGeneration == Volatile.Read(ref _fileLoadGeneration))
                    sid = liveSelection.PreviousSid;
                var appliedSidecar = sid > 0 && _loadedExternalSubtitleSids.TryGetValue(retained.Index, out var cached) &&
                    cached == sid && mpv!.GetSubtitleTrackIds(externalOnly: true).Contains(sid);
                var appliedNative = sid > 0 && string.Equals(retained.Source, "embedded", StringComparison.OrdinalIgnoreCase) &&
                    CanUseNativeEmbeddedSubtitleTrack() && ResolveNativeEmbeddedSid(retained) == sid;
                if (!appliedSidecar && !appliedNative) retained = null;
            }
            if (retained == null) _mpv?.SetSubtitleTrack(0);
            _activeSubtitleServerIndex = retained?.Index ?? -1;
            _pendingSubtitleSelection = _activeSubtitleServerIndex;
            _pendingInitialServerSubtitleIndex = null;
            if (!reapply || retained != null || previousIntent != null)
            {
                _pendingSubtitlePreferenceIndex = null;
                _pendingSubtitlePreferenceOwner = null;
            }
            // A failed load is not a viewer choice of Off. A tentative pick
            // instead restores its exact prior identity and provenance.
            if (session != null && previousIntent != null &&
                (previousIntent.MediaFileId == session.MediaFileId ||
                    initialOwner != null && ReferenceEquals(previousIntent, initialOwner.PreviousIntent)))
                _playbackManager!.RestoreLocalSubtitleIntent(previousIntent);
            CommitExecutedSubtitleSelection(retained);
            return true;
        }
    }

    private void ShowSubtitleSelectionUnavailable(bool showNotice = true)
    {
        // Caption shortcuts optimistically paint their choice. Reassert the
        // retained choice when it has no executable route for this file.
        _mpv?.SendScriptMessage("osc-set-active-subtitle", _activeSubtitleServerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (showNotice)
            ShowNotice("Subtitle unavailable", "This subtitle cannot be selected in the current stream. Choose another subtitle or turn subtitles off.", "warning");
    }

    private static bool PrefersDirectionalSubtitleSidecar(SubtitleTrackInfo track) =>
        string.Equals(track.Source, "embedded", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(track.Url) &&
        MediaLanguageCatalog.Normalize(track.Language) is ("ar" or "arb" or "he" or "iw" or "fa" or "pes" or "ur" or "urd") &&
        track.Codec?.Trim().ToLowerInvariant() is ("srt" or "subrip" or "webvtt" or "vtt" or "text" or "mov_text");

    private void RequestDirectionalSubtitleUpgrade(SubtitleTrackInfo track)
    {
        if (!PrefersDirectionalSubtitleSidecar(track) || !CanUseNativeEmbeddedSubtitleTrack()) return;
        lock (_subtitleTrackStateLock)
        {
            if (_mpv is not { } mpv || _playbackManager?.CurrentSession is not { } session || session.IsSubtitleBurnedIn ||
                _activeSubtitleServerIndex != track.Index || !session.SubtitleUrls.Contains(track) ||
                _directionalSubtitleAttempts.TryGetValue(track, out var attempt) && (attempt == null || attempt()) ||
                CaptureSubtitleOperationOwner(session) is not { } owner || _executedSubtitleContext is not { } context) return;
            var sid = ResolveNativeEmbeddedSid(track);
            if (sid <= 0 || (int)Math.Round(mpv.GetPropertyDouble("sid")) != sid) return;
            var file = Volatile.Read(ref _fileLoadGeneration);
            var play = Volatile.Read(ref _playRequestGeneration);
            var generation = CurrentSubtitleSidecarGeneration();
            var selection = Volatile.Read(ref _subtitleSelectionOperation);
            // An initializer can apply the previous grant during a manual preflight.
            // Its optional read must never cancel the viewer's pending download.
            if (selection is { PreflightPending: true }) return;
            // A same-file inventory application can replace the row and its URL,
            // but may not lend the old read to a new viewer choice or authority.
            bool SameChoice() => !owner.Token.IsCancellationRequested && owner.HasCurrentSubtitleChoice &&
                _activeAuthority.ApiClient.IsCurrentContext(context) && play == Volatile.Read(ref _playRequestGeneration) &&
                ReferenceEquals(mpv, _mpv) && ReferenceEquals(selection, Volatile.Read(ref _subtitleSelectionOperation)) &&
                file == Volatile.Read(ref _fileLoadGeneration) && generation == CurrentSubtitleSidecarGeneration();
            bool Current()
            {
                lock (_subtitleTrackStateLock)
                    return owner.IsCurrent && SameChoice() && !_switchingContent && !IsLoading &&
                        ReferenceEquals(track, _executedSubtitleTrack) && _activeSubtitleServerIndex == track.Index &&
                        !track.Unplayable && session.SubtitleUrls.Contains(track);
            }

            // Preflight, draft validation and execution can all inspect one choice.
            // Only the committed native selection starts a bounded optional read.
            Func<bool> pending = SameChoice;
            _directionalSubtitleAttempts[track] = pending;
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await ReadSubtitleSidecarAsync(track, Current, directionalUpgrade: true);
                    lock (_subtitleTrackStateLock)
                        if (result != SubtitlePrefetchOutcome.Ready || !Current() || !_prefetchedSubtitleFiles.ContainsKey(track.Index)) return;
                    // The non-selecting add checks ownership again before switching SIDs.
                    SelectSubtitleSidecar(track, () => Current() && (int)Math.Round(mpv.GetPropertyDouble("sid")) == sid);
                }
                catch (Exception ex)
                {
                    LogToFile("state_trace.txt", $"Optional subtitle direction upgrade skipped: {ex.GetType().Name}");
                }
                finally
                {
                    lock (_subtitleTrackStateLock)
                    {
                        // A published replacement may still be waiting to remap this attempt.
                        if (ReferenceEquals(_directionalSubtitleAttempts.GetValueOrDefault(track), pending))
                        {
                            if (Current()) _directionalSubtitleAttempts[track] = null;
                            else if (!SameChoice()) _directionalSubtitleAttempts.Remove(track);
                        }
                    }
                }
            });
        }
    }

    private bool SelectSubtitleTrackForOwner(SubtitleTrackInfo track, Func<bool>? selectionOwner)
    {
        if (_mpv == null || track.Unplayable || !HasSubtitleSelectionRoute(track)) return false;
        var mpv = _mpv;
        var manager = _playbackManager;
        var session = manager?.CurrentSession;
        var authority = _activeAuthority;
        var token = _authorityLifetimeCts.Token;
        var activeIndex = _activeSubtitleServerIndex;
        var activeTrack = session?.SubtitleUrls.FirstOrDefault(t => t.Index == activeIndex);
        var preferenceOwner = _pendingSubtitlePreferenceOwner;
        var sidecarGeneration = CurrentSubtitleSidecarGeneration();
        var loadGeneration = Volatile.Read(ref _loadedMediaInitGeneration);
        bool CurrentSelection() => (selectionOwner?.Invoke() ?? true) &&
            !_closing && !_switchingContent && !IsLoading && !token.IsCancellationRequested &&
            ReferenceEquals(mpv, _mpv) && ReferenceEquals(manager, _playbackManager) &&
            ReferenceEquals(session, manager?.CurrentSession) && session?.SubtitleUrls.Contains(track) == true &&
            ReferenceEquals(authority, _activeAuthority) &&
            _activeSubtitleServerIndex == (activeTrack?.Index ?? activeIndex) && ReferenceEquals(preferenceOwner, _pendingSubtitlePreferenceOwner) &&
            sidecarGeneration == CurrentSubtitleSidecarGeneration() &&
            loadGeneration == Volatile.Read(ref _loadedMediaInitGeneration);
        int previousSid;
        lock (_subtitleTrackStateLock)
        {
            if (!CurrentSelection()) return false;
            previousSid = (int)Math.Round(mpv.GetPropertyDouble("sid"));
        }
        // The plan's burn-in grant, not the row's codec/delivery, attests execution.
        // Never add a second copy of an already composited text/ASS subtitle.
        if (IsBurnedInSubtitle(session, track)) return true;
        if (IsUnsupportedBitmapSubtitle(track)) return false;

        var preferredSidecar = PrefersDirectionalSubtitleSidecar(track);
        if (preferredSidecar && SelectSubtitleSidecar(track, CurrentSelection)) return true;

        if (string.Equals(track.Source, "embedded", StringComparison.OrdinalIgnoreCase) &&
            CanUseNativeEmbeddedSubtitleTrack())
        {
            var sid = ResolveNativeEmbeddedSid(track);
            if (sid > 0)
            {
                lock (_subtitleTrackStateLock)
                {
                    if (!CurrentSelection()) return false;
                    mpv.SetSubtitleTrack(sid);
                    if ((int)Math.Round(mpv.GetPropertyDouble("sid")) == sid) return true;
                }
            }
        }

        // Remux/HLS need the advertised complete sidecar, as do external tracks.
        // Prefetch downloads it once; cached SIDs remain valid until the next file load.
        if (!preferredSidecar && SelectSubtitleSidecar(track, CurrentSelection)) return true;
        lock (_subtitleTrackStateLock)
        {
            if (CurrentSelection()) mpv.SetSubtitleTrack(previousSid);
        }
        return false;
    }

    private bool SelectSubtitleSidecar(SubtitleTrackInfo track, Func<bool> currentSelection)
    {
        var mpv = _mpv;
        if (mpv == null || track.Unplayable) return false;

        // Only local adds and already downloaded SIDs enter this gate. Network
        // reads happen in async prefetch, never while UI/realtime callers wait.
        lock (_subtitleAddGate)
        {
            string source;
            lock (_subtitleTrackStateLock)
            {
                if (!currentSelection()) return false;
                if (_loadedExternalSubtitleSids.TryGetValue(track.Index, out var loadedSid))
                {
                    if (!_staleExternalSubtitleIndices.Contains(track.Index) &&
                        mpv.GetSubtitleTrackIds(externalOnly: true).Contains(loadedSid))
                    {
                        mpv.SetSubtitleTrack(loadedSid);
                        return (int)Math.Round(mpv.GetPropertyDouble("sid")) == loadedSid;
                    }
                    if (!mpv.GetSubtitleTrackIds(externalOnly: true).Contains(loadedSid))
                        _loadedExternalSubtitleSids.Remove(track.Index);
                }

                if (_prefetchedSubtitleSids.Remove(track.Index, out var ready))
                {
                    if (ready.FileGeneration != Volatile.Read(ref _fileLoadGeneration) ||
                        !mpv.GetSubtitleTrackIds(externalOnly: true).Contains(ready.Sid)) return false;
                    mpv.SetSubtitleTrack(ready.Sid);
                    if ((int)Math.Round(mpv.GetPropertyDouble("sid")) != ready.Sid)
                    {
                        mpv.RemoveSubtitle(ready.Sid);
                        return false;
                    }
                    var retainedSid = _loadedExternalSubtitleSids.GetValueOrDefault(track.Index);
                    _loadedExternalSubtitleSids[track.Index] = ready.Sid;
                    _staleExternalSubtitleIndices.Remove(track.Index);
                    if (retainedSid > 0 && retainedSid != ready.Sid) mpv.RemoveSubtitle(retainedSid);
                    return true;
                }

                // A failed, oversized or unsupported download must not fall
                // through to a synchronous HTTP sub-add on the dispatcher.
                if (!_prefetchedSubtitleFiles.TryGetValue(track.Index, out var local)) return false;
                source = local;
                if (!File.Exists(source)) return false;
            }
            var label = !string.IsNullOrEmpty(track.Label) ? track.Label : track.Language ?? "Unknown";
            var fileLoadGeneration = Volatile.Read(ref _fileLoadGeneration);
            var previousIds = mpv.GetSubtitleTrackIds().ToHashSet();
            // mpv's supported auto flag adds without selecting. Only the
            // still-current owner below may select the newly discovered SID.
            var added = mpv.AddSubtitle(source, label, track.Language, select: false);
            // Prove ownership by the local path as well as the native ID delta.
            var newIds = mpv.GetSubtitleTrackIds(externalOnly: true, externalFilename: source)
                .Where(id => !previousIds.Contains(id)).ToArray();
            lock (_subtitleTrackStateLock)
            {
                if (!currentSelection() || !added || newIds.Length != 1)
                {
                    // Undo only this add, never tracks from a replacement load
                    // whose native IDs may have been reused in the meantime.
                    if (!_closing && ReferenceEquals(mpv, _mpv) &&
                        fileLoadGeneration == Volatile.Read(ref _fileLoadGeneration))
                    {
                        // The non-selecting add leaves sid untouched. Preserve
                        // the current SID, not a snapshot from before the add:
                        // a newer Off/native choice may already have executed.
                        var retainedSid = (int)Math.Round(mpv.GetPropertyDouble("sid"));
                        foreach (var addedSid in newIds) mpv.RemoveSubtitle(addedSid);
                        mpv.SetSubtitleTrack(retainedSid);
                    }
                    return false;
                }
                var sid = newIds[0];
                var staleSid = _staleExternalSubtitleIndices.Contains(track.Index)
                    ? _loadedExternalSubtitleSids.GetValueOrDefault(track.Index) : 0;
                mpv.SetSubtitleTrack(sid);
                if ((int)Math.Round(mpv.GetPropertyDouble("sid")) != sid)
                {
                    mpv.RemoveSubtitle(sid);
                    return false;
                }
                _loadedExternalSubtitleSids[track.Index] = sid;
                _staleExternalSubtitleIndices.Remove(track.Index);
                if (staleSid > 0 && staleSid != sid) mpv.RemoveSubtitle(staleSid);
                return true;
            }
        }
    }

    /// <summary>
    /// A synchronous libmpv sub-add of an HTTP URL blocks its caller for the
    /// whole download. Download sidecars locally, with a longer disk-streaming
    /// fallback for non-busy text failures and native-probed formats. Only a
    /// current picker may select the result; busy retains the applied SID.
    /// </summary>
    private long CurrentSubtitleSidecarGeneration() => Interlocked.Read(ref _subtitleSidecarGeneration);

    // Complete-track extraction can outlast the short timing-correction client.
    private static readonly HttpClient SubtitleSidecarDownloadClient = new(PlaybackDeliveryHttp.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    // Disk-streaming URL reads have their own deadline, outside the text probe.
    // Managed HTTP, unlike mpv's reader, can wait minutes for extraction headers.
    private static readonly TimeSpan SubtitleUrlFallbackTimeout = TimeSpan.FromMinutes(5);
    private TimeProvider _subtitleUrlFallbackTimeProvider = TimeProvider.System;

    private Task<SubtitlePrefetchOutcome> PrefetchSubtitleSidecarForSelectionAsync(SubtitleTrackInfo track, Func<bool> current)
        => WithAttachedSubtitleFontsAsync(track, current, PrefetchSubtitleSidecarForOwnerAsync(track, current));

    private async Task<SubtitlePrefetchOutcome> PrefetchSubtitleSidecarForOwnerAsync(SubtitleTrackInfo track, Func<bool>? currentOwner)
        => await ReadSubtitleSidecarAsync(track, currentOwner, directionalUpgrade: false);

    private async Task<SubtitlePrefetchOutcome> ReadSubtitleSidecarAsync(SubtitleTrackInfo track, Func<bool>? currentOwner, bool directionalUpgrade)
    {
        if (currentOwner?.Invoke() == false || _mpv == null) return SubtitlePrefetchOutcome.Retired;
        if (track.Unplayable) return SubtitlePrefetchOutcome.Error;
        var manager = _playbackManager;
        var session = manager?.CurrentSession;
        bool CurrentInventory() => ReferenceEquals(manager, _playbackManager) &&
            ReferenceEquals(session, manager?.CurrentSession) && !track.Unplayable &&
            session?.SubtitleUrls.Contains(track) == true;
        if (!CurrentInventory()) return SubtitlePrefetchOutcome.Retired;
        if (IsBurnedInSubtitle(session, track) || IsUnsupportedBitmapSubtitle(track))
            return currentOwner?.Invoke() == false || !CurrentInventory() ? SubtitlePrefetchOutcome.Retired : SubtitlePrefetchOutcome.Ready;
        var native = string.Equals(track.Source, "embedded", StringComparison.OrdinalIgnoreCase) &&
            CanUseNativeEmbeddedSubtitleTrack() && ResolveNativeEmbeddedSid(track) > 0;
        if (native && !directionalUpgrade)
            return currentOwner?.Invoke() == false || !CurrentInventory() ? SubtitlePrefetchOutcome.Retired : SubtitlePrefetchOutcome.Ready;
        if (directionalUpgrade && !native) return SubtitlePrefetchOutcome.Retired;
        long generation;
        var mpv = _mpv;
        var authority = _activeAuthority;
        var identity = authority.ApiClient.CaptureIdentityContext();
        var ownerToken = _authorityLifetimeCts.Token;
        var playGeneration = Volatile.Read(ref _playRequestGeneration);
        var choiceVersion = Volatile.Read(ref _legacySubtitleChoiceVersion);
        var loadedMediaGeneration = Volatile.Read(ref _loadedMediaInitGeneration);
        var fileLoadGeneration = Volatile.Read(ref _fileLoadGeneration);
        using var selection = BeginSubtitleRead(currentOwner);
        if (selection == null) return SubtitlePrefetchOutcome.Retired;
        var manualChoice = Volatile.Read(ref _subtitleSelectionOperation);
        var context = authority.ApiClient.CaptureContext();
        var readTrack = session?.SubtitleUrls.Contains(track) == true ? track : null;
        var readTrackId = readTrack?.TrackId;
        var readStoredId = readTrack?.Id;
        var readSyncKey = readTrack?.SyncKey;
        if (readTrack == null || readTrack.Unplayable ||
            !string.IsNullOrEmpty(track.TrackId) && track.TrackId != readTrackId ||
            track.Id is > 0 && track.Id != readStoredId ||
            !string.IsNullOrEmpty(track.SyncKey) && track.SyncKey != readSyncKey)
            return SubtitlePrefetchOutcome.Retired;
        Uri url;
        lock (_subtitleTrackStateLock)
        {
            if (!CurrentInventory() || currentOwner?.Invoke() == false)
                return SubtitlePrefetchOutcome.Retired;
            if ((_loadedExternalSubtitleSids.ContainsKey(track.Index) && !_staleExternalSubtitleIndices.Contains(track.Index)) ||
                _prefetchedSubtitleFiles.ContainsKey(track.Index) ||
                _prefetchedSubtitleSids.TryGetValue(track.Index, out var ready) &&
                    ready.FileGeneration == fileLoadGeneration && mpv.GetSubtitleTrackIds(externalOnly: true).Contains(ready.Sid))
                return SubtitlePrefetchOutcome.Ready;
            var pair = manager!.GetSubtitleUrls().FirstOrDefault(candidate => candidate.Track.Index == track.Index);
            if (!Uri.TryCreate(pair.FullUrl, UriKind.Absolute, out var parsed) ||
                parsed.Scheme is not ("http" or "https"))
                return native ? SubtitlePrefetchOutcome.Ready : SubtitlePrefetchOutcome.Error;
            url = parsed;
            generation = _subtitleSidecarGeneration;
        }
        bool CurrentOwner()
        {
            lock (_subtitleTrackStateLock)
                return currentOwner?.Invoke() != false && !_closing && !ownerToken.IsCancellationRequested &&
                    playGeneration == Volatile.Read(ref _playRequestGeneration) &&
                    choiceVersion == Volatile.Read(ref _legacySubtitleChoiceVersion) &&
                    authority.ApiClient.IsCurrentIdentityContext(identity) && ReferenceEquals(authority, _activeAuthority) &&
                    authority.ApiClient.IsCurrentContext(context) && ReferenceEquals(manager, _playbackManager) && ReferenceEquals(mpv, _mpv) &&
                    ReferenceEquals(session, manager?.CurrentSession) &&
                    session!.SubtitleUrls.Contains(readTrack) && !readTrack.Unplayable &&
                    readTrack.TrackId == readTrackId && readTrack.Id == readStoredId && readTrack.SyncKey == readSyncKey &&
                    ReferenceEquals(selection, Volatile.Read(ref _subtitleReadOperation)) && !selection.Token.IsCancellationRequested &&
                    ReferenceEquals(manualChoice, Volatile.Read(ref _subtitleSelectionOperation)) &&
                    CurrentSubtitleSidecarGeneration() == generation && loadedMediaGeneration == Volatile.Read(ref _loadedMediaInitGeneration) &&
                    fileLoadGeneration == Volatile.Read(ref _fileLoadGeneration);
        }
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ownerToken, selection.Token,
            manualChoice?.Token ?? CancellationToken.None);
        bounded.CancelAfter(TimeSpan.FromMinutes(10));
        using var watchStop = new CancellationTokenSource();
        // Profile changes have no cancellation event. Observe captured context
        // during requests as well as delays so retired reads stop promptly.
        async Task WatchOwnerAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(250, watchStop.Token).ConfigureAwait(false);
                    if (!CurrentOwner()) { bounded.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) when (watchStop.IsCancellationRequested) { }
        }
        var watch = WatchOwnerAsync();
        // A direct session's sidecars go through its gateway handler (pooled pipe connections are shared), with the shared
        // client's own handler settings for a sidecar on another origin; a regular session keeps the shared client. The
        // local deliberately takes the shared client's name, so every read below names "the sidecar download client" of
        // this session.
        using var directSidecarClient = session?.DirectTransport is { } directTransport
            ? new HttpClient(directTransport.CreateHandler(PlaybackDeliveryHttp.CreateHandler()), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan }
            : null;
        var SubtitleSidecarDownloadClient = directSidecarClient ?? PlayerService.SubtitleSidecarDownloadClient;
        Uri.TryCreate(identity.BaseUrl, UriKind.Absolute, out var serverOrigin);
        string? path = null;
        var allowUrlFallback = true;
        async Task<SubtitlePrefetchOutcome> ReadUrlFallbackAsync()
        {
            allowUrlFallback = false;
            if (!CurrentOwner()) return SubtitlePrefetchOutcome.Retired;
            if (path != null)
            {
                try { File.Delete(path); } catch { }
                path = null;
            }
            using var fallbackDeadline = new CancellationTokenSource(SubtitleUrlFallbackTimeout, _subtitleUrlFallbackTimeProvider);
            using var fallbackBudget = CancellationTokenSource.CreateLinkedTokenSource(bounded.Token, fallbackDeadline.Token);
            ShowNotice(AppStrings.Get("web.player.subtitles.loading", fallback: "Loading subtitles…"), "Large or bitmap subtitles can take a few minutes to load. Your current captions stay applied; choose another subtitle to cancel this download.", "info");
            // Do not hand slow extraction to mpv: its per-file socket timeout
            // also limits the header wait. Stream to disk without buffering a
            // second full copy of bitmap tracks or changing the applied SID.
            using var response = await PlaybackDeliveryHttp.SendSidecarAsync(SubtitleSidecarDownloadClient, url, serverOrigin, fallbackBudget.Token);
            if (!CurrentOwner()) return SubtitlePrefetchOutcome.Retired;
            if (response.StatusCode is System.Net.HttpStatusCode.ServiceUnavailable or System.Net.HttpStatusCode.TooManyRequests)
                return SubtitlePrefetchOutcome.Busy;
            response.EnsureSuccessStatusCode();
            var extension = SubtitleSidecarFile.DownloadExtension(response.Content.Headers.ContentType?.MediaType, url, track.Codec);
            var maxBytes = SubtitleSidecarFile.DownloadMaxBytes(extension);
            var limitOutcome = maxBytes == SubtitleSidecarFile.MaxBitmapBytes
                ? SubtitlePrefetchOutcome.BitmapDownloadLimit : SubtitlePrefetchOutcome.DownloadLimit;
            if (response.Content.Headers.ContentLength > maxBytes) return limitOutcome;
            path = Path.Combine(Path.GetTempPath(), "silo-subtitle-" + Guid.NewGuid().ToString("N") + extension);
            long total = 0;
            await using (var body = await response.Content.ReadAsStreamAsync(fallbackBudget.Token))
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var chunk = new byte[81920];
                int read;
                while ((read = await body.ReadAsync(chunk, fallbackBudget.Token)) > 0)
                {
                    if (total + read > maxBytes) return limitOutcome;
                    await file.WriteAsync(chunk.AsMemory(0, read), fallbackBudget.Token);
                    total += read;
                }
            }
            if (!CurrentOwner()) return SubtitlePrefetchOutcome.Retired;
            fallbackBudget.Token.ThrowIfCancellationRequested();
            if (total == 0) throw new InvalidDataException("Empty subtitle sidecar.");
            if (LtrAuthoredSubtitles.CanMark(extension))
            {
                var original = await File.ReadAllBytesAsync(path, fallbackBudget.Token).ConfigureAwait(false);
                var marked = LtrAuthoredSubtitles.Mark(original, extension, fallbackBudget.Token);
                if (!ReferenceEquals(original, marked))
                    await File.WriteAllBytesAsync(path, marked, fallbackBudget.Token).ConfigureAwait(false);
            }
            lock (_subtitleSyncGate)
            lock (_subtitleTrackStateLock)
            {
                if (generation != _subtitleSidecarGeneration || !CurrentOwner()) return SubtitlePrefetchOutcome.Retired;
                if (_prefetchedSubtitleFiles.ContainsKey(track.Index)) return SubtitlePrefetchOutcome.Ready;
                _prefetchedSubtitleFiles[track.Index] = path;
                _subtitleSyncFiles.Add(path);
                path = null;
            }
            return SubtitlePrefetchOutcome.Ready;
        }
        try
        {
            if (!CurrentOwner()) return SubtitlePrefetchOutcome.Retired;
            // Known bitmap sidecars stream straight to disk for local probing,
            // without a redundant text probe or the text buffering cap.
            if (!native && SubtitleSidecarFile.DownloadExtension(null, url, track.Codec) == ".sup")
                return await ReadUrlFallbackAsync();
            // Same URL mpv would request; never attach account Authorization
            // to server-advertised CDN/worker sidecars.
            var read = await SubtitleSidecarReader.ReadAsync(SubtitleSidecarDownloadClient, url, track.Codec, bounded.Token, serverOrigin: serverOrigin);
            if (!CurrentOwner()) return SubtitlePrefetchOutcome.Retired;
            allowUrlFallback = !read.WasBusy;
            // An optional sidecar leaves the exact embedded track usable on a slow or older server.
            if (native && (read.Outcome != SubtitleSidecarReadOutcome.Ready || !read.DirectionMarked))
                return SubtitlePrefetchOutcome.Ready;
            if (read.Outcome == SubtitleSidecarReadOutcome.Busy) return SubtitlePrefetchOutcome.Busy;
            if (read.Outcome == SubtitleSidecarReadOutcome.Error)
            {
                if (read.Failure == SubtitleSidecarReadFailure.DownloadLimit) return SubtitlePrefetchOutcome.DownloadLimit;
                return read.CanUseUrlFallback ? await ReadUrlFallbackAsync() :
                    read.Failure == SubtitleSidecarReadFailure.Timeout ? SubtitlePrefetchOutcome.TimedOut : SubtitlePrefetchOutcome.Error;
            }
            if (read.Outcome == SubtitleSidecarReadOutcome.Fallback)
                return read.CanUseUrlFallback ? await ReadUrlFallbackAsync() : SubtitlePrefetchOutcome.Error;
            path = Path.Combine(Path.GetTempPath(), "silo-subtitle-" + Guid.NewGuid().ToString("N") + read.Extension);
            await File.WriteAllBytesAsync(path, read.Bytes!, bounded.Token);
            lock (_subtitleSyncGate)
            lock (_subtitleTrackStateLock)
            {
                if (generation != _subtitleSidecarGeneration || !CurrentOwner()) return SubtitlePrefetchOutcome.Retired;
                if (_prefetchedSubtitleFiles.ContainsKey(track.Index)) return SubtitlePrefetchOutcome.Ready;
                _prefetchedSubtitleFiles[track.Index] = path;
                _subtitleSyncFiles.Add(path);
                path = null;
            }
            return SubtitlePrefetchOutcome.Ready;
        }
        catch (OperationCanceledException)
        {
            if (!CurrentOwner()) return SubtitlePrefetchOutcome.Retired;
            return native ? SubtitlePrefetchOutcome.Ready : SubtitlePrefetchOutcome.TimedOut;
        }
        catch (DirectMediaPathUnavailableException ex)
        {
            // Never retried or sent another way: the session's transport already replans or stops playback.
            LogToFile("state_trace.txt", $"Subtitle sidecar prefetch stopped: direct path unavailable ({ex.Reason})");
            if (!CurrentOwner()) return SubtitlePrefetchOutcome.Retired;
            return native ? SubtitlePrefetchOutcome.Ready : SubtitlePrefetchOutcome.Error;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            LogToFile("state_trace.txt", $"Subtitle sidecar prefetch skipped: {ex.GetType().Name}");
            if (!CurrentOwner()) return SubtitlePrefetchOutcome.Retired;
            if (native) return SubtitlePrefetchOutcome.Ready;
            if (!allowUrlFallback) return SubtitlePrefetchOutcome.Error;
            try { return await ReadUrlFallbackAsync(); }
            catch (Exception fallbackError) when (fallbackError is HttpRequestException or IOException or InvalidDataException or
                UnauthorizedAccessException or OperationCanceledException or DirectMediaPathUnavailableException)
            {
                return !CurrentOwner() ? SubtitlePrefetchOutcome.Retired :
                    fallbackError is OperationCanceledException ? SubtitlePrefetchOutcome.TimedOut : SubtitlePrefetchOutcome.Error;
            }
        }
        finally
        {
            watchStop.Cancel();
            await watch;
            if (path != null) try { File.Delete(path); } catch { }
        }
    }

    private int ResolveNativeEmbeddedSid(SubtitleTrackInfo track)
    {
        var manager = _playbackManager;
        if (manager == null) return 0;
        lock (manager.SubtitleInventorySyncRoot)
            return ResolveNativeEmbeddedSidFromSnapshot(track, CaptureSubtitleSelectionRoutes());
    }

    private static int ResolveNativeEmbeddedSidFromSnapshot(SubtitleTrackInfo track, SubtitleRouteSnapshot routes)
    {
        if (track.Unplayable) return 0;
        // Pre-v3 rows carry their raw label directly; adapted v3 display labels
        // may instead be synthesized from the language and are not identity.
        var title = track.NativeTitle ?? (routes.LegacyTitles ? track.Label : null);
        return NativeSubtitleSelection.Resolve(new(0, track.StreamIndex, track.ContainerTrackId,
            track.Codec, track.Language, title, track.Forced, track.HearingImpaired),
            routes.EmbeddedTracks, routes.TrustworthyStreamIndex, routes.TrustworthyContainerTrackId);
    }

    private void SendTitleToOsc()
    {
        if (_mpv == null) return;
        _mpv.SendScriptMessage("osc-set-title", Title ?? "", Subtitle ?? "");
    }

    private void SendMediaInfoToOsc()
    {
        if (_mpv == null || _playbackManager == null) return;

        var session = _playbackManager.CurrentSession;
        var direct = LoadedDirectAudio;
        var version = direct?.Version ?? Versions.FirstOrDefault(v => v.FileId == session?.MediaFileId);
        if (version == null) return;

        var videoTrack = version.VideoTracks?.FirstOrDefault();

        var info = new Dictionary<string, object?>
        {
            ["container"] = version.Container ?? "",
            ["file_size"] = version.FileSize,
            ["bitrate"] = version.Bitrate,
            ["codec_video"] = version.CodecVideo ?? "",
            ["hdr"] = version.Hdr,
            ["resolution"] = version.Resolution ?? "",
            ["video_profile"] = videoTrack?.Profile ?? "",
            ["video_bitrate"] = videoTrack?.Bitrate ?? 0,
            ["video_range"] = FormatVideoRangeForHud(version, videoTrack),
            ["color_range"] = videoTrack?.ColorRange ?? "",
            ["requested_source"] = BuildRequestedSourceLabel(version),
            ["buffering_limit"] = BufferingQualityPlaybackInfo,
        };

        if (direct != null) AudioTrackDisplayText.AddPlaybackSourceInfo(info, direct);
        else if (session != null) AudioTrackDisplayText.AddPlaybackSourceInfo(info, version, session);
        var json = System.Text.Json.JsonSerializer.Serialize(info);
        _mpv.SendScriptMessage("osc-set-media-info", json);

        // A local switch after retirement changes the source rows, not the last stream grant.
        if (session == null) return;
        var pi = session.PlaybackInfo;
        // Display text only; the raw method travels separately for OSC logic.
        var playMethodDisplay = session.PlayMethod switch
        {
            "direct" => AppStrings.Get("web.player.info.delivery.directPlay", fallback: "Direct Play"),
            "remux" => AppStrings.Get("web.player.info.delivery.directStream", fallback: "Direct Streaming"),
            "transcode" => AppStrings.Get("web.player.info.delivery.transcode", fallback: "Transcode"),
            _ => session.PlayMethod
        };
        var streamType = pi?.StreamType switch
        {
            "hls" => "HLS",
            _ => AppStrings.Get("web.player.info.streamTypeProgressive", fallback: "Progressive")
        };
        var streamUrl = _playbackManager.StreamUrl ?? "";
        var protocol = streamUrl.StartsWith("https") ? "https" : "http";

        var vcSuffix = session.PlayMethod == "direct" ? "direct" : session.PlayMethod == "remux" ? "copy" : "transcoded";
        var acSuffix = (pi?.TranscodeAudio == true) ? "transcoded" : (session.PlayMethod == "direct" ? "direct" : "copy");
        static string CodecDisplay(string codec, string delivery) => AppStrings.Get("web.player.info.codec." + delivery,
            new Dictionary<string, object?> { ["codec"] = codec }, fallback: $"{codec} ({delivery})");
        var vcDisplay = CodecDisplay((pi?.VideoCodec ?? version.CodecVideo ?? "").ToUpper(), vcSuffix);
        var acDisplay = CodecDisplay((pi?.AudioCodec ?? version.CodecAudio ?? "").ToUpper(), acSuffix);

        _mpv.SendScriptMessage("osc-set-stream-info", playMethodDisplay, streamType, protocol, vcDisplay, acDisplay,
            (pi?.TargetVideoBitrateKbps ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture), session.PlayMethod ?? "");
        SendConnectionPathToOsc();
    }

    private string BuildRequestedSourceLabel(FileVersion currentVersion)
    {
        if (!_requestedMediaFileId.HasValue || _requestedMediaFileId.Value == currentVersion.FileId)
            return "";
        var requested = Versions.FirstOrDefault(item => item.FileId == _requestedMediaFileId.Value);
        if (requested == null) return "";
        return string.Join(" ", new[]
        {
            requested.Resolution,
            requested.CodecVideo?.ToUpperInvariant(),
            MediaVideoRange.Label(requested)
        }.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    private static string FormatVideoRangeForHud(FileVersion version, VersionVideoTrack? track)
    {
        var compactRange = MediaVideoRange.Label(version);
        if (!string.IsNullOrWhiteSpace(track?.DolbyVision))
        {
            var dolbyVision = track.DolbyVision.StartsWith("Dolby Vision", StringComparison.OrdinalIgnoreCase)
                ? track.DolbyVision
                : $"Dolby Vision {track.DolbyVision}";
            return string.IsNullOrWhiteSpace(track.VideoRange)
                ? dolbyVision
                : $"{dolbyVision} ({track.VideoRange})";
        }

        // Current Silo probes may identify Dolby Vision through dv_profile or
        // a DOVI* video_range_type without populating the display string.
        // Preserve that richer signal instead of collapsing it to HDR10/HLG.
        if (compactRange.StartsWith("DV", StringComparison.Ordinal))
            return compactRange;

        if (!string.IsNullOrWhiteSpace(track?.VideoRange))
            return track.VideoRange;

        return compactRange is { Length: > 0 } range ? range : "SDR";
    }

    private bool IsSubtitleMenuCurrent()
        // Queue picks from the published outgoing grant while a version switch
        // waits. After adoption, even a same-file replacement must republish
        // its inventory before raw menu indices can address it.
        => !_subtitleMenuPending &&
           (!_subtitleVersionSwitchActive || _subtitleMenuSession != null &&
               ReferenceEquals(_subtitleMenuSession, _playbackManager?.CurrentSession)) &&
           (_subtitleMenuFileId == null || _subtitleMenuFileId == _playbackManager?.CurrentSession?.MediaFileId);

    private void RetireForeignSubtitleSelections()
    {
        lock (_subtitleTrackStateLock)
        {
            var fileId = _playbackManager?.CurrentSession?.MediaFileId;
            if (_pendingInitialSubtitleFileId != fileId)
            {
                _pendingLegacySubtitleSelection = null;
                _pendingInitialServerSubtitleIndex = null;
                _pendingAutomaticSubtitleSelection = null;
                _pendingInitialSubtitleFileId = null;
            }
            if (_pendingExplicitInitialSubtitleOwner is { } initialOwner &&
                (initialOwner.MediaFileId != fileId || !ReferenceEquals(initialOwner.Manager, _playbackManager)))
                _pendingExplicitInitialSubtitleOwner = null;
            if (_pendingSubtitlePreferenceOwner?.MediaFileId != fileId)
            {
                if (_subtitleVersionSwitchActive && _pendingSubtitlePreferenceOwner is { } owner &&
                    !owner.Token.IsCancellationRequested && ReferenceEquals(owner.Authority, _activeAuthority) &&
                    ReferenceEquals(owner.Manager, _playbackManager) && owner.Authority.ApiClient.IsCurrentContext(owner.Context) &&
                    (owner.RequestedIntent is { } requested
                        ? owner.Manager?.CaptureLocalSubtitleIntent() == requested
                        : owner.FollowsVersionSwitch && _pendingSubtitlePreferenceIndex == -1))
                {
                    // A current manual intent can map to the replacement inventory.
                    // Save its preference only after that file executes the choice.
                    _pendingSubtitlePreferenceOwner = owner with { MediaFileId = fileId };
                }
                else
                {
                    _pendingSubtitlePreferenceIndex = null;
                    _pendingSubtitlePreferenceOwner = null;
                }
            }
        }
    }

    private void SendSubtitleListToOsc()
    {
        PublishNativeMenuScopes();
        if (_mpv == null || CaptureSubtitleMenuSnapshot() is not { } menu) return;
        var session = menu.Session;

        _subtitleMenuFileId = session.MediaFileId;
        _subtitleMenuSession = session;
        if (!_switchingContent && !IsLoading) _subtitleVersionSwitchActive = false;
        var tracks = menu.Entries.Select(entry => entry.Track).ToArray();
        var jsonTracks = menu.Entries.Select(entry =>
        {
            var t = entry.Track;
            return new Dictionary<string, object?>
            {
                ["index"] = t.Index,
                ["track_id"] = t.TrackId,
                ["sync_key"] = t.SyncKey,
                ["language"] = t.Language ?? "",
                ["language_name"] = string.IsNullOrWhiteSpace(t.Language) ? null : MediaLanguageCatalog.Label(t.Language),
                ["label"] = t.Label ?? "",
                ["source"] = t.Source ?? "embedded",
                ["codec"] = t.Codec ?? "",
                ["forced"] = t.Forced,
                ["unplayable"] = !entry.CanSelect,
                ["hearing_impaired"] = t.HearingImpaired,
                ["media_file_id"] = t.MediaFileId
            };
        }).ToArray();

        var json = System.Text.Json.JsonSerializer.Serialize(jsonTracks);
        _mpv.SendScriptMessage("osc-set-subtitles", json,
            session.MediaFileId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _subtitleMenuPending = false;
        // A pending initial choice may still be downloading. Only execution
        // may publish it as active; inventory publication retains the applied choice.
        _mpv.SendScriptMessage(
            "osc-set-active-subtitle",
            (_executedSubtitleFileId == session.MediaFileId && _executedSubtitleTrack is { } executed &&
                tracks.Contains(executed) ? executed.Index : -1)
                .ToString(System.Globalization.CultureInfo.InvariantCulture));
        EnsureSubtitleSync();
        SendSubtitleSyncState();
    }

    private void SendAudioTrackListToOsc()
    {
        PublishNativeMenuScopes();
        if (_mpv == null)
            return;
        var version = LoadedDirectAudio?.Version ?? ActiveVersion;
        if (version == null && _playbackManager is { CurrentSession: null } &&
            _activeTransportPlan?.TransportKind == PlaybackTransportKind.DirectProgressive)
            return;

        var tracks = version?.AudioTracks ?? [];
        var payload = tracks.Select((track, index) => new
        {
            index,
            title = track.Title,
            embedded_title = track.EmbeddedTitle,
            menu_stream_title = AudioTrackDisplayText.MenuStreamTitle(track) ?? "",
            language = track.Language?.Trim(),
            language_name = string.IsNullOrWhiteSpace(track.Language) ? null : MediaLanguageCatalog.Label(track.Language),
            codec = track.Codec,
            layout = track.Layout,
            channels = track.Channels,
            bitrate = track.Bitrate,
            sample_rate = track.SampleRate,
            bit_depth = track.BitDepth,
            @default = track.Default,
        });
        _mpv.SendScriptMessage("osc-set-audio-tracks", JsonSerializer.Serialize(payload));
        _mpv.SendScriptMessage(
            "osc-set-active-audio",
            ActiveAudioIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private void SendChapterListToOsc()
    {
        if (_mpv == null)
            return;

        var chapters = ActiveVersion?.Chapters ?? [];
        var payload = chapters.Select(chapter => new
        {
            index = chapter.Index,
            title = chapter.Title,
            start_seconds = chapter.StartSeconds,
            end_seconds = chapter.EndSeconds,
            thumbnail_url = chapter.ThumbnailUrl,
        });
        _mpv.SendScriptMessage("osc-set-chapters", JsonSerializer.Serialize(payload));
    }

    private Task<string?> GetChapterThumbnailPathAsync(string contentId, int chapterIndex, string url, CancellationToken token)
    {
        var resolved = _apiClient.ResolveServerUrl(url);
        if (resolved == null) return Task.FromResult<string?>(null);
        return App.Services.GetRequiredService<ImageService>().GetImageDiskPathAsync(
            $"chapter_{contentId}_{chapterIndex}", "chapter", resolved, App.Services.GetRequiredService<HttpClient>(), token);
    }

    private async Task LoadChapterThumbnailForOscAsync(int chapterIndex)
    {
        var chapter = ActiveVersion?.Chapters?.FirstOrDefault(item => item.Index == chapterIndex);
        var url = chapter?.ThumbnailUrl;
        var mpv = _mpv;
        var contentId = ContentId;
        if (chapter == null || string.IsNullOrWhiteSpace(url) || mpv == null || string.IsNullOrWhiteSpace(contentId))
            return;

        if (!_chapterThumbnailRequests.TryAdd(chapterIndex, 0))
            return;

        var ownerCts = _chapterThumbnailCts;
        if (ownerCts == null)
        {
            var created = _playbackCts == null
                ? new CancellationTokenSource()
                : CancellationTokenSource.CreateLinkedTokenSource(_playbackCts.Token);
            ownerCts = Interlocked.CompareExchange(ref _chapterThumbnailCts, created, null);
            if (ownerCts == null)
                ownerCts = created;
            else
                created.Dispose();
        }
        var token = ownerCts.Token;

        try
        {
            var sourcePath = await GetChapterThumbnailPathAsync(contentId, chapterIndex, url, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(sourcePath))
                return;

            token.ThrowIfCancellationRequested();
            // The image cache intentionally uses a generic .img extension.
            // Loading that path through Win2D makes codec selection depend on
            // the filename, and the server now supplies chapter previews as
            // WebP. Decode from an IRandomAccessStream so Windows Imaging
            // sniffs the actual file bytes instead.
            var sourceFile = await StorageFile.GetFileFromPathAsync(sourcePath);
            using var sourceStream = await sourceFile.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(sourceStream);
            token.ThrowIfCancellationRequested();
            var pixelData = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                new BitmapTransform(),
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.ColorManageToSRgb);
            token.ThrowIfCancellationRequested();
            var pixels = pixelData.DetachPixelData();
            var width = checked((int)decoder.OrientedPixelWidth);
            var height = checked((int)decoder.OrientedPixelHeight);
            if (width <= 0 || height <= 0 || pixels.Length < width * height * 4)
                return;

            var rawDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SiloPlayer",
                "ChapterThumbnailOverlay");
            Directory.CreateDirectory(rawDir);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..20];
            var rawPath = Path.Combine(rawDir, $"{hash}-{width}x{height}.bgra");
            if (!File.Exists(rawPath) || new FileInfo(rawPath).Length != pixels.Length)
                await File.WriteAllBytesAsync(rawPath, pixels, token).ConfigureAwait(false);

            lock (_chapterThumbnailFileLock)
                _chapterThumbnailRawFiles.Add(rawPath);

            if (token.IsCancellationRequested || !ReferenceEquals(_mpv, mpv) || ContentId != contentId)
                return;

            mpv.SendScriptMessage(
                "osc-set-chapter-thumbnail",
                chapterIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                rawPath,
                width.ToString(System.Globalization.CultureInfo.InvariantCulture),
                height.ToString(System.Globalization.CultureInfo.InvariantCulture),
                checked(width * 4).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Chapter thumbnail overlay load failed: {ex.Message}");
        }
        finally
        {
            _chapterThumbnailRequests.TryRemove(chapterIndex, out _);
        }
    }

    private void ClearChapterThumbnailOverlayCache()
    {
        var cts = Interlocked.Exchange(ref _chapterThumbnailCts, null);
        cts?.Cancel();
        cts?.Dispose();
        _chapterThumbnailRequests.Clear();
        _mpv?.SendScriptMessage("osc-clear-chapter-thumbnail");

        string[] files;
        lock (_chapterThumbnailFileLock)
        {
            files = [.. _chapterThumbnailRawFiles];
            _chapterThumbnailRawFiles.Clear();
        }
        if (files.Length == 0)
            return;

        _ = Task.Run(() =>
        {
            foreach (var file in files)
            {
                try { File.Delete(file); }
                catch { }
            }
        });
    }

    private void SendMarkersToOsc()
    {
        lock (_markerDetailsGate)
        {
        if (_mpv == null || _playbackManager?.WatchDetail == null) return;
        var wd = _playbackManager.WatchDetail;

        var markers = new
        {
            content_id = ContentId ?? wd.ContentId,
            file_id = _playbackManager.CurrentSession?.MediaFileId ?? 0,
            load_generation = Volatile.Read(ref _fileLoadGeneration),
            play_generation = Volatile.Read(ref _playRequestGeneration),
            reset_auto_skip = _autoSkipMarkerIdentity.ShouldResetFor(ContentId),
            marker_segments = CurrentMarkerVersion?.MarkerSegments?.Where(segment => segment is not null).ToArray(),
            intro_start = MarkerTimingFor("intro")?.Start ?? 0,
            intro_end = MarkerTimingFor("intro")?.End ?? 0,
            recap_start = MarkerTimingFor("recap")?.Start ?? 0,
            recap_end = MarkerTimingFor("recap")?.End ?? 0,
            credits_start = MarkerTimingFor("credits")?.Start ?? 0,
            credits_end = MarkerTimingFor("credits")?.End ?? 0,
            preview_start = MarkerTimingFor("preview")?.Start ?? 0,
            preview_end = MarkerTimingFor("preview")?.End ?? 0
        };

        var json = System.Text.Json.JsonSerializer.Serialize(markers);
        _mpv.SendScriptMessage("osc-set-markers", json);
        SendMarkerDetailsToOsc();
        }
    }

    private async Task SendAutoSkipSettingsToOscAsync(CancellationToken ct)
    {
        // Autoplay belongs to playback, not this cancellable initializer: a
        // refused replan can retire initialization without another FILE_LOADED.
        _ = RefreshCreditsAutoPlayPreferenceAsync(_authorityLifetimeCts.Token);
        _ = RefreshNextUpPromptSecondsAsync(_authorityLifetimeCts.Token, reset: true);
        _ = RefreshMarkerDetailsPreferencesAsync(ct);
        await RefreshSeekPreferencesAsync(ct);
        var authority = _activeAuthority;
        var identity = authority.SettingsApi.CaptureSettingsIdentityContext();
        var profileId = identity.Identity.ProfileId;
        var mpv = _mpv;
        var play = Volatile.Read(ref _playRequestGeneration);
        var file = Volatile.Read(ref _fileLoadGeneration);
        var revision = Volatile.Read(ref _autoSkipSettingsRevision);
        var settings = new ContractEffectiveSettingsResponse();
        var fallback = new AutoSkipSettings();

        if (!string.IsNullOrWhiteSpace(profileId))
        {
            try
            {
                settings = await authority.SettingsApi.GetContractEffectiveSettingsAsync(identity,
                    [AutoSkipIntroSettingKey, AutoSkipCreditsSettingKey, AutoSkipRecapSettingKey], ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogToFile("state_trace.txt", $"Auto-skip settings unavailable: {ex.GetType().Name}");
            }

            if (settings.Settings.Count < 3)
            {
                try
                {
                    var profiles = await authority.SettingsApi.GetProfilesAsync(ct).ConfigureAwait(false);
                    var profile = profiles.Profiles.FirstOrDefault(item => item.Id == profileId);
                    fallback = new(profile?.AutoSkipIntro == true, profile?.AutoSkipRecap == true,
                        profile?.AutoSkipCredits == true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    LogToFile("state_trace.txt", $"Auto-skip profile settings unavailable: {ex.GetType().Name}");
                }
            }

            try
            {
                var mode = await authority.SettingsApi.GetContractEffectiveSettingsAsync(identity,
                    [IntroSkipModeKey], ct).ConfigureAwait(false);
                settings.Settings.AddRange(mode.Settings);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* Older servers resolve intro mode from the legacy flag. */ }
        }

        lock (_autoSkipSettingsGate)
        {
            ct.ThrowIfCancellationRequested();
            if (_closing || mpv == null || !ReferenceEquals(mpv, _mpv) ||
                !ReferenceEquals(authority, _activeAuthority) || !authority.SettingsApi.IsCurrentSettingsIdentityContext(identity) ||
                revision != _autoSkipSettingsRevision || play != Volatile.Read(ref _playRequestGeneration) ||
                file != Volatile.Read(ref _fileLoadGeneration)) return;
            PublishAutoSkipSettings(mpv, ReadAutoSkipSettings(settings, fallback), play, file);
        }
    }

    private void SendQualityInfoToOsc() => PublishOscQuality(labelsOnly: false);

    private void PublishOscQuality(bool labelsOnly)
    {
        if (_mpv == null || _playbackManager?.WatchDetail == null || _playbackManager.CurrentSession == null) return;

        var wd = _playbackManager.WatchDetail;
        var session = _playbackManager.CurrentSession;

        var files = _tvProgram != null ? Versions : wd.Versions ?? [];
        var hasEditions = PlaybackQualityMenuModel.HasEditions(files);
        var versions = files.Select(v => new Dictionary<string, object?>
        {
            ["file_id"] = v.FileId,
            ["label"] = PlaybackQualityMenuModel.SourceFileLabel(v, hasEditions),
            ["resolution"] = v.Resolution ?? ""
        }).ToArray();

        // A locale change is not a switch acknowledgement or a new native menu scope.
        if (labelsOnly)
        {
            _mpv.SendScriptMessage("osc-set-quality-info", JsonSerializer.Serialize(new { versions }), "labels");
            return;
        }

        var info = new Dictionary<string, object?>
        {
            ["versions"] = versions,
            ["active_file_id"] = session.MediaFileId,
            ["requested_file_id"] = _requestedMediaFileId ?? session.MediaFileId,
            ["active_quality"] = SelectedQualityMenuId,
            // Names the gear when the plan lights no menu entry ("4K" for a 2160p preference).
            ["quality_preference"] = PlaybackQualityPreferences.Normalize(SelectedQualityIntent),
            ["qualities"] = session.ProtocolVersion >= 3
                ? AvailableQualities.Select(quality => new Dictionary<string, object?>
                {
                    ["id"] = quality.Label,
                    ["label"] = quality.DisplayName ?? quality.Label,
                    ["height"] = quality.Height,
                    ["bitrate_kbps"] = quality.BitrateKbps,
                    ["preserves_source"] = quality.PreservesSource,
                }).ToArray()
                : null,
        };

        var json = System.Text.Json.JsonSerializer.Serialize(info);
        _mpv.SendScriptMessage("osc-set-quality-info", json);
        PublishNativeMenuScopes();
    }

    // ── Video window events ────────────────────────────────────────────

    private void WireVideoWindowEvents()
    {
        if (_videoWindow == null) return;

        _videoWindow.EscapeRequested += () =>
        {
            if (_videoWindow.IsFullscreen)
            {
                _videoWindow.ExitFullscreen();
                // The state transition is queued to the XAML thread, but the
                // OSC lives in the native popup and should repaint immediately.
                PublishFullscreenVisualState(false);
                // Dispatch to UI thread for XAML state updates
                App.MainWindowInstance?.DispatcherQueue?.TryEnqueue(() => SetState(PlayerState.Expanded));
            }
            else if (State == PlayerState.PictureInPicture)
            {
                App.MainWindowInstance?.DispatcherQueue?.TryEnqueue(
                    () => SetState(PlayerState.Expanded));
            }
            else
            {
                _videoWindow.Hide();
                // Run CloseAsync on UI thread so SetState(Idle) updates XAML properly
                App.MainWindowInstance?.DispatcherQueue?.TryEnqueue(() => _ = CloseAsync());
            }
        };
        _videoWindow.MinimizeRequested += () =>
        {
            App.MainWindowInstance?.DispatcherQueue?.TryEnqueue(() => Minimize());
        };
        _videoWindow.ExpandRequested += () =>
        {
            App.MainWindowInstance?.DispatcherQueue?.TryEnqueue(() =>
            {
                if (_postRollActive && !_postRollVideoEnded)
                    ReturnFromPostRollPreview();
                else
                    Expand();
            });
        };
        _videoWindow.FullscreenToggleRequested += () =>
        {
            if (_videoWindow.IsFullscreen)
            {
                _videoWindow.ExitFullscreen();
                PublishFullscreenVisualState(false);
                App.MainWindowInstance?.DispatcherQueue?.TryEnqueue(() => SetState(PlayerState.Expanded));
            }
            else
            {
                _videoWindow.EnterFullscreen();
                var enteredFullscreen = _videoWindow.SynchronizeFullscreenState();
                PublishFullscreenVisualState(enteredFullscreen);
                App.MainWindowInstance?.DispatcherQueue?.TryEnqueue(
                    () => SetState(enteredFullscreen ? PlayerState.Fullscreen : PlayerState.Expanded));
            }
        };
    }


    // ── Script message dispatch (Lua → Host) ─────────────────────────────

    private void OnScriptMessage(string[] args)
    {
        if (args.Length == 0) return;
        // Only handle silo-* messages (Lua→Host intents).
        // Ignore echo-back of host→Lua messages (osc-mouse-move etc.) to avoid flooding.
        if (!args[0].StartsWith("silo-")) return;

        // A dragged marker handle reports many times a second.
        if (args[0] != "silo-marker-edge")
            LogToFile("state_trace.txt", $"ScriptMessage received: {args[0]} thread={Environment.CurrentManagedThreadId}");

        var dispatch = App.MainWindowInstance?.DispatcherQueue ?? _nativeMenuDispatcher;
        if (dispatch == null) return;
        if (args[0].StartsWith("silo-live-", StringComparison.Ordinal))
        {
            dispatch.TryEnqueue(() => OnLiveScriptMessage(args));
            return;
        }

        if (_tvProgram != null && NotOfAProgram.Contains(args[0])) return;

        switch (args[0])
        {
            case "silo-native-subtitle-open":
            case "silo-native-audio-open":
            case "silo-native-quality-open":
            case "silo-native-chapters-open":
            case "silo-native-more-open":
            case "silo-native-party-open":
            case "silo-native-speed-open":
                if (PlaybackMenuRequest.TryParse(args, out var menuRequest))
                    dispatch.TryEnqueue(() => _ = HandleNativeMenuOpenAsync(menuRequest));
                break;
            case "silo-native-menu-input":
                if (args.Length == 4)
                    dispatch.TryEnqueue(() => HandleNativeMenuInput(args[1], args[2], args[3]));
                break;
            case "silo-companion-metrics":
            case "silo-companion-toggle":
            case "silo-companion-chip":
            case "silo-companion-close":
            case "silo-companion-back":
            case "silo-companion-back-dismiss":
                dispatch.TryEnqueue(() => HandleCompanionMessage(args));
                break;
            case "silo-marker-edit-toggle":
            case "silo-marker-edge":
            case "silo-marker-cursor":
                dispatch.TryEnqueue(() => HandleMarkerMessage(args));
                break;
            case "silo-stats-panel-rows":
                if (args.Length == 3)
                    dispatch.TryEnqueue(() => AnnouncePlaybackInfoRows(args[1], args[2]));
                break;
            case "silo-buffering-lower":
                dispatch.TryEnqueue(() => _ = LowerBufferingQualityAsync());
                break;
            case "silo-buffering-restore":
                dispatch.TryEnqueue(() => _ = RestoreBufferingQualityAsync());
                break;
            case "silo-buffering-keep":
                dispatch.TryEnqueue(KeepBufferingQuality);
                break;
            case "silo-buffering-obscured":
                dispatch.TryEnqueue(() => SetBufferingPillObscured(args.Length > 1 && args[1] == "true"));
                break;
            case "silo-exit":
                if (State == PlayerState.Idle) return; // Prevent duplicate close
                dispatch.TryEnqueue(() => _ = CloseAsync());
                break;
            case "silo-playback-retry":
                dispatch.TryEnqueue(() => _ = RetryPlaybackFromTerminalAsync());
                break;
            case "silo-playback-switch-automatic":
                dispatch.TryEnqueue(() => _ = SwitchToAutomaticFromTerminalAsync());
                break;
            case "silo-fullscreen-toggle":
                dispatch.TryEnqueue(ToggleFullscreenFromOsc);
                break;
            case "silo-escape-unhandled":
                dispatch.TryEnqueue(HandleUnhandledPlaybackEscape);
                break;
            case "silo-pip-toggle":
                dispatch.TryEnqueue(() =>
                {
                    if (State == PlayerState.PictureInPicture)
                        SetState(PlayerState.Expanded);
                    else
                        EnterPictureInPicture();
                });
                break;
            case "silo-minimize":
                dispatch.TryEnqueue(Minimize);
                break;
            case "silo-subtitle-select":
                if (args.Length > 1 && int.TryParse(args[1], out var subIdx))
                {
                    dispatch.TryEnqueue(() => _ = SelectSubtitleByServerIndexAsync(subIdx));
                }
                break;
            case "silo-subtitle-cycle":
                dispatch.TryEnqueue(() => CycleSubtitle(forward: args.Length > 1 && args[1] == "forward"));
                break;
            case "silo-subtitle-search":
                dispatch.TryEnqueue(() => _ = ShowSubtitleSearchDialogAsync());
                break;
            case "silo-subtitle-offset":
                if (args.Length > 1 && int.TryParse(args[1], out var subtitleOffset))
                    _subtitleDispatcher?.TryEnqueue(() => _ = SetSubtitleOffsetAsync(subtitleOffset));
                break;
            case "silo-subtitle-appearance":
                dispatch.TryEnqueue(() => _ = ShowSubtitleAppearanceDialogAsync());
                break;
            case "silo-subtitle-ai":
                dispatch.TryEnqueue(() => _ = ShowSubtitleAiDialogAsync());
                break;
            case "silo-report-problem":
                dispatch.TryEnqueue(() => _ = ShowReportIssueDialogAsync());
                break;
            case "silo-subtitle-sync":
            case "silo-subtitle-reset-timing":
                if (args.Length > 1)
                    _ = SubtitleSyncActionAsync(args[1], args[0] == "silo-subtitle-sync" ? "sync" : "reset");
                break;
            case "silo-subtitle-sync-reload":
                _ = SubtitleSyncActionAsync("", "reload");
                break;
            case "silo-subtitle-sync-refresh":
                _ = SubtitleSyncActionAsync("", "refresh");
                break;
            case "silo-audio-select":
                if (args.Length > 1 && int.TryParse(args[1], out var audioIdx))
                    dispatch.TryEnqueue(() => _ = SwitchAudioTrackAsync(audioIdx));
                break;
            case "silo-version-select":
                if (IsWatchTogetherPlayback) break;
                if (args.Length > 1 && int.TryParse(args[1], out var vFileId))
                {
                    var version = Versions.FirstOrDefault(v => v.FileId == vFileId);
                    if (version != null)
                    {
                        DispatchLegacyPlaybackSwitch(dispatch, quality: false,
                            current => SwitchVersionCoreAsync(version, current));
                    }
                }
                break;
            case "silo-quality-select":
                if (args.Length > 1)
                {
                    var tier = args[1];
                    DispatchLegacyPlaybackSwitch(dispatch, quality: true,
                        current => SwitchQualityTierCoreAsync(tier, acceptSelection: current, alreadyClaimed: true));
                }
                break;
            case "silo-seek-absolute":
                if (args.Length > 1 && double.TryParse(
                        args[1],
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var seekPosition))
                {
                    var forceResume = args.Length > 2 &&
                        bool.TryParse(args[2], out var parsedResume) &&
                        parsedResume;
                    var seekTrigger = args.Length > 3 && args[3] == "automatic"
                        ? PlaybackStartTrigger.Automatic
                        : PlaybackStartTrigger.Viewer;
                    var intent = args.Length > 3 && args[3] is "skip_intro" or "skip_recap" ? args[3] : null;
                    dispatch.TryEnqueue(() => RequestSeek(seekPosition, forceResume, seekTrigger, intent));
                }
                break;
            case "silo-seek-relative":
                if (args.Length > 1 && double.TryParse(
                        args[1],
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var seekDelta))
                {
                    var relativeForceResume = args.Length > 2 &&
                        bool.TryParse(args[2], out var relativeParsedResume) &&
                        relativeParsedResume;
                    dispatch.TryEnqueue(() => RequestUserRelativeSeek(seekDelta, relativeForceResume));
                }
                break;
            case "silo-pause-toggle":
                dispatch.TryEnqueue(RequestUserPauseToggle);
                break;
            case "silo-volume-changed":
                if (args.Length > 1 && double.TryParse(args[1], System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var newVol))
                {
                    dispatch.TryEnqueue(() =>
                    {
                        Volume = Math.Clamp(newVol, 0, 100);
                        SaveVolumeState();
                    });
                }
                break;
            case "silo-next-episode":
                // The in-player Next Episode controls (viewer) or the credits
                // countdown running out (automatic). ContinuePlayingNextAsync
                // applies the still-watching gate to the automatic start.
                if (_closing) break;
                var nextTrigger = args.Length > 1 && args[1] == "automatic"
                    ? PlaybackStartTrigger.Automatic
                    : PlaybackStartTrigger.Viewer;
                var continuingReload = (_switchingContent || IsLoading) && nextTrigger == PlaybackStartTrigger.Viewer;
                // A current viewer can leave a continuing transport reload.
                // Playback-request ownership rejects an outgoing episode's
                // intent once a newer manual preparation has begun, without
                // treating every busy flag as a control blackout (#138).
                if (args.Length <= 2 && (_switchingContent || IsLoading)) break;
                if (args.Length > 2 && (args[2] != ContentId || args.Length < 5 ||
                    !long.TryParse(args[3], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var intentLoad) ||
                    !long.TryParse(args[4], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var intentPlay) ||
                    intentPlay != Volatile.Read(ref _playRequestGeneration) ||
                    (intentLoad != Volatile.Read(ref _fileLoadGeneration) && !continuingReload))) break;
                var nextOwnerContent = ContentId;
                var nextOwnerGeneration = Volatile.Read(ref _playRequestGeneration);
                var nextOwnerLoad = Volatile.Read(ref _fileLoadGeneration);
                LogToFile("state_trace.txt", $"Next Episode requested ({nextTrigger})");
                dispatch.TryEnqueue(() =>
                {
                    if (nextOwnerContent == ContentId && nextOwnerGeneration == Volatile.Read(ref _playRequestGeneration) &&
                        nextOwnerLoad == Volatile.Read(ref _fileLoadGeneration) && !_closing)
                        _ = ContinuePlayingNextAsync(nextTrigger);
                });
                break;
            case "silo-loading-backdrop-request":
                if (args.Length > 3 &&
                    int.TryParse(args[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var coverWidth) &&
                    int.TryParse(args[3], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var coverHeight))
                {
                    var coverKey = args[1];
                    dispatch.TryEnqueue(() => RequestLoadingCoverSize(coverKey, coverWidth, coverHeight));
                }
                break;
            case "silo-prev-episode":
                LogToFile("state_trace.txt", "Previous Episode button clicked");
                dispatch.TryEnqueue(() => _ = PlayPreviousEpisodeAsync());
                break;
            case "silo-next-episode-still-request":
                if (args.Length > 1) _ = LoadCreditsStillAsync(args[1]);
                break;
            case "silo-seek-preview-focus":
                if (args.Length > 2) OnSeekPreviewFocus(args[1], args[2]);
                break;
            case "silo-chapter-thumbnail-request":
                if (args.Length > 1 && int.TryParse(args[1], out var chapterIndex))
                    _ = LoadChapterThumbnailForOscAsync(chapterIndex);
                break;
            case "silo-watch-party-action":
                if (args.Length > 1)
                {
                    var action = args[1];
                    dispatch.TryEnqueue(() => InvokeSubscribersSafely(
                        WatchTogetherActionRequested,
                        action,
                        nameof(WatchTogetherActionRequested)));
                }
                break;
            case "silo-cursor-hidden":
                dispatch.TryEnqueue(() => _videoWindow?.SetCursorVisible(false));
                break;
            case "silo-cursor-visible":
                dispatch.TryEnqueue(() => _videoWindow?.SetCursorVisible(true));
                break;
        }
    }

    // Preserve the existing entry point; scoped selections use the guarded core.
    private Task SwitchQualityTierAsync(string tierId, PlaybackBufferingReplan? bufferingReplan = null,
        PlaybackStartResponse? bufferingExpectedSession = null)
        => SwitchQualityTierCoreAsync(tierId, bufferingReplan, bufferingExpectedSession);

    private async Task SwitchQualityTierCoreAsync(string tierId, PlaybackBufferingReplan? bufferingReplan = null,
        PlaybackStartResponse? bufferingExpectedSession = null, Func<bool>? acceptSelection = null, bool alreadyClaimed = false)
    {
        if (_playbackTerminalState != null) return;
        if (acceptSelection != null && !acceptSelection()) return;
        var authority = _activeAuthority;
        var manager = _playbackManager;
        if (_mpv == null || manager == null) return;
        var selectionContext = authority.ApiClient.CaptureIdentityContext();
        var selectionMpv = _mpv;
        var selectionContent = ContentId;
        var selectionPlayGeneration = Volatile.Read(ref _playRequestGeneration);
        var admitted = false;
        var selectionFileGeneration = Volatile.Read(ref _playbackFileGeneration);
        var loadingOwner = _playbackCts;
        using var switchCts = CancellationTokenSource.CreateLinkedTokenSource(loadingOwner?.Token ?? CancellationToken.None, _authorityLifetimeCts.Token);
        var ct = switchCts.Token;
        bool CurrentSwitch() => !ct.IsCancellationRequested && !_closing && !manager.CurrentSessionEnded &&
            _playbackTerminalState == null && ReferenceEquals(authority, _activeAuthority) && authority.ApiClient.IsCurrentIdentityContext(selectionContext) &&
            ReferenceEquals(manager, _playbackManager) && ReferenceEquals(selectionMpv, _mpv) && selectionContent == ContentId &&
            (admitted || selectionPlayGeneration == Volatile.Read(ref _playRequestGeneration)) &&
            selectionFileGeneration == Volatile.Read(ref _playbackFileGeneration);
        await using var drain = BeginPlaybackSwitchDrain(preemptSubtitleReplan: !alreadyClaimed && bufferingReplan == null);
        if (!await DrainBeforePlaybackSwitchAsync(ct, drain) ||
            !CurrentSwitch() || (acceptSelection != null && !acceptSelection())) return;
        if (bufferingExpectedSession != null && !ReferenceEquals(bufferingExpectedSession, manager.CurrentSession)) return;
        _offeredRoomQuality = _offeredFromQuality = null;
        _mpv?.SendScriptMessage("osc-room-quality-offer", "");
        var inheritedGrant = bufferingReplan == null ? PendingSubtitleGrant(drain?.Preemption) : null;
        var wasPaused = inheritedGrant?.PauseIntent ?? CaptureUserPausedState();
        bool PauseIntent() { lock (_playbackBusyLock) return inheritedGrant?.PauseIntent ?? wasPaused; }
        var currentPos = CurrentMediaPosition;
        if (bufferingReplan == null)
        {
            lock (_bufferingGate) { _bufferingController?.QualityPicked(); PublishBufferingPillCore(); }
            manager.KeptBufferingEstimateKbps = null;
        }

        // The session has ended; there is nothing to switch.
        var survivingSession = manager.CurrentSession;
        if (survivingSession is null) return;
        var reconcileSubtitles = false;
        CloseNativeActionMenuForPlaybackSwitch();
        admitted = true;
        using var hold = HoldEpisodeClose();
        var busyOwner = BeginPlaybackBusy(claimState: () =>
        {
            _qualitySwitchActive = true;
            if (inheritedGrant != null) inheritedGrant.Revision = _playbackBusyRevision;
        }) with { FollowFile = true };
        if (!_sessionHasFramed && loadingOwner != null)
            App.MainWindowInstance?.ShowLoadingOverlay(loadingOwner);
        try
        {
            var quality = tierId.ToLowerInvariant() switch
            {
                "420p" => "480p",
                _ => tierId,
            };
            var session = bufferingReplan == null
                ? await manager.ReplanQualityAsync(quality, currentPos, ct).ConfigureAwait(false)
                : await manager.ReplanBufferingQualityAsync(bufferingReplan, currentPos, ct, bufferingExpectedSession).ConfigureAwait(false);
            if (inheritedGrant != null)
                lock (_playbackBusyLock) inheritedGrant.AdoptedSession = session;
            busyOwner = busyOwner with { Session = session };
            if (!CurrentSwitch() || !ResumePlaybackBusy(busyOwner)) return;
            var version = Versions.FirstOrDefault(v => v.FileId == session.MediaFileId)
                ?? throw new InvalidOperationException("No active version is available for the quality switch.");
            var streamUrl = manager.StreamUrl
                ?? throw new InvalidOperationException("No stream URL was returned for the quality switch.");
            var prepared = await PreparePlaybackTransportAsync(
                session,
                version,
                streamUrl,
                currentPos,
                ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!CurrentSwitch() || !ResumePlaybackBusy(busyOwner) ||
                !ReferenceEquals(manager.CurrentSession, session))
                return;
            PlayMethod = session.PlayMethod;
            ApplyPreparedTransport(prepared);
            BeginOwnedMpvLoad(prepared, restorePaused: PauseIntent(),
                acceptLoad: generation =>
                {
                    selectionFileGeneration = generation;
                    busyOwner = busyOwner with { FileGeneration = generation };
                },
                acceptBusy: owner => busyOwner = owner);
            if (!CurrentSwitch()) return;
            // Show the quality actually accepted by the server, including
            // any fallback; a requested tier is not proof of delivery.
            _activeQualityTier = session.ActiveQuality;
            _mpv?.SendScriptMessage("osc-set-active-quality", SelectedQualityMenuId, PlaybackQualityPreferences.Normalize(SelectedQualityIntent));
            SendQualityInfoToOsc();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            LogToFile("state_trace.txt", "Protocol-v3 quality switch canceled");
        }
        catch (OperationCanceledException) when (bufferingReplan != null &&
            !ReferenceEquals(bufferingExpectedSession, manager.CurrentSession) &&
            !OwnsPlaybackBusy(busyOwner with { Session = manager.CurrentSession }))
        { LogToFile("state_trace.txt", "Buffering quality action superseded by another plan."); }
        catch (Exception ex)
        {
            if (!CurrentSwitch()) return;
            // A pending subtitle Off can adopt a track_change plan before the
            // quality_change fails. Follow that plan, but release/recover only
            // if this operation still owns the busy revision and playback.
            var intermediatePlanAccepted = !ReferenceEquals(busyOwner.Session, manager.CurrentSession);
            busyOwner = busyOwner with { Session = manager.CurrentSession };
            var released = ReleasePlaybackBusy(busyOwner, () =>
            {
                _qualitySwitchActive = false;
                if (!CurrentSwitch()) return;
                LogToFile("player_quality_switch_error.txt", ex.ToString());
                var (title, detail) = DescribePlaybackError(ex);
                ErrorMessage = detail;
                if (intermediatePlanAccepted)
                {
                    _prematureEofRecoveryActive = true;
                    SetSwitchingContent(true);
                    IsLoading = true;
                    ShowNotice("Reconnecting playback",
                        "The quality switch was interrupted. Restoring playback from your current position…", "warning");
                    _ = RunStreamRecoveryAsync(currentPos, "quality-switch-failed", manager, PauseIntent(),
                        loadingOwner?.Token ?? CancellationToken.None);
                }
                else
                {
                    ShowNotice(title, detail, "error");
                    _mpv?.SendScriptMessage("osc-set-active-quality", SelectedQualityMenuId, PlaybackQualityPreferences.Normalize(SelectedQualityIntent));
                    SendQualityInfoToOsc();
                    reconcileSubtitles = true;
                }
            }, rejectedSwitch: ReferenceEquals(survivingSession, manager.CurrentSession));
            if (released != null && loadingOwner != null)
                App.MainWindowInstance?.HideLoadingOverlay(loadingOwner,
                    collapse => RunIfBusyReleaseCurrent(released, collapse));
            if (reconcileSubtitles && CurrentSwitch())
                await ReconcileDeferredSubtitleSelectionAsync(manager, survivingSession);
        }
        finally
        {
            if (!CurrentSwitch())
            {
                // Cancellation/identity retirement can also follow the first
                // adoption. The revision check still protects any successor.
                if (ReferenceEquals(manager, _playbackManager))
                    busyOwner = busyOwner with { Session = manager.CurrentSession };
                var released = ReleasePlaybackBusy(busyOwner, () => _qualitySwitchActive = false);
                if (released != null && loadingOwner != null)
                    App.MainWindowInstance?.HideLoadingOverlay(loadingOwner,
                        collapse => RunIfBusyReleaseCurrent(released, collapse));
            }
        }
    }

    private async Task ShowSubtitleSearchDialogAsync(PlaybackMenuRequest? nativeRequest = null)
    {
        RetireNativeMenus();
        var session = _playbackManager?.CurrentSession;
        var mainWindow = App.MainWindowInstance;
        if (session == null || mainWindow?.Content?.XamlRoot == null)
            return;

        var snapshot = CapturePlaybackUiSnapshot();
        // Official #6024: the search opens on the viewer's subtitle language for this title (the watch response's effective value, else
        // the profile's), as the web player's does, not on whichever subtitle track is listed first.
        var preferredLanguage = _playbackManager?.WatchDetail?.EffectiveSubtitleLanguage;
        if (string.IsNullOrWhiteSpace(preferredLanguage))
            preferredLanguage = (_initialSubtitleProfile ?? _authService.SelectedProfile)?.SubtitleLanguage;
        var changed = false;
        long? downloadedSubtitleId = null;
        Func<bool>? activation = null;
        var dialog = new SiloPlayer.Controls.SubtitleSearchDialog(_activeAuthority, session.MediaFileId, preferredLanguage);
        dialog.SubtitleDownloadStarted += () => activation = BeginSubtitleActivationIntent();
        dialog.SubtitleDownloaded += subtitleId =>
        {
            changed = true;
            downloadedSubtitleId = subtitleId;
        };

        RetireNativeMenus();
        if (!await _playbackDialogGate.WaitAsync(0))
        {
            PublishNativeMenuScopes();
            return;
        }
        var restorePlayerInput = false;
        try
        {
            restorePlayerInput = await PlaybackDialogHost.ShowAsync(
                _videoWindow?.Hwnd ?? IntPtr.Zero,
                async (xamlRoot, hostHwnd) =>
                {
                    dialog.XamlRoot = xamlRoot;
                    dialog.HostWindowHandle = hostHwnd;
                    if (snapshot.IsCurrent())
                        await ShowOwnedSubtitleDialogAsync(dialog, snapshot, hostHwnd);
                }, PlaybackDialogHost.IsForegroundOwnedBy(_videoWindow?.Hwnd ?? IntPtr.Zero), snapshot.IsCurrent);
        }
        finally
        {
            _playbackDialogGate.Release();
            RestorePlaybackUiSnapshot(snapshot, restorePlayerInput);
            NotifySubtitleDialogClosed(snapshot, nativeRequest);
            PublishNativeMenuScopes();
        }

        if (!changed || !snapshot.IsCurrent() || _closing || !ReferenceEquals(session, _playbackManager?.CurrentSession))
            return;

        // The refresh-and-select path snapshots the live state at the actual
        // attachment boundary. Do not restore the older dialog-open position:
        // playback is intentionally allowed to continue behind the modal.
        await RefreshSubtitlesAfterAiForOwnerAsync(session.MediaFileId, downloadedSubtitleId, null,
            mayActivate: activation, isCurrent: snapshot.IsCurrent);
        if (snapshot.IsCurrent() && downloadedSubtitleId is > 0 && _subtitleSyncCts is { } syncOwner)
            await ReadSubtitleSyncAsync("stored-" + downloadedSubtitleId.Value, syncOwner.Token, watch: true);
    }

    private async Task ShowSubtitleAppearanceDialogAsync(PlaybackMenuRequest? nativeRequest = null)
    {
        RetireNativeMenus();
        var mainWindow = App.MainWindowInstance;
        if (mainWindow?.Content?.XamlRoot == null)
            return;

        var snapshot = CapturePlaybackUiSnapshot();
        var dialog = new SiloPlayer.Controls.SubtitleAppearanceDialog(_activeAuthority);
        RetireNativeMenus();
        if (!await _playbackDialogGate.WaitAsync(0))
        {
            PublishNativeMenuScopes();
            return;
        }
        var restorePlayerInput = false;
        try
        {
            restorePlayerInput = await PlaybackDialogHost.ShowAsync(
                _videoWindow?.Hwnd ?? IntPtr.Zero,
                async (xamlRoot, hostHwnd) =>
                {
                    dialog.XamlRoot = xamlRoot;
                    if (snapshot.IsCurrent())
                        await ShowOwnedSubtitleDialogAsync(dialog, snapshot, hostHwnd);
                }, PlaybackDialogHost.IsForegroundOwnedBy(_videoWindow?.Hwnd ?? IntPtr.Zero), snapshot.IsCurrent);
        }
        finally
        {
            _playbackDialogGate.Release();
            RestorePlaybackUiSnapshot(snapshot, restorePlayerInput);
            NotifySubtitleDialogClosed(snapshot, nativeRequest);
            PublishNativeMenuScopes();
        }
    }

    private void HandleUnhandledPlaybackEscape()
    {
        if (BufferingQualityPill is "prompt" or "undo") { KeepBufferingQuality(); return; }
        // A docked channel goes back to the player; only there does Escape leave it.
        if (IsLiveDocked) { Expand(); return; }
        if (_videoWindow == null || State == PlayerState.Idle)
            return;

        if (_videoWindow.IsFullscreen)
        {
            _videoWindow.ExitFullscreen();
            PublishFullscreenVisualState(false);
            SetState(PlayerState.Expanded);
            return;
        }

        // The browser WebUI returns the video to its playback page when the
        // native PiP surface is dismissed. Escape/controller Back should do
        // the same here instead of terminating the playback session.
        if (State == PlayerState.PictureInPicture)
        {
            SetState(PlayerState.Expanded);
            return;
        }

        // Escape never throws marker edits away: it takes the keyboard to their panel.
        if (FocusMarkerEditor()) return;

        _videoWindow.Hide();
        _ = CloseAsync();
    }

    private async Task ShowSubtitleAiDialogAsync(PlaybackMenuRequest? nativeRequest = null)
    {
        RetireNativeMenus();
        var mainWindow = App.MainWindowInstance;
        if (mainWindow == null)
            return;

        var snapshot = CapturePlaybackUiSnapshot();
        RetireNativeMenus();
        if (!await _playbackDialogGate.WaitAsync(0))
        {
            PublishNativeMenuScopes();
            return;
        }
        var restorePlayerInput = false;
        try
        {
            restorePlayerInput = await PlaybackDialogHost.ShowAsync(
                _videoWindow?.Hwnd ?? IntPtr.Zero,
                (xamlRoot, hostHwnd) => mainWindow.ShowSubtitleAiDialogAsync(xamlRoot, snapshot.IsCurrent, PlaybackDialogHost.IsForegroundOwnedBy(hostHwnd),
                    dialog => ShowOwnedSubtitleDialogAsync(dialog, snapshot, hostHwnd)),
                PlaybackDialogHost.IsForegroundOwnedBy(_videoWindow?.Hwnd ?? IntPtr.Zero), snapshot.IsCurrent);
        }
        finally
        {
            _playbackDialogGate.Release();
            RestorePlaybackUiSnapshot(snapshot, restorePlayerInput);
            NotifySubtitleDialogClosed(snapshot, nativeRequest);
            PublishNativeMenuScopes();
        }
    }

    private sealed record PlaybackUiSnapshot(PlaybackAuthorityScope Authority, PlaybackManager? Manager,
        bool WasFullscreen, bool WasPaused, double Position, Func<bool> IsCurrent);

    private PlaybackUiSnapshot CapturePlaybackUiSnapshot()
    {
        var authority = _activeAuthority; var context = authority.ApiClient.CaptureContext();
        var manager = _playbackManager; var session = manager?.CurrentSession; var mpv = _mpv; var video = _videoWindow;
        var generation = Volatile.Read(ref _playRequestGeneration); var file = Volatile.Read(ref _fileLoadGeneration);
        var roomGeneration = Volatile.Read(ref _roomPlaybackGeneration);
        var playbackFile = Volatile.Read(ref _playbackFileGeneration);
        bool Current() => !_closing && ReferenceEquals(authority, _activeAuthority) && authority.ApiClient.IsCurrentContext(context) &&
            ReferenceEquals(manager, _playbackManager) && ReferenceEquals(session, manager?.CurrentSession) &&
            ReferenceEquals(mpv, _mpv) && ReferenceEquals(video, _videoWindow) &&
            generation == Volatile.Read(ref _playRequestGeneration) && file == Volatile.Read(ref _fileLoadGeneration) &&
            roomGeneration == Volatile.Read(ref _roomPlaybackGeneration) && playbackFile == Volatile.Read(ref _playbackFileGeneration);
        return new(authority, manager, video?.IsFullscreen == true, CaptureUserPausedState(), CurrentMediaPosition, Current);
    }

    private void NotifySubtitleDialogClosed(PlaybackUiSnapshot snapshot, PlaybackMenuRequest? request)
    {
        if (request == null) _mpv?.SendScriptMessage("osc-subtitle-dialog-closed");
        else _mpv?.SendScriptMessage("osc-subtitle-dialog-closed", request.OwnerToken,
            request.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture), snapshot.IsCurrent() ? "true" : "false");
    }

    private void RestorePlaybackUiSnapshot(PlaybackUiSnapshot snapshot, bool activatePlaybackSurface)
    {
        if (!snapshot.IsCurrent() || _closing || !ReferenceEquals(snapshot.Authority, _activeAuthority) ||
            !ReferenceEquals(snapshot.Manager, _playbackManager) || State is PlayerState.Idle or PlayerState.Minimized)
            return;

        try
        {
            if (snapshot.WasFullscreen)
            {
                _videoWindow?.EnterFullscreen(activate: activatePlaybackSurface);
                var restored = _videoWindow?.SynchronizeFullscreenState() == true;
                SetState(restored ? PlayerState.Fullscreen : PlayerState.Expanded);
                PublishFullscreenVisualState(restored);
            }
            else
            {
                if (_videoWindow?.IsFullscreen == true)
                    _videoWindow.ExitFullscreen();
                if (State == PlayerState.Fullscreen)
                    SetState(PlayerState.Expanded);
                else
                    _videoWindow?.Show();
                PublishFullscreenVisualState(false);
            }
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Restore player dialog surface failed: {ex.Message}");
            if (State == PlayerState.Fullscreen)
                SetState(PlayerState.Expanded);
            else
                _videoWindow?.Show();
            PublishFullscreenVisualState(_videoWindow?.IsFullscreen == true);
        }

        RestorePlaybackStateAfterSubtitleChange(snapshot.WasPaused, snapshot.Position, allowSeek: false);
    }

    private async Task SendSubtitleAiAvailabilityToOscAsync(CancellationToken ct)
    {
        if (_tvProgram != null) return;
        var authority = _activeAuthority;
        // Capability belongs to the playback identity, not a refreshable read context.
        var context = authority.ApiClient.CaptureIdentityContext();
        var manager = _playbackManager;
        var capabilitySession = manager?.CurrentSession;
        var generation = Volatile.Read(ref _playRequestGeneration);
        var fileGeneration = Volatile.Read(ref _playbackFileGeneration);
        var canTranslateTrack = false;
        var canTranscribeAudio = false;
        try
        {
            var status = await authority.PlaybackApi.GetSubtitleAiStatusAsync(ct);
            var session = _playbackManager?.CurrentSession;
            var currentVersion = session == null
                ? null
                : Versions.FirstOrDefault(version => version.FileId == session.MediaFileId);
            canTranslateTrack = status.Enabled &&
                session?.SubtitleUrls.Any(IsTranslatableSubtitleSource) == true;
            canTranscribeAudio = status.TranscribeEnabled &&
                currentVersion?.AudioTracks?.Count > 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Subtitle AI capability check failed: {ex.Message}");
        }
        if (ct.IsCancellationRequested || !ReferenceEquals(authority, _activeAuthority) ||
            !authority.ApiClient.IsCurrentIdentityContext(context) || !ReferenceEquals(manager, _playbackManager) ||
            !ReferenceEquals(capabilitySession, manager?.CurrentSession) || generation != Volatile.Read(ref _playRequestGeneration) ||
            fileGeneration != Volatile.Read(ref _playbackFileGeneration)) return;
        var capability = new NativeSubtitleAiCapability(authority, context, capabilitySession, fileGeneration, canTranslateTrack, canTranscribeAudio);
        _nativeSubtitleAiCapability = capability;
        _mpv?.SendScriptMessage("osc-set-subtitle-ai-mode", capability.Mode);
    }

    private void ToggleFullscreenFromOsc()
    {
        if (_videoWindow == null) return;
        LogToFile("state_trace.txt", $"ToggleFullscreenFromOsc: currently={_videoWindow.IsFullscreen}");

        if (_videoWindow.IsFullscreen)
        {
            _videoWindow.ExitFullscreen();
            SetState(PlayerState.Expanded);
        }
        else
        {
            _videoWindow.EnterFullscreen();
            var enteredFullscreen = _videoWindow.SynchronizeFullscreenState();
            SetState(enteredFullscreen ? PlayerState.Fullscreen : PlayerState.Expanded);
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private void PositionVideoForMiniBar()
    {
        if (_videoWindow == null) return;
        if (IsAudiobook) { _videoWindow.Hide(); return; }
        if (IsLiveTv) { PositionLiveDockPicture(); return; }
        var mw = App.MainWindowInstance;
        if (mw == null) { _videoWindow.Hide(); return; }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(mw);
        GetWindowRect(hwnd, out var windowRect);

        // Get DPI scale factor (96 = 100%, 144 = 150%, 192 = 200%)
        double dpi = GetDpiForWindow(hwnd);
        double scale = dpi / 96.0;

        // Mini-bar thumbnail: 200x112 logical pixels (16:9), bar height 132
        int thumbW = (int)(200 * scale);
        int thumbH = (int)(112 * scale);
        int thumbX = windowRect.Left + (int)(12 * scale);
        int thumbY = windowRect.Bottom - (int)(132 * scale) + (int)(10 * scale);

        _videoWindow.PositionAt(thumbX, thumbY, thumbW, thumbH);
    }

    public void HandleWindowResize()
    {
        if (IsAudiobook)
            _videoWindow?.Hide();
        else if (_postRollActive && !_postRollVideoEnded)
            _videoWindow?.EnterPostRollPreview();
        else if (_postRollVideoEnded)
            _videoWindow?.Hide();
        else if (State == PlayerState.Minimized)
            PositionVideoForMiniBar();
        else if (State == PlayerState.PictureInPicture)
            _videoWindow?.EnterPictureInPicture();
        else
            _videoWindow?.SynchronizePosition();
    }

    public void HandleWindowMinimized(bool minimized)
    {
        if (State == PlayerState.Idle) return;
        _channel?.SetShown(!minimized);
        if (minimized && State != PlayerState.PictureInPicture)
            _videoWindow?.Hide();
        else if (_postRollActive && !_postRollVideoEnded)
            _videoWindow?.EnterPostRollPreview();
        else if (_postRollVideoEnded)
            // Restoring the owner must keep the finished canvas above video.
            _videoWindow?.Hide();
        else if (!IsAudiobook && (State == PlayerState.Expanded || State == PlayerState.Fullscreen))
            _videoWindow?.Show();
        else if (State == PlayerState.Minimized)
            PositionVideoForMiniBar();
        else if (State == PlayerState.PictureInPicture)
            _videoWindow?.EnterPictureInPicture();
    }

    // ── Close / Dispose ──────────────────────────────────────────────────

    private bool _closing;
    private long _closeGeneration;
    private readonly object _closeTaskGate = new();
    private TaskCompletionSource? _closeCompletion;

    public Task CloseAsync()
    {
        lock (_closeTaskGate)
        {
            if (_closeCompletion is { Task.IsCompleted: false }) return _closeCompletion.Task;
            var completion = _closeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _closing = true;
            RetireNativeMenus();
            _ = CompleteCloseAsync(completion);
            return completion.Task;
        }
    }

    private async Task CompleteCloseAsync(TaskCompletionSource completion)
    {
        try { await CloseCoreAsync(); _closing = false; completion.TrySetResult(); }
        catch (Exception ex) { _closing = false; completion.TrySetException(ex); }
    }

    private async Task CloseCoreAsync()
    {
        Interlocked.Increment(ref _closeGeneration);
        // A canceled program can leave its catalog id beside the previous picture's mpv sample.
        var closingChannel = IsLiveTv;
        await StopLiveChannelAsync();
        EndBufferingQuality();
        var closingAuthority = _activeAuthority;
        await Task.WhenAny(FlushSubtitleOffsetAsync(), Task.Delay(2000));
        ResetSubtitlePreferenceSession();
        ResetVideoPlaybackRateSession();
        _authorityLifetimeCts.Cancel();
        _shuffleController?.Leave();
        ActiveLibraryId = null;

        LogToFile("state_trace.txt", $"CloseAsync called: State={State} _switchingContent={_switchingContent}");
        await CancelAndDrainPlayRequestAsync();
        await CancelAndDrainTransportRestartsAsync();
        var loadingOwner = _playbackCts;
        // A refused room start left _playbackCts empty; its fallback cover is retired here instead.
        RetirePendingRoomSourceFallbackCover();
        Volatile.Write(ref _mpvLoadingOverlayOwner, null);
        CancelPendingFileLoadTimeout();
        CancelPendingLoadedMediaInitialization();
        StopPlaybackStallWatchdog();
        if (State == PlayerState.Fullscreen)
            ExitAnyFullscreen();

        string? closedContentId = ContentId;
        var closingManager = _playbackManager;
        var (closedPosition, closedDuration) = ProgressSample(closingManager, PlaybackRecoveryPosition, CurrentMediaDuration);
        var audiobookProgressTask = IsAudiobook
            ? ReportAudiobookProgressAsync(closedPosition, force: true)
            : Task.CompletedTask;
        var unpublishedRoomPreparation = closingManager?.RoomPreparationPending == true;
        var closingIdentity = ProgressIdentityFor(closingManager);
        var multipartProgress = closingManager?.UsesMultipartTimeline == true;
        var canCompleteMultipartItem = closingManager?.IsFinalMultipartPart == true;
        var sessionStopTask = closingManager != null
            ? closingManager.StopSessionAsync(
                closedPosition > 0 ? ToSessionPosition(closedPosition) : null,
                isPaused: true)
            : Task.CompletedTask;
        var closedFinalSave = Task.WhenAll(sessionStopTask, audiobookProgressTask);
        TrackFinalProgressSave(closedFinalSave, closingIdentity, local: !HasRemoteAuthority);

        // B15 + F4: publish PlaybackProgressUpdated so Home / History /
        // ItemDetail view models reflect the new position without waiting
        // for a full refetch. "Completed" = watched past 90% of duration,
        // matching the webui `isCompleted` heuristic.
        if (!closingChannel && !HasRemoteAuthority && !unpublishedRoomPreparation && !string.IsNullOrEmpty(closedContentId) &&
            (closedPosition > 0 || multipartProgress))
        {
            if (closingIdentity is not { } owner || _localAuthority.ApiClient.IsCurrentIdentityContext(owner))
                _watchDetailFreshness.TrackFinalSave(closedContentId, closedFinalSave,
                    () => closingIdentity is not { } identity || _localAuthority.ApiClient.IsCurrentIdentityContext(identity));
            bool completed = !multipartProgress && closedDuration > 0 && closedPosition >= closedDuration * 0.9;
            try
            {
                WeakReferenceMessenger.Default.Send(
                    new PlaybackProgressUpdated(
                        closedContentId, closedPosition, closedDuration, completed)
                    {
                        Persisted = closedFinalSave, SeriesId = closingManager?.WatchDetail?.SeriesId,
                        Identity = closingIdentity, RefreshServerProgress = multipartProgress,
                        CanCompleteMultipartItem = canCompleteMultipartItem,
                    });
            }
            catch (Exception ex) { LogToFile("state_trace.txt", $"Publish progress event error: {ex.Message}"); }
        }

        FlushVolumeStateOnClose();

        // Clear the next-episode hint BEFORE stopping mpv. _mpv.Stop()
        // fires end-file → _mpvPlaybackEndedHandler which checks
        // NextEpisodeContentId. If it's still set, the handler shows the
        // Playing Next cinematic — wrong when the user manually clicked X
        // to exit. Clearing first ensures the handler takes the natural-end
        // path (CloseAsync dispatch) instead of the next-episode path.
        ClearNextEpisodeHint();
        ClearPlaybackTerminalState();
        StopSubtitleSync();
        ClearLiveSubtitleTranslation(restorePreviousSubtitle: false);
        ClearAudiobookSleepTimer();

        if (!NativePlaybackBlocked) _mpv?.Stop();
        StopDirectStreamProxy();
        StopHlsProxy();

        if (closingManager != null)
        {
            closingManager.ProgressReportingFailed -= OnProgressReportingFailed;
            closingManager.SessionEnded -= OnPlaybackSessionEnded;
            if (ReferenceEquals(_playbackManager, closingManager)) WatchDirectTransport(null);
            if (ReferenceEquals(_playbackManager, closingManager))
                _playbackManager = null;
            if (ReferenceEquals(_playbackProgressOwner?.Manager, closingManager)) _playbackProgressOwner = null;
            _ = FinishClosingSessionAsync(closingManager, sessionStopTask);
        }
        // The book save is tracked with the session stop above. Neither should hold the local player open.
        ContentId = null;
        Title = "";
        Subtitle = null;
        Position = 0;
        Duration = 0;
        IsPaused = true;
        IsLoading = false;
        SetSwitchingContent(false);
        _qualitySwitchActive = false;
        _prematureEofRecoveryActive = false;
        _prematureEofRecoveryPosition = 0;
        _prematureEofLastAttemptMs = 0;
        _prematureEofStreak = 0;
        _activeTransportPlan = null;
        _recoveryPauseIntentOverride = null;
        _timelineOffsetSeconds = 0;
        _transportStartPosition = null;
        _transportDurationSeconds = null;
        _canSeekAnywhere = true;
        _activeQualityTier = "original";
        _requestedMediaFileId = null;
        IsAudiobook = false;
        _completedAudiobook = null;
        AudiobookPosterUrl = null;
        AudiobookAuthor = null;
        AudiobookNarrator = null;
        _audiobookPartOffsetSeconds = 0;
        _audiobookTotalDurationSeconds = 0;
        Interlocked.Exchange(ref _lastAudiobookProgressReportTicks, 0);
        _pendingSubtitleSelection = null;
        _pendingInitialServerSubtitleIndex = null;
        _autoSkipMarkerIdentity.Clear();
        _pendingExplicitInitialSubtitleOwner = null;
        _activeSubtitleServerIndex = -1;
        ClearChapterThumbnailOverlayCache();
        RetireSeekPreviews();
        RetireLoadingCover();
        StopDirectStreamProxy();
        StopHlsProxy();
        DisconnectWebSocket();
        _playbackCts?.Cancel();
        _playbackCts?.Dispose();
        _playbackCts = null;
        ErrorMessage = null;
        Versions = [];

        // Already cleared above (before _mpv.Stop()) but belt-and-suspenders
        // so a subsequent PlayAsync starts from a known-clean state.
        ClearNextEpisodeHint();

        if (loadingOwner != null)
            App.MainWindowInstance?.HideLoadingOverlay(loadingOwner);
        _videoWindow?.Hide();
        SetState(PlayerState.Idle);
        if (!ReferenceEquals(closingAuthority, _localAuthority))
        {
            try { await _pendingProgressSave; } catch { /* Final writes are best effort. */ }
            _activeAuthority = _localAuthority;
            _shuffleController = null;
            _watchDetailPrefetches.Clear();
            _subtitlePreferences = null;
            _subtitleAppearance = null;
            _seekContext = null;
            Interlocked.Increment(ref _seekGeneration);
            RemoteAuthorityEnded?.Invoke(closingAuthority);
        }
        LogToFile("state_trace.txt", "CloseAsync completed");
    }

    private async Task FinishClosingSessionAsync(PlaybackManager manager, Task sessionStopTask)
    {
        try
        {
            await sessionStopTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Stop previous session error: {ex.Message}");
        }
        finally
        {
            manager.Dispose();
        }
    }

    public void Dispose()
    {
        BeginNativeShutdown();
        _settingsService.TextWeightChanged -= OnOscTextWeightChanged;
        if (_channel is { } live) StopLiveChannel(live);
        DetachPlaybackLocalization();
        RetirePendingSubtitleReadyRefresh();
        RetireNativeMenus();
        DisposeCompanion();
        RetireMarkerEditor();
        ResetVideoPlaybackRateSession();
        _volumePersistenceDisposed = true;
        try { _volumeSaveTimer?.Stop(); } catch { /* Dispatcher may be shutting down. */ }
        EndBufferingQuality();
        NetworkInformation.NetworkStatusChanged -= OnPlaybackNetworkChanged;
        _localAuthority.Auth.LoggedOut -= RetireConnectionObservation;
        _localAuthority.Auth.ProfileChanged -= CancelRetiredPlaybackSettings;
        _localAuthority.Auth.UserChanged -= CancelRetiredPlaybackSettings;
        _localAuthority.Auth.LoggedOut -= CancelRetiredPlaybackSettings;
        _localAuthority.PlaybackApi.SubtitlePreferenceChanged -= InvalidateWatchDetail;
        _localAuthority.SettingsApi.LocalProfileSettingChanged -= OnLocalPlaybackSettingChanged;
        _subtitleOffsetDelay?.Cancel();
        _closing = true;
        _authorityLifetimeCts.Cancel();
        CancelPendingPlayRequest();
        CancelPendingTransportRestarts();
        CancelPendingFileLoadTimeout();
        CancelPendingLoadedMediaInitialization();
        StopPlaybackStallWatchdog();
        ClearChapterThumbnailOverlayCache();
        RetireSeekPreviews();
        StopSubtitleSync();
        RetireLoadingCover();
        ClearLiveSubtitleTranslation(restorePreviousSubtitle: false);
        UpdateDisplayWakeLock(false);
        DisconnectWebSocket();
        try { _playbackCts?.Cancel(); } catch (ObjectDisposedException) { }
        _playbackCts?.Dispose();
        _playbackCts = null;

        if (State == PlayerState.Fullscreen)
            ExitAnyFullscreen();

        StopDirectStreamProxy();
        StopHlsProxy();
        if (_playbackManager != null)
        {
            _playbackManager.ProgressReportingFailed -= OnProgressReportingFailed;
            _playbackManager.SessionEnded -= OnPlaybackSessionEnded;
            _playbackManager.Dispose();
            WatchDirectTransport(null);
            _playbackManager = null;
        }
    }

    // ── WebSocket session control ───────────────────────────────────────

    private void ConnectWebSocket()
    {
        var sessionId = _playbackManager?.SessionId;
        var authority = _activeAuthority;
        var client = authority.ApiClient;
        if (sessionId != null && _webSocket is { } current && current.SessionId == sessionId && current.HasAuthority(client))
            return;
        DisconnectWebSocket();
        if (sessionId == null) return;

        var socket = new PlaybackWebSocket(client, authority.PlaybackApi, sessionId);
        socket.CommandReceived += HandleWebSocketCommand;
        socket.EventReceived += HandleWebSocketEvent;
        socket.SessionEnded += OnControlSessionEnded;
        _webSocket = socket;
        _ = Task.Run(async () =>
        {
            try
            {
                await socket.ConnectAsync();
                if (!ReferenceEquals(_webSocket, socket))
                    socket.Disconnect();
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(_webSocket, socket))
                    LogToFile("state_trace.txt", $"WebSocket error: {ex.Message}");
            }
        });
    }

    private void DisconnectWebSocket()
    {
        if (_webSocket != null)
        {
            _webSocket.CommandReceived -= HandleWebSocketCommand;
            _webSocket.EventReceived -= HandleWebSocketEvent;
            _webSocket.SessionEnded -= OnControlSessionEnded;
            _webSocket.Disconnect();
            _webSocket = null;
        }
    }

    private sealed record CapturedAudioPreference(PlaybackAuthorityScope Authority, ApiIdentityContext Owner,
        string Key, AudioPreference Preference, CancellationToken OwnerToken);

    private CapturedAudioPreference? CaptureAudioPreference(int trackIndex, string? language = null)
    {
        var authority = _activeAuthority;
        var key = GetPrefsKey();
        if (string.IsNullOrEmpty(key)) return null;
        var track = ActiveVersion?.AudioTracks?.ElementAtOrDefault(trackIndex);
        return new(authority, authority.ApiClient.CaptureIdentityContext(), key,
            new AudioPreference { AudioTrackIndex = trackIndex, AudioLanguage = track?.Language ?? language,
                TrackSignature = CreateAudioTrackSignature(track) }, _authorityLifetimeCts.Token);
    }

    private async Task PersistAudioPreferenceAsync(CapturedAudioPreference? captured)
    {
        if (captured == null) return;
        bool OwnerIsCurrent() => !captured.OwnerToken.IsCancellationRequested
            && captured.Authority.ApiClient.IsCurrentIdentityContext(captured.Owner);
        var notice = await AudioPreferenceSave.RunAsync(
            () => captured.Authority.CatalogApi.SetAudioPrefsAsync(captured.Owner, captured.Key,
                captured.Preference, captured.OwnerToken),
            OwnerIsCurrent,
            ex => LogToFile("state_trace.txt", $"SetAudioPrefs error: {ex.Message}"));
        // The toast host moves above the video, windowed and fullscreen.
        if (notice != null) App.Services.GetService<ToastService>()?.Error(notice, isCurrent: OwnerIsCurrent);
    }

    private static Core.Models.Catalog.AudioTrackSignature? CreateAudioTrackSignature(AudioTrackInfo? track)
    {
        if (track == null)
            return null;

        return new Core.Models.Catalog.AudioTrackSignature
        {
            Language = track.Language,
            Title = track.Title,
            EmbeddedTitle = track.EmbeddedTitle,
            Codec = track.Codec,
            Layout = track.Layout,
            Channels = Math.Max(0, track.Channels ?? 0),
            Default = track.Default,
        };
    }

    private void HandleWebSocketEvent(PlaybackRealtimeEvent ev)
    {
        switch (ev.Name)
        {
            case "subtitle_sync_updated":
                ApplySubtitleSyncEvent(ev.Payload, timingChanged: false);
                break;
            case "subtitle_timing_changed":
                ApplySubtitleSyncEvent(ev.Payload, timingChanged: true);
                break;
            case "chapter_thumbnail_ready":
                ApplyRealtimeChapterThumbnail(ev.Payload);
                break;
            case "markers_updated":
                ApplyRealtimeMarkersUpdated(ev.Payload);
                break;
            case "subtitle_translation_started":
                ApplySubtitleTranslationStarted(ev.Payload);
                break;
            case "subtitle_translation_cues":
                ApplySubtitleTranslationCues(ev.Payload);
                break;
            case "subtitle_translation_completed":
                ApplySubtitleTranslationCompleted(ev.Payload);
                break;
            case "subtitle_translation_failed":
                ApplySubtitleTranslationFailed(ev.Payload);
                break;
            case "subtitle_ready":
                _ = ApplySubtitleReadyAsync(ev.Payload, ev.SessionId);
                break;
        }
    }

    private void ApplyRealtimeChapterThumbnail(JsonElement payload)
    {
        if (!TryGetPayloadInt(payload, "file_id", out var fileId) ||
            !TryGetPayloadInt(payload, "chapter_index", out var chapterIndex))
            return;

        var session = _playbackManager?.CurrentSession;
        if (session == null || session.MediaFileId != fileId)
            return;

        var thumbnailUrl = TryGetPayloadString(payload, "thumbnail_url");
        if (string.IsNullOrWhiteSpace(thumbnailUrl))
            return;

        var version = Versions.FirstOrDefault(item => item.FileId == fileId);
        var chapter = version?.Chapters?.FirstOrDefault(item => item.Index == chapterIndex);
        if (chapter == null)
            return;

        var thumbnailThumbhash = TryGetPayloadString(payload, "thumbnail_thumbhash");
        if (string.Equals(chapter.ThumbnailUrl, thumbnailUrl, StringComparison.Ordinal) &&
            string.Equals(chapter.ThumbnailThumbhash, thumbnailThumbhash, StringComparison.Ordinal))
            return;

        chapter.ThumbnailUrl = thumbnailUrl;
        chapter.ThumbnailThumbhash = thumbnailThumbhash;

        // The current WebUI patches its active playback version in response to
        // this event. Keep both native player surfaces in sync without
        // recreating the stream or disturbing play/pause state.
        _mpv?.SendScriptMessage(
            "osc-patch-chapter-thumbnail-url",
            chapterIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
            thumbnailUrl);
        InvokeSubscribersSafely(ChaptersChanged, nameof(ChaptersChanged));
    }

    internal void PrepareLiveSubtitleTranslationForOwner(long jobId, int mediaFileId, string language, string label, SubtitleOperationOwner owner)
    {
        if (jobId <= 0 || mediaFileId <= 0 || !owner.IsCurrentForAi) return;
        BeginLiveSubtitleTranslationForOwner(jobId, mediaFileId, language, label, owner);
    }

    private void ApplySubtitleTranslationStarted(JsonElement payload)
    {
        if (!TryGetPayloadLong(payload, "job_id", out var jobId) ||
            !TryGetPayloadInt(payload, "file_id", out var fileId)) return;
        var language = TryGetPayloadString(payload, "language") ?? "";
        var label = TryGetPayloadString(payload, "label");
        BeginLiveSubtitleTranslation(jobId, fileId, language,
            string.IsNullOrWhiteSpace(label) ? "translated" : label);
    }

    private void BeginLiveSubtitleTranslation(long jobId, int fileId, string language, string label)
        => BeginLiveSubtitleTranslationForOwner(jobId, fileId, language, label, null);

    private void BeginLiveSubtitleTranslationForOwner(long jobId, int fileId, string language, string label, SubtitleOperationOwner? owner)
    {
        var session = _playbackManager?.CurrentSession;
        if (owner?.IsCurrentForAi == false || _mpv == null || session == null || session.MediaFileId != fileId) return;
        var activation = _subtitleAiActivation is { } registered && (registered.JobId == jobId || registered.JobId == 0) && registered.MediaFileId == fileId
            ? registered.IsCurrent : CaptureSubtitleActivationIntent();
        if (!activation()) return;

        lock (_subtitleTrackStateLock)
        lock (_liveSubtitleLock)
        {
            if (_acceptedSubtitleAiJobs.TryGetValue(jobId, out var reported) && reported.Failed && reported.Owner.IsCurrentForAi) return;
            if (_liveSubtitleJobId == jobId)
            {
                if (_liveSubtitleOperationOwner == null && owner != null) _liveSubtitleOperationOwner = owner;
                return;
            }
            // Realtime-started jobs need the same lifetime/choice receipt as
            // dialog-started jobs; a completion must not capture a newer pick.
            owner ??= _playbackManager?.CurrentSession is { } activeSession && activeSession.MediaFileId == fileId
                ? CaptureSubtitleOperationOwner(activeSession) : null;
            if (owner == null) return;
            if (!owner.IsCurrentForAi || !owner.HasCurrentSubtitleChoice) return;
            ClearLiveSubtitleTranslationLocked(restorePreviousSubtitle: true);
            _liveSubtitleJobId = jobId;
            _liveSubtitleActivation = activation;
            _liveSubtitleOperationOwner = owner;
            _liveSubtitleFileId = fileId;
            _liveSubtitleFileLoadGeneration = Volatile.Read(ref _fileLoadGeneration);
            _liveSubtitleCues.Clear();
            _preLiveSubtitleSid = Math.Max(0, (int)Math.Round(_mpv.GetPropertyDouble("sid")));
            _resumeAfterLiveSubtitleBuffer = !_mpv.IsPaused;
            if (_resumeAfterLiveSubtitleBuffer)
                _mpv.Pause();

            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SiloPlayer", "live-subtitles");
            Directory.CreateDirectory(folder);
            _liveSubtitlePath = Path.Combine(folder, LiveSubtitleFile.NameFor(session.SessionId, jobId));
            WriteLiveSubtitleFileLocked();

            SendTranslationBufferingState(true, label);

            _liveSubtitleResumeCts = new CancellationTokenSource();
            var timeoutToken = _liveSubtitleResumeCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), timeoutToken).ConfigureAwait(false);
                    ResumeAfterLiveSubtitleBuffer(jobId);
                }
                catch (OperationCanceledException) { }
            });
        }
    }

    private void ApplySubtitleTranslationCues(JsonElement payload)
    {
        if (!TryGetPayloadLong(payload, "job_id", out var jobId) ||
            !payload.TryGetProperty("cues", out var cuesElement) ||
            cuesElement.ValueKind != JsonValueKind.Array) return;

        var receivedCue = false;
        // Use the same add gate as sidecars and corrected cues: their SID
        // discovery/rollback must never claim this live track.
        lock (_subtitleAddGate)
        lock (_subtitleTrackStateLock)
        lock (_liveSubtitleLock)
        {
            if (!TryRetainLiveSubtitleTranslationLocked(jobId) || _mpv == null || string.IsNullOrWhiteSpace(_liveSubtitlePath) ||
                _liveSubtitleActivation?.Invoke() == false) return;
            foreach (var cueElement in cuesElement.EnumerateArray())
            {
                if (!cueElement.TryGetProperty("start", out var startEl) || !startEl.TryGetDouble(out var start) ||
                    !cueElement.TryGetProperty("end", out var endEl) || !endEl.TryGetDouble(out var end) ||
                    !cueElement.TryGetProperty("text", out var textEl)) continue;
                var text = textEl.GetString();
                if (string.IsNullOrWhiteSpace(text) || end <= start) continue;
                _liveSubtitleCues.Add(new LiveSubtitleCue(start, end, text));
                receivedCue = true;
            }
            if (!receivedCue) return;

            _liveSubtitleCues.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            WriteLiveSubtitleFileLocked();
            // Keep collecting cues during reloads, without attaching to an outgoing file.
            if (!_switchingContent && !IsLoading && _liveSubtitleOperationOwner?.HasCurrentSubtitleChoice != false)
            {
                var loadGeneration = Volatile.Read(ref _fileLoadGeneration);
                if (_liveSubtitleFileLoadGeneration != loadGeneration)
                {
                    // Native IDs are file-local even when the AI job survives.
                    Volatile.Write(ref _liveSubtitleSelection, null);
                    _liveSubtitleSid = 0;
                    _preLiveSubtitleSid = Math.Max(0, (int)Math.Round(_mpv.GetPropertyDouble("sid")));
                    _liveSubtitleFileLoadGeneration = loadGeneration;
                }
                if (_liveSubtitleSid <= 0)
                {
                    var mpv = _mpv;
                    var previousIds = mpv.GetSubtitleTrackIds().ToHashSet();
                    // Add without selecting so a rejected add cannot borrow or
                    // disturb the viewer's SID. Only this path's new ID is ours.
                    var added = mpv.AddSubtitle(_liveSubtitlePath, "AI translation", null, select: false);
                    var ownedIds = mpv.GetSubtitleTrackIds(externalOnly: true, externalFilename: _liveSubtitlePath)
                        .Where(id => !previousIds.Contains(id)).ToArray();
                    var newSid = ownedIds.Length == 1 ? ownedIds[0] : 0;
                    if (ReferenceEquals(mpv, _mpv) && loadGeneration == Volatile.Read(ref _fileLoadGeneration) && newSid > 0)
                    {
                        if (added)
                        {
                            _liveSubtitleSid = newSid;
                            Volatile.Write(ref _liveSubtitleSelection,
                                new LiveSubtitleSelection(newSid, _preLiveSubtitleSid, _liveSubtitleFileId, loadGeneration));
                            mpv.SetSubtitleTrack(newSid);
                        }
                        else mpv.RemoveSubtitle(newSid);
                    }
                }
                else
                {
                    _mpv.ReloadSubtitle(_liveSubtitleSid);
                    _mpv.SetSubtitleTrack(_liveSubtitleSid);
                }
            }
        }

        ResumeAfterLiveSubtitleBuffer(jobId);
    }

    private void ApplySubtitleTranslationCompleted(JsonElement payload)
    {
        if (!TryGetPayloadLong(payload, "job_id", out var jobId)) return;
        SubtitleOperationOwner? owner;
        lock (_liveSubtitleLock)
        {
            if (!TryRetainLiveSubtitleTranslationLocked(jobId)) return;
            owner = _liveSubtitleOperationOwner;
        }
        ResumeAfterLiveSubtitleBuffer(jobId);
        var subtitleId = TryGetPayloadInt(payload, "subtitle_id", out var id) ? id : (int?)null;
        var fileId = TryGetPayloadInt(payload, "file_id", out var payloadFileId)
            ? payloadFileId
            : _liveSubtitleFileId;
        var activation = _subtitleAiActivation is { } registered && registered.JobId == jobId && registered.MediaFileId == fileId
            ? registered.IsCurrent : _liveSubtitleJobId == jobId ? _liveSubtitleActivation : null;
        _ = owner == null
            ? RefreshSubtitlesAfterAiAsync(fileId, subtitleId, mayActivate: activation ?? (() => false))
            : RefreshSubtitlesAfterAiForOwnerAsync(fileId, subtitleId, owner, mayActivate: activation ?? (() => false), completedJobId: jobId);
    }

    private void ApplySubtitleTranslationFailed(JsonElement payload)
    {
        if (!TryGetPayloadLong(payload, "job_id", out var jobId)) return;
        FailLiveSubtitleTranslation(jobId, TryGetPayloadString(payload, "message"));
    }

    private sealed record AcceptedSubtitleAiJob(long Id, SubtitleOperationOwner Owner, bool Failed = false);

    internal bool AcceptSubtitleAiJob(long jobId, SubtitleOperationOwner owner)
    {
        lock (_liveSubtitleLock)
        {
            if (jobId <= 0 || !owner.IsCurrentForAi) return false;
            foreach (var job in _acceptedSubtitleAiJobs.Values)
                if (!job.Owner.IsCurrentForAi) _acceptedSubtitleAiJobs.TryRemove(job.Id, out _);
            if (_acceptedSubtitleAiJobs.TryGetValue(jobId, out var previous) && previous.Failed) return false;
            var accepted = new AcceptedSubtitleAiJob(jobId, owner);
            _acceptedSubtitleAiJobs[jobId] = accepted;
            Volatile.Write(ref _latestSubtitleAiJob, accepted);
            return true;
        }
    }

    internal bool IsAcceptedSubtitleAiJob(long jobId, SubtitleOperationOwner owner) =>
        _acceptedSubtitleAiJobs.TryGetValue(jobId, out var accepted) && !accepted.Failed && accepted.Id == jobId &&
        ReferenceEquals(accepted.Owner, owner) && owner.IsCurrentForAi;

    public void FailLiveSubtitleTranslation(long jobId, string? message) => FailSubtitleAiJob(jobId, message, null);

    internal void FailSubtitleAiJob(long jobId, string? message, SubtitleOperationOwner? pollingOwner)
    {
        if (jobId <= 0) return;
        SubtitleOperationOwner? owner;
        lock (_subtitleTrackStateLock)
        lock (_liveSubtitleLock)
        {
            if (pollingOwner != null && !IsAcceptedSubtitleAiJob(jobId, pollingOwner)) return;
            var live = TryRetainLiveSubtitleTranslationLocked(jobId);
            _acceptedSubtitleAiJobs.TryGetValue(jobId, out var accepted);
            owner = live ? _liveSubtitleOperationOwner : accepted?.Owner;
            if (owner?.IsCurrentForAi != true) return;
            if (live) ClearLiveSubtitleTranslationLocked(restorePreviousSubtitle: true);
            if (accepted is { Failed: true } && accepted.Owner.IsCurrentForAi) return;
            _acceptedSubtitleAiJobs[jobId] = new(jobId, owner, Failed: true);
        }
        try
        {
            var title = AppStrings.Get("web.player.subtitles.processingFailed", fallback: "Subtitle processing failed");
            App.Services.GetService<ToastService>()?.Error(string.IsNullOrWhiteSpace(message) ? title : $"{title}\n{message}",
                isCurrent: () => owner.IsCurrentForAi);
        }
        catch { }
    }

    private void ResumeAfterLiveSubtitleBuffer(long jobId)
    {
        lock (_liveSubtitleLock)
        {
            if (!TryRetainLiveSubtitleTranslationLocked(jobId)) return;
            try { _liveSubtitleResumeCts?.Cancel(); } catch { }
            _liveSubtitleResumeCts?.Dispose();
            _liveSubtitleResumeCts = null;
            var current = _liveSubtitleActivation?.Invoke() != false;
            if (current) SendTranslationBufferingState(false, null);
            if (_playbackManager?.CurrentSessionEnded == true) _resumeAfterLiveSubtitleBuffer = false;
            if (_resumeAfterLiveSubtitleBuffer && current && (!IsWatchTogetherPlayback || !_roomPlaybackPaused))
            {
                // A same-file reload may have captured the temporary buffer
                // pause. Its eventual FILE_LOADED must not reinstate it.
                if (_switchingContent || IsLoading) _restorePausedAfterLoad = false;
                else if (_mpv?.IsPaused == true) _mpv.Play();
            }
            _resumeAfterLiveSubtitleBuffer = false;
        }
    }

    // Called under _liveSubtitleLock. A retired owner must release its UI and
    // timer state, but a late event for another job must not clear the new job.
    private bool TryRetainLiveSubtitleTranslationLocked(long jobId)
    {
        if (jobId <= 0 || _liveSubtitleJobId != jobId) return false;
        if (_liveSubtitleOperationOwner?.IsCurrentForAi == false ||
            _playbackManager?.CurrentSession?.MediaFileId != _liveSubtitleFileId)
        {
            ClearLiveSubtitleTranslationLocked(restorePreviousSubtitle: false);
            return false;
        }
        return true;
    }

    private void SendTranslationBufferingState(bool active, string? label)
    {
        if (_mpv == null) return;
        _mpv.SendScriptMessage("osc-set-translation-buffering", active
            ? JsonSerializer.Serialize(new { active = true, label = string.IsNullOrWhiteSpace(label) ? "translated" : label })
            : "false");
    }

    private sealed record StoredSubtitleCompletion(PlaybackAuthorityScope Authority, ApiRequestContext Context,
        PlaybackManager Manager, MpvPlayer Mpv, int MediaFileId, long PlayGeneration, long NativeFileGeneration,
        string? Content, long JobId, long SubtitleId);
    private StoredSubtitleCompletion? _storedSubtitleCompletion;

    private void CompleteStoredSubtitleReplacement(SubtitleTrackInfo? executed)
    {
        var completion = _storedSubtitleCompletion;
        bool Current() => completion != null && ReferenceEquals(completion, _storedSubtitleCompletion) && !_closing &&
            ReferenceEquals(completion.Authority, _activeAuthority) && completion.Authority.ApiClient.IsCurrentContext(completion.Context) &&
            ReferenceEquals(completion.Manager, _playbackManager) && ReferenceEquals(completion.Mpv, _mpv) &&
            completion.MediaFileId == _playbackManager?.CurrentSession?.MediaFileId && completion.Content == ContentId &&
            completion.PlayGeneration == Volatile.Read(ref _playRequestGeneration) && completion.JobId == _liveSubtitleJobId &&
            executed?.Id == completion.SubtitleId && ReferenceEquals(executed, _executedSubtitleTrack) &&
            _executedSubtitleFileId == completion.MediaFileId;
        if (!Current()) return;
        lock (_liveSubtitleLock)
        {
            if (!Current()) return;
            ResumeAfterLiveSubtitleBuffer(completion!.JobId);
            // Native IDs can be reused by a replacement load. Remove an old
            // live SID only in its original native file, never the stored cue.
            if (_liveSubtitleSid > 0 && completion.NativeFileGeneration == Volatile.Read(ref _fileLoadGeneration) &&
                _liveSubtitleSid != (int)Math.Round(completion.Mpv.GetPropertyDouble("sid")))
                try { completion.Mpv.RemoveSubtitle(_liveSubtitleSid); } catch { }
            _liveSubtitleSid = 0;
            ClearLiveSubtitleTranslationLocked(restorePreviousSubtitle: false);
        }
    }

    internal async Task RefreshSubtitlesAfterAiForOwnerAsync(int mediaFileId, long? preferredSubtitleId,
        SubtitleOperationOwner? currentOwner, Func<bool>? mayActivate = null, Func<bool>? isCurrent = null, long? completedJobId = null)
    {
        var manager = _playbackManager;
        var session = manager?.CurrentSession;
        if (manager == null || session == null || session.MediaFileId != mediaFileId) return;
        var authority = _activeAuthority;
        var identity = authority.ApiClient.CaptureIdentityContext();
        var mpv = _mpv;
        var playGeneration = Volatile.Read(ref _playRequestGeneration);
        var intent = mayActivate ?? CaptureSubtitleActivationIntent();
        // All accepted jobs can refresh inventory. Only the latest can select a result;
        // a realtime completion can also arrive before its acceptance response.
        mayActivate = () => intent() && (completedJobId == null ||
            !_acceptedSubtitleAiJobs.TryGetValue(completedJobId.Value, out var accepted) ||
            ReferenceEquals(Volatile.Read(ref _latestSubtitleAiJob), accepted));
        bool Current() => !_closing && isCurrent?.Invoke() != false && currentOwner?.IsCurrentForAi != false &&
            ReferenceEquals(authority, _activeAuthority) && ReferenceEquals(mpv, _mpv) &&
            playGeneration == Volatile.Read(ref _playRequestGeneration) &&
            authority.ApiClient.IsCurrentIdentityContext(identity) && ReferenceEquals(manager, _playbackManager) &&
            manager.CurrentSession?.MediaFileId == mediaFileId &&
            (currentOwner == null ? ReferenceEquals(session, manager.CurrentSession) : currentOwner.IsCurrentForAi);
        if (!Current()) return;
        long liveJobId;
        lock (_liveSubtitleLock) liveJobId = _liveSubtitleFileId == mediaFileId ? _liveSubtitleJobId : 0;
        // The inventory the stored list is read against. Any list published by
        // now predates that read: rows it lacks at the commit were announced since.
        var readInventory = session.SubtitleUrls;
        // Without an owner this refresh cannot follow an accepted plan. When an
        // announcement's inventory replaces its response, start over on that
        // inventory once it is applied instead of dropping the selection. An
        // owner cannot follow an inventory its deferred announcement still owes
        // either, and is registered for that application alone.
        Action<PlaybackStartResponse> superseded = null!;
        // Set under the refresh lock when this refresh ends while the inventory
        // that replaced its response is still to be applied; see finally.
        var ended = false;
        // The pick was executed or queued. Nothing is left to start over.
        var handedOver = false;
        // The pick's fallback announcement deferred itself: its inventory is still owed.
        var deferred = false;
        superseded = applied =>
        {
            if (ReferenceEquals(applied, session)) return;
            var replaces = applied.SessionId == session.SessionId && applied.MediaFileId == mediaFileId;
            lock (_subtitleReadyRefreshLock)
            {
                // A refresh that ended is owed the next applied inventory only.
                // One for another session or file retires its registration.
                if (!replaces && !ended || !_storedSubtitleListRefreshes.Remove(superseded)) return;
            }
            if (!replaces) return;
            // That inventory is authoritative. Started over on it, this pick is
            // answered there and never asks for another.
            if (preferredSubtitleId is long stored) MarkStoredSubtitlePickReplanned(applied, stored);
            DeferUntilSubtitleReadyIdle(() =>
            {
                // Every fence above except the response the inventory replaced.
                if (!_closing && isCurrent?.Invoke() != false && mayActivate?.Invoke() != false &&
                    ReferenceEquals(authority, _activeAuthority) && ReferenceEquals(mpv, _mpv) &&
                    playGeneration == Volatile.Read(ref _playRequestGeneration) &&
                    authority.ApiClient.IsCurrentIdentityContext(identity) && ReferenceEquals(manager, _playbackManager) &&
                    liveJobId == (_liveSubtitleFileId == mediaFileId ? Volatile.Read(ref _liveSubtitleJobId) : 0) &&
                    manager.CurrentSession is { } current &&
                    current.SessionId == applied.SessionId && current.MediaFileId == mediaFileId)
                    _ = RefreshSubtitlesAfterAiForOwnerAsync(mediaFileId, preferredSubtitleId, currentOwner, mayActivate, isCurrent, completedJobId);
            });
        };
        if (currentOwner == null && preferredSubtitleId.HasValue)
            lock (_subtitleReadyRefreshLock) _storedSubtitleListRefreshes.Add(superseded);
        try
        {
            bool replannedPick;
            lock (_subtitleReadyRefreshLock)
                replannedPick = preferredSubtitleId is long id && _replannedStoredSubtitlePicks is { } picks &&
                    ReferenceEquals(picks.Session, session) && picks.SubtitleIds.Contains(id);
            var read = Interlocked.Increment(ref _subtitleAiInventoryRead);
            var response = await authority.PlaybackApi.GetSubtitlesAsync(mediaFileId).ConfigureAwait(false);
            if (!Current()) return;

            List<SubtitleTrackInfo> downloaded;
            // A replacement plan or stored list could not uniquely route the requested subtitle.
            var uncertainPick = false;
            lock (_subtitleSyncGate)
            lock (_subtitleTrackStateLock)
            lock (manager.SubtitleInventorySyncRoot)
            {
                if (!Current()) return;
                // The file-scoped read is also valid for a same-file plan
                // accepted while the request was in flight.
                var replaced = !ReferenceEquals(session, manager.CurrentSession);
                if (currentOwner != null) session = manager.CurrentSession!;
                if (!ReferenceEquals(session, manager.CurrentSession)) return;

                // Completion order need not match job acceptance order. A later read
                // that already committed owns the inventory, but this job may still
                // own activation or need to retire its live cues.
                if (read < _publishedSubtitleAiInventoryRead)
                {
                    downloaded = [];
                    if (preferredSubtitleId is > 0 && currentOwner?.HasCurrentSubtitleChoice != false && mayActivate())
                    {
                        // A replacement plan can identify the stored track solely by SyncKey.
                        // Never use the stale list's ordinals or choose between duplicate identities.
                        var key = "stored-" + preferredSubtitleId;
                        var matches = session.SubtitleUrls.Where(track =>
                            string.Equals(track.Source, "downloaded", StringComparison.OrdinalIgnoreCase) &&
                            (track.Id == preferredSubtitleId || track.SyncKey == key)).Take(2).ToArray();
                        if (matches is [var match] && !match.Unplayable &&
                            (match.Id == null || match.Id == preferredSubtitleId) &&
                            (match.SyncKey?.StartsWith("stored-", StringComparison.Ordinal) != true || match.SyncKey == key))
                        {
                            match.Id ??= preferredSubtitleId;
                            downloaded.Add(match);
                        }
                        // A nonselecting job can win the restarted read too. Use only
                        // its committed mapping, never the delayed response's ordinal.
                        else if (replannedPick && !replaced && matches.Length == 0 &&
                            _publishedKeylessSubtitles is { } published && ReferenceEquals(published.Inventory, session.SubtitleUrls) &&
                            published.Candidates.TryGetValue(preferredSubtitleId.Value, out var candidate) &&
                            candidate.Track is { Unplayable: false } row && IsCanonicalDownloadWithoutStoredIdentity(row) &&
                            row.TrackId == candidate.TrackId && row.Index == candidate.Index && published.Inventory.Contains(row) &&
                            published.Inventory.Count(track => track.Index == row.Index) == 1 &&
                            StoredEntryMayBeCanonicalDownload(row, candidate.Language) &&
                            row.Forced == candidate.Forced && row.HearingImpaired == candidate.HearingImpaired)
                        {
                            row.Id = preferredSubtitleId;
                            downloaded.Add(row);
                        }
                        // A newer list can retain a canonical row without assigning an ID
                        // when another job published it. Replan rather than trust stale ordinals.
                        else uncertainPick = replaced || matches.Length != 0 ||
                            (response.Subtitles.Any(entry => entry.Id == preferredSubtitleId) &&
                             session.SubtitleUrls.Any(IsCanonicalDownloadWithoutStoredIdentity));
                    }
                }
                else
                {
                    PublishInventory();
                    _publishedSubtitleAiInventoryRead = read;
                }
            }

            void PublishInventory()
            {
                var previousInventory = session.SubtitleUrls;
                var previousDownloads = previousInventory
                    .Where(track => string.Equals(track.Source, "downloaded", StringComparison.OrdinalIgnoreCase)).ToArray();
                var existing = previousInventory.Except(previousDownloads).ToList();
                var reserved = previousDownloads.Where(track => !string.IsNullOrWhiteSpace(track.TrackId) &&
                    !string.IsNullOrWhiteSpace(track.Delivery)).Concat(existing).ToArray();
                var baseIndex = existing.Count == 0 ? 0 : existing.Max(track => track.Index) + 1;
                var canonicalOrdinalsAgree = response.Subtitles.Select((entry, offset) =>
                    !reserved.Any(track => (track.Id == entry.Id || track.SyncKey == "stored-" + entry.Id) &&
                        track.Index != baseIndex + offset)).All(agrees => agrees);
                var displacedCanonical = new HashSet<SubtitleTrackInfo>();
                Dictionary<long, KeylessSubtitleCandidate>? candidatesById = null;
                // The plan-only row the list places the caller's requested subtitle on.
                SubtitleTrackInfo? pickedCanonical = null;
                downloaded = response.Subtitles.Select((entry, offset) =>
                {
                    var syncKey = "stored-" + entry.Id;
                    var unique = entry.Id > 0 && response.Subtitles.Count(item => item.Id == entry.Id) == 1;
                    var matches = previousDownloads.Where(track => unique && (track.Id == entry.Id || track.SyncKey == syncKey)).Take(2).ToArray();
                    var previous = matches.Length == 1 ? matches[0] : null;
                    // The stored-list response cannot downgrade canonical
                    // identity, ordinal, URL or delivery facts from a plan/event.
                    if (previous != null && !string.IsNullOrWhiteSpace(previous.TrackId) &&
                        !string.IsNullOrWhiteSpace(previous.Delivery))
                    {
                        previous.Id ??= entry.Id;
                        return previous;
                    }
                    var ordinal = baseIndex + offset;
                    // A stored-ID list cannot replace an older plan-only row
                    // or prove a stored identity for it from its position alone.
                    var unknownCanonical = previousDownloads.Where(track => track.Index == ordinal &&
                        IsCanonicalDownloadWithoutStoredIdentity(track)).Take(2).ToArray();
                    if (unknownCanonical.Length == 1)
                    {
                        // An entry that owns another row, or names another language,
                        // is not this row: it now holds the row's stored ordinal.
                        if (previous == null && StoredEntryMayBeCanonicalDownload(unknownCanonical[0], entry.Language))
                        {
                            // A pick names its entry by stored id, and this row is that
                            // entry's only executable route. Carry the id for the pick
                            // alone; any other refresh still proves no identity here.
                            // Ordinal and language cannot tell a same-language pair apart:
                            // an entry with other forced or hearing-impaired facts is not
                            // proven to be this row, and its pick is left to a replan.
                            if (unique && matches.Length == 0 && entry.Id == preferredSubtitleId &&
                                entry.Forced == unknownCanonical[0].Forced && entry.HearingImpaired == unknownCanonical[0].HearingImpaired &&
                                canonicalOrdinalsAgree && !unknownCanonical[0].Unplayable)
                                pickedCanonical = unknownCanonical[0];
                            else if (unique && matches.Length == 0 && canonicalOrdinalsAgree && !unknownCanonical[0].Unplayable)
                                (candidatesById ??= [])[entry.Id] = new(unknownCanonical[0], ordinal, unknownCanonical[0].TrackId,
                                    entry.Language, entry.Forced, entry.HearingImpaired);
                            return unknownCanonical[0];
                        }
                        displacedCanonical.Add(unknownCanonical[0]);
                    }
                    var collision = reserved.Any(track => track.Index == ordinal);
                    var executable = unique && canonicalOrdinalsAgree && !collision;
                    if (collision) ordinal = Math.Max(reserved.Max(track => track.Index) + 1, baseIndex + response.Subtitles.Count) + offset;
                    return new SubtitleTrackInfo
                    {
                        TrackId = previous?.TrackId,
                        SyncKey = previous?.SyncKey ?? syncKey,
                        Id = entry.Id,
                        Unplayable = !executable || (previous?.Unplayable ?? false),
                        Delivery = previous?.Delivery,
                        Index = ordinal,
                        MediaFileId = mediaFileId,
                        Language = entry.Language,
                        Codec = previous?.Codec ?? (string.IsNullOrWhiteSpace(entry.Format) ? entry.Codec : entry.Format),
                        // Display fallbacks are not the saved-signature identity.
                        NativeTitle = string.IsNullOrEmpty(entry.ReleaseName) && string.IsNullOrEmpty(entry.Provider)
                            ? "" : $"{entry.ReleaseName} ({entry.Provider})",
                        Label = string.IsNullOrWhiteSpace(entry.ReleaseName)
                            ? (entry.Title ?? entry.Language)
                            : $"{entry.ReleaseName} ({entry.Provider})",
                        Source = "downloaded",
                        HearingImpaired = entry.HearingImpaired,
                        Forced = entry.Forced,
                        Url = executable ? $"/stream/{session.SessionId}/subtitles/{ordinal}" : "",
                    };
                }).ToList();
                // Carry the pick's id unless a displaced row left this list's ordinals uncertain.
                if (pickedCanonical != null && displacedCanonical.Count == 0) pickedCanonical.Id = preferredSubtitleId;
                // A displaced plan-only row keeps its identity and any bytes it
                // already loaded, never a URL that may now address another subtitle.
                // That evidence leaves every new positional URL from this list
                // uncertain too. Only a replan can make those rows executable.
                foreach (var displaced in displacedCanonical)
                {
                    displaced.Unplayable |= !(_executedSubtitleFileId == mediaFileId && ReferenceEquals(_executedSubtitleTrack, displaced) ||
                        _loadedExternalSubtitleSids.GetValueOrDefault(displaced.Index) > 0 ||
                        _prefetchedSubtitleFiles.ContainsKey(displaced.Index));
                    displaced.Url = "";
                }
                if (displacedCanonical.Count > 0)
                    foreach (var fresh in downloaded.Where(track => !previousDownloads.Contains(track)))
                    {
                        fresh.Unplayable = true;
                        fresh.Url = "";
                    }
                uncertainPick = (displacedCanonical.Count > 0 || !canonicalOrdinalsAgree) &&
                    response.Subtitles.Any(entry => entry.Id == preferredSubtitleId);

                // MatchCurrentSubtitle, SubtitleSelectionForLoad and presentation
                // readers share the inventory gate, so retained identities and
                // their indices are updated as one transaction.
                // Snapshot index-keyed state before updating any retained row.
                var previousRows = previousInventory.Select(track => (Track: track, Index: track.Index)).ToArray();
                var loaded = previousDownloads.Select(track =>
                    (Track: track, Sid: _loadedExternalSubtitleSids.GetValueOrDefault(track.Index))).ToArray();
                var prefetched = previousDownloads.Select(track =>
                    (Track: track, Path: _prefetchedSubtitleFiles.GetValueOrDefault(track.Index))).ToArray();
                downloaded = downloaded.Select(refreshed =>
                {
                    if (previousDownloads.Contains(refreshed)) return refreshed;
                    var matches = previousDownloads.Where(track => track.Id == refreshed.Id ||
                        track.SyncKey == refreshed.SyncKey).Take(2).ToArray();
                    if (matches.Length != 1 || downloaded.Count(track => track.Id == refreshed.Id ||
                        track.SyncKey == refreshed.SyncKey) != 1) return refreshed;
                    var retained = matches[0];
                    // An uncertain positional URL cannot retire bytes already
                    // loaded for this identity. Inspect caches before re-indexing.
                    var keepPlayable = !retained.Unplayable &&
                        (_executedSubtitleFileId == mediaFileId && ReferenceEquals(_executedSubtitleTrack, retained) ||
                         _loadedExternalSubtitleSids.GetValueOrDefault(retained.Index) > 0 ||
                         _prefetchedSubtitleFiles.ContainsKey(retained.Index));
                    var unplayable = refreshed.Unplayable && !keepPlayable;
                    retained.Index = refreshed.Index;
                    retained.MediaFileId = refreshed.MediaFileId;
                    retained.SyncKey = refreshed.SyncKey;
                    retained.Id = refreshed.Id;
                    retained.Unplayable = unplayable;
                    retained.Language = refreshed.Language;
                    retained.Codec = refreshed.Codec;
                    retained.NativeTitle = refreshed.NativeTitle;
                    retained.Label = refreshed.Label;
                    retained.HearingImpaired = refreshed.HearingImpaired;
                    retained.Forced = refreshed.Forced;
                    retained.Url = refreshed.Url;
                    return retained;
                }).ToList();
                // A list read before an announcement landed cannot prove its row gone.
                RetainDownloadsAnnouncedDuringRead(readInventory, previousDownloads, downloaded);

                // Older plan downloads without stored keys cannot be proven gone
                // by this inventory. Keep their exact rows at separate indices,
                // never binding their SID/bytes to a metadata lookalike.
                bool UnknownDownload(SubtitleTrackInfo? track) => track != null &&
                    string.Equals(track.Source, "downloaded", StringComparison.OrdinalIgnoreCase) &&
                    track.Id is not > 0 && string.IsNullOrWhiteSpace(track.SyncKey);
                RetainDownloadsWithoutStoredIdentity(mediaFileId, previousDownloads, reserved, downloaded, baseIndex);
                // The entry's own row can withhold the route as well: an ordinal a
                // canonical row absent from the list still holds, a repeated id, a
                // plan-only row it was not proven to be, or a row already unplayable.
                uncertainPick |= response.Subtitles.Any(entry => entry.Id == preferredSubtitleId) &&
                    !downloaded.Any(track => !track.Unplayable && track.Id == preferredSubtitleId);

                SubtitleTrackInfo? Rebind(SubtitleTrackInfo? track)
                {
                    if (track == null || existing.Contains(track)) return track;
                    if (UnknownDownload(track) && downloaded.Contains(track)) return track.Unplayable ? null : track;
                    var candidates = string.Equals(track.Source, "downloaded", StringComparison.OrdinalIgnoreCase)
                        ? downloaded : existing;
                    var matches = candidates.Where(candidate => !candidate.Unplayable &&
                        string.Equals(candidate.Source, track.Source, StringComparison.OrdinalIgnoreCase) &&
                        (!string.IsNullOrWhiteSpace(track.TrackId) && candidate.TrackId == track.TrackId ||
                         !string.IsNullOrWhiteSpace(track.SyncKey) && candidate.SyncKey == track.SyncKey ||
                         track.Id is > 0 && candidate.Id == track.Id)).Take(2).ToArray();
                    return matches.Length == 1 ? matches[0] : null;
                }
                int? RebindIndex(int? index) => index == null || index < 0 ? index :
                    Rebind(previousRows.FirstOrDefault(row => row.Index == index).Track)?.Index;

                // A refresh is not a file load. Remap caches under the same
                // lock used by prefetch/sub-add completion instead of retiring
                // valid in-flight selections with the file-load generation.
                foreach (var index in previousRows.Where(row => previousDownloads.Contains(row.Track)).Select(row => row.Index)
                    .Concat(downloaded.Select(track => track.Index)).Distinct())
                {
                    _loadedExternalSubtitleSids.Remove(index);
                    _prefetchedSubtitleFiles.Remove(index);
                }
                foreach (var entry in loaded)
                    if (Rebind(entry.Track) is { } rebound && entry.Sid > 0) _loadedExternalSubtitleSids[rebound.Index] = entry.Sid;
                foreach (var entry in prefetched)
                {
                    if (entry.Path == null) continue;
                    if (Rebind(entry.Track) is { } rebound) _prefetchedSubtitleFiles[rebound.Index] = entry.Path;
                    else
                    {
                        _subtitleSyncFiles.Remove(entry.Path);
                        try { File.Delete(entry.Path); } catch { }
                    }
                }
                var activeTrack = previousRows.FirstOrDefault(row => row.Index == _activeSubtitleServerIndex).Track;
                var activeRetired = _activeSubtitleServerIndex >= 0 && !RebindIndex(_activeSubtitleServerIndex).HasValue &&
                    !UnknownDownload(activeTrack);
                _activeSubtitleServerIndex = RebindIndex(_activeSubtitleServerIndex) ?? -1;
                if (_executedSubtitleFileId == mediaFileId)
                {
                    var executed = _executedSubtitleTrack;
                    _executedSubtitleTrack = Rebind(executed) ?? (UnknownDownload(executed) ? executed : null);
                    if (executed != null && _executedSubtitleTrack == null && _liveSubtitleSid <= 0)
                        _mpv?.SetSubtitleTrack(0);
                }
                if (_pendingInitialSubtitleFileId == mediaFileId)
                {
                    if (_pendingInitialServerSubtitleIndex.HasValue)
                    {
                        var pendingTrack = previousRows.FirstOrDefault(row => row.Index == _pendingInitialServerSubtitleIndex).Track;
                        _pendingInitialServerSubtitleIndex = RebindIndex(_pendingInitialServerSubtitleIndex) ??
                            (UnknownDownload(pendingTrack) ? null : (int?)-1);
                    }
                    _pendingSubtitleSelection = RebindIndex(_pendingSubtitleSelection);
                }
                if (_pendingSubtitlePreferenceOwner?.MediaFileId == mediaFileId)
                {
                    _pendingSubtitlePreferenceIndex = RebindIndex(_pendingSubtitlePreferenceIndex);
                    if (!_pendingSubtitlePreferenceIndex.HasValue && !activeRetired) _pendingSubtitlePreferenceOwner = null;
                }
                var granted = previousRows.FirstOrDefault(row => !string.IsNullOrWhiteSpace(session.SelectedSubtitleTrackId)
                    ? row.Track.TrackId == session.SelectedSubtitleTrackId : row.Index == session.SelectedSubtitleTrackIndex).Track;
                if (granted != null)
                {
                    var rebound = Rebind(granted);
                    session.SelectedSubtitleTrackId = rebound?.TrackId;
                    session.SelectedSubtitleTrackIndex = rebound?.Index;
                }
                session.SubtitleUrls = [.. existing, .. downloaded];
                _publishedKeylessSubtitles = candidatesById != null && displacedCanonical.Count == 0
                    ? (session.SubtitleUrls, candidatesById) : null;
                if (activeRetired)
                {
                    RestoreExecutedSubtitleSelection(reapply: false);
                    ShowSubtitleSelectionUnavailable();
                }
            }
            if (!Current() || !ReferenceEquals(session, manager.CurrentSession)) return;
            SendSubtitleListToOsc();

            if (currentOwner?.HasCurrentSubtitleChoice == false || mayActivate?.Invoke() == false)
            {
                lock (_subtitleTrackStateLock)
                lock (_liveSubtitleLock)
                {
                    if (Current() && liveJobId > 0 && _liveSubtitleJobId == liveJobId &&
                        (completedJobId == null || completedJobId == liveJobId))
                    {
                        ResumeAfterLiveSubtitleBuffer(liveJobId);
                        ClearLiveSubtitleTranslationLocked(restorePreviousSubtitle: completedJobId == liveJobId && currentOwner?.HasCurrentSubtitleChoice == true);
                    }
                }
                return;
            }

            // A row this refresh could not make executable is never activated.
            var preferred = preferredSubtitleId.HasValue
                ? downloaded.FirstOrDefault(track => !track.Unplayable && track.Id == preferredSubtitleId)
                : null;
            if (preferred != null && _mpv != null)
            {
                StoredSubtitleCompletion? completion = null;
                lock (_liveSubtitleLock)
                {
                    if (!Current() || mayActivate?.Invoke() == false) return;
                    if (liveJobId > 0 && _liveSubtitleJobId == liveJobId)
                    {
                        _storedSubtitleCompletion = new(authority, authority.ApiClient.CaptureContext(), manager,
                            _mpv, mediaFileId, Volatile.Read(ref _playRequestGeneration),
                            _liveSubtitleFileLoadGeneration, ContentId, liveJobId, preferred.Id!.Value);
                        completion = _storedSubtitleCompletion;
                    }
                }
                var selected = await TrySetSubtitleTrackAndPersistAsync(
                    preferred.Index + 1, preferred.Language, preferred, claimActivation: false,
                    acceptActivation: () => Current() && mayActivate?.Invoke() != false &&
                        currentOwner?.HasCurrentSubtitleChoice != false,
                    currentOwner: currentOwner).ConfigureAwait(false);
                handedOver = selected;
                // A refused attempt leaves no completion for a later selection to consume.
                if (!selected && completion != null && ReferenceEquals(_storedSubtitleCompletion, completion))
                    _storedSubtitleCompletion = null;
                if (!selected || !Current()) return;
                // AI owners may follow accepted same-file plans; ordinary
                // callers still retain their original response object.
                if (currentOwner != null) session = manager.CurrentSession!;
                // A superseded/deferred choice is not proof that the final
                // subtitle replaced the live track.
                lock (_subtitleTrackStateLock)
                {
                    if (!Current() || _switchingContent || IsLoading || _pendingSubtitlePreferenceOwner != null ||
                        !ReferenceEquals(manager, _playbackManager) || manager.CurrentSession != session ||
                        _executedSubtitleFileId != mediaFileId || _executedSubtitleTrack?.Id != preferred.Id ||
                        _activeSubtitleServerIndex != preferred.Index) return;
                    _mpv.SendScriptMessage("osc-set-active-subtitle",
                        _activeSubtitleServerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    lock (_liveSubtitleLock)
                    {
                        if (liveJobId > 0 && _liveSubtitleJobId == liveJobId)
                        {
                            ResumeAfterLiveSubtitleBuffer(liveJobId);
                            // The final row has committed. Retire all job/restore
                            // ownership, not just its SID and temporary file.
                            ClearLiveSubtitleTranslationLocked(restorePreviousSubtitle: false);
                        }
                    }
                }
            }
            else if (preferred == null && uncertainPick && preferredSubtitleId is long requested && Current())
            {
                // Only an authoritative inventory can route that entry. Without an
                // owner its application starts this refresh over; an owner follows
                // the plan itself. An announcement that deferred itself still owes
                // that inventory: its application starts either refresh over. When
                // none is applied or owed, or the list cannot place the entry there
                // either, tell the viewer.
                var published = await ReplanForStoredSubtitlePickAsync(manager, session, requested).ConfigureAwait(false);
                if (published == null)
                {
                    deferred = AwaitsDeferredSubtitleReadyAnnouncement(session, currentOwner != null ? superseded : null);
                    if (!deferred && Current()) ShowSubtitleSelectionUnavailable();
                }
                else if (currentOwner != null && Current())
                {
                    MarkStoredSubtitlePickReplanned(published, requested);
                    await RefreshSubtitlesAfterAiForOwnerAsync(mediaFileId, preferredSubtitleId, currentOwner, mayActivate, isCurrent, completedJobId).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Subtitle refresh failed: {ex.Message}");
        }
        finally
        {
            // A replan can publish its inventory, retiring this response, before
            // that inventory is applied. Ending on it is not ending the pick: stay
            // registered so the application still starts this refresh over.
            var awaiting = !handedOver && (deferred || AwaitsSubtitleInventoryApplication(manager, session));
            lock (_subtitleReadyRefreshLock)
            {
                ended = awaiting;
                if (!awaiting) _storedSubtitleListRefreshes.Remove(superseded);
            }
        }
    }

    public Func<bool> BeginSubtitleActivationIntent()
    {
        RetireLiveSubtitleBufferForManualSelection();
        var intent = new object();
        lock (_subtitleTrackStateLock) Interlocked.Exchange(ref _subtitleActivationIntent, intent);
        return CaptureSubtitleActivationIntent(intent);
    }

    private void RetireLiveSubtitleBufferForManualSelection()
    {
        var job = Volatile.Read(ref _liveSubtitleJobId);
        if (job > 0) ResumeAfterLiveSubtitleBuffer(job);
    }

    private Func<bool> CaptureSubtitleActivationIntent(object? expectedIntent = null)
    {
        var intent = expectedIntent ?? Volatile.Read(ref _subtitleActivationIntent);
        var authority = _activeAuthority; var identity = authority.ApiClient.CaptureIdentityContext();
        var manager = _playbackManager; var file = manager?.CurrentSession?.MediaFileId; var mpv = _mpv;
        var play = Volatile.Read(ref _playRequestGeneration);
        return () => !_closing && ReferenceEquals(intent, Volatile.Read(ref _subtitleActivationIntent)) &&
            ReferenceEquals(authority, _activeAuthority) && authority.ApiClient.IsCurrentIdentityContext(identity) &&
            ReferenceEquals(manager, _playbackManager) && file == manager?.CurrentSession?.MediaFileId &&
            ReferenceEquals(mpv, _mpv) && play == Volatile.Read(ref _playRequestGeneration);
    }

    public void RegisterSubtitleAiActivationIntent(long jobId, int mediaFileId, Func<bool> isCurrent)
    {
        if (jobId < 0 || mediaFileId <= 0) return;
        if (jobId == 0 || _subtitleAiActivation == null || ReferenceEquals(_subtitleAiActivation.IsCurrent, isCurrent))
        {
            _subtitleAiActivation = new(jobId, mediaFileId, isCurrent);
            if (_liveSubtitleJobId == jobId && _liveSubtitleFileId == mediaFileId) _liveSubtitleActivation = isCurrent;
        }
    }

    private void WriteLiveSubtitleFileLocked()
    {
        if (string.IsNullOrWhiteSpace(_liveSubtitlePath)) return;
        var builder = new StringBuilder("WEBVTT\n\n");
        for (var index = 0; index < _liveSubtitleCues.Count; index++)
        {
            var cue = _liveSubtitleCues[index];
            builder.Append(index + 1).Append('\n')
                .Append(FormatVttTime(cue.Start)).Append(" --> ").Append(FormatVttTime(cue.End)).Append('\n')
                .Append(cue.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'))
                .Append("\n\n");
        }
        File.WriteAllText(_liveSubtitlePath, builder.ToString(), new UTF8Encoding(false));
    }

    private static string FormatVttTime(double seconds)
    {
        var value = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}.{value.Milliseconds:000}";
    }

    private void ClearLiveSubtitleTranslation(bool restorePreviousSubtitle)
    {
        lock (_subtitleTrackStateLock)
        lock (_liveSubtitleLock)
            ClearLiveSubtitleTranslationLocked(restorePreviousSubtitle);
    }

    private void ClearLiveSubtitleTranslationLocked(bool restorePreviousSubtitle)
    {
        _storedSubtitleCompletion = null;
        var activationCurrent = _liveSubtitleActivation?.Invoke() != false;
        restorePreviousSubtitle &= activationCurrent;
        try { _liveSubtitleResumeCts?.Cancel(); } catch { }
        _liveSubtitleResumeCts?.Dispose();
        _liveSubtitleResumeCts = null;
        SendTranslationBufferingState(false, null);
        if (_mpv != null)
        {
            var sameLoad = _liveSubtitleFileId == _playbackManager?.CurrentSession?.MediaFileId &&
                _liveSubtitleFileLoadGeneration == Volatile.Read(ref _fileLoadGeneration);
            // Only undo a temporary live selection still owned by this job.
            // A completed job or a newer viewer pick must never restore its
            // pre-translation SID over the currently executed choice.
            var restoreLiveSelection = restorePreviousSubtitle && sameLoad && _liveSubtitleSid > 0 &&
                (int)Math.Round(_mpv.GetPropertyDouble("sid")) == _liveSubtitleSid;
            if (_liveSubtitleSid > 0 && sameLoad)
            {
                try { _mpv.RemoveSubtitle(_liveSubtitleSid); } catch { }
            }
            if (restoreLiveSelection)
            {
                // Restore the latest executed identity, not a SID captured
                // before a viewer pick (or a corrected-sidecar replacement).
                // These tracks are already loaded; do not sub-add while holding
                // the state/live locks or retire a pending picker preference.
                var restoreSid = _preLiveSubtitleSid;
                if (_executedSubtitleFileId == _liveSubtitleFileId)
                {
                    var track = _executedSubtitleTrack;
                    restoreSid = track == null ? 0 :
                        _loadedExternalSubtitleSids.TryGetValue(track.Index, out var cached) &&
                            _mpv.GetSubtitleTrackIds(externalOnly: true).Contains(cached) ? cached :
                        string.Equals(track.Source, "embedded", StringComparison.OrdinalIgnoreCase)
                            ? ResolveNativeEmbeddedSid(track) : 0;
                }
                try { _mpv.SetSubtitleTrack(restoreSid); } catch { }
            }
            if (_resumeAfterLiveSubtitleBuffer && activationCurrent && sameLoad && _playbackManager?.CurrentSessionEnded != true &&
                (!IsWatchTogetherPlayback || !_roomPlaybackPaused) && _mpv.IsPaused)
            {
                try { _mpv.Play(); } catch { }
            }
        }
        DeleteLiveSubtitleFileLocked();
        _liveSubtitleCues.Clear();
        _liveSubtitleJobId = 0;
        _liveSubtitleActivation = null;
        _liveSubtitleOperationOwner = null;
        _liveSubtitleFileId = 0;
        Volatile.Write(ref _liveSubtitleSelection, null);
        _liveSubtitleSid = 0;
        _liveSubtitleFileLoadGeneration = 0;
        _preLiveSubtitleSid = 0;
        _resumeAfterLiveSubtitleBuffer = false;
    }

    private void DeleteLiveSubtitleFileLocked()
    {
        if (!string.IsNullOrWhiteSpace(_liveSubtitlePath))
        {
            try { File.Delete(_liveSubtitlePath); } catch { }
        }
        _liveSubtitlePath = null;
    }

    private static bool TryGetPayloadInt(JsonElement payload, string name, out int value)
    {
        value = 0;
        return payload.ValueKind == JsonValueKind.Object &&
               payload.TryGetProperty(name, out var element) && element.TryGetInt32(out value);
    }

    private static bool TryGetPayloadLong(JsonElement payload, string name, out long value)
    {
        value = 0;
        return payload.ValueKind == JsonValueKind.Object &&
               payload.TryGetProperty(name, out var element) && element.TryGetInt64(out value);
    }

    private static string? TryGetPayloadString(JsonElement payload, string name)
        => payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var element) &&
           element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private sealed record LiveSubtitleCue(double Start, double End, string Text);

    private void ApplyRealtimeMarkersUpdated(JsonElement payload)
    {
        try
        {
            if (MarkerEditPlan.DisplayedFileId(payload, null) is not long id || id > int.MaxValue) return;
            var fileId = (int)id;
            lock (_markerDetailsGate)
            {
                if (_markerReceipt is { } receipt && receipt.FileId == fileId)
                {
                    receipt.Revision++;
                    // A complete occurrence list also replaces kinds omitted from the timing fields.
                    var allSegments = payload.TryGetProperty("marker_segments", out var segments) && segments.ValueKind == JsonValueKind.Array;
                    foreach (var kind in MarkerEditPlan.Kinds)
                        if (allSegments || payload.TryGetProperty(kind, out _)) receipt.Announced.Add(kind);
                }
                if (!ApplyMarkerUpdateLocked(fileId, payload)) return;
            }
            InvokeSubscribersSafely(MarkersChanged, nameof(MarkersChanged));
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"markers_updated handling failed: {ex.Message}");
        }
    }

    // Under _markerDetailsGate, update every copy of the file, but only publish the active one.
    private bool ApplyMarkerUpdateLocked(int fileId, JsonElement payload)
    {
        var versions = MarkerVersions().Where(version => version.FileId == fileId).ToArray();
        if (versions.Length == 0) return false;
        foreach (var candidate in versions) PlaybackMarkerUpdate.Apply(candidate, payload);
        var version = versions[0];
        LogToFile("state_trace.txt", $"Realtime markers_updated applied: fileId={fileId} intro={FormatMarker(version.Intro)} recap={FormatMarker(version.Recap)} credits={FormatMarker(version.Credits)} preview={FormatMarker(version.Preview)}");

        var manager = _playbackManager;
        if (manager?.CurrentSession?.MediaFileId != fileId || manager.WatchDetail is not { } detail) return false;
        if (payload.TryGetProperty("intro", out _)) detail.Intro = version.Intro;
        if (payload.TryGetProperty("credits", out _)) detail.Credits = version.Credits;
        if (payload.TryGetProperty("recap", out _)) detail.Recap = version.Recap;
        if (payload.TryGetProperty("preview", out _)) detail.Preview = version.Preview;
        SendMarkersToOsc();
        return true;
    }

    private static string FormatMarker(TimeRange? marker)
        => marker == null ? "none" : $"{marker.Start:F1}-{marker.End:F1}";

    private Task<CommandResult> HandleWebSocketCommand(WebSocketCommand cmd)
    {
        static Task<CommandResult> Complete(CommandResult result) => Task.FromResult(result);

        switch (cmd.Name)
        {
            case "pause":
                SetPaused(true);
                return Complete(new CommandResult());

            case "unpause":
                SetPaused(false);
                return Complete(new CommandResult());

            case "play_pause":
                SetPaused(_idleRemuxResume.IsReopening ? !_idleRemuxResume.DesiredPaused : _mpv?.IsPaused != true);
                return Complete(new CommandResult());

            case "seek":
                var pos = cmd.GetNumber("position", "position_seconds", "seconds");
                if (pos == null) return Complete(new CommandResult { Status = "rejected", Error = "missing_seek_position" });
                // Someone chose this position for the viewer, so to the companion it is the viewer's seek.
                NoteCompanionSeek(pos.Value);
                SeekFastTo(pos.Value);
                return Complete(new CommandResult());

            case "set_volume":
                var vol = cmd.GetNumber("volume", "level");
                if (vol == null) return Complete(new CommandResult { Status = "rejected", Error = "missing_volume" });
                var normalizedVolume = Math.Min(1, Math.Max(0, vol.Value));
                _mpv?.SetVolume(normalizedVolume * 100);
                // Match the WebUI command contract: a positive remote volume
                // also restores audible output when the player was muted.
                if (normalizedVolume > 0)
                    _mpv?.SetMute(false);
                return Complete(new CommandResult());

            case "display_message":
                ShowNotice(
                    // Server-written title/message are shown as sent; only the fallbacks are catalog text.
                    cmd.GetString("title") ?? AppStrings.Get("web.player.serverMessage.title", fallback: "Playback notice"),
                    cmd.GetString("message") ?? AppStrings.Get("web.player.serverMessage.fallback", fallback: "A server message was received."),
                    "info");
                return Complete(new CommandResult());

            case "server_restarting":
                ShowNotice(
                    cmd.GetString("title") ?? AppStrings.Get("web.player.serverMessage.restartingTitle", fallback: "Server restarting"),
                    cmd.GetString("message") ?? AppStrings.Get("web.player.serverMessage.restarting", fallback: "Playback may end shortly while the server restarts."),
                    "warning");
                return Complete(new CommandResult());

            case "server_shutting_down":
                ShowNotice(
                    cmd.GetString("title") ?? AppStrings.Get("web.player.serverMessage.shuttingDownTitle", fallback: "Server shutting down"),
                    cmd.GetString("message") ?? AppStrings.Get("web.player.serverMessage.shuttingDown", fallback: "Playback may end shortly while the server shuts down."),
                    "warning");
                return Complete(new CommandResult());

            case "plan_invalidated":
                if (!PlaybackPlanInvalidation.TryCreate(cmd.Payload, out var invalidation))
                    return Complete(new CommandResult
                    {
                        Status = "rejected",
                        Error = "invalid_plan_invalidated_payload",
                    });
                StartPlanInvalidationRecovery(invalidation);
                return Complete(new CommandResult());

            case "stop":
            case "terminate":
                // Serialize this notice with a racing final progress/replan response. A command from
                // a disconnected control socket must never close the replacement session.
                App.MainWindowInstance?.DispatcherQueue?.TryEnqueue(() =>
                {
                    var sessionId = cmd.OriginSessionId;
                    if (sessionId.Length == 0) return;
                    var active = _playbackManager?.SessionId;
                    if (active != null && active != sessionId) return;
                    var endNotice = PlaybackControlRules.EndNotice(cmd.Name, cmd.GetString("title"),
                        cmd.GetString("message"), cmd.Reason, cmd.IssuedByKind);
                    if (_serverEndedSessionLeft == sessionId)
                    {
                        // The server revokes before it sends the control command. The 410 may have
                        // already started closing the player when the actual admin reason arrives.
                        if (_serverEndNoticeKey is { } key && cmd.IssuedByKind == "admin" && endNotice != null)
                        {
                            _serverEndNoticeKey = null;
                            App.Services.GetRequiredService<ToastService>().PlaybackEnded(endNotice, key, replaceOnly: true);
                        }
                        return;
                    }
                    lock (_playbackBusyLock)
                    {
                        var manager = _playbackManager;
                        if (_closing || manager == null || manager.SessionId != sessionId) return;
                        _serverEndedSessionLeft = sessionId;
                        _serverEndNoticeKey = null;
                        // Retire this transport just as a final 410 would, without
                        // canceling a successor waiting on the restart gate.
                        manager.ReportServerEnd(sessionId, cmd.IssuedByKind == "admin"
                            ? PlaybackSessionEndReason.Administrator : PlaybackSessionEndReason.Ended);
                        _mpv?.Pause();
                    }
                    if (endNotice != null) App.Services.GetRequiredService<ToastService>().Warning(endNotice);
                    _ = CloseEndedPlaybackAsync(sessionId);
                });
                return Complete(new CommandResult());

            default:
                return Complete(new CommandResult { Status = "rejected", Error = "unsupported" });
        }
    }

    private void StartPlanInvalidationRecovery(PlaybackPlanInvalidation invalidation)
        => _ = ObservePlanInvalidationRecoveryAsync(invalidation);

    private async Task ObservePlanInvalidationRecoveryAsync(
        PlaybackPlanInvalidation invalidation)
    {
        var gateAcquired = false;
        try
        {
            await _planInvalidationGate.WaitAsync().ConfigureAwait(false);
            gateAcquired = true;
            var result = await HandlePlanInvalidationAsync(invalidation).ConfigureAwait(false);
            if (!string.Equals(result.Status, "completed", StringComparison.Ordinal))
            {
                LogToFile(
                    "state_trace.txt",
                    $"Plan invalidation recovery rejected: {result.Error ?? "unknown"}");
            }
        }
        catch (Exception ex)
        {

            LogToFile(
                "player_recovery_error.txt",
                $"Unhandled plan invalidation recovery failure: {ex}");
        }
        finally
        {
            if (gateAcquired)
                _planInvalidationGate.Release();
        }
    }

    private async Task<CommandResult> HandlePlanInvalidationAsync(
        PlaybackPlanInvalidation invalidation)
    {
        var manager = _playbackManager;
        var currentSession = manager?.CurrentSession;
        if (manager == null || currentSession == null || currentSession.ProtocolVersion < 3 || _mpv == null)
            return new CommandResult { Status = "rejected", Error = "plan_invalidation_unsupported" };

        var ct = _playbackCts?.Token ?? CancellationToken.None;
        PlaybackBusyOwner? busyOwner = null;
        // Publish before sampling position. A newer seek must land on the
        // surviving input or on the exact load submitted by this invalidation.
        var copyReady = _activeTransportPlan?.HasPlannedCopyWindow == true
            ? new TaskCompletionSource<PlaybackTransportPlan?>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        PlaybackTransportPlan? survivingPlan = null;
        // Suppress outgoing EOF while waiting without retiring an in-flight
        // switch's claim: an invalidation of its old plan can become a no-op.
        var currentPosition = Position;
        var wasPaused = IsPaused;
        _copyInvalidation = copyReady?.Task;
        Interlocked.Increment(ref _pendingPlanInvalidations);
        try
        {
            currentPosition = CurrentMediaPosition;
            wasPaused = CaptureUserPausedState();
            var replacement = await manager.ReplanInvalidatedPlanAsync(
                invalidation.PlanId,
                invalidation.Reason,
                currentPosition,
                ct).ConfigureAwait(false);
            if (replacement == null)
            {
                await ReconcileDeferredSubtitleSelectionAsync(manager, currentSession);
                if (ReferenceEquals(manager, _playbackManager) && ReferenceEquals(currentSession, manager.CurrentSession))
                    survivingPlan = _activeTransportPlan;
                return new CommandResult();
            }
            if (_closing || State == PlayerState.Idle || manager.CurrentSessionEnded ||
                !ReferenceEquals(_playbackManager, manager) ||
                !ReferenceEquals(manager.CurrentSession, replacement))
                return new CommandResult { Status = "rejected", Error = "playback_session_changed" };
            busyOwner = BeginPlaybackBusy(loading: false);

            var version = Versions.FirstOrDefault(item => item.FileId == replacement.MediaFileId)
                ?? throw new InvalidOperationException("The replanned media version is unavailable.");
            var streamUrl = manager.StreamUrl
                ?? throw new InvalidOperationException("No stream URL was returned after plan invalidation.");
            var prepared = await PreparePlaybackTransportAsync(
                replacement,
                version,
                streamUrl,
                currentPosition,
                ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (_closing || State == PlayerState.Idle || manager.CurrentSessionEnded ||
                !ReferenceEquals(_playbackManager, manager) ||
                !ReferenceEquals(manager.CurrentSession, replacement))
            {
                ReleasePlaybackBusy(busyOwner);
                return new CommandResult { Status = "rejected", Error = "playback_session_changed" };
            }

            PlayMethod = replacement.PlayMethod;
            _activeQualityTier = replacement.ActiveQuality;
            ApplyPreparedTransport(prepared);
            BeginMpvLoad(prepared, wasPaused);
            survivingPlan = prepared.Plan;
            _mpv.SendScriptMessage("osc-set-play-method", PlayMethod ?? "direct");
            LogToFile(
                "state_trace.txt",
                $"Realtime plan invalidation adopted plan={replacement.PlanId} " +
                $"reason={invalidation.Reason} position={currentPosition:F1}");
            return new CommandResult();
        }
        catch (Exception ex) when (ex is PlaybackSessionEndedException || manager.CurrentSessionEnded)
        {
            if (busyOwner != null) ReleasePlaybackBusy(busyOwner);
            return new CommandResult { Status = "rejected", Error = "playback_session_changed" };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (busyOwner != null) ReleasePlaybackBusy(busyOwner);
            return new CommandResult { Status = "rejected", Error = "playback_canceled" };
        }
        catch (Exception ex)
        {
            LogToFile("player_recovery_error.txt", $"Plan invalidation failed: {ex}");
            EnterPlaybackTerminalState(ex, currentPosition, "plan_invalidated", wasPaused);
            return new CommandResult
            {
                Status = "rejected",
                Error = ex is PlaybackPlanTerminalException terminal
                    ? terminal.Reason
                    : "plan_invalidation_failed",
            };
        }
        finally
        {
            var lastInvalidation = Interlocked.Decrement(ref _pendingPlanInvalidations) == 0;
            _copyInvalidation = null;
            copyReady?.TrySetResult(survivingPlan);
            if (lastInvalidation) ResumeSuppressedEpisodeEnd();
            // Also release announcements after a no-op invalidation (no
            // FILE_LOADED), or one whose load completed before this finally.
            ResumePendingSubtitleReadyRefreshes();
        }
    }

    internal event Action<string>? PlaybackNoticeShown;

    private void ShowNotice(string title, string message, string tone)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["title"] = title,
            ["message"] = message,
            ["tone"] = tone
        });
        _mpv?.SendScriptMessage("osc-show-notice", json);
        InvokeSubscribersSafely(PlaybackNoticeShown, title, nameof(PlaybackNoticeShown));
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    public static string FormatTime(double totalSeconds)
    {
        if (totalSeconds < 0) totalSeconds = 0;
        var ts = TimeSpan.FromSeconds(totalSeconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    /// <summary>A media language code's display name in the interface language (English names are the fallback).</summary>
    public static string LanguageCodeToName(string? code)
    {
        if (string.IsNullOrEmpty(code)) return AppStrings.Get("web.languageName.unknown", fallback: "Unknown");
        return AudioTrackDisplayText.LanguageName(code, EnglishLanguageName(code));
    }

    private static string EnglishLanguageName(string code)
    {
        return code.ToLowerInvariant() switch
        {
            "eng" or "en" => "English",
            "spa" or "es" => "Spanish",
            "fre" or "fra" or "fr" => "French",
            "ger" or "deu" or "de" => "German",
            "ita" or "it" => "Italian",
            "por" or "pt" => "Portuguese",
            "rus" or "ru" => "Russian",
            "jpn" or "ja" => "Japanese",
            "kor" or "ko" => "Korean",
            "chi" or "zho" or "zh" => "Chinese",
            "ara" or "ar" => "Arabic",
            "hin" or "hi" => "Hindi",
            "tur" or "tr" => "Turkish",
            "pol" or "pl" => "Polish",
            "dut" or "nld" or "nl" => "Dutch",
            "swe" or "sv" => "Swedish",
            "dan" or "da" => "Danish",
            "fin" or "fi" => "Finnish",
            "nob" or "nor" or "no" => "Norwegian",
            "cze" or "ces" or "cs" => "Czech",
            "hun" or "hu" => "Hungarian",
            "rum" or "ron" or "ro" => "Romanian",
            "bul" or "bg" => "Bulgarian",
            "hrv" or "hr" => "Croatian",
            "srp" or "sr" => "Serbian",
            "bos" or "bs" => "Bosnian",
            "mkd" or "mac" or "mk" => "Macedonian",
            "slo" or "slk" or "sk" => "Slovak",
            "slv" or "sl" => "Slovenian",
            "gre" or "ell" or "el" => "Greek",
            "heb" or "he" => "Hebrew",
            "tha" or "th" => "Thai",
            "vie" or "vi" => "Vietnamese",
            "ind" or "id" => "Indonesian",
            "may" or "msa" or "ms" => "Malay",
            "fil" or "tl" => "Filipino",
            "ukr" or "uk" => "Ukrainian",
            "cat" or "ca" => "Catalan",
            "baq" or "eus" or "eu" => "Basque",
            "glg" or "gl" => "Galician",
            "tam" or "ta" => "Tamil",
            "tel" or "te" => "Telugu",
            "ben" or "bn" => "Bengali",
            "per" or "fas" or "fa" => "Persian",
            _ => code.ToUpperInvariant()
        };
    }

    private static readonly QueuedLocalLog _queuedLog = new();
    private static readonly Timer _logFlushTimer = new(_ => _queuedLog.TryFlush(), null, 100, 200);

    internal static void FlushLogs() => _queuedLog.Flush();

    /// <summary>A flush that gives up waiting after <paramref name="limit"/>; see <see cref="QueuedLocalLog.Flush(TimeSpan)"/>.</summary>
    internal static bool FlushLogsWithTimeout(TimeSpan limit) => _queuedLog.Flush(limit);

    private static void InvokeSubscribersSafely(Action? handlers, string eventName)
    {
        if (handlers == null)
            return;

        foreach (var subscriber in handlers.GetInvocationList().Cast<Action>())
        {
            try { subscriber(); }
            catch (Exception ex)
            {
                LogToFile("state_trace.txt", $"{eventName} subscriber failed: {ex}");
            }
        }
    }

    private static void InvokeSubscribersSafely<T>(Action<T>? handlers, T value, string eventName)
    {
        if (handlers == null)
            return;

        foreach (var subscriber in handlers.GetInvocationList().Cast<Action<T>>())
        {
            try { subscriber(value); }
            catch (Exception ex)
            {
                LogToFile("state_trace.txt", $"{eventName} subscriber failed: {ex}");
            }
        }
    }

    private static void LogToFile(string fileName, string content)
    {
        _queuedLog.Enqueue(fileName, content);
    }

}
