using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.WatchCompanion;
using SiloPlayer.Player;
using SiloPlayer.Services.Companion;

namespace SiloPlayer.Services;

// Watch Companion in the player (official #6930, #6941). WatchCompanionSession decides everything; this part tells it what plays,
// carries out its seeks and reports, and gives its view to the three places that draw it: the on-screen controls (the button, the
// start chip and the way back), the panel and the pause card.
public partial class PlayerService : IWatchCompanionHost
{
    /// <summary>A play started for a cited line, and where the viewer came from. Memory only.</summary>
    private sealed record CompanionJump(string ContentId, int FileId, double LineSeconds, WatchCompanionReturn? Return, CompanionPlace Place);

    private readonly object _companionGate = new();
    private WatchCompanionSession? _companion;
    private PlaybackManager? _companionManager;
    private ApiIdentityContext _companionOwner;
    private PlaybackStartResponse? _companionPlaying;
    private double _companionPosition = double.NaN;
    private (bool InRoom, bool CanSeek, bool Waiting) _companionRoom = (false, true, false);
    private int _companionViewQueued;
    private bool _companionDisposed;

    // What was asked for, until the play it is for takes it; and the one of this play.
    private CompanionJump? _pendingCompanionJump, _companionJump;
    private double? _companionReplayLine;
    private string? _sentCompanionHold, _sentCompanion;
    private MpvPlayer? _companionPlayer;

    // The two windows. Used on the UI thread alone.
    private PlaybackCompanionPanel? _companionPanel;
    private PlaybackCompanionCard? _companionCard;
    private MpvVideoWindow? _companionVideo;
    private CompanionMetrics _companionMetrics;
    private bool _companionPanelOpen;
    private long _companionActivityAt;

    // -- What the session is told --

    private WatchCompanionSession Companion()
    {
        lock (_companionGate)
        {
            if (_companion != null) return _companion;
            var api = App.Services?.GetService<IWatchCompanionApi>() ?? new WatchCompanionApi(_localAuthority.ApiClient);
            var capabilities = App.Services?.GetService<WatchCompanionCapabilityCache>() ?? new WatchCompanionCapabilityCache(api);
            var companion = new WatchCompanionSession(api, capabilities, this);
            companion.Changed += QueueCompanionView;
            return _companion = companion;
        }
    }

    /// <summary>
    /// Gives the companion the player as it is now. Called where the play, its session, the window state or the track may have
    /// changed, and a few times a second while the video plays; equal values change nothing.
    /// </summary>
    private void SyncCompanion()
    {
        if (_markersEdited) QueueMarkerEditor();
        if (_companionDisposed) return;
        try
        {
            var manager = _playbackManager;
            var owner = FollowCompanionReports(manager);
            var session = manager?.CurrentSession;
            var detail = manager?.WatchDetail;
            // A channel, an audiobook and a play for another person's device offer none.
            var offered = !_closing && _channel == null && !IsAudiobook && !HasRemoteAuthority && State != PlayerState.Idle && manager != null &&
                detail is { Type: "movie" or "episode", ContentId.Length: > 0 };
            var previousPosition = _companionPosition;
            _companionPosition = UserSeekPosition;
            var retired = manager != null && !_activeAuthority.ApiClient.IsCurrentIdentityContext(owner);
            if (!offered || retired)
            {
                if (_companionPlaying == null && _sentCompanion is null or "null") return;
                _companionPlaying = null;
                _companion?.SetPlay(null);
                if (retired)
                {
                    _companionJump = _pendingCompanionJump = null;
                    _companionReplayLine = null;
                    SendCompanionHold();
                }
                QueueCompanionView();
                return;
            }
            // A replacement may have retired its predecessor before failing. Visibility still follows the player.
            var enabled = State is PlayerState.Expanded or PlayerState.Fullscreen && !_postRollActive && _playbackTerminalState == null;
            if (session is not { SessionId.Length: > 0 })
            {
                _companion?.SetEnabled(enabled);
                return;
            }
            var companion = Companion();
            var newSession = !ReferenceEquals(session, _companionPlaying);
            if (newSession)
            {
                _companionPlaying = session;
                var version = CurrentMarkerVersion;
                var split = version?.PresentationPartTotal > 1;
                companion.SetPlay(new(owner, detail!.ContentId, session.MediaFileId, session.SessionId,
                    session.PlaybackAttemptId, split, split && version?.PresentationPartIndex > 1));
                SendCompanionHold();
                QueueCompanionView();
            }
            companion.SetEnabled(enabled);
            companion.SetOverlayShowing(_markersShown);
            companion.SetRoom(_companionRoom.InRoom || IsWatchTogetherPlayback, !(_companionRoom.InRoom || IsWatchTogetherPlayback) || _companionRoom.CanSeek, _companionRoom.Waiting);
            companion.SetSubtitleLanguage(_executedSubtitleTrack is { } track && _executedSubtitleFileId == session.MediaFileId &&
                !IsBurnedInSubtitle(session, track) && !SubtitleAutoSelect.IsBitmapCodec(track.Codec) ? track.Language : null);
            // A restart can confirm a frame before the matching PositionChanged notification.
            // A pause or overlay refresh must not feed the same old position back over it.
            if (newSession || previousPosition != _companionPosition) companion.SetPosition(_companionPosition);
            FeedCompanionPause(companion, manager!);
        }
        catch (Exception ex) { LogToFile("state_trace.txt", $"Watch Companion state skipped: {ex.GetType().Name}"); }
    }

