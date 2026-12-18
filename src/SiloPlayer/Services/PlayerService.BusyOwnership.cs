using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Player;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    private readonly object _playbackBusyLock = new();
    private EpisodeEnd? _suppressedEpisodeEnd;
    private long _playbackBusyRevision;
    private long _mpvLoadBusyRevision;
    private long _mpvLoadParentBusyRevision;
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
            var play = Volatile.Read(ref _playRequestGeneration);
            _transportPauseIntent = new(_playbackBusyRevision,
                () => ReferenceEquals(manager, _playbackManager) && ReferenceEquals(lifetime, _playbackCts) &&
                    play == Volatile.Read(ref _playRequestGeneration) && ReferenceEquals(authority, _activeAuthority) &&
                    authority.ApiClient.IsCurrentIdentityContext(identity), paused);
        }
    }

    private bool? TakeTransportPauseIntent()
    {
        lock (_playbackBusyLock)
        {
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
            if (!value) _transportPauseIntent = null;
        }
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
            _mpvLoadBusyRevision = owner.Revision;
            return owner;
        }
    }

    // Keep the drain's claim through admission. A successful switch takes a new
    // revision; an early return must finish the work the canceled owner left.
    private sealed class PlaybackSwitchDrain(PlayerService service, PlaybackBusyOwner claim) : IAsyncDisposable
    {
        public bool IsCurrent => service.OwnsPlaybackBusy(claim);
        public ValueTask DisposeAsync() => new(service.ReleaseAbandonedSwitchAsync(claim));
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
                return new(this, BeginPlaybackBusy(loading: false) with { MatchSession = false });
            return null;
        }
    }

    private async Task ReleaseAbandonedSwitchAsync(PlaybackBusyOwner claim, Action? releaseState = null, bool recover = true)
    {
        if (claim.Revision != Volatile.Read(ref _playbackBusyRevision)) return;
        // Release can deliver Off immediately. Protect the surviving input until
        // its deferred selection has run, including the preference write.
        using var hold = HoldEpisodeClose();
        var surviving = recover && _playbackTerminalState == null && claim.Session != null &&
            ReferenceEquals(claim.Session, _playbackManager?.CurrentSession);
        var released = ReleasePlaybackBusy(claim with { FollowFile = true }, releaseState, rejectedSwitch: surviving);
        if (released == null) return;
        if (claim.LoadingToken != null)
            App.MainWindowInstance?.HideLoadingOverlay(claim.LoadingToken,
                collapse => RunIfBusyReleaseCurrent(released, collapse));
        if (surviving && claim.Manager is { } manager && ReferenceEquals(claim.Session, manager.CurrentSession))
            await ReconcileDeferredSubtitleSelectionAsync(manager, claim.Session);
    }

    private void CompleteMpvLoadBusy(long revision)
    {
        lock (_playbackBusyLock)
        {
            // FILE_LOADED belongs to the submitted load, not a selection that
            // started replanning (or claimed legacy dispatch) while it opened.
            if (revision != _playbackBusyRevision) return;
            _qualitySwitchActive = false;
            SetSwitchingContent(false);
            IsLoading = false;
        }
    }

    private sealed record PlaybackBusyRelease(PlaybackBusyOwner Owner, long Revision);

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
        lock (_playbackBusyLock)
        {
            // A profile change retires publication but can leave this same
            // operation's flags behind. A successor's flags are never ours.
            if (owner.Revision != _playbackBusyRevision || !BusyPlaybackMatches(owner)) return null;
            ++_playbackBusyRevision;
            SetSwitchingContent(false);
            IsLoading = false;
            var releasedRevision = _playbackBusyRevision;
            releaseState?.Invoke();
            release = new(owner, releasedRevision);
        }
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
        if (end != null && !_postRollVideoEnded && IsCurrentPlaybackSeriesEpisode() &&
            _nativeOutputOwner is { FileLoaded: true, EpisodeEndConsumed: false } output &&
            _mpv is { } mpv && output.SessionCurrent() && ReferenceEquals(output, _nativeOutputOwner) &&
            output.FileGeneration == Volatile.Read(ref _playbackFileGeneration) && mpv.IsCurrentInput(output.Url) &&
            mpv.GetPropertyFlag("eof-reached") && IsAtMediaEnd(CurrentMediaPosition, CurrentMediaDuration))
            ProcessMpvEndSignal(end.Trigger, end);
    }

    private bool BusyPlaybackMatches(PlaybackBusyOwner owner) => !_closing &&
        ReferenceEquals(owner.Authority, _activeAuthority) && ReferenceEquals(owner.Manager, _playbackManager) &&
        (!owner.MatchSession || ReferenceEquals(owner.Session, _playbackManager?.CurrentSession)) && ReferenceEquals(owner.Mpv, _mpv) &&
        ReferenceEquals(owner.Video, _videoWindow) && ReferenceEquals(owner.LoadingToken, _playbackCts) &&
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
        var claim = BeginPlaybackBusy(loading: false, claimState: () => _qualitySwitchActive = quality)
            with { MatchSession = false };
        bool ContextCurrent() => _playbackTerminalState == null && ReferenceEquals(authority, _activeAuthority) &&
            authority.ApiClient.IsCurrentIdentityContext(context);
        bool Current() => ContextCurrent() && OwnsPlaybackBusy(claim);
        // Admission follows the reservation, but only a successor busy revision
        // or file can take responsibility for clearing these early flags.
        Task ReleaseDispatchAsync(Exception? error = null)
        {
            lock (_playbackBusyLock)
            {
                // Dispatch may have been retired before it even canceled the
                // seek. Hand busy back without replaying that seek's EOF.
                if (claim.Revision == _playbackBusyRevision && _switchingContent &&
                    Volatile.Read(ref _seekRestartCts) is { IsCancellationRequested: false } &&
                    BusyPlaybackMatches(claim with { FollowFile = true }))
                {
                    _qualitySwitchActive = false;
                    _seekRestartBusyRevision = ++_playbackBusyRevision;
                    return Task.CompletedTask;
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
