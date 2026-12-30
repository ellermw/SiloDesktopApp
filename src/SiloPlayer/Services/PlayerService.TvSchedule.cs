using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services.LiveTv;

namespace SiloPlayer.Services;

// A scheduled channel's programs. Each is a file of the library, played by the library's own machinery
// (transport, recovery, tracks, quality, heartbeat, remote control) for the channel that is on: _tvProgram
// names it from its start to its end. What belongs to a title of the library is off meanwhile: resume, next
// up, markers, versions, speed, saved track choices, watched state. Its start says origin "tv" and keeps
// progress to itself, so the server writes no resume point and no history. The channel decides what plays
// and when (LiveChannelPlayback.Scheduled.cs); from here it hears of the first picture, the end and a failure.
public partial class PlayerService
{
    private sealed class TvProgram(LiveChannelPlayback channel, ProgramStart start)
    {
        public LiveChannelPlayback Channel { get; } = channel;
        public OnAirTune Tune { get; } = start.OnAir.Tune;
        public long Attempt { get; } = start.Attempt;
        public CancellationTokenSource Over { get; } = new();
        /// <summary>mpv has been given its file: from here on it is taken down, not only called off.</summary>
        public volatile bool Submitted;
        public bool Only4K;
        public FileVersion? ScheduledVersion { get; set; }
        public WatchDetailResponse? ReadAhead { get; } = start.ReadAhead;
        public Task Preparation { get; set; } = Task.CompletedTask;
        /// <summary>Seconds into the file where the channel is now.</summary>
        public double LivePosition => Channel.ProgramLivePosition ?? Tune.LivePositionSeconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private volatile TvProgram? _tvProgram;
    // A recovery loads from its own thread: who has mpv changes together with the program.
    private readonly object _tvGate = new();
    // A program chose tracks of its own, which the next live stream must not inherit.
    private int _tvTracksChosen;

    // What the on-screen controls or a key may still ask for, and a channel's program does not offer.
    private static readonly HashSet<string> NotOfAProgram =
    [
        "silo-version-select", "silo-report-problem", "silo-subtitle-search", "silo-subtitle-ai",
        "silo-subtitle-sync", "silo-subtitle-reset-timing", "silo-subtitle-sync-reload", "silo-subtitle-sync-refresh",
        "silo-next-episode", "silo-prev-episode",
    ];

    internal void StartTvProgram(LiveChannelPlayback channel, ProgramStart start, Task vacated)
    {
        StopTvProgram()();
        if (!ReferenceEquals(channel, _channel)) return;
        var program = _tvProgram = new(channel, start);
        // Let the next program read the saved offset, without holding up a live stream.
        if (!_subtitleOffsetSaveTask.IsCompleted)
            vacated = Task.WhenAll(vacated, Task.WhenAny(_subtitleOffsetSaveTask, Task.Delay(2000)));
        LogToFile("state_trace.txt", $"Channel program {start.Attempt} starting");
        program.Preparation = PlayTvProgramAsync(program, vacated);
    }