    /// <summary>The playhead moved. The rest of the player's state is looked at with it, a few times a second.</summary>
    private void NoteCompanionPosition()
    {
        if (Math.Abs(UserSeekPosition - _companionPosition) < 0.25) return;
        SyncCompanion();
    }

    // Pauses are the viewer's (or their party's). The player's own freezes, for a reload, a replacement or the first live cues, are
    // not, and neither is mpv resting at the end of the file.
    private void FeedCompanionPause(WatchCompanionSession companion, PlaybackManager manager)
    {
        if (_switchingContent || IsLoading || TransportReloadPauseIntent.HasValue || _subtitleReplanPauseIntent.HasValue || _liveSubtitleResumeCts != null) return;
        var paused = IsPaused;
        companion.SetPaused(paused, manager.PauseNumber, ended: paused && _mpv?.GetPropertyFlag("eof-reached") == true);
    }

    private ApiIdentityContext FollowCompanionReports(PlaybackManager? manager)
    {
        lock (_companionGate)
        {
            if (ReferenceEquals(manager, _companionManager)) return _companionOwner;
            if (_companionManager != null) _companionManager.ProgressAccepted -= OnCompanionProgressAccepted;
            _companionManager = manager;
            // A profile switch must not transfer the existing play, even if its stream is later replaced.
            _companionOwner = manager == null ? default : ProgressIdentityFor(manager) ?? _activeAuthority.ApiClient.CaptureIdentityContext();
            if (manager != null) manager.ProgressAccepted += OnCompanionProgressAccepted;
            return _companionOwner;
        }
    }

    private void OnCompanionProgressAccepted(AcceptedProgressReport report)
    {
        if (!_companionDisposed && !IsAudiobook && !HasRemoteAuthority) Companion().NoteProgressAccepted(report);
    }

    /// <summary>A seek the viewer made. A guest's press in a Watch Party goes nowhere, so it is none.</summary>
    private Action<double?>? NoteCompanionSeek(double target)
    {
        if (_companion is not { } companion || !companion.View.CanSeek) return null;
        if (_companionReplayLine != null)
        {
            _companionReplayLine = null;
            SendCompanionHold();
        }
        var finish = companion.NoteViewerSeek(Math.Max(0, target));
        return IsWatchTogetherPlayback ? null : finish;
    }

