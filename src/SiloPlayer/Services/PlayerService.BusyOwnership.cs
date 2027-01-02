using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Player;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    private readonly object _playbackBusyLock = new();
    private EpisodeEnd? _suppressedEpisodeEnd;
    private long _playbackBusyRevision;
    // A queued switch can inherit an adopted subtitle grant before it has
    // entered the restart gate. Its lifetime extends through the switch core.
    private sealed class SubtitlePreemption : IDisposable
    {
        public long Revision;
        public long? ReleasedRevision;
        public bool? PauseIntent;
        public PlaybackStartResponse? AdoptedSession;
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() => Finished.TrySetResult();
    }
    private SubtitlePreemption? _subtitlePreemption;

    // Legacy selections already own a dispatch revision. Other switches must
    // present the exact preemption they took before entering the drain.
    private SubtitlePreemption? PendingSubtitleGrant(SubtitlePreemption? owner)
    {
        lock (_playbackBusyLock)
            return _subtitlePreemption is { PauseIntent: not null } pending && !pending.Finished.Task.IsCompleted &&
                (owner == null ? pending.Revision == _playbackBusyRevision :
                    ReferenceEquals(pending, owner) && pending.Revision == _playbackBusyRevision)
                ? pending : null;
    }

    private long _mpvLoadBusyRevision;
    private long _mpvLoadParentBusyRevision;
    private long? _pendingMpvLoadOwner;
    private (long Revision, long Parent)? _legacyDispatch;
    private volatile bool _isLoading;
    private long _roomPlaybackGeneration;
    private CancellationTokenSource? _soloVersionSwitchCts;

    private void CancelPendingSoloVersionSwitch()
    {
        var pending = Volatile.Read(ref _soloVersionSwitchCts);
        try { pending?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    // Only a new busy claim, including true -> true, retires an earlier one.
    // FILE_LOADED may release an older load's flags while a replan is awaiting
    // the server; that release is not a successor taking transport ownership.
    private sealed record TransportPauseIntent(long Revision, Func<bool> IsCurrent, bool Paused);
    private TransportPauseIntent? _transportPauseIntent;

    private void RecordTransportPauseIntent(bool paused)
    {
        lock (_playbackBusyLock)
        {
            var manager = _playbackManager; var lifetime = _playbackCts;
            var authority = _activeAuthority; var identity = authority.ApiClient.CaptureIdentityContext();
            _transportPauseIntent = new(_playbackBusyRevision,
                () => ReferenceEquals(manager, _playbackManager) && ReferenceEquals(lifetime, _playbackCts) &&
                    lifetime?.IsCancellationRequested != true && ReferenceEquals(authority, _activeAuthority) &&
                    authority.ApiClient.IsCurrentIdentityContext(identity), paused);
        }
    }

    private bool? TakeTransportPauseIntent(long? expectedRevision = null)
    {
        lock (_playbackBusyLock)
        {
            if (expectedRevision.HasValue && expectedRevision != _playbackBusyRevision) return null;
            var intent = _transportPauseIntent; _transportPauseIntent = null;
            return intent != null && intent.Revision == _playbackBusyRevision && intent.IsCurrent() ? intent.Paused : null;
        }
    }

    private void ClearTransportPauseIntent()
    {
        lock (_playbackBusyLock) _transportPauseIntent = null;
    }

    private void SetSwitchingContent(bool value)
    {
        lock (_playbackBusyLock)
        {
            if (value) ++_playbackBusyRevision;
            _switchingContent = value;
            if (!value)
            {
                _transportPauseIntent = null;
                _seekRestartBusyRevision = _pendingMpvLoadOwner = null;
                _legacyDispatch = null;
            }
        }
    }

    private bool ReleaseRefusedSeekBusy(long generation)
    {
        var wasAudiobookPaused = IsAudiobook && IsAudiobookPaused;
        lock (_playbackBusyLock)
        {
            if (generation != _seekRestartBusyGeneration || generation != Volatile.Read(ref _seekRestartGeneration)) return false;
            var owned = _seekRestartBusyRevision == _playbackBusyRevision;
            // An OSC claim may still be queued. It must not restore this seek.
            _seekRestartBusyRevision = null;
            if (!owned) return false;
            SetSwitchingContent(false);
            IsLoading = false;
        }
        NotifyAudiobookPauseChange(wasAudiobookPaused);
        return true;
    }

    private sealed record PlaybackBusyOwner(long Revision, PlaybackAuthorityScope Authority,
        PlaybackManager? Manager, PlaybackStartResponse? Session, MpvPlayer? Mpv,
        MpvVideoWindow? Video, CancellationTokenSource? LoadingToken, long PlayGeneration, long FileGeneration,
        bool MatchSession = true, bool FollowFile = false);

    private PlaybackBusyOwner BeginPlaybackBusy(bool loading = true, Action? claimState = null)
    {
        lock (_playbackBusyLock)
        {
            SetSwitchingContent(true);
            if (loading) IsLoading = true;
            claimState?.Invoke();
            return new(_playbackBusyRevision, _activeAuthority, _playbackManager, _playbackManager?.CurrentSession,
                _mpv, _videoWindow, _playbackCts, Volatile.Read(ref _playRequestGeneration),
                Volatile.Read(ref _playbackFileGeneration));
        }
    }

    private PlaybackBusyOwner BeginMpvLoadBusy()
    {
        lock (_playbackBusyLock)
        {
            _mpvLoadParentBusyRevision = _playbackBusyRevision;
            var owner = BeginPlaybackBusy();
            _seekRestartBusyRevision = null;
            _mpvLoadBusyRevision = owner.Revision;
            _pendingMpvLoadOwner = owner.Revision;
            return owner;
        }
    }

    // Keep the drain's claim through admission. A successful switch takes a new
    // revision; an early return must finish the work the canceled owner left.
    private sealed class PlaybackSwitchDrain(PlayerService service, PlaybackBusyOwner claim) : IAsyncDisposable
    {
        public bool IsCurrent => service.OwnsPlaybackBusy(claim);
        public SubtitlePreemption? Preemption { get; init; }
        public async ValueTask DisposeAsync()
        {
            try { await service.ReleaseAbandonedSwitchAsync(claim); }
            finally { Preemption?.Dispose(); }
        }
    }

    private PlaybackSwitchDrain? BeginPlaybackSwitchDrain(bool preemptSubtitleReplan)
    {
        // Retire the seek generation before inspecting its revision. The seek
        // rechecks that generation under this lock before it can claim busy.
        CancelPendingTransportRestarts();
        lock (_playbackBusyLock)
        {
            // A viewer's switch must retire the subtitle claim before waiting
            // for the restart gate. Inherit a seek only while it still owns
            // busy; legacy OSC already took its own revision before dispatch.
            if ((preemptSubtitleReplan && _subtitleReplanPauseIntent.HasValue) ||
                (_switchingContent && _seekRestartBusyRevision == _playbackBusyRevision))
            {
                var claim = BeginPlaybackBusy(loading: false, claimState: () => _qualitySwitchActive = false)
                    with { MatchSession = false };
                SubtitlePreemption? grant = null;
                if (preemptSubtitleReplan && _subtitleReplanPauseIntent.HasValue)
                    _subtitlePreemption = grant = new() { Revision = claim.Revision };
                return new(this, claim) { Preemption = grant };
            }
            return null;
        }
    }

    private async Task<bool> DrainBeforePlaybackSwitchAsync(CancellationToken ct, PlaybackSwitchDrain? drain)
    {
        await DrainTransportRestartsAsync(ct);
        return drain?.IsCurrent != false;
    }

    private async Task ReleaseAbandonedSwitchAsync(PlaybackBusyOwner claim, Action? releaseState = null, bool recover = true)
    {
        if (claim.Revision != Volatile.Read(ref _playbackBusyRevision)) return;
        // Release can deliver Off immediately. Protect the surviving input until
        // its deferred selection has run, including the preference write.
        using var hold = HoldEpisodeClose();
        // A replan can publish a new manager response without submitting a load.
        // Only the native input tells us which inventory actually reached mpv.
        var loaded = recover && _playbackTerminalState == null && _nativeOutputOwner is { FileLoaded: true } output &&
            output.FileGeneration == claim.FileGeneration && OwnsNativeOutput(output) ? output.Session : null;
        var released = ReleasePlaybackBusy(claim with { FollowFile = true }, releaseState, rejectedSwitch: loaded != null);
        if (released == null) return;
        if (claim.LoadingToken != null)
            App.MainWindowInstance?.HideLoadingOverlay(claim.LoadingToken,
                collapse => RunIfBusyReleaseCurrent(released, collapse));
        if (loaded != null && claim.Manager is { } manager)
            await ReconcileDeferredSubtitleSelectionAsync(manager, loaded);
    }

    private void CompleteMpvLoadBusy(long revision)
    {
        lock (_playbackBusyLock)
        {
            // FILE_LOADED belongs to the submitted load, not a selection that
            // started replanning (or claimed legacy dispatch) while it opened.
            if (revision != _mpvLoadBusyRevision) return;
            var owned = _pendingMpvLoadOwner == _playbackBusyRevision;
            _pendingMpvLoadOwner = null;
            if (!owned) return;
            _qualitySwitchActive = false;
            SetSwitchingContent(false);
            IsLoading = false;
        }
    }

    private sealed record PlaybackBusyRelease(PlaybackBusyOwner Owner, long Revision, bool? PauseIntent);

    private bool OwnsPlaybackBusy(PlaybackBusyOwner owner)
    {
        lock (_playbackBusyLock)
            return owner.Revision == _playbackBusyRevision && _playbackTerminalState == null && BusyPlaybackMatches(owner);
    }

    private bool ResumePlaybackBusy(PlaybackBusyOwner owner)
    {
        lock (_playbackBusyLock)
        {
            if (!OwnsPlaybackBusy(owner)) return false;
            // Reassert this claim after an earlier FILE_LOADED released flags.
            // Do not create a new claim or adopt a successor's identities.
            _switchingContent = true;
            _isLoading = true;
            return true;
        }
    }

    private PlaybackBusyRelease? ReleasePlaybackBusy(PlaybackBusyOwner owner, Action? releaseState = null,
        bool rejectedSwitch = false)
    {
        PlaybackBusyRelease release;
        var wasAudiobookPaused = IsAudiobook && IsAudiobookPaused;
        lock (_playbackBusyLock)
        {
            // A profile change retires publication but can leave this same
            // operation's flags behind. A successor's flags are never ours.
            if (owner.Revision != _playbackBusyRevision || !BusyPlaybackMatches(owner)) return null;
            var pause = TakeTransportPauseIntent(owner.Revision);
            ++_playbackBusyRevision;
            // Only this exact claim-to-release transition can carry an unloaded
            // subtitle grant across a switch that never took the native file.
            if (_subtitlePreemption is { } preemption && owner.Revision == preemption.Revision)
                preemption.ReleasedRevision = _playbackBusyRevision;
            SetSwitchingContent(false);
            IsLoading = false;
            var releasedRevision = _playbackBusyRevision;
            releaseState?.Invoke();
            release = new(owner, releasedRevision, pause);
        }
        NotifyAudiobookPauseChange(wasAudiobookPaused);
        // A rejected switch must rebind even a pending live Off before delivery.
        if (rejectedSwitch) RestoreRefusedEpisodeEnd();
        else ResumePendingEpisodeEnd();
        ResumeInterruptedNextUpRead();
        return release;
    }

    // The outgoing file keeps playing during a replan. A persistent native EOF
    // flag can confirm a suppressed signal, but is not itself a new signal.
    private void ResumeSuppressedEpisodeEnd()
    {
        EpisodeEnd? end;
        lock (_playbackBusyLock)
        {
            if (IsSwitchingContent || _playbackTerminalState != null) return;
            // Leave the signal on the file while checking mpv. A successor can
            // claim it before we return to the busy lock for delivery.
            end = _suppressedEpisodeEnd;
        }
        if (end != null && !_postRollVideoEnded &&
            _nativeOutputOwner is { FileLoaded: true, EpisodeEndConsumed: false } output &&
            _mpv is { } mpv && output.SessionCurrent() && ReferenceEquals(output, _nativeOutputOwner) &&
            output.FileGeneration == Volatile.Read(ref _playbackFileGeneration) && mpv.IsCurrentInput(output.Url) &&
            mpv.GetPropertyFlag("eof-reached"))
        {
            var position = CurrentMediaPosition;
            if (HasConfirmedHlsMediaEnd(position) ||
                (IsCurrentPlaybackSeriesEpisode() && PlaybackTimeline.IsAtMediaEnd(position, CurrentMediaDuration)))
                ProcessMpvEndSignal(end.Trigger, end);
        }
    }

    private bool BusyPlaybackMatches(PlaybackBusyOwner owner) => !_closing &&
        ReferenceEquals(owner.Authority, _activeAuthority) && ReferenceEquals(owner.Manager, _playbackManager) &&
        (!owner.MatchSession || ReferenceEquals(owner.Session, _playbackManager?.CurrentSession)) && ReferenceEquals(owner.Mpv, _mpv) &&
        ReferenceEquals(owner.Video, _videoWindow) && ReferenceEquals(owner.LoadingToken, _playbackCts) &&
        owner.LoadingToken?.IsCancellationRequested != true &&
        (owner.FollowFile || owner.PlayGeneration == Volatile.Read(ref _playRequestGeneration)) &&
        owner.FileGeneration == Volatile.Read(ref _playbackFileGeneration);

    private void RunIfBusyReleaseCurrent(PlaybackBusyRelease release, Action action)
    {
        lock (_playbackBusyLock)
        {
            if (release.Revision == _playbackBusyRevision && BusyPlaybackMatches(release.Owner)) action();
        }
    }

    // Legacy OSC selection must guard EOF before UI dispatch, but that early
    // claim also needs a lifetime when dispatch/drain retires the selection.
    private void DispatchLegacyPlaybackSwitch(Microsoft.UI.Dispatching.DispatcherQueue dispatcher,
        bool quality, Func<Func<bool>, Task> selection)
    {
        if (_playbackTerminalState != null) return;
        var authority = _activeAuthority;
        var context = authority.ApiClient.CaptureIdentityContext();
        // An in-flight switch can adopt a session before this selection finishes
        // draining. This early claim owns dispatch, not that session snapshot;
        // the switch core takes a session-bound claim once the drain completes.
        SubtitlePreemption? preemption = null;
        PlaybackBusyOwner claim;
        long displaced;
        lock (_playbackBusyLock)
        {
            // Consecutive queued messages displace the same underlying work.
            displaced = _legacyDispatch is { } prior && prior.Revision == _playbackBusyRevision
                ? prior.Parent : _playbackBusyRevision;
            claim = BeginPlaybackBusy(loading: false, claimState: () => _qualitySwitchActive = quality)
                with { MatchSession = false };
            _legacyDispatch = (claim.Revision, displaced);
            if (_subtitleReplanPauseIntent.HasValue)
                _subtitlePreemption = preemption = new() { Revision = claim.Revision };
        }
        bool ContextCurrent() => _playbackTerminalState == null && ReferenceEquals(authority, _activeAuthority) &&
            authority.ApiClient.IsCurrentIdentityContext(context);
        bool Current() => ContextCurrent() && OwnsPlaybackBusy(claim);
        // Admission follows the reservation, but only a successor busy revision
        // or file can take responsibility for clearing these early flags.
        async Task ReleaseDispatchAsync(Exception? error = null)
        {
            try { await ReleaseClaimAsync(error); }
            finally { preemption?.Dispose(); }
        }
        Task ReleaseClaimAsync(Exception? error)
        {
            lock (_playbackBusyLock)
            {
                // The seek can refuse or transfer to mpv before its CTS retires.
                // Restore only work that is still awaiting its own completion.
                if (claim.Revision == _playbackBusyRevision && _switchingContent &&
                    BusyPlaybackMatches(claim with { FollowFile = true }))
                {
                    _legacyDispatch = null;
                    var seek = displaced == _seekRestartBusyRevision &&
                        _seekRestartBusyGeneration == Volatile.Read(ref _seekRestartGeneration);
                    if (seek || displaced == _pendingMpvLoadOwner)
                    {
                        _qualitySwitchActive = false;
                        if (seek) _seekRestartBusyRevision = claim.Revision;
                        else _pendingMpvLoadOwner = claim.Revision;
                        return Task.CompletedTask;
                    }
                }
            }
            return ReleaseAbandonedSwitchAsync(claim, () =>
            {
                _qualitySwitchActive = false;
                if (error == null || !ContextCurrent() || claim.PlayGeneration != Volatile.Read(ref _playRequestGeneration)) return;
                LogToFile("player_quality_switch_error.txt", error.ToString());
                var (title, detail) = DescribePlaybackError(error);
                ErrorMessage = detail;
                ShowNotice(title, detail, "error");
            }, recover: ContextCurrent());
        }
        async Task InvokeSelectionAsync()
        {
            Exception? failure = null;
            try { if (Current()) await selection(Current); }
            catch (OperationCanceledException) { }
            catch (Exception error) { failure = error; }
            finally { await ReleaseDispatchAsync(failure); }
        }
        if (!dispatcher.TryEnqueue(() => _ = InvokeSelectionAsync()))
            _ = ReleaseDispatchAsync();
    }
}
