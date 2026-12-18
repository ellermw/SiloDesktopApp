using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Player;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    private readonly object _playbackBusyLock = new();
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
                    ReferenceEquals(pending, owner) && pending.ReleasedRevision == _playbackBusyRevision)
                ? pending : null;
    }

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
            _transportPauseIntent = new(_playbackBusyRevision,
                () => ReferenceEquals(manager, _playbackManager) && ReferenceEquals(lifetime, _playbackCts) &&
                    lifetime?.IsCancellationRequested != true && ReferenceEquals(authority, _activeAuthority) &&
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
        bool MatchSession = true, bool MatchPlayRequest = true);

    private PlaybackBusyOwner BeginPlaybackBusy(bool loading = true, Action? claimState = null, SubtitlePreemption? inheritedGrant = null)
    {
        lock (_playbackBusyLock)
        {
            SetSwitchingContent(true);
            if (loading) IsLoading = true;
            if (inheritedGrant != null) inheritedGrant.Revision = _playbackBusyRevision;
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

    private async Task<bool> DrainBeforePlaybackSwitchAsync(CancellationToken ct, SubtitlePreemption? preemption)
    {
        PlaybackBusyOwner? claim = null;
        lock (_playbackBusyLock)
        {
            // A viewer's switch must retire the subtitle claim before waiting
            // for the restart gate. Legacy OSC selections already claim busy
            // before dispatch, and automatic quality waits for the viewer.
            if (preemption != null && _subtitleReplanPauseIntent.HasValue)
            {
                claim = BeginPlaybackBusy(loading: false) with { MatchSession = false };
                preemption.Revision = claim.Revision;
                _subtitlePreemption = preemption;
            }
        }
        try
        {
            await CancelAndDrainTransportRestartsAsync(ct);
            return claim == null || OwnsPlaybackBusy(claim);
        }
        finally
        {
            // A new request retires the switch, but may abandon its drain without
            // ever claiming the native file. Release only this preemption revision.
            if (claim != null) ReleasePlaybackBusy(claim with { MatchPlayRequest = false });
        }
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

    private PlaybackBusyRelease? ReleasePlaybackBusy(PlaybackBusyOwner owner, Action? releaseState = null)
    {
        lock (_playbackBusyLock)
        {
            // A profile change retires publication but can leave this same
            // operation's flags behind. A successor's flags are never ours.
            if (owner.Revision != _playbackBusyRevision || !BusyPlaybackMatches(owner)) return null;
            ++_playbackBusyRevision;
            // Only this exact claim-to-release transition can carry an unloaded
            // subtitle grant across a switch that never took the native file.
            if (_subtitlePreemption is { } preemption && owner.Revision == preemption.Revision)
                preemption.ReleasedRevision = _playbackBusyRevision;
            SetSwitchingContent(false);
            IsLoading = false;
            var releasedRevision = _playbackBusyRevision;
            releaseState?.Invoke();
            return new(owner, releasedRevision);
        }
    }

    private bool BusyPlaybackMatches(PlaybackBusyOwner owner) => !_closing &&
        ReferenceEquals(owner.Authority, _activeAuthority) && ReferenceEquals(owner.Manager, _playbackManager) &&
        (!owner.MatchSession || ReferenceEquals(owner.Session, _playbackManager?.CurrentSession)) && ReferenceEquals(owner.Mpv, _mpv) &&
        ReferenceEquals(owner.Video, _videoWindow) && ReferenceEquals(owner.LoadingToken, _playbackCts) &&
        owner.LoadingToken?.IsCancellationRequested != true &&
        (!owner.MatchPlayRequest || owner.PlayGeneration == Volatile.Read(ref _playRequestGeneration)) &&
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
        var preemption = new SubtitlePreemption();
        var claim = BeginPlaybackBusy(loading: false, claimState: () =>
        {
            _qualitySwitchActive = quality;
            if (_subtitleReplanPauseIntent.HasValue)
            {
                preemption.Revision = _playbackBusyRevision;
                _subtitlePreemption = preemption;
            }
        }) with { MatchSession = false };
        void ReleaseDispatch()
        {
            ReleasePlaybackBusy(claim with { MatchPlayRequest = false }, () =>
            {
                _qualitySwitchActive = false;
                // Dispatch can retire before it even queues at the restart gate.
                if (preemption.Revision == claim.Revision && _subtitleReplanPauseIntent.HasValue)
                    preemption.Revision = _playbackBusyRevision;
            });
            preemption.Dispose();
        }
        bool ContextCurrent() => _playbackTerminalState == null && ReferenceEquals(authority, _activeAuthority) &&
            authority.ApiClient.IsCurrentIdentityContext(context);
        bool Current() => ContextCurrent() && OwnsPlaybackBusy(claim);
        async Task InvokeSelectionAsync()
        {
            try { if (Current()) await selection(Current); }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                ReleasePlaybackBusy(claim, () =>
                {
                    _qualitySwitchActive = false;
                    if (!ContextCurrent()) return;
                    LogToFile("player_quality_switch_error.txt", error.ToString());
                    var (title, detail) = DescribePlaybackError(error);
                    ErrorMessage = detail;
                    ShowNotice(title, detail, "error");
                });
            }
            finally { ReleaseDispatch(); }
        }
        if (!dispatcher.TryEnqueue(() => _ = InvokeSelectionAsync())) ReleaseDispatch();
    }
}