    // A reanchor can start directly at the requested place or need a native seek after FILE_LOADED.
    // Keep the callback with the input so a replacement can take it over, but only its own frame can finish it.
    private void TrackCompanionSeek(MpvPlayer player, NativeOutputOwner? output, Action<double?> finish, double? position, bool fast)
    {
        var offset = _timelineOffsetSeconds;
        void Landed(double? native)
        {
            if (!ReferenceEquals(player, _mpv) || !ReferenceEquals(output, _nativeOutputOwner)) return;
            if (output != null && (!OwnsNativeOutput(output) ||
                !ReferenceEquals(Interlocked.CompareExchange(ref output.CompanionLanding, null, finish), finish))) return;
            finish(native is { } at ? PlaybackTimeline.ToMediaTime(at, offset) : null);
        }
        if (position is { } to) player.SeekTracked(to, fast, Landed);
        else player.TrackLoadLanding(Landed);
    }

    private void SetCompanionRoom(WatchTogetherRoomSnapshot? room, string connectionState)
    {
        _companionRoom = room == null ? (false, true, false) : (true, room.CanSeek && connectionState == "connected", room.PlaybackState == "waiting");
        SyncCompanion();
    }

    /// <summary>The account's access changed: nothing the companion read or answered before it stays.</summary>
    internal void NoteCompanionAccessChanged() => _companion?.AccessChanged();

    /// <summary>The events connection was down: revalidate the current reads in place.</summary>
    internal void ReloadCompanion() => _companion?.Reload();

    // -- What the session asks for --

