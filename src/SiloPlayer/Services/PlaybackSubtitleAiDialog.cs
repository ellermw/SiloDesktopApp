using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Services;

internal sealed class PlaybackSubtitleAiDialog
{
    private readonly PlayerService _playerService;
    private readonly DispatcherQueue _dispatcherQueue;

    public PlaybackSubtitleAiDialog(PlayerService playerService, DispatcherQueue dispatcherQueue)
    {
        _playerService = playerService;
        _dispatcherQueue = dispatcherQueue;
    }

    public async Task ShowSubtitleAiDialogAsync(XamlRoot? dialogXamlRoot, Func<bool>? isCurrent = null, bool activate = true, Func<ContentDialog, Task>? showDialog = null)
    {
        var session = _playerService.Manager?.CurrentSession;
        if (session == null) return;
        var authority = _playerService.ActiveAuthority;
        var context = authority.ApiClient.CaptureContext();
        var manager = _playerService.Manager;
        bool CurrentDialog() => (isCurrent?.Invoke() ?? true) && ReferenceEquals(authority, _playerService.ActiveAuthority) &&
            authority.ApiClient.IsCurrentContext(context) && ReferenceEquals(manager, _playerService.Manager) &&
            ReferenceEquals(session, manager?.CurrentSession) && _playerService.State != PlayerState.Idle;
        if (!CurrentDialog()) return;
        var api = authority.PlaybackApi;
        var operationOwner = _playerService.CaptureSubtitleOperationOwner(session);
        if (operationOwner == null) return;
        bool Current() => CurrentDialog() && operationOwner.IsCurrent;
        SubtitleAiStatus capability;
        try { capability = await api.GetSubtitleAiStatusAsync(); }
        catch (Exception ex) { if (Current()) await ShowPlayerDialogAsync("AI subtitles unavailable", ex.Message, dialogXamlRoot, activate, showDialog); return; }
        if (!Current()) return;
        if (!capability.Enabled && !capability.TranscribeEnabled)
        {
            await ShowPlayerDialogAsync("AI subtitles unavailable", "This Silo server has not enabled subtitle translation or transcription.", dialogXamlRoot, activate, showDialog);
            return;
        }

        var version = _playerService.Versions.FirstOrDefault(v => v.FileId == session.MediaFileId);
        var menu = _playerService.CaptureSubtitleMenuSnapshot();
        if (!ReferenceEquals(menu?.Session, session)) return;
        var subtitleTracks = menu!.Entries
            .Select(entry => entry.Track)
            .Where(IsTranslatableSubtitleSource)
            .ToList();
        var audioTracks = version?.AudioTracks ?? [];
        var canTranslate = capability.Enabled && subtitleTracks.Count > 0;
        var canTranscribe = capability.TranscribeEnabled && audioTracks.Count > 0;
        if (!canTranslate && !canTranscribe)
        {
            await ShowPlayerDialogAsync(
                "No compatible source",
                "Add a text subtitle track first, or ask the server administrator to enable audio transcription.",
                dialogXamlRoot, activate, showDialog);
            return;
        }

        SubtitleAiQuota? quota = null;
        if (capability.TranscribeEnabled)
        {
            try { quota = await api.GetSubtitleAiQuotaAsync(); } catch { }
        }
        if (!Current()) return;
        var dialog = new SubtitleAiDialog(
            subtitleTracks,
            audioTracks,
            capability.Enabled,
            capability.TranscribeEnabled,
            quota,
            async selection =>
            {
                if (!Current())
                    throw new InvalidOperationException(
                        "Playback changed while the subtitle tool was open. Open it again for the current item.");

                var request = new SubtitleAiRequest
                {
                    MediaFileId = session.MediaFileId,
                    TargetLanguage = MediaLanguageCatalog.Normalize(selection.TargetLanguage),
                    SessionId = session.SessionId,
                    StartPosition = _playerService.Position,
                    SourceIndex = selection.SourceIndex,
                    SourceLanguage = MediaLanguageCatalog.Normalize(selection.SourceLanguage),
                };
                if (selection.Mode == "audio")
                {
                    request.Kind = string.Equals(
                        selection.SourceLanguage,
                        selection.TargetLanguage,
                        StringComparison.OrdinalIgnoreCase)
                        ? "transcribe"
                        : "transcribe_translate";
                    if (request.Kind == "transcribe")
                        request.TargetLanguage = "";
                }

                SubtitleAiStartResponse started;
                try { started = await api.StartSubtitleAiAsync(context, request, operationOwner.Token); }
                catch when (!Current()) { return; }
                if (!_playerService.AcceptSubtitleAiJob(started.Job.Id, operationOwner)) return;
                if (started.Job.Status == "completed" && started.Job.ResultSubtitleId is { } storedSubtitle)
                {
                    _ = _playerService.RefreshSubtitlesAfterAiForOwnerAsync(session.MediaFileId, storedSubtitle, operationOwner,
                        isCurrent: () => _playerService.IsAcceptedSubtitleAiJob(started.Job.Id, operationOwner), completedJobId: started.Job.Id);
                    return;
                }
                if (started.Job.Status is "failed" or "cancelled")
                {
                    _playerService.FailSubtitleAiJob(started.Job.Id, started.Job.ErrorMessage, operationOwner);
                    return;
                }
                var liveLanguage = string.IsNullOrWhiteSpace(request.TargetLanguage)
                    ? request.SourceLanguage
                    : request.TargetLanguage;
                if (string.Equals(started.Job.Status, "running", StringComparison.OrdinalIgnoreCase))
                {
                    App.Services.GetService<ToastService>()?.Info(
                        "A job for this track is already in progress — it'll appear when it's ready.");
                }
                else if (operationOwner.HasCurrentSubtitleChoice)
                {
                    _playerService.PrepareLiveSubtitleTranslationForOwner(
                        started.Job.Id,
                        session.MediaFileId,
                        liveLanguage,
                        $"{PlayerService.LanguageCodeToName(liveLanguage)} AI", operationOwner);
                }
                _ = MonitorSubtitleAiJobAsync(api, started.Job.Id, session.MediaFileId, operationOwner);
            },
            async () =>
            {
                if (!Current()) return null;
                try { var refreshed = await api.GetSubtitleAiQuotaAsync(); return Current() ? refreshed : null; }
                catch { return null; }
            })
        {
            XamlRoot = dialogXamlRoot,
            FocusOnOpen = activate,
        };
        if (Current())
        {
            if (showDialog != null) await showDialog(dialog);
            else await PlaybackDialogHost.ShowContentDialogAsync(dialog, activate);
        }
    }

