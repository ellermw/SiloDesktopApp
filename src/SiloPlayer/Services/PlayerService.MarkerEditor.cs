using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Messaging;
using SiloPlayer.Player;
using SiloPlayer.Services.PlaybackMenus;

namespace SiloPlayer.Services;

// Edit markers in the player (official MarkerEditPanel and useMarkerEditor). PlayerMarkerEditor holds the draft; this part opens it
// for the file that plays, shows it in its panel and on the seek bar, and saves the changed kinds. All of it runs on the UI thread;
// the rest of the player only asks for a look at it (QueueMarkerEditor).
public partial class PlayerService
{
    private readonly PlayerMarkerEditor _markerEditor = new();
    private PlaybackMarkerPanel? _markerPanel;
    private MpvVideoWindow? _markerVideo;
    private MpvPlayer? _markerPlayer;
    private sealed record MarkerEditOwner(PlaybackAuthorityScope Authority, ApiIdentityContext Identity, string Content, int FileId);
    private MarkerEditOwner? _markerOwner;

    // Only one PUT can be pending. Record intervening announcements for its file under _markerDetailsGate.
    private sealed class MarkerReceipt(int fileId)
    {
        public int FileId { get; } = fileId;
        public HashSet<string> Announced { get; } = [];
        public int Revision;
    }
    private MarkerReceipt? _markerReceipt;
    private string _sentMarkerEdit = "null";
    private long _markerEdgeSerial;
    private int _markerViewQueued;
    // Whether a draft is open, and whether its panel is on the video. Read from any thread.
    private volatile bool _markersEdited, _markersShown;

    // A channel, an audiobook and a play for another person's device offer none (WatchPlaybackChrome.tsx, WatchPage.tsx).
    private bool MayEditMarkers => !_closing && _channel == null && _tvProgram == null && !IsAudiobook && !HasRemoteAuthority &&
        AuthorizationPolicy.CanEditMarkers(_authService);
    private bool MarkerEditorVisible => State is PlayerState.Expanded or PlayerState.Fullscreen && !_postRollActive && _playbackTerminalState == null;
    private bool MarkerEditingOffered => MayEditMarkers && MarkerEditorVisible && Duration > 0 && CurrentMarkerVersion is { FileId: > 0 };

    private bool MarkerContentCurrent(MarkerEditOwner owner) => ReferenceEquals(owner.Authority, _activeAuthority) &&
        owner.Authority.ApiClient.IsCurrentIdentityContext(owner.Identity) && owner.Content == ContentId;

    private bool MarkerOwnerCurrent(MarkerEditOwner owner, bool allowReload = false)
    {
        if (State == PlayerState.Idle || !MayEditMarkers || !MarkerContentCurrent(owner)) return false;
        var manager = _playbackManager;
        var file = manager?.CurrentSession?.MediaFileId;
        // A reload may briefly have no session. Keep the draft, but don't dispatch a write in that gap.
        if (allowReload) return file is null or <= 0 || file == owner.FileId;
        return file == owner.FileId && manager is { SessionRetirementPending: false, CurrentSessionEnded: false, CurrentSessionMissing: false } &&
            manager.WatchDetail?.ContentId == owner.Content && ReferenceEquals(manager, _playbackManager);
    }

