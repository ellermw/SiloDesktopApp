using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Helpers;
using SiloPlayer.Player;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using SiloPlayer.Views.Dialogs;

namespace SiloPlayer.Services;

/// <summary>
/// "Report an issue", the last item of the player's More menu (official #5579 at bc17dc056: PlayerControlsParts.tsx
/// <c>MoreMenuItems</c>, VideoPlayer.tsx <c>handleReportProblem</c>, playback/WatchIssueReport.tsx). Wired as Picture in
/// picture is: the native More menu forwards the choice to Lua (<c>osc-native-more-action</c> "report"), Lua's utility
/// control sends <c>silo-report-problem</c>, and the player opens the report dialog over the video without leaving
/// fullscreen. The dialog pauses playback unless the viewer is in a watch party, and closing it resumes only a pause it
/// made; "View issue" ends playback and opens the issue, as following the WebUI's link off the watch route does. The SiloCast receiver never offers it (it plays under a temporary identity).
/// </summary>
public partial class PlayerService
{
    private IssueStatusStore? _issueReportStatus;
    private sealed record IssueReportRead(MpvPlayer Mpv, IssueStatusStore Status, long PlayGeneration);
    private IssueReportRead? _issueReportRead;

    /// <summary>The app's reporting status, subscribed so a change updates both More menus; null outside the app.</summary>
    private IssueStatusStore? IssueReportStatus()
    {
        IssueStatusStore? status;
        try { status = App.Services.GetService<IssueStatusStore>(); }
        catch (InvalidOperationException) { status = null; }
        if (!ReferenceEquals(status, _issueReportStatus))
        {
            if (_issueReportStatus != null) _issueReportStatus.Changed -= IssueReportStatusChanged;
            _issueReportStatus = status;
            if (status != null) status.Changed += IssueReportStatusChanged;
        }
        return status;
    }

    private bool IssueReportEligible
    {
        get
        {
            var manager = _playbackManager;
            var content = string.IsNullOrEmpty(manager?.WatchDetail?.ContentId) ? ContentId : manager!.WatchDetail!.ContentId;
            return !_closing && !IsLiveTv && !_postRollActive && _playbackTerminalState == null && !IsAudiobook && !string.IsNullOrEmpty(content) &&
                PlayerIssueReport.Offered(manager?.WatchDetail?.Type, manager?.CurrentSession?.SessionId, HasRemoteAuthority, canReport: true);
        }
    }

    /// <summary>Whether the More menu offers "Report an issue" for what is playing now.</summary>
    private bool IssueReportOffered => IssueReportEligible && IssueReportStatus()?.CanReport == true;

    /// <summary>Tells the Lua controls whether to offer the entry, and reads a stale status again (as the WebUI's useIssueStatus).</summary>
    private void PublishIssueReportAvailability(MpvPlayer mpv, bool onlyIfUnknown = false)
    {
        var status = IssueReportEligible ? IssueReportStatus() : null;
        var current = status?.Current;
        mpv.SendScriptMessage("osc-set-report-available", current?.CanReport == true ? "true" : "false");
        if (status == null || (onlyIfUnknown && current != null)) return;
        var dispatcher = App.MainWindowInstance?.DispatcherQueue ?? _nativeMenuDispatcher;
        if (dispatcher == null) return;
        var read = new IssueReportRead(mpv, status, Volatile.Read(ref _playRequestGeneration));
        // Repeated menu publications share one probe and its backoff for this playback.
        if (_issueReportRead == read) return;
        _issueReportRead = read;
        const int firstRetryDelay = 500;
        const int maxRetryDelay = 30_000;
        _ = ReadAsync(firstRetryDelay);

        async Task ReadAsync(int retryDelay)
        {
            var nextRetryDelay = firstRetryDelay;
            try { await status.GetAsync().ConfigureAwait(false); }
            catch (Exception)
            {
                // Neither a failed read nor a viewer invalidation should exhaust the probe.
                await Task.Delay(retryDelay).ConfigureAwait(false);
                nextRetryDelay = Math.Min(retryDelay * 2, maxRetryDelay);
            }

            dispatcher.TryEnqueue(() =>
            {
                if (!ReferenceEquals(_issueReportRead, read)) return;
                // A successful answer can also be invalidated before this callback; that resets the backoff.
                if (IssueReportEligible && ReferenceEquals(_mpv, mpv) &&
                    read.PlayGeneration == Volatile.Read(ref _playRequestGeneration) &&
                    ReferenceEquals(_issueReportStatus, status) && status.Current == null)
                    _ = ReadAsync(nextRetryDelay);
                else
                    _issueReportRead = null;
            });
        }
    }