    private async Task MonitorSubtitleAiJobAsync(PlaybackApi api, long jobId, int mediaFileId, PlayerService.SubtitleOperationOwner operationOwner)
    {
        bool CurrentJob() => _playerService.IsAcceptedSubtitleAiJob(jobId, operationOwner);
        if (jobId <= 0) return;
        for (var attempt = 0; attempt < 3600; attempt++)
        {
            var activeSession = _playerService.Manager?.CurrentSession;
            if (!CurrentJob() || activeSession == null ||
                activeSession.MediaFileId != mediaFileId ||
                _playerService.State == PlayerState.Idle)
            {
                return;
            }

            // The first read reconciles a stop that beat the acceptance
            // response. Later reads cover missed realtime events.
            SubtitleAiJob? job = null;
            try { job = await api.GetSubtitleAiJobAsync(operationOwner.CaptureAiRequestContext(), jobId, operationOwner.Token); }
            catch (Exception) { if (!CurrentJob()) return; }
            if (!CurrentJob()) return;
            if (job?.Status is "failed" or "cancelled")
            {
                _dispatcherQueue.TryEnqueue(() =>
                {
                    if (CurrentJob()) _playerService.FailSubtitleAiJob(jobId, job.ErrorMessage, operationOwner);
                });
                return;
            }
            if (job?.Status == "completed")
            {
                _dispatcherQueue.TryEnqueue(() =>
                {
                    if (CurrentJob()) _ = _playerService.RefreshSubtitlesAfterAiForOwnerAsync(
                        mediaFileId, job.ResultSubtitleId, operationOwner, isCurrent: CurrentJob, completedJobId: jobId);
                });
                return;
            }
            try { await Task.Delay(TimeSpan.FromSeconds(2), operationOwner.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static async Task ShowPlayerDialogAsync(string title, string message, XamlRoot? dialogXamlRoot, bool activate, Func<ContentDialog, Task>? showDialog)
    {
        var dialog = new ContentDialog { XamlRoot = dialogXamlRoot, Title = title, Content = message, CloseButtonText = "Close" };
        if (showDialog != null) await showDialog(dialog);
        else await PlaybackDialogHost.ShowContentDialogAsync(dialog, activate);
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
}
