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
    private long _episodeSeek;
    private sealed record EpisodeEnd(long Play, long Load, long Seek, string Trigger);
    private EpisodeEnd? _pendingEpisodeEnd;
    private EpisodeEnd? _interruptedEpisodeEnd;
    internal bool NextUpAllowed => IsShufflePlayback || Volatile.Read(ref _nextUpPromptSeconds) >= 0;
    internal bool NextUpOff => !IsShufflePlayback && Volatile.Read(ref _nextUpPromptSeconds) == NextUpDisabled;

    private void RetireEpisodeEnd(bool seeking = false)
    {
        lock (_nextUpPromptGate)
        {
            var seek = ++_episodeSeek;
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
        lock (_nextUpPromptGate)
        {
            end = _interruptedEpisodeEnd;
            _interruptedEpisodeEnd = null;
        }
        if (end != null) HandleSeriesEnd(end);
    }

    private void ResumeInterruptedNextUpRead()
    {
        if (_closing || _switchingContent || State == PlayerState.Idle || IsWatchTogetherPlayback ||
            !IsCurrentPlaybackSeriesEpisode() || _playbackManager?.CurrentSession == null) return;
        long revision;
        lock (_nextUpPromptGate)
        {
            if (_nextUpPromptSeconds != NextUpPromptUnloaded || _nextUpReadFile != Volatile.Read(ref _fileLoadGeneration) ||
                _nextUpReadPlay == Volatile.Read(ref _playRequestGeneration)) return;
            // A reserved start was abandoned before replacing the file.
            if (_pendingEpisodeEnd is { } held && held.Load == _nextUpReadFile)
                _pendingEpisodeEnd = held with { Play = Volatile.Read(ref _playRequestGeneration) };
            revision = _nextUpPromptRevision;
        }
        _ = RefreshNextUpPromptSecondsAsync(_authorityLifetimeCts.Token, reset: true, replacing: revision);
    }

    private bool Current(EpisodeEnd end) => !_closing && !_switchingContent && State != PlayerState.Idle &&
        !IsWatchTogetherPlayback && !IsShufflePlayback && end.Play == Volatile.Read(ref _playRequestGeneration) &&
        end.Load == Volatile.Read(ref _fileLoadGeneration) && end.Seek == Volatile.Read(ref _episodeSeek);

    private EpisodeEnd CaptureEpisodeEnd(string trigger) => new(Volatile.Read(ref _playRequestGeneration),
        Volatile.Read(ref _fileLoadGeneration), Volatile.Read(ref _episodeSeek), trigger);

    private void HandleSeriesEnd(EpisodeEnd end)
    {
        if (!Current(end)) return;
        long? restart = null;
        lock (_nextUpPromptGate)
        {
            if (!Current(end)) return;
            if (_nextUpPromptSeconds == NextUpPromptUnloaded)
            {
                _pendingEpisodeEnd = end;
                if (_nextUpReadPlay == end.Play && _nextUpReadFile == end.Load &&
                    (_liveNextUpRead != 0 || _nextUpPromptRead != null)) return;
                restart = _nextUpPromptRevision;
            }
        }
        if (restart != null)
        {
            _ = RefreshNextUpPromptSecondsAsync(_authorityLifetimeCts.Token, reset: true, replacing: restart);
            return;
        }
        if (NextUpAllowed) { ShowEndedNextUp(end.Trigger); return; }
        void CloseIfCurrent()
        {
            if (!Current(end)) return;
            if (!NextUpOff) { HandleSeriesEnd(end); return; }
            if (_postRollActive) InvokeSubscribersSafely(PostRollReturnRequested, nameof(PostRollReturnRequested));
            _postRollActive = _postRollVideoEnded = _playingNextShown = false;
            // Leave the surface being browsed alone, just like the WebUI mini player.
            if (State is PlayerState.Minimized or PlayerState.PictureInPicture) { SetPaused(true); return; }
            RetireEpisodeEnd();
            InvokeSubscribersSafely(PlaybackEnded, nameof(PlaybackEnded));
            _ = CloseAsync();
        }
        if (App.MainWindowInstance?.DispatcherQueue is { } dispatcher) dispatcher.TryEnqueue(CloseIfCurrent);
        else CloseIfCurrent();
    }

    private void ResolveNextUpRead(long revision, int? seconds)
    {
        EpisodeEnd? pending;
        lock (_nextUpPromptGate)
        {
            if (revision != _nextUpPromptRevision || _closing) return;
            _liveNextUpRead = 0;
            Volatile.Write(ref _nextUpPromptSeconds, seconds ?? NextUpDisabled);
            pending = Interlocked.Exchange(ref _pendingEpisodeEnd, null);
        }
        if (_mpv is { } mpv) PublishCreditsAutoPlay(mpv);
        InvokeSubscribersSafely(StillWatchingChanged, nameof(StillWatchingChanged));
        if (pending != null) HandleSeriesEnd(pending);
        else if (NextUpOff && _postRollActive && !IsWatchTogetherPlayback)
        {
            var end = CaptureEpisodeEnd("Show Next Up turned off");
            if (_postRollVideoEnded) HandleSeriesEnd(end);
            else App.MainWindowInstance?.DispatcherQueue.TryEnqueue(() =>
            {
                if (!Current(end) || !NextUpOff || !_postRollActive || _postRollVideoEnded) return;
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
    /// Read the effective choice for the playback owner. A failed read must not
    /// start another episode, even if the last successful read allowed it.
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
            int? seconds = null;
            if (string.IsNullOrWhiteSpace(identity.Identity.ProfileId)) seconds = NextUpPromptTiming.DefaultSeconds;
            for (var attempt = 0; seconds is null && attempt < 3; attempt++)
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
                        seconds = NextUpPromptTiming.Resolve(effective, supportsOff, IsShufflePlayback);
                        break;
                    }
                    catch (ApiException ex) when (!supportsOff && ex.StatusCode is 404 or 405 or 422 or 501)
                    {
                        seconds = NextUpPromptTiming.DefaultSeconds;
                    }
                }
                catch (OperationCanceledException) when (read.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    LogToFile("state_trace.txt", $"Next Up prompt setting unavailable: {ex.Message}");
                }
                if (seconds is null && attempt < 2) await Task.Delay(250 << attempt, read.Token).ConfigureAwait(false);
            }
            if (Current() && !read.IsCancellationRequested)
                ResolveNextUpRead(revision, seconds ?? (IsShufflePlayback ? NextUpPromptTiming.DefaultSeconds : null));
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