    private void IssueReportStatusChanged()
    {
        var dispatcher = App.MainWindowInstance?.DispatcherQueue ?? _nativeMenuDispatcher;
        // A dropped answer needs a new read; publishing a completed answer must not start another read.
        void Publish() { if (!_closing && _mpv is { } mpv) PublishIssueReportAvailability(mpv, onlyIfUnknown: true); }
        if (dispatcher?.HasThreadAccess == true) Publish(); else dispatcher?.TryEnqueue(Publish);
    }

    private bool InWatchParty => IsWatchTogetherPlayback || App.Services.GetService<WatchTogetherCoordinator>()?.ActiveRoom != null;

    /// <summary>
    /// What the report says about this playback (WatchIssueReport.tsx): the session, the media position, the playing file,
    /// and mpv's <c>sub-delay</c>, <c>frame-drop-count</c> and <c>hwdec-current</c>.
    /// </summary>
    private ReportIssuePlayback CaptureIssueReportPlayback(PlaybackStartResponse session, MpvPlayer mpv)
    {
        static double? Number(string? text) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;
        var dropped = Number(mpv.GetPropertyText("frame-drop-count"));
        var observations = PlayerIssueReport.Observations(Number(mpv.GetPropertyText("sub-delay")),
            dropped is { } frames ? (long)frames : null, mpv.GetPropertyText("hwdec-current"));
        return new ReportIssuePlayback(session.SessionId, Math.Max(0, CurrentMediaPosition) * 1000,
            session.MediaFileId.ToString(CultureInfo.InvariantCulture), observations);
    }

    private async Task ShowReportIssueDialogAsync()
    {
        RetireNativeMenus();
        var manager = _playbackManager; var session = manager?.CurrentSession; var detail = manager?.WatchDetail;
        if (!IssueReportOffered || session == null || IssueReportStatus() is not { } status || _mpv is not { } mpv ||
            PlayerIssueReport.ReportKind(detail?.Type) is not { } kind)
            return;
        var contentId = string.IsNullOrEmpty(detail!.ContentId) ? ContentId! : detail.ContentId;
        var subject = PlayerIssueReport.Subject(kind, contentId, detail.Title, detail.SeriesTitle, detail.SeasonNumber, detail.EpisodeNumber);
        // The position and observations are read when the viewer asks, before the pause.
        var playback = CaptureIssueReportPlayback(session, mpv);
        var snapshot = CapturePlaybackUiSnapshot();
        if (!await _playbackDialogGate.WaitAsync(0))
        {
            PublishNativeMenuScopes();
            return;
        }
        var restorePlayerInput = false;
        var pausedByReport = false;
        string? viewReport = null;
        try
        {
            pausedByReport = PlayerIssueReport.PauseForReport(snapshot.WasPaused, InWatchParty, () => SetPaused(true));
            var model = new ReportIssueViewModel(App.Services.GetRequiredService<IssuesApi>(), status, kind, contentId, subject, playback: playback);
            restorePlayerInput = await PlaybackDialogHost.ShowAsync(
                _videoWindow?.Hwnd ?? IntPtr.Zero,
                async (xamlRoot, hostHwnd) =>
                {
                    var dialog = new ReportIssueDialog(model, App.Services.GetService<AccessibilityService>()) { XamlRoot = xamlRoot };
                    if (snapshot.IsCurrent())
                        await ShowOwnedSubtitleDialogAsync(dialog, snapshot, hostHwnd);
                    viewReport = dialog.ViewReportId;
                }, PlaybackDialogHost.IsForegroundOwnedBy(_videoWindow?.Hwnd ?? IntPtr.Zero), snapshot.IsCurrent);
        }
        finally
        {
            _playbackDialogGate.Release();
            // The surface comes back as it was (fullscreen stays fullscreen). The pause is this dialog's own rule: the surface
            // keeps the pause state it has now (a watch party may have changed it), then only the dialog's own pause is undone.
            var stillPaused = _mpv is { } current && current.TryGetPropertyFlag("pause", out var paused) ? paused : IsPaused;
            RestorePlaybackUiSnapshot(snapshot with { WasPaused = stillPaused }, restorePlayerInput && viewReport == null);
            PlayerIssueReport.ResumeAfterReport(pausedByReport, viewReport != null, snapshot.IsCurrent() && !_closing,
                stillPaused, () => SetPaused(false));
            PublishNativeMenuScopes();
        }

        // "View issue" is a link in the WebUI: following it leaves the watch route, which unmounts the player and ends playback
        // (WatchIssueReport.tsx, ReportProblemDialog.tsx at bc17dc056; there is no video mini player). Close the player as its
        // Exit control does, then open the issue.
        if (viewReport != null && snapshot.IsCurrent())
        {
            await CloseAsync();
            App.Services.GetService<NavigationService>()?.Navigate<IssueDetailPage>(viewReport);
        }
    }
}
