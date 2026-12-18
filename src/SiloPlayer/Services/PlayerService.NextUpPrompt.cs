using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    // Show Next Up (playback.next_up_prompt_seconds), official silo-server 3b2b32168 (#4502).
    // -1 until the effective setting loads: nothing opens early meanwhile, so a viewer
    // who chose "At end" and resumes near the end is never shown Next Up on the default.
    private const int NextUpPromptUnloaded = -1;
    private const int NextUpDisabled = -2;
    private readonly object _nextUpPromptGate = new();
    private int _nextUpPromptSeconds = NextUpPromptUnloaded;
    private long _nextUpPromptRevision;
    private CancellationTokenSource? _nextUpPromptRead;
    private long _liveNextUpRead;
    private long _nextUpReadPlay;
    private long _nextUpReadFile;
    // A transport reload invalidates in-flight reads, not the viewer's choice.
    private (PlaybackManager? Manager, SettingsIdentityContext Identity, int? Seconds)? _lastNextUpChoice;
    private long _episodeSeek;
    private sealed record EpisodeEnd(long Play, long Load, long Seek, string Trigger);
    private EpisodeEnd? _pendingEpisodeEnd;
    // An EOF in delivery or interrupted by a remux seek stays attached to the
    // outgoing file until the card, Off, or a successful seek/load commits.
    private EpisodeEnd? _interruptedEpisodeEnd;
    internal bool NextUpAllowed => IsShufflePlayback || Volatile.Read(ref _nextUpPromptSeconds) >= 0;
    internal bool NextUpOff => !IsShufflePlayback && Volatile.Read(ref _nextUpPromptSeconds) == NextUpDisabled;

    private void RetireEpisodeEnd(bool seeking = false)
    {
        lock (_playbackBusyLock)
        lock (_nextUpPromptGate)
        {
            // Another scrub can supersede a replan after the outgoing file ended.
            // A canceled play reservation changes the request, not the file or seek.
            var suppressed = seeking && _suppressedEpisodeEnd is { } held && CurrentEpisodeBoundary(held) ? held : null;
            var seek = ++_episodeSeek;
            _suppressedEpisodeEnd = suppressed == null ? null : suppressed with
                { Play = Volatile.Read(ref _playRequestGeneration), Seek = seek };
            var pending = _pendingEpisodeEnd ?? _interruptedEpisodeEnd;
            _pendingEpisodeEnd = null;
            // A remux seek may be refused while the old stream stays at EOF.
            // Carry that boundary only until this seek succeeds or is replaced.
            _interruptedEpisodeEnd = seeking && pending != null ? pending with { Seek = seek } : null;
        }
    }

    private void RestoreRefusedEpisodeEnd()
    {
        EpisodeEnd? end;
        lock (_playbackBusyLock)
        lock (_nextUpPromptGate)
        {
            // A live Off can queue the already-presented end during the replan.
            end = _pendingEpisodeEnd ?? _interruptedEpisodeEnd;
            // A canceled play reservation can leave the same file and seek at EOF.
            var play = Volatile.Read(ref _playRequestGeneration);
            var load = Volatile.Read(ref _fileLoadGeneration);
            if (end != null && end.Play != play && end.Load == load && end.Seek == _episodeSeek)
                end = end with { Play = play };
            if (_suppressedEpisodeEnd is { } held && held.Play != play && held.Load == load && held.Seek == _episodeSeek)
                _suppressedEpisodeEnd = held with { Play = play };
            _interruptedEpisodeEnd = end;
            _pendingEpisodeEnd = null;
        }
        if (end != null && Current(end)) HandleSeriesEnd(end);
        else ResumeSuppressedEpisodeEnd();
    }

    private void ResumeInterruptedNextUpRead()
    {
        if (_closing || _switchingContent || State == PlayerState.Idle || IsWatchTogetherPlayback ||
            !IsCurrentPlaybackSeriesEpisode() || _playbackManager?.CurrentSession == null) return;
        EpisodeEnd? rebound = null;
        long revision;
        lock (_nextUpPromptGate)
        {
            var play = Volatile.Read(ref _playRequestGeneration);
            var load = Volatile.Read(ref _fileLoadGeneration);
            // An abandoned reservation invalidates queued delivery, not the surviving file's EOF.
            if (_interruptedEpisodeEnd is { } end && end.Play != play && end.Load == load &&
                end.Seek == _episodeSeek && Volatile.Read(ref _seekRestartCts) == null)
                _interruptedEpisodeEnd = rebound = end with { Play = play };
            else
            {
                if (_nextUpPromptSeconds != NextUpPromptUnloaded || _nextUpReadFile != load || _nextUpReadPlay == play) return;
                if (_pendingEpisodeEnd is { } held && held.Load == _nextUpReadFile)
                    _pendingEpisodeEnd = held with { Play = play };
            }
            revision = _nextUpPromptRevision;
        }
        if (rebound != null)
        {
            HandleSeriesEnd(rebound);
            return;
        }
        _ = RefreshNextUpPromptSecondsAsync(_authorityLifetimeCts.Token, reset: true, replacing: revision);
    }

    private bool Current(EpisodeEnd end) => end.Play == Volatile.Read(ref _playRequestGeneration) && CurrentEpisodeBoundary(end);

    private bool CurrentEpisodeBoundary(EpisodeEnd end) => !_closing && State != PlayerState.Idle &&
        !IsWatchTogetherPlayback && !IsShufflePlayback &&
        end.Load == Volatile.Read(ref _fileLoadGeneration) && end.Seek == Volatile.Read(ref _episodeSeek);

    private EpisodeEnd CaptureEpisodeEnd(string trigger) => new(Volatile.Read(ref _playRequestGeneration),
        Volatile.Read(ref _fileLoadGeneration), Volatile.Read(ref _episodeSeek), trigger);

    private void HandleSeriesEnd(EpisodeEnd end)
    {
        long? restart = null;
        lock (_nextUpPromptGate)
        {
            if (!Current(end)) return;
            if (_switchingContent || _nextUpPromptSeconds == NextUpPromptUnloaded)
            {
                _interruptedEpisodeEnd = null;
                _pendingEpisodeEnd = end;
                if (_switchingContent) return;
                if (_nextUpReadPlay == end.Play && _nextUpReadFile == end.Load &&
                    (_liveNextUpRead != 0 || _nextUpPromptRead != null)) return;
                restart = _nextUpPromptRevision;
            }
            // Keep the boundary inheritable until the UI accepts the card or Off.
            else _interruptedEpisodeEnd = end;
        }
        if (restart != null)
        {
            _ = RefreshNextUpPromptSecondsAsync(_authorityLifetimeCts.Token, reset: true, replacing: restart);
            return;
        }
        void CompleteIfCurrent()
        {
            bool dismiss, retry, show;
            var alreadyShown = false;
            lock (_playbackBusyLock)
            lock (_nextUpPromptGate)
            {
                if (!Current(end)) return;
                retry = _switchingContent || _nextUpPromptSeconds == NextUpPromptUnloaded;
                show = NextUpAllowed;
                dismiss = _postRollActive;
                if (!retry && show)
                {
                    if (!TryCommitEndedNextUp(out alreadyShown)) return;
                }
                else if (!retry)
                {
                    // Natural close cancels the authority token used by the accepted
                    // subtitle write. Keep this end inheritable until it finishes.
                    if (State is PlayerState.Expanded or PlayerState.Fullscreen &&
                        _nativeOutputOwner is { SubtitleReconciliations: > 0 } saving)
                    {
                        saving.DeferredClose = end;
                        return;
                    }
                    // keep-open leaves eof-reached set even after the compact player expands.
                    if (_nativeOutputOwner is { } output) output.EpisodeEndConsumed = true;
                    _postRollActive = _postRollVideoEnded = _playingNextShown = false;
                    RetireEpisodeEnd();
                }
            }
            if (retry) { HandleSeriesEnd(end); return; }
            if (show) { ShowEndedNextUp(end.Trigger, alreadyShown); return; }
            if (dismiss) InvokeSubscribersSafely(PostRollReturnRequested, nameof(PostRollReturnRequested));
            // Leave the surface being browsed alone, just like the WebUI mini player.
            if (State is PlayerState.Minimized or PlayerState.PictureInPicture)
            {
                if (dismiss) RestoreVideoAfterPostRoll();
                SetPaused(true);
                return;
            }
            InvokeSubscribersSafely(PlaybackEnded, nameof(PlaybackEnded));
            _ = CloseAsync();
        }
        if (App.MainWindowInstance?.DispatcherQueue is { } dispatcher) dispatcher.TryEnqueue(CompleteIfCurrent);
        else CompleteIfCurrent();
    }

    // Take this hold before releasing transport busy or queuing an applied save.
    // A real replacement owns a different output and never waits on this one.
    private IDisposable? HoldEpisodeClose()
    {
        lock (_playbackBusyLock)
        {
            if (_nativeOutputOwner is not { } output) return null;
            ++output.SubtitleReconciliations;
            return new EpisodeCloseHold(this, output);
        }
    }

    private sealed class EpisodeCloseHold(PlayerService service, NativeOutputOwner output) : IDisposable
    {
        public void Dispose() => service.FinishSubtitleReconciliation(output);
    }

    private void FinishSubtitleReconciliation(NativeOutputOwner output)
    {
        EpisodeEnd? end;
        lock (_playbackBusyLock)
        {
            if (--output.SubtitleReconciliations != 0) return;
            end = output.DeferredClose;
            output.DeferredClose = null;
        }
        if (end != null && ReferenceEquals(output, _nativeOutputOwner) && output.SessionCurrent())
            HandleSeriesEnd(end);
    }

    // A replan can be refused without another EOF signal. Only consume the
    // boundary once both the settings read and the transport claim have settled.
    private bool ResumePendingEpisodeEnd()
    {
        EpisodeEnd? pending;
        lock (_nextUpPromptGate)
        {
            pending = _pendingEpisodeEnd;
            if (pending == null) return false;
            if (_switchingContent || _nextUpPromptSeconds == NextUpPromptUnloaded) return true;
            _interruptedEpisodeEnd = pending;
            _pendingEpisodeEnd = null;
        }
        HandleSeriesEnd(pending);
        return true;
    }

    private int? NextUpFallback(SettingsIdentityContext identity)
    {
        lock (_nextUpPromptGate)
            return _lastNextUpChoice is { } last && ReferenceEquals(last.Manager, _playbackManager) && last.Identity == identity
                ? last.Seconds : NextUpPromptTiming.DefaultSeconds;
    }

    private void ResolveNextUpRead(long revision, int? seconds, SettingsIdentityContext identity)
    {
        lock (_nextUpPromptGate)
        {
            if (revision != _nextUpPromptRevision || _closing || _nextUpReadPlay != Volatile.Read(ref _playRequestGeneration) ||
                _nextUpReadFile != Volatile.Read(ref _fileLoadGeneration)) return;
            _liveNextUpRead = 0;
            _lastNextUpChoice = (_playbackManager, identity, seconds);
            Volatile.Write(ref _nextUpPromptSeconds, seconds ?? NextUpDisabled);
        }
        if (_mpv is { } mpv) PublishCreditsAutoPlay(mpv);
        InvokeSubscribersSafely(StillWatchingChanged, nameof(StillWatchingChanged));
        if (ResumePendingEpisodeEnd()) return;
        if (NextUpOff && _postRollActive && !IsWatchTogetherPlayback)
        {
            var end = CaptureEpisodeEnd("Show Next Up turned off");
            if (_postRollVideoEnded) HandleSeriesEnd(end);
            else App.MainWindowInstance?.DispatcherQueue.TryEnqueue(() =>
            {
                if (!Current(end) || _switchingContent || !NextUpOff || !_postRollActive || _postRollVideoEnded) return;
                ReturnFromPostRollPreview();
                _playingNextShown = false;
            });
        }
    }

    private long BeginLiveNextUpRead(string key)
    {
        lock (_nextUpPromptGate)
        {
            if (key is NextUpPromptTiming.SettingKey or NextUpPromptTiming.EnabledKey)
            {
                _nextUpPromptRead?.Cancel();
                _liveNextUpRead = ++_nextUpPromptRevision;
                _nextUpReadPlay = Volatile.Read(ref _playRequestGeneration);
                _nextUpReadFile = Volatile.Read(ref _fileLoadGeneration);
                Volatile.Write(ref _nextUpPromptSeconds, NextUpPromptUnloaded);
            }
            return _liveNextUpRead;
        }
    }

    internal void RefreshNextUpAfterReconnect()
    {
        if (HasRemoteAuthority || _closing || State == PlayerState.Idle || IsWatchTogetherPlayback ||
            IsAudiobook || !IsCurrentPlaybackSeriesEpisode()) return;
        _liveSettingsContract = null;
        OnPlaybackSettingChanged(NextUpPromptTiming.EnabledKey, null);
    }

    private int? NextUpPromptSeconds
    {
        get { var value = Volatile.Read(ref _nextUpPromptSeconds); return value < 0 ? null : value; }
    }

    /// <summary>Whether Next Up opens early at <paramref name="mediaPosition"/> of the file now playing.</summary>
    private bool IsNextUpPromptDue(double mediaPosition)
    {
        if (!NextUpPromptTiming.IsInWindow(mediaPosition, CurrentMediaDuration, NextUpPromptSeconds))
            return false;
        var part = PlaybackPartSequence.PartOf(WatchDetail, ActiveMediaFileId);
        return !NextUpPromptTiming.HoldsForLaterPart(part?.Index ?? 0, part?.Count ?? 1);
    }

    /// <summary>
    /// A refresh holds the boundary while reading, but a failure must not
    /// replace this playback owner's last choice (including an explicit Off).
    /// </summary>
    private async Task RefreshNextUpPromptSecondsAsync(CancellationToken ct, bool reset, long? replacing = null)
    {
        var authority = _activeAuthority;
        var playback = Volatile.Read(ref _playRequestGeneration);
        var file = Volatile.Read(ref _fileLoadGeneration);
        var identity = authority.SettingsApi.CaptureSettingsIdentityContext();
        CancellationTokenSource read;
        long revision;
        lock (_nextUpPromptGate)
        {
            if (replacing.HasValue && replacing != _nextUpPromptRevision) return;
            _nextUpReadPlay = playback;
            _nextUpReadFile = file;
            _nextUpPromptRead?.Cancel();
            read = CancellationTokenSource.CreateLinkedTokenSource(ct,
                _authorityLifetimeCts.Token, _playbackCts?.Token ?? CancellationToken.None);
            _nextUpPromptRead = read;
            revision = ++_nextUpPromptRevision;
            _liveNextUpRead = 0;
            if (reset) Volatile.Write(ref _nextUpPromptSeconds, NextUpPromptUnloaded);
        }
        bool Current() => !_closing && revision == Volatile.Read(ref _nextUpPromptRevision) &&
            ReferenceEquals(authority, _activeAuthority) && authority.SettingsApi.IsCurrentSettingsIdentityContext(identity) &&
            playback == Volatile.Read(ref _playRequestGeneration) && file == Volatile.Read(ref _fileLoadGeneration);
        try
        {
            var seconds = NextUpFallback(identity);
            var attempts = string.IsNullOrWhiteSpace(identity.Identity.ProfileId) ? 0 : 3;
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                read.Token.ThrowIfCancellationRequested();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(read.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    SettingsContractCapabilities capability;
                    try { capability = await authority.SettingsApi.GetContractCapabilitiesAsync(authority.ApiClient.CaptureContext(), deadline.Token).ConfigureAwait(false); }
                    catch (ApiException ex) when (ex.StatusCode is 404 or 405 or 501) { capability = new(); }
                    if (!Current()) return;
                    var supportsOff = NextUpPromptTiming.SupportsOff(capability);
                    try
                    {
                        var effective = await authority.SettingsApi.GetContractEffectiveSettingsAsync(identity,
                            NextUpPromptTiming.Keys(supportsOff), ct: deadline.Token).ConfigureAwait(false);
                        seconds = NextUpPromptTiming.Resolve(effective, supportsOff, IsShufflePlayback, seconds);
                        break;
                    }
                    catch (ApiException ex) when (!supportsOff && ex.StatusCode is 404 or 405 or 422 or 501)
                    {
                        // A confirmed legacy server without the setting uses its own default.
                        if (seconds.HasValue && capability is { ApiVersion: 1, Revision: > 0 and < 33 })
                            seconds = NextUpPromptTiming.DefaultSeconds;
                        break;
                    }
                }
                catch (OperationCanceledException) when (read.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    LogToFile("state_trace.txt", $"Next Up prompt setting unavailable: {ex.Message}");
                }
                if (attempt + 1 < attempts) await Task.Delay(250 << attempt, read.Token).ConfigureAwait(false);
            }
            if (Current() && !read.IsCancellationRequested)
                ResolveNextUpRead(revision, seconds, identity);
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        finally
        {
            lock (_nextUpPromptGate)
                if (ReferenceEquals(_nextUpPromptRead, read)) _nextUpPromptRead = null;
            read.Dispose();
        }
    }
}
