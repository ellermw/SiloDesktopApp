using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using Windows.Networking.Connectivity;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    private readonly object _bufferingGate = new();
    private BufferingQualityController? _bufferingController;
    private readonly NativeMediaThroughputMeter _nativeMediaMeter = new();
    private PlaybackManager? _bufferingManager;
    private PlaybackStartResponse? _bufferingSession;
    private MediaRecoveryMeter? _bufferingRecoveryMeter;
    private (PlaybackAuthorityScope Authority, ApiIdentityContext Owner, string Network)? _bufferingRecoverySource;
    private bool _bufferingRecoveryTrouble;
    private (PlaybackAuthorityScope Authority, ApiIdentityContext Owner)? _limitedPlaybackConnection;
    private long _bufferingLastDataAt;
    private int _bufferingActionRunning;
    private double? _bufferingLastPosition;
    private long _bufferingLastPositionAt;
    private bool _bufferingObscured;
    // Samples are taken outside _bufferingGate, so they need their own
    // ordering: one sample at a time, discarded if a plan was adopted or
    // ended while libmpv was being read.
    private int _bufferingSampling;
    private int _bufferingCacheSampling;
    private long _bufferingPlanGeneration;
    private string? _publishedBufferingPill;
    private bool _bufferingOutage, _publishedBufferingOutage;
    // Keep the synchronous native boundary separate from controller bookkeeping.
    private Func<SiloPlayer.Player.MpvPlayer, (long? Bytes, double? InputBytesPerSecond, double BufferedSeconds, double? SinceLastByteMs, bool TransportFailing, bool Seeking)> _readBufferingNetwork = static player => player.ReadMediaNetworkObservation();
    private Action<SiloPlayer.Player.MpvPlayer, string> _writeBufferingPill = static (player, pill) => player.SendScriptMessage("osc-buffering-quality", pill);
    private sealed record BufferingPillPublication(SiloPlayer.Player.MpvPlayer Player, string Text, long Generation, bool Outage);
    private BufferingPillPublication? _pendingBufferingPill;
    private bool _bufferingPillPublishing;
    private sealed record BufferingActionOwner(PlaybackManager Manager, PlaybackStartResponse Session,
        PlaybackAuthorityScope Authority, BufferingQualityController Controller);
    public event Action? BufferingQualityChanged;
    public string? BufferingQualityPill { get { lock (_bufferingGate) return _bufferingObscured || IsWatchTogetherPlayback ? null : _bufferingController?.Pill; } }
    public string BufferingQualityPlaybackInfo => _playbackManager?.ConnectionPlan?.BandwidthLimit is { } limit && limit.ExpiresAt > DateTimeOffset.UtcNow
        ? $"{limit.Kbps / 1000d:0.#} Mbps after buffering · expires {limit.ExpiresAt.ToLocalTime():g}" : "";
    public void RefreshConnectionObservation()
    {
        _ = RefreshConnectionObservationCoreAsync(_localAuthority);
    }
    private async Task RefreshConnectionObservationCoreAsync(PlaybackAuthorityScope authority, bool playbackEnded = false,
        ApiIdentityContext? limitedOwner = null)
    {
        try
        {
            if (!authority.Auth.IsLoggedIn || authority.Auth.SelectedProfileId == null) return;
            var network = PlaybackConnectionNetwork.Capture();
            var observer = PlaybackConnectionService.For(authority.PlaybackApi);
            if (playbackEnded)
                await observer.PlaybackEndedAsync(network.Key, network.Metered, network.Transport, limitedOwner);
            else
                await observer.RefreshAsync(network.Key, network.Metered, network.Transport, true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { LogToFile("state_trace.txt", $"Connection observation unavailable: {ex.GetType().Name}"); }
    }
    private void InitializeConnectionObservation()
    {
        NetworkInformation.NetworkStatusChanged += OnPlaybackNetworkChanged;
        _localAuthority.Auth.LoggedOut += RetireConnectionObservation;
    }
    private void OnPlaybackNetworkChanged(object sender)
    {
        var network = PlaybackConnectionNetwork.CaptureSafely().Key;
        lock (_bufferingGate)
        {
            if (_bufferingRecoverySource is { } source && source.Network != network)
                _bufferingRecoverySource = null;
        }
        RefreshConnectionObservation();
    }
    private void RetireConnectionObservation() => PlaybackConnectionService.For(_localAuthority.PlaybackApi).Retire();
    internal IDisposable AcquireThemeMusicActivity() => PlaybackConnectionService.For(_localAuthority.PlaybackApi).AcquireMediaActivity();
    private void SetConnectionMediaActive(bool active)
    {
        PlaybackConnectionService.For(_localAuthority.PlaybackApi).SetMediaActive(active);
        if (!ReferenceEquals(_localAuthority.PlaybackApi, _activeAuthority.PlaybackApi))
            PlaybackConnectionService.For(_activeAuthority.PlaybackApi).SetMediaActive(active);
    }
    private void SynchronizeConnectionMediaActivity(bool? paused = null, bool? buffering = null)
    {
        // A user pause frees the link for Settings' test. A source load or
        // paused-for-cache stall still owns it, and resuming cancels a test
        // before playback competes with the transfer.
        var active = !_closing && _playbackTerminalState == null &&
            (IsLoading || _switchingContent || State != PlayerState.Idle &&
                ((buffering ?? _mpv?.IsBufferingForCache) == true || !(paused ?? IsPaused)));
        SetConnectionMediaActive(active);
    }
    private void AdoptBufferingQualityPlan()
    {
        lock (_bufferingGate)
        {
            _bufferingPlanGeneration++;
            _bufferingOutage = false;
            FlushBufferingSummaryCore();
            var manager = _playbackManager;
            if (manager?.CurrentSession is not { } session || !manager.SupportsBufferingQuality) { _bufferingController = null; PublishBufferingPillCore(force: true); return; }
            if (!ReferenceEquals(_bufferingManager, manager) || _bufferingSession?.PlaybackAttemptId != session.PlaybackAttemptId)
                _bufferingController = null;
            _bufferingController ??= new(manager.BufferingQualityMode, () => _bufferingRecoveryMeter?.ResetRecovery());
            _bufferingManager = manager; _bufferingSession = session;
            _bufferingRecoveryTrouble = false;
            _bufferingRecoverySource = null;
            _bufferingRecoveryMeter = null;
            if (manager.SupportsPlanSummary && manager.SupportsConnectionRecovery)
            {
                var network = PlaybackConnectionNetwork.CaptureSafely().Key;
                if (network is not ("offline" or "unavailable"))
                {
                    var authority = _activeAuthority;
                    _bufferingRecoverySource = (authority, authority.PlaybackApi.CaptureConnectionOwner(), network);
                    if (_hlsProxy != null || _directStreamProxy != null)
                        _bufferingRecoveryMeter = new() { OnMediaTrouble = OnRecoveryMediaTrouble };
                }
            }
            if (_hlsProxy != null) _hlsProxy.RecoveryMeter = _bufferingRecoveryMeter;
            if (_directStreamProxy != null) _directStreamProxy.RecoveryMeter = _bufferingRecoveryMeter;
            var plan = manager.ConnectionPlan;
            var delivered = plan?.EffectiveRecipe.BitrateKbps is > 0 && session.Delivery == "server_transcode_hls"
                ? plan.EffectiveRecipe.BitrateKbps.Value : plan?.Source.BitrateKbps ?? ActiveVersion?.Bitrate ?? 0;
            _bufferingController.Mode = manager.BufferingQualityMode;
            _bufferingController.Adopt(new(session.PlanId ?? "", Guid.NewGuid().ToString(), manager.QualityPreference,
                session.ActiveQuality, delivered, session.AvailableQualities,
                plan?.DegradationWarnings.Any(w => w.Code == "quality_reduction_unavailable") == true), Environment.TickCount64);
            _nativeMediaMeter.Reset(); _bufferingLastDataAt = Environment.TickCount64; _bufferingLastPosition = null;
            PublishBufferingPillCore(force: true);
        }
    }

    private void ApplyLiveBufferingQuality(PlaybackManager manager, string mode)
    {
        lock (_bufferingGate)
        {
            if (!ReferenceEquals(manager, _playbackManager) || !manager.SupportsBufferingQuality) return;
            manager.BufferingQualityMode = mode;
            if (_bufferingController != null) _bufferingController.Mode = mode;
        }
    }

    private void OnRecoveryMediaTrouble(MediaRecoveryMeter meter)
    {
        lock (_bufferingGate)
            if (ReferenceEquals(meter, _bufferingRecoveryMeter))
                _bufferingController?.ReportRecoveryMediaTrouble(Environment.TickCount64);
    }

    private void ObserveBufferingQuality() => ObserveBufferingQualityCore(null);
    private void ObserveBufferingQualityCore(bool? cacheTransition)
    {
        // A libmpv read can outlast the 1s watchdog period; a later tick must
        // not overtake this sample. Native cache transitions take priority
        // only on the recovery clock, never over a watchdog quality tick.
        var native = cacheTransition.HasValue;
        if (native) Interlocked.Increment(ref _bufferingCacheSampling);
        else if (Interlocked.Exchange(ref _bufferingSampling, 1) != 0) return;
        BufferingQualityAction? action = null;
        BufferingActionOwner? actionOwner = null;
        try
        {
            var mpv = _mpv;
            if (Volatile.Read(ref _bufferingController) == null || mpv == null || _closing || State == PlayerState.Idle) return;
            var plan = Interlocked.Read(ref _bufferingPlanGeneration);
            var lastDataAt = Interlocked.Read(ref _bufferingLastDataAt);
            var now = Environment.TickCount64;
            var output = _nativeOutputOwner;
            if (native && (_bufferingManager?.SupportsConnectionRecovery != true || output == null || !output.FileLoaded ||
                !OwnsNativeOutput(output) || !mpv.IsCurrentInput(output.Url))) return;
            // libmpv reads can wait for a busy player core. Take them before the
            // gate that UI-thread pill reads and key handling also take.
            var cacheWait = cacheTransition ?? mpv.IsBufferingForCache;
            var sample = _readBufferingNetwork(mpv);
            var paused = _restorePausedAfterLoad ?? CaptureUserPausedState();
            var ended = paused && _bufferingManager?.SupportsConnectionRecovery == true && mpv.GetPropertyFlag("eof-reached");
            var position = CurrentMediaPosition;
            // Waiting while the direct path is down is an outage. It must not lower the quality or teach a limit.
            var pathDown = DirectMedia?.IsPathDown(Volatile.Read(ref _watchedDirectTransport)) == true;
            lock (_bufferingGate)
            {
                if (plan != _bufferingPlanGeneration || _bufferingController == null || !ReferenceEquals(_mpv, mpv) || _closing || State == PlayerState.Idle || !ReferenceEquals(_bufferingManager, _playbackManager)) return;
                if (native && !ReferenceEquals(output, _nativeOutputOwner)) return;
                var jump = !native && NativeBufferingSignalPolicy.IsPositionJump(_bufferingLastPosition, _bufferingLastPositionAt, position, now);
                var seeking = sample.Seeking || _qualitySwitchActive || (_switchingContent && _transportHasFirstOutput);
                var skipMeasurement = seeking || jump || !double.IsFinite(sample.BufferedSeconds);
                var rate = native ? null : _nativeMediaMeter.Observe(now, sample.Bytes, paused, skipMeasurement);
                // HLS raw input proves liveness even when the watchdog's position
                // jumped or the rate is too low to use as a throughput estimate.
                var input = sample.Bytes == null ? sample.InputBytesPerSecond.GetValueOrDefault() : 0;
                var receiving = input > 0 && double.IsFinite(input);
                if (receiving && !paused && !skipMeasurement)
                {
                    var kbps = input * 8 / 1000;
                    rate = kbps >= 100 ? (int)Math.Min(kbps, 1000000) : null;
                }
                // A later resume may already have published fresh bytes. They
                // cannot change the silence observed before the renderer deadline.
                if (_bufferingLastDataAt <= now) lastDataAt = _bufferingLastDataAt;
                if (receiving || rate != null)
                {
                    lastDataAt = now;
                    _bufferingLastDataAt = Math.Max(_bufferingLastDataAt, now);
                }
                var wait = cacheWait || (!_transportHasFirstOutput && IsLoading);
                var silence = sample.SinceLastByteMs ?? now - lastDataAt;
                var segmented = _bufferingSession?.Delivery is "server_transcode_hls" or "server_remux_hls";
                var outage = NativeBufferingSignalPolicy.IsOutage(wait, sample.TransportFailing || pathDown, silence, segmented);
                var observation = new BufferingObservation(now, wait, paused, seeking, outage, IsWatchTogetherPlayback,
                    sample.BufferedSeconds, rate, _bufferingObscured, _transportHasFirstOutput, ended,
                    _bufferingRecoveryTrouble || sample.TransportFailing, position);
                if (native)
                {
                    _bufferingController.ObserveRecovery(observation, watchdogPending: Volatile.Read(ref _bufferingSampling) != 0);
                    return;
                }
                _bufferingLastPosition = position; _bufferingLastPositionAt = now;
                _bufferingOutage = outage && !paused && !skipMeasurement;
                action = _bufferingController.Observe(observation, cacheTransitionPending: Volatile.Read(ref _bufferingCacheSampling) != 0,
                    qualityPositionJump: jump);
                actionOwner = CaptureBufferingActionOwnerCore();
                if (_bufferingManager != null) _bufferingManager.KeptBufferingEstimateKbps = _bufferingController.KeptEstimateKbps;
                PublishBufferingPillCore();
            }
        }
        finally
        {
            // Release under the publication gate so a completed read can't
            // strand its peer's observations, even on a failed or stale read.
            lock (_bufferingGate)
            {
                if (native) Interlocked.Decrement(ref _bufferingCacheSampling);
                else Volatile.Write(ref _bufferingSampling, 0);
                if (Volatile.Read(ref _bufferingCacheSampling) == 0 && Volatile.Read(ref _bufferingSampling) == 0)
                    _bufferingController?.FlushPendingRecovery();
            }
        }
        if (action != null && actionOwner != null) DispatchBufferingAction(action, actionOwner);
    }
    public void SetBufferingPillObscured(bool obscured)
    {
        lock (_bufferingGate) { _bufferingObscured = obscured; PublishBufferingPillCore(); }
    }
    public void KeepBufferingQuality()
    {
        lock (_bufferingGate) { _bufferingController?.Keep(); PublishBufferingPillCore(); }
    }
    public Task LowerBufferingQualityAsync() => BufferingPillActionAsync(false);
    public Task RestoreBufferingQualityAsync() => BufferingPillActionAsync(true);
    private bool TryBufferingStartupRecovery()
    {
        BufferingQualityAction? action;
        BufferingActionOwner? owner;
        lock (_bufferingGate)
        {
            if (IsWatchTogetherPlayback || IsDirectPathLost(_bufferingSession)) return false;
            action = _bufferingController?.StartDeadlinePassed(Environment.TickCount64);
            owner = CaptureBufferingActionOwnerCore();
        }
        if (action == null || owner == null) return false;
        DispatchBufferingAction(action, owner); return true;
    }
    private Task BufferingPillActionAsync(bool restore)
    {
        BufferingQualityAction? action;
        BufferingActionOwner? owner;
        lock (_bufferingGate)
        {
            if (IsWatchTogetherPlayback) return Task.CompletedTask;
            action = restore ? _bufferingController?.Restore(Environment.TickCount64) : _bufferingController?.Accept(Environment.TickCount64);
            owner = CaptureBufferingActionOwnerCore();
            PublishBufferingPillCore();
        }
        return action?.Replan is { } replan && owner != null ? ApplyBufferingQualityAsync(replan, owner) : Task.CompletedTask;
    }
    private BufferingActionOwner? CaptureBufferingActionOwnerCore() => _bufferingManager != null && _bufferingSession != null && _bufferingController != null
        ? new(_bufferingManager, _bufferingSession, _activeAuthority, _bufferingController) : null;
    private bool IsBufferingActionCurrent(BufferingActionOwner owner) => !_closing && !IsWatchTogetherPlayback &&
        ReferenceEquals(owner.Manager, _playbackManager) && ReferenceEquals(owner.Session, owner.Manager.CurrentSession) &&
        ReferenceEquals(owner.Authority, _activeAuthority) && ReferenceEquals(owner.Controller, _bufferingController);
    private void DispatchBufferingAction(BufferingQualityAction action, BufferingActionOwner owner)
    {
        var dispatcher = App.MainWindowInstance?.DispatcherQueue;
        dispatcher?.TryEnqueue(() =>
        {
            if (!IsBufferingActionCurrent(owner)) return;
            if (action.Replan is { } replan) _ = ApplyBufferingQualityAsync(replan, owner);
            else if (action.Kind == "cant_lower") ShowNotice(HudText("bufferingQuality.prompt.title", "Playback keeps buffering"), HudText("bufferingQuality.cantLower", "Can't lower quality for this video"), "info");
        });
    }
    private async Task ApplyBufferingQualityAsync(PlaybackBufferingReplan replan, BufferingActionOwner actionOwner)
    {
        if (Interlocked.Exchange(ref _bufferingActionRunning, 1) != 0) return;
        var manager = _playbackManager; var owner = _activeAuthority;
        try
        {
            if (!IsBufferingActionCurrent(actionOwner) || manager == null) return;
            if (replan.LearnedLimit != "clear" && IsDirectPathLost(actionOwner.Session))
            {
                // The path is gone, not slow, and its recovery replans. Take the unsent lowering back.
                lock (_bufferingGate) actionOwner.Controller.ReplanFailed(unsent: true);
                return;
            }
            manager.KeptBufferingEstimateKbps = replan.LearnedLimit == "clear" ? null : replan.BandwidthEstimateKbps;
            await SwitchQualityTierAsync(replan.QualityPreference, replan, actionOwner.Session);
            if (!ReferenceEquals(owner, _activeAuthority) || !ReferenceEquals(manager, _playbackManager)) return;
            if (!ReferenceEquals(_bufferingSession, manager.CurrentSession))
                lock (_bufferingGate) _bufferingController?.ReplanFailed(unsent: false);
        }
        finally { Interlocked.Exchange(ref _bufferingActionRunning, 0); }
    }
    private void PublishBufferingPillCore(bool force = false)
    {
        var pill = _bufferingObscured || IsWatchTogetherPlayback ? null : _bufferingController?.Pill;
        if (!force && _publishedBufferingPill == pill && _publishedBufferingOutage == _bufferingOutage) return;
        _publishedBufferingPill = pill;
        _publishedBufferingOutage = _bufferingOutage;
        // Called with the controller gate held. Only capture managed state here:
        // mpv_command can block just like mpv_get_property. One worker sends
        // outside the UI gate, coalescing pending updates without reordering an
        // in-flight send and the latest replacement/clear.
        _pendingBufferingPill = _mpv is { } player ? new(player, pill ?? "", _bufferingPlanGeneration, _bufferingOutage) : null;
        if (!_bufferingPillPublishing && _pendingBufferingPill != null)
        {
            _bufferingPillPublishing = true;
            ThreadPool.QueueUserWorkItem(_ => DrainBufferingPill());
        }
        App.MainWindowInstance?.DispatcherQueue?.TryEnqueue(() => BufferingQualityChanged?.Invoke());
    }
    private void DrainBufferingPill()
    {
        while (true)
        {
            BufferingPillPublication publication;
            lock (_bufferingGate)
            {
                if (_pendingBufferingPill is not { } pending)
                {
                    _bufferingPillPublishing = false;
                    return;
                }
                _pendingBufferingPill = null;
                if (pending.Generation != _bufferingPlanGeneration || !ReferenceEquals(pending.Player, _mpv)) continue;
                publication = pending;
            }
            try
            {
                _writeBufferingPill(publication.Player, publication.Text);
                publication.Player.SendScriptMessage("osc-set-connection-outage", publication.Outage ? "true" : "false");
            }
            catch (Exception ex) { LogToFile("state_trace.txt", $"Buffering pill publication failed: {ex.GetType().Name}"); }
        }
    }
    private void FlushBufferingSummaryBeforeStart(PlaybackStartResponse outgoing)
    {
        lock (_bufferingGate)
            if (_bufferingSession?.SessionId == outgoing.SessionId && _bufferingSession?.PlaybackAttemptId == outgoing.PlaybackAttemptId)
                FlushBufferingSummaryCore(beforeStart: true);
    }
    private void FlushEndedBufferingSummary()
    {
        lock (_bufferingGate)
            if (_bufferingManager is { SupportsConnectionRecovery: true, SupportsPlanSummary: true })
                FlushBufferingSummaryCore(ended: true);
    }
    private void FlushBufferingSummaryCore(bool ended = false, bool beforeStart = false)
    {
        if (_bufferingController?.Plan is not { } plan || _bufferingManager == null || _bufferingSession == null) return;
        var summary = _bufferingController.EndSummary(Environment.TickCount64, ended);
        if (!beforeStart) _bufferingController.Stop(Environment.TickCount64, ended);
        if (summary == null) return;
        if (IsWatchTogetherPlayback) summary.BufferingAction = "none";
        var recoveryEnabled = _bufferingRecoverySource is { } source &&
            source.Authority.PlaybackApi.IsCurrentConnectionOwner(source.Owner) &&
            PlaybackConnectionNetwork.CaptureSafely().Key == source.Network;
        int? headroom = null;
        if (recoveryEnabled && _bufferingRecoverySource is { } openedOn)
        {
            headroom = _bufferingRecoveryMeter?.HeadroomKbps(summary.CleanPlayedMs);
            // The reading shown and kept here is the regular connection's; a direct plan's rate belongs to another one.
            if (headroom is int rate && _bufferingSession.DirectTransport == null)
                PlaybackConnectionService.For(openedOn.Authority.PlaybackApi)
                    .NotePlaybackRecovery(openedOn.Owner, openedOn.Network, summary.CleanPlayedMs, rate);
        }
        _ = _bufferingManager.ReportRouteEventAsync(_bufferingSession, "plan_summary",
            summary.Diagnostics(plan.DeliveredKbps, recoveryEnabled, headroom));
    }
    private void EndBufferingQuality()
    {
        lock (_bufferingGate)
        {
            _bufferingPlanGeneration++;
            _bufferingOutage = false;
            FlushBufferingSummaryCore();
            _bufferingController = null;
            _bufferingManager = null;
            _bufferingSession = null;
            _bufferingRecoverySource = null;
            _bufferingRecoveryMeter = null;
            PublishBufferingPillCore(force: true);
        }
        // Closing first flushes the summary, then reaches Idle after stopping mpv.
        if (!_closing || State == PlayerState.Idle) SetConnectionMediaActive(false);
        if (State == PlayerState.Idle) RefreshAfterPlayback();
    }
    private void RefreshAfterPlayback()
    {
        (PlaybackAuthorityScope Authority, ApiIdentityContext Owner)? limitedPlayback;
        lock (_bufferingGate)
        {
            limitedPlayback = _limitedPlaybackConnection;
            _limitedPlaybackConnection = null;
        }
        _ = RefreshConnectionObservationCoreAsync(_localAuthority, playbackEnded: true,
            limitedOwner: limitedPlayback?.Authority == _localAuthority ? limitedPlayback.Value.Owner : null);
        if (!ReferenceEquals(_activeAuthority, _localAuthority))
            _ = RefreshConnectionObservationCoreAsync(_activeAuthority, playbackEnded: true,
                limitedOwner: limitedPlayback?.Authority == _activeAuthority ? limitedPlayback.Value.Owner : null);
    }
    private void RecordLimitedPlaybackConnection()
    {
        lock (_bufferingGate)
        {
            if (!_closing && _playbackManager is { SupportsConnectionRecovery: true, ConnectionPlan.BandwidthLimit: not null })
                _limitedPlaybackConnection = (_activeAuthority, _activeAuthority.ApiClient.CaptureIdentityContext());
        }
    }

    private void SetPlaybackOutage(bool outage)
    {
        lock (_bufferingGate)
        {
            _bufferingRecoveryTrouble = outage;
            if (outage) _bufferingController?.SetRecoveryTrouble(true, Environment.TickCount64);
            _bufferingOutage = outage;
            PublishBufferingPillCore();
        }
    }
}