    private async Task PlayTvProgramAsync(TvProgram program, Task vacated)
    {
        var token = program.Over.Token;
        var tune = program.Tune;
        try
        {
            if (string.IsNullOrEmpty(tune.MediaItemId) || tune.FileId is <= 0 or > int.MaxValue)
            {
                program.Channel.OnProgramFailed(program.Attempt, ProgramFailure.Refused);
                return;
            }
            var file = (int)tune.FileId;
            WatchDetailResponse detail;
            try
            {
                detail = program.ReadAhead is { Versions.Count: 1 } read && read.ContentId == tune.MediaItemId &&
                    read.Versions[0].FileId == file && IsCurrentWatchDetail(read)
                    ? read
                    : await GetOrFetchWatchDetailAsync(tune.MediaItemId, token, fileId: file);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                LogToFile("state_trace.txt", $"Channel program {program.Attempt} not looked up: {error.GetType().Name}");
                program.Channel.OnProgramFailed(program.Attempt, ScheduledChannel.LookupFailureOf(error), (error as ApiException)?.RetryAfterSeconds);
                return;
            }
            await vacated.WaitAsync(token);
            // A canceled program can still own the reservation while an earlier start drains.
            // A viewer's title, on the other hand, will cancel us when it takes the player.
            while (PendingReplacement() is { } pending) await pending.WaitAsync(token);
            if (!ReferenceEquals(program, _tvProgram)) return;
            await PlayWithOwnerAsync(tune.MediaItemId, fileId: file, startPositionOverride: program.LivePosition, prefetchedWatchDetail: detail,
                cancellationToken: token, automaticContinuation: true, tvProgram: program);
            // A reservation may also have won the race to admission and then been abandoned.
            if (program.Submitted || token.IsCancellationRequested) return;
            if (PendingReplacement() is { } replacement) await replacement.WaitAsync(token);
            if (!token.IsCancellationRequested && ReferenceEquals(program, _tvProgram))
                program.Channel.OnProgramFailed(program.Attempt, ProgramFailure.Passing);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { FailTvProgram(program, error); }
    }

    private static double ScheduledVersionShift(FileVersion version, FileVersion? scheduled) =>
        version.Duration > 0 && scheduled is { Duration: > 0 } ? version.Duration - scheduled.Duration : 0;

    private void GiveMpvToTvProgram()
    {
        lock (_tvGate)
            if (_tvProgram != null) _live = null;
    }

    private void FailTvProgram(TvProgram program, Exception error)
    {
        var kind = ScheduledChannel.FailureOf(error);
        LogToFile("state_trace.txt", $"Channel program {program.Attempt} failed: {error.GetType().Name} {kind}");
        var message = kind == ProgramFailure.Refused
            ? error is PlaybackPlanTerminalException { Reason: "no_alternate_version" } && program.Only4K
                ? SiloPlayer.Core.Localization.AppStrings.Get("web.tv.player.startFailed.only4K", fallback:
                    "This program is only available in 4K and needs to be transcoded for this device, but 4K transcoding is turned off on this server.")
                : DescribePlaybackError(error).Detail
            : null;
        program.Channel.OnProgramFailed(program.Attempt, kind, (error as ApiException)?.RetryAfterSeconds, message);
    }

    internal ProgramPicture? TvProgramPicture
    {
        get
        {
            // The timeline offset changes before the replacement file shows its first picture.
            if (_tvProgram is not { Submitted: true } || _mpv is not { } mpv || IsLoading || _switchingContent ||
                !_transportHasFirstOutput || mpv.IsBufferingForCache || !mpv.TryGetPropertyFlag("seeking", out var seeking) || seeking)
                return null;
            var paused = IsPaused;
            return new ProgramPicture(CurrentMediaPosition, CurrentMediaDuration, !paused) { ConfirmedPaused = paused };
        }
    }

    /// <summary>The marked ranges of the file the program plays. Nothing of them is skipped or shown; the channel's logo may stay away from them.</summary>
    internal IReadOnlyList<LogoQuietSpan> TvProgramMarks => _tvProgram is not { Submitted: true } ? [] : OnScreenLogoRules.MarkedSpans(
        Versions.FirstOrDefault(version => version.FileId == _playbackManager?.CurrentSession?.MediaFileId) ?? Versions.FirstOrDefault());

    internal void PlayTvProgramFrom(double seconds)
    {
        if (_tvProgram == null) return;
        SeekCore(seconds, fast: false, forceResume: true);
        if (IsPaused) SetPaused(false);
    }

    /// <summary>
    /// Takes a program down and leaves the player to its channel: the window, its state and the last picture
    /// stay. The server hears at once that it is over. The answer lets go of the stream, which the picture on
    /// screen may still need for a moment.
    /// </summary>
    internal Action StopTvProgram()
    {
        if (_tvProgram is not { } program) return static () => { };
        lock (_tvGate)
        {
            _tvProgram = null;
            // What mpv says from here on is the channel's again.
            _live = _channel;
        }
        program.Over.Cancel();
        if (program.Submitted) return RetireTvProgram(program);
        // Preparation may already have a session. Its cancellation handler returns that stream.
        program.Channel.ProgramStopping(program.Preparation);
        return static () => { };
    }

    private Action RetireTvProgram(TvProgram program)
    {
        Interlocked.Exchange(ref _tvTracksChosen, 1);
        // Dispatch the draft with its original preference owner before resetting the session.
        _ = FlushSubtitleOffsetAsync();
        CancelPendingPlayRequest();
        CancelPendingTransportRestarts();
        Volatile.Write(ref _mpvLoadingOverlayOwner, null);
        CancelPendingFileLoadTimeout();
        CancelPendingLoadedMediaInitialization();
        StopPlaybackStallWatchdog();
        EndBufferingQuality();
        ResetSubtitlePreferenceSession();
        ResetVideoPlaybackRateSession();
        if (_playbackManager is { } manager)
        {
            var at = ProgressSample(manager, PlaybackRecoveryPosition).Position;
            manager.ProgressReportingFailed -= OnProgressReportingFailed;
            manager.SessionEnded -= OnPlaybackSessionEnded;
            WatchDirectTransport(null);
            _playbackManager = null;
            if (ReferenceEquals(_playbackProgressOwner?.Manager, manager)) _playbackProgressOwner = null;
            var stopping = manager.StopSessionAsync(at > 0 ? ToSessionPosition(at) : null, isPaused: true);
            // The next program waits only briefly. An identity change must wait for the actual stop, including the DELETE.
            TrackFinalProgressSave(stopping, _liveOwner, local: true);
            program.Channel.ProgramStopping(stopping);
            _ = FinishClosingSessionAsync(manager, stopping);
        }
        ClearNextEpisodeHint();
        ClearPlaybackTerminalState();
        StopSubtitleSync();
        ClearLiveSubtitleTranslation(restorePreviousSubtitle: false);
        ClearChapterThumbnailOverlayCache();
        RetireSeekPreviews();
        DisconnectWebSocket();
        var loading = _playbackCts;
        _playbackCts = null;
        loading?.Cancel();
        if (loading != null) App.MainWindowInstance?.HideLoadingOverlay(loading);
        loading?.Dispose();

        ContentId = null;
        Position = 0;
        Duration = 0;
        IsLoading = false;
        SetSwitchingContent(false);
        _qualitySwitchActive = false;
        _prematureEofRecoveryActive = false;
        _prematureEofRecoveryPosition = 0;
        _prematureEofLastAttemptMs = 0;
        _prematureEofStreak = 0;
        _recoveryPauseIntentOverride = null;
        _activeTransportPlan = null;
        _framedSession = null;
        _timelineOffsetSeconds = 0;
        _transportStartPosition = null;
        _transportDurationSeconds = null;
        _canSeekAnywhere = true;
        _activeQualityTier = "original";
        _requestedMediaFileId = null;
        _pendingSubtitleSelection = null;
        _pendingInitialServerSubtitleIndex = null;
        _pendingExplicitInitialSubtitleOwner = null;
        _activeSubtitleServerIndex = -1;
        ErrorMessage = null;
        Versions = [];

        var direct = Interlocked.Exchange(ref _directStreamProxy, null);
        var hls = Interlocked.Exchange(ref _hlsProxy, null);
        LogToFile("state_trace.txt", $"Channel program {program.Attempt} left");
        return () =>
        {
            foreach (var relay in new IDisposable?[] { direct, hls })
            {
                try { relay?.Dispose(); }
                catch (Exception error) { LogToFile("state_trace.txt", $"Channel program relay stop error: {error.GetType().Name}"); }
            }
            StopRetiredDirectStreamProxies();
        };
    }
}

/// <summary>Plays the programs of scheduled channels with the library's player.</summary>
public sealed class ScheduledChannelPlayer(PlayerService player) : IScheduledChannelPlayer
{
    public void Start(LiveChannelPlayback channel, ProgramStart start, Task vacated) => player.StartTvProgram(channel, start, vacated);
    public Action Stop() => player.StopTvProgram();
    public ProgramPicture? Picture => player.TvProgramPicture;
    public IReadOnlyList<LogoQuietSpan> Marked => player.TvProgramMarks;
    public void PlayFrom(double seconds) => player.PlayTvProgramFrom(seconds);
    public async Task<WatchDetailResponse?> ReadAheadAsync(string contentId, CancellationToken token) =>
        await player.GetOrFetchWatchDetailAsync(contentId, token).ConfigureAwait(false);
}