    /// <summary>A message of the on-screen controls: the More menu's switch, a dragged handle, or the pointer over one.</summary>
    private void HandleMarkerMessage(string[] args)
    {
        switch (args[0])
        {
            case "silo-marker-edit-toggle":
                ToggleMarkerEditor(fromKeyboard: args.Length > 1 && args[1] == "true");
                break;
            case "silo-marker-cursor":
                _videoWindow?.SetSizingCursor(args.Length > 1 && args[1] == "true");
                break;
            case "silo-marker-edge":
                // opening, kind, start or finish, seconds, and the number of the move, which the answer carries back.
                if (args.Length < 6 || !_markerEditor.Editing || args[1] != _markerEditor.Opening.ToString(CultureInfo.InvariantCulture) ||
                    !double.TryParse(args[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
                    !long.TryParse(args[5], NumberStyles.None, CultureInfo.InvariantCulture, out var serial)) return;
                _markerEditor.SetEdge(args[2], start: args[3] == "start", seconds);
                _markerEdgeSerial = serial;
                ShowMarkerEditor();
                break;
        }
    }

    private static MarkerSpan? MarkerSpanFor(FileVersion version, string kind)
    {
        var range = kind switch { "intro" => version.Intro, "recap" => version.Recap, "credits" => version.Credits, _ => version.Preview };
        return range == null ? null : new MarkerSpan(range.Start, range.End);
    }

    private void ToggleMarkerEditor(bool fromKeyboard)
    {
        if (_markerEditor.Editing) { CloseMarkerEditor(); return; }
        var authority = _activeAuthority;
        var identity = authority.ApiClient.CaptureIdentityContext();
        var manager = _playbackManager;
        var session = manager?.CurrentSession;
        var duration = Duration;
        if (session is not { MediaFileId: > 0 } || ContentId is not { Length: > 0 } content || !MarkerEditorVisible ||
            !double.IsFinite(duration) || duration <= 0) return;
        var owner = new MarkerEditOwner(authority, identity, content, session.MediaFileId);
        lock (_markerDetailsGate)
        {
            // Never use the display fallback to another version for a writable draft.
            var version = MarkerVersions().FirstOrDefault(item => item.FileId == owner.FileId);
            if (version == null || !MarkerOwnerCurrent(owner)) return;
            _markerEditor.Begin(owner.FileId, duration, kind => MarkerSpanFor(version, kind));
        }
        if (!ReferenceEquals(manager, _playbackManager) || !ReferenceEquals(session, manager?.CurrentSession) || !MarkerOwnerCurrent(owner))
        {
            _markerEditor.Cancel();
            return;
        }
        _markerOwner = owner;
        _markerEdgeSerial = 0;
        _markersEdited = true;
        ShowMarkerEditor(activate: fromKeyboard);
    }

    private void CloseMarkerEditor()
    {
        var hadKeyboard = _markerPanel?.IsForeground == true;
        _markerEditor.Cancel();
        ShowMarkerEditor();
        if (hadKeyboard) _markerPanel?.ReturnToVideo();
    }

    /// <summary>Moves the keyboard to the open panel. False when there is none.</summary>
    private bool FocusMarkerEditor()
    {
        if (!_markersShown || _markerPanel is not { Shown: true } panel) return false;
        panel.Open(activate: true);
        return true;
    }

    /// <summary>Something the editor depends on may have changed: the file, the window, the playhead or the language.</summary>
    private void QueueMarkerEditor()
    {
        if (Interlocked.Exchange(ref _markerViewQueued, 1) != 0) return;
        var dispatcher = App.MainWindowInstance?.DispatcherQueue ?? _nativeMenuDispatcher;
        if (dispatcher?.TryEnqueue(() => ShowMarkerEditor()) != true) Volatile.Write(ref _markerViewQueued, 0);
    }

    private void ShowMarkerEditor(bool activate = false)
    {
        Volatile.Write(ref _markerViewQueued, 0);
        try
        {
            if (_markerEditor.Editing)
            {
                if (_markerOwner == null || !MarkerOwnerCurrent(_markerOwner, allowReload: true)) _markerEditor.Cancel();
                else _markerEditor.Duration = Duration;
            }
            _markersEdited = _markerEditor.Editing;
            FollowMarkerVideo();
            var shown = _markerEditor.Editing && MarkerEditorVisible && _markerVideo is { } video && PlaybackToastWindow.IsSurfaceVisible(video.Hwnd);
            PublishMarkerEdit(shown);
            if (shown)
            {
                if (_markerPanel is not { Closed: false })
                    _markerPanel = new PlaybackMarkerPanel(_markerVideo!, _markerEditor,
                        new(() => ShowMarkerEditor(), () => Position, CloseMarkerEditor, () => _ = SaveMarkersAsync(), key => _mpv?.SendKeypress(key)));
                if (_markerPanel.Shown && !activate) _markerPanel.Apply(); else _markerPanel.Open(activate);
            }
            // A draft that is only out of sight keeps the place its panel was dragged to.
            else if (_markerEditor.Editing) _markerPanel?.Hide();
            else _markerPanel?.Leave();
            if (_markersShown == shown) return;
            _markersShown = shown;
            if (_companion == null) return;
            SyncCompanion();
            QueueCompanionView();
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Marker editor view skipped: {ex}");
            _markerEditor.Cancel();
            _markersEdited = _markersShown = false;
            PublishMarkerEdit(shown: false);
            RetireMarkerEditor();
        }
    }

    /// <summary>The draft for the seek bar, which draws it and lets the selected range be dragged by its ends.</summary>
    private void PublishMarkerEdit(bool shown)
    {
        if (_mpv is not { } mpv) return;
        var payload = "null";
        if (shown)
        {
            var ranges = MarkerEditPlan.Kinds.Where(kind => _markerEditor[kind] is { } range && range.End > range.Start)
                .ToDictionary(kind => kind, kind => new { start = _markerEditor[kind]!.Value.Start, finish = _markerEditor[kind]!.Value.End });
            var kind = _markerEditor.ActiveKind;
            payload = JsonSerializer.Serialize(new
            {
                opening = _markerEditor.Opening, serial = _markerEdgeSerial, kind, ranges,
                labels = new { start = MarkerEdgeLabel(kind, "start"), finish = MarkerEdgeLabel(kind, "end") },
            });
        }
        if (!ReferenceEquals(mpv, _markerPlayer)) { _markerPlayer = mpv; _sentMarkerEdit = "null"; }
        if (payload == _sentMarkerEdit) return;
        _sentMarkerEdit = payload;
        mpv.SendScriptMessage("osc-set-marker-edit", payload);
    }

    // The official bubble capitalises every word of "intro start".
    private static string MarkerEdgeLabel(string kind, string edge) => AppStrings.FormatCulture.TextInfo.ToTitleCase(
        AppStrings.Get("web.player.seekBar.markerEdge", new Dictionary<string, object?> { ["kind"] = kind, ["edge"] = edge }, $"{kind} {edge}"));

    private async Task SaveMarkersAsync()
    {
        if (_markerOwner is not { } owner || !MarkerOwnerCurrent(owner)) { ShowMarkerEditor(); return; }
        _markerEditor.Duration = Duration;
        var save = _markerEditor.BeginSave();
        ShowMarkerEditor();
        if (save == null) return;
        var client = owner.Authority.ApiClient;
        var context = client.CaptureContext();
        var receipt = new MarkerReceipt(owner.FileId);
        lock (_markerDetailsGate) _markerReceipt = receipt;
        try
        {
            // Rendering can retire the draft. Check its original identity after capturing the request context.
            if (!_markerEditor.Editing || !ReferenceEquals(owner, _markerOwner) || save.FileId != owner.FileId || !MarkerOwnerCurrent(owner))
            {
                _markerEditor.AbandonSave();
                ShowMarkerEditor();
                return;
            }
            var api = new MediaMarkerApi(client);
            try { await api.SetFileMarkersAsync(context, save.FileId, save.Body()); }
            catch (Exception ex)
            {
                LogToFile("state_trace.txt", $"Marker save failed: {ex.GetType().Name} status={(ex as ApiException)?.StatusCode}");
                if (MarkerOwnerCurrent(owner, allowReload: true))
                {
                    var message = ex is OperationCanceledException ? "" : ex.DisplayMessage();
                    _markerEditor.FailSave(save, message.Length > 0 ? message : AppStrings.Get("web.markers.saveFailed", fallback: "Failed to save markers"));
                }
                else _markerEditor.AbandonSave();
                ShowMarkerEditor();
                return;
            }

            var hadKeyboard = _markerPanel?.IsForeground == true;
            if (MarkerOwnerCurrent(owner, allowReload: true)) _markerEditor.CompleteSave(save);
            else _markerEditor.AbandonSave();
            // The accepted write retires snapshots of the edited content even after playback has moved on.
            if (client.IsCurrentContext(context))
            {
                try { WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.ItemMetadataRefreshed, owner.Content, context: context)); }
                catch (Exception ex) { LogToFile("state_trace.txt", $"Marker metadata notification failed: {ex.GetType().Name}"); }
            }
            var update = ApplySavedMarkersAsync(owner, save, receipt, api, context);
            ShowMarkerEditor();
            if (hadKeyboard && !_markerEditor.Editing) _markerPanel?.ReturnToVideo();
            try { await update; }
            catch (Exception ex) { LogToFile("state_trace.txt", $"Marker refresh skipped: {ex.GetType().Name}"); }
        }
        finally
        {
            lock (_markerDetailsGate) if (ReferenceEquals(_markerReceipt, receipt)) _markerReceipt = null;
        }
    }