    async Task<AcceptedProgressReport> IWatchCompanionHost.ReportPositionAsync()
    {
        // The report is about what the video shows, so it is refused while another transport is on its way in.
        if (_playbackManager is not { CurrentSession: { } session } manager || _mpv == null || _closing || _switchingContent || IsLoading ||
            _nativeOutputOwner is not { FileLoaded: true, Session: { } output } || output.SessionId != session.SessionId)
            throw new PlaybackPositionException("The video has no position to report.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await manager.ReportCurrentPositionAsync(ToSessionPosition(CurrentMediaPosition), IsPaused, timeout.Token).ConfigureAwait(false);
    }

    bool IWatchCompanionHost.Seek(double seconds, double? line)
    {
        if (!double.IsFinite(seconds) || _companion is not { } companion || !companion.View.CanSeek || _closing || _mpv is not { } mpv || _activeTransportPlan == null ||
            _playbackTerminalState != null || (_switchingContent && Volatile.Read(ref _seekRestartCts) == null)) return false;
        _stillWatching.RecordViewerInteraction();
        // Before the seek, so the controls know the line when the playhead arrives in the intro or recap that holds it.
        _companionReplayLine = line;
        SendCompanionHold();
        var finish = companion.NoteViewerSeek(seconds, replay: true);
        if (IsWatchTogetherPlayback) RoomTransportRequested?.Invoke("seek", seconds, IsPaused);
        // Exact, as the official player's: a keyframe can lie seconds before the line.
        else SeekCore(seconds, fast: false, forceResume: !mpv.IsPaused, landing: finish);
        return true;
    }

    // -- Lines of other files, and the way back --

    private CompanionPlace CurrentCompanionPlace()
    {
        var detail = WatchDetail;
        return new(detail?.Type == "episode" ? detail.SeasonNumber : null, detail?.Type == "episode" ? detail.EpisodeNumber : null, CurrentMarkerVersion?.PresentationPartIndex ?? 1);
    }

    private void PlayCompanionLine(WatchAnswerSource source)
    {
        var place = CurrentCompanionPlace();
        if (_companion?.TakeCitedLine(source) is not { } start) return;
        _ = StartCompanionJumpAsync(new(start.ContentId, start.FileId, start.LineSeconds, start.Return, place), start.StartSeconds);
    }

    private void ReturnFromCompanionLine()
    {
        if (_companionJump?.Return is not { } back || IsWatchTogetherPlayback) return;
        // The viewer was watching this moment: an intro or recap that holds it is not skipped.
        _ = StartCompanionJumpAsync(new(back.ContentId, back.FileId, back.Seconds, null, default), back.Seconds);
    }

    private async Task StartCompanionJumpAsync(CompanionJump jump, double startSeconds)
    {
        _pendingCompanionJump = jump;
        try
        {
            await PlayAsync(jump.ContentId, fileId: jump.FileId, startPositionOverride: startSeconds, libraryId: ActiveLibraryId, sourceVersionPinned: true);
        }
        catch (Exception ex) { LogToFile("state_trace.txt", $"Watch Companion line start failed: {ex.GetType().Name}"); }
        finally { Interlocked.CompareExchange(ref _pendingCompanionJump, null, jump); }
    }

    /// <summary>A play begins. It is the one a line was asked for, or it has no line and no way back.</summary>
    private void BeginCompanionPlay(string contentId, int? fileId)
    {
        var pending = Interlocked.Exchange(ref _pendingCompanionJump, null);
        _companionJump = pending != null && pending.ContentId == contentId && pending.FileId == fileId ? pending : null;
        _companionReplayLine = null;
        SyncCompanion();
    }

    /// <summary>Tells the controls which line an automatic skip must leave alone, before the file's markers and before each seek.</summary>
    private void SendCompanionHold()
    {
        var file = _playbackManager?.CurrentSession?.MediaFileId ?? 0;
        double? jump = _companionJump is { } held && held.FileId == file ? held.LineSeconds : null;
        static string Number(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? "";
        var hold = $"{file.ToString(CultureInfo.InvariantCulture)}|{Number(jump)}|{Number(_companionReplayLine)}";
        var mpv = _mpv;
        if (mpv == null || (ReferenceEquals(mpv, _companionPlayer) && hold == _sentCompanionHold)) return;
        // Most plays hold nothing, and then the controls are told nothing.
        if (_sentCompanionHold == null && jump == null && _companionReplayLine == null) return;
        AdoptCompanionPlayer(mpv);
        _sentCompanionHold = hold;
        var parts = hold.Split('|');
        mpv.SendScriptMessage("osc-hold-marker-line", parts[0], parts[1], parts[2]);
    }

    private void AdoptCompanionPlayer(MpvPlayer mpv)
    {
        if (ReferenceEquals(mpv, _companionPlayer)) return;
        _companionPlayer = mpv;
        _sentCompanion = _sentCompanionHold = null;
    }

    // -- What the viewer sees --

    private void QueueCompanionView()
    {
        if (Interlocked.Exchange(ref _companionViewQueued, 1) != 0) return;
        var dispatcher = App.MainWindowInstance?.DispatcherQueue ?? _nativeMenuDispatcher;
        if (dispatcher?.TryEnqueue(ShowCompanionView) != true) Volatile.Write(ref _companionViewQueued, 0);
    }

    private void ShowCompanionView()
    {
        Volatile.Write(ref _companionViewQueued, 0);
        try
        {
            var view = _companion?.View ?? WatchCompanionView.Hidden;
            FollowCompanionVideo(view.Available);
            // On a narrow or short player the way back takes the place of the chip and the card.
            // The marker editor holds the viewer's attention while it is open, as it does the start chip's place.
            var card = _markersShown ? null : view.Card;
            var pill = card != null && CompanionFrame is { IsShort: true } ? card : null;
            var covered = _companionJump?.Return != null && CompanionFrame is { IsShort: true } or { IsNarrow: true };
            PublishCompanion(view, covered ? null : pill);
            ShowCompanionPanel(view);
            ShowCompanionCard(covered || pill != null ? null : card);
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Watch Companion view skipped: {ex.GetType().Name}");
            RetireCompanionWindows();
        }
    }

    private readonly record struct CompanionFrameSize(double Width, double Height)
    {
        internal bool IsShort => Width > Height && Height <= PlaybackCompanionPanel.ShortHeight;
        internal bool IsNarrow => Width < PlaybackCompanionPanel.NarrowWidth;
    }

    private double CompanionScale => _companionVideo is { } video && video.Hwnd != IntPtr.Zero ? Math.Max(96, GetCompanionDpi(video.Hwnd)) / 96d : 1;

    private CompanionFrameSize? CompanionFrame => _companionVideo is { } video && video.Hwnd != IntPtr.Zero && GetWindowRect(video.Hwnd, out var rect)
        ? new((rect.Right - rect.Left) / CompanionScale, (rect.Bottom - rect.Top) / CompanionScale) : null;

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetDpiForWindow")]
    private static extern uint GetCompanionDpi(IntPtr hwnd);

    /// <summary>The button, the chip and the way back, drawn by the on-screen controls. No recap, question or answer is ever sent there.</summary>
    private void PublishCompanion(WatchCompanionView view, CompanionPauseCard? pill)
    {
        if (_mpv is not { } mpv) return;
        static object Words(CompanionLabel label) => new { before = label.Before, sub = label.Sub, after = label.After };
        object? chip = pill != null ? new { full = Words(new(WatchCompanionText.CardTitle)), compact = Words(new(WatchCompanionText.CardTitle)) }
            : view.Chip is { } start ? new { full = Words(WatchCompanionText.Chip(start, compact: false)), compact = Words(WatchCompanionText.Chip(start, compact: true)) } : null;
        var back = _companionJump is { Return: { } from } jump ? WatchCompanionText.BackTo(jump.Place, from.Seconds) : null;
        var payload = !view.Available && back == null ? "null" : JsonSerializer.Serialize(new { button = view.Available, open = view.Open, scale = CompanionScale, chip, back });
        if (ReferenceEquals(mpv, _companionPlayer) ? payload == _sentCompanion || (_sentCompanion == null && payload == "null") : payload == "null") return;
        AdoptCompanionPlayer(mpv);
        _sentCompanion = payload;
        mpv.SendScriptMessage("osc-set-companion", payload);
    }

    private void FollowCompanionVideo(bool available)
    {
        var video = _videoWindow;
        if (ReferenceEquals(video, _companionVideo) || (!available && _companionVideo == null)) return;
        RetireCompanionWindows();
        _companionVideo = video;
        if (video != null) video.SurfaceChanged += OnCompanionVideoChanged;
    }

    // The windows follow every move of the video at once, and leave before the video's own window is destroyed.
    private void OnCompanionVideoChanged()
    {
        if (_companionVideo is not { } video) return;
        if (video.Hwnd == IntPtr.Zero) { RetireCompanionWindows(); return; }
        if (_companionPanel is { Shown: true } panel) panel.Place();
        if (_companionCard is { Shown: true } card) card.Place();
        // The scale and the frame decide between the card, one button and none. Visibility is known once this message is done.
        QueueCompanionView();
    }

    private bool CompanionVideoVisible => _companionVideo is { } video && PlaybackToastWindow.IsSurfaceVisible(video.Hwnd);

    private void ShowCompanionPanel(WatchCompanionView view)
    {
        if (!view.Available || !view.Open || !CompanionVideoVisible)
        {
            _companionPanel?.Leave();
            _companionPanelOpen = false;
            return;
        }
        if (_companionPanel is not { Closed: false })
        {
            _companionPanel?.Dispose();
            _companionPanelOpen = false;
            _companionPanel = new PlaybackCompanionPanel(_companionVideo!, _companion!, CloseCompanionPanel, PlayCompanionLine, NoteCompanionActivity);
        }
        _companionPanel.Metrics = _companionMetrics;
        _companionPanel.Apply(view);
        if (_companionPanelOpen) return;
        _companionPanelOpen = true;
        // The keyboard moves to the panel only when the viewer is in the player: its video, its card or the app's own window.
        _companionPanel.Open(PlaybackDialogHost.IsForegroundOwnedBy(CompanionSurface.OwnerOf(_companionVideo!.Hwnd)));
    }

    private void ShowCompanionCard(CompanionPauseCard? card)
    {
        if (card == null || !CompanionVideoVisible) { _companionCard?.Leave(); return; }
        if (_companionCard is not { Closed: false }) _companionCard = new PlaybackCompanionCard(_companionVideo!, _companion!);
        _companionCard.TopEnd = _companionMetrics.TopEnd;
        _companionCard.Apply(card);
        _companionCard.Show(activate: false);
    }

    private void CloseCompanionPanel(bool fromKeyboard)
    {
        var hadKeyboard = _companionPanel?.IsForeground == true;
        _companion?.Close();
        ShowCompanionView();
        if (hadKeyboard) _companionPanel?.ReturnToVideo();
        if (fromKeyboard) _mpv?.SendScriptMessage("osc-companion-focus");
    }

    private void NoteCompanionActivity()
    {
        // A moving pointer reports many times a frame; the controls need to hear of it twice a second.
        var now = Environment.TickCount64;
        if (now - _companionActivityAt < 500) return;
        _companionActivityAt = now;
        _mpv?.SendScriptMessage("osc-companion-activity");
    }

    private void RetireCompanionWindows()
    {
        if (_companionVideo != null) _companionVideo.SurfaceChanged -= OnCompanionVideoChanged;
        _companionVideo = null;
        _companionPanelOpen = false;
        var (panel, card) = (_companionPanel, _companionCard);
        _companionPanel = null; _companionCard = null;
        panel?.Dispose();
        card?.Dispose();
    }

    /// <summary>A press on one of the controls' companion parts. Runs on the UI thread.</summary>
    private void HandleCompanionMessage(string[] args)
    {
        if (args[0] == "silo-companion-metrics")
        {
            if (args.Length < 6 || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var controls) ||
                !int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var top)) return;
            _companionMetrics = new(Math.Max(0, controls), Math.Max(0, top), args[5] == "floating");
            if (_companionPanel is { Shown: true } panel) { panel.Metrics = _companionMetrics; panel.Place(); }
            if (_companionCard is { Shown: true } card) { card.TopEnd = _companionMetrics.TopEnd; card.Place(); }
            return;
        }
        if (_closing) return;
        switch (args[0])
        {
            case "silo-companion-back": ReturnFromCompanionLine(); return;
            case "silo-companion-back-dismiss":
                if (_companionJump is { } jump) _companionJump = jump with { Return = null };
                QueueCompanionView();
                return;
        }
        if (_companion is not { View.Available: true } companion) return;
        switch (args[0])
        {
            case "silo-companion-toggle": companion.Toggle(); break;
            case "silo-companion-chip":
                // On a short player one button stands in for the card and opens its first row.
                if (companion.View.Card is { } card && PlaybackCompanionCard.First(card) is { } row) companion.OpenCard(row.Tab, row.LastSeason);
                else companion.OpenChip();
                break;
            case "silo-companion-close": CloseCompanionPanel(fromKeyboard: args.Length > 1 && args[1] == "true"); break;
        }
    }

    /// <summary>Words follow a new interface language at once; what the server wrote is read again in it.</summary>
    private void RefreshCompanionText()
    {
        _companion?.LanguageChanged();
        ShowCompanionView();
    }

    private void DisposeCompanion()
    {
        _companionDisposed = true;
        FollowCompanionReports(null);
        WatchCompanionSession? companion;
        lock (_companionGate) (companion, _companion) = (_companion, null);
        if (companion != null) companion.Changed -= QueueCompanionView;
        companion?.Dispose();
        var dispatcher = App.MainWindowInstance?.DispatcherQueue ?? _nativeMenuDispatcher;
        if (dispatcher == null || dispatcher.HasThreadAccess) RetireCompanionWindows();
        else dispatcher.TryEnqueue(RetireCompanionWindows);
    }
}