    private async Task ApplySavedMarkersAsync(MarkerEditOwner owner, MarkerSave save, MarkerReceipt receipt, MediaMarkerApi api, ApiRequestContext context)
    {
        bool notify, refresh;
        int revision;
        lock (_markerDetailsGate)
        {
            // A switch to another version does not retire the saved file from this content's inventory.
            if (!ReferenceEquals(receipt, _markerReceipt) || !MarkerContentCurrent(owner) ||
                MarkerVersions().FirstOrDefault(v => v.FileId == owner.FileId) is not { } version) return;
            revision = receipt.Revision;
            refresh = save.Ranges.Any(pair => receipt.Announced.Contains(pair.Key) && MarkerSpanFor(version, pair.Key) != pair.Value);
            var local = save.Ranges.Where(pair => !receipt.Announced.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
            notify = local.Count > 0 && ApplyMarkerUpdateLocked(owner.FileId, PlaybackMarkerUpdate.Saved(version, local));
        }
        if (notify) InvokeSubscribersSafely(MarkersChanged, nameof(MarkersChanged));
        if (!refresh) return;

        // A different announcement could precede or follow our write. Never replay the PUT over it.
        var current = await api.GetFileMarkersAsync(context, owner.FileId);
        lock (_markerDetailsGate)
        {
            if (!ReferenceEquals(receipt, _markerReceipt) || receipt.Revision != revision || !MarkerContentCurrent(owner) ||
                MarkerEditPlan.DisplayedFileId(current, owner.FileId) == null || !ApplyMarkerUpdateLocked(owner.FileId, current)) return;
        }
        InvokeSubscribersSafely(MarkersChanged, nameof(MarkersChanged));
    }

    // -- The panel's window: it follows the video and leaves before the video's own window is destroyed --

    private void FollowMarkerVideo()
    {
        var video = _videoWindow;
        if (ReferenceEquals(video, _markerVideo) || (!_markerEditor.Editing && _markerVideo == null)) return;
        RetireMarkerEditor();
        _markerVideo = video;
        if (video != null) video.SurfaceChanged += OnMarkerVideoChanged;
    }

    private void OnMarkerVideoChanged()
    {
        if (_markerVideo is not { } video) return;
        if (video.Hwnd == IntPtr.Zero) { RetireMarkerEditor(); return; }
        if (_markerPanel is { Shown: true } panel) panel.Place();
        // Whether the video still shows is known once this message is done.
        if (_markersEdited) QueueMarkerEditor();
    }

    private void RetireMarkerEditor()
    {
        void Retire()
        {
            if (_markerVideo != null) _markerVideo.SurfaceChanged -= OnMarkerVideoChanged;
            _markerVideo = null;
            _markerPanel?.Dispose();
            _markerPanel = null;
        }
        var dispatcher = App.MainWindowInstance?.DispatcherQueue ?? _nativeMenuDispatcher;
        if (dispatcher == null || dispatcher.HasThreadAccess) Retire(); else dispatcher.TryEnqueue(Retire);
    }
}
