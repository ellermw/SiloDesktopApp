using System.Net.WebSockets;
using System.Text.Json;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.ViewModels;

public partial class WatchTogetherRoomViewModel
{
    private sealed class PartyRequest(string action, Func<bool?>? selection = null)
    {
        public string Action { get; } = action;
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _accepted;

        public void Observe(bool? accepted = null)
        {
            if (accepted.HasValue) _accepted = accepted.Value;
            var matches = selection == null ? true : selection();
            if (accepted == false || matches == false) Completion.TrySetResult(false);
            else if (_accepted && matches == true) Completion.TrySetResult(true);
        }
    }

    private readonly Dictionary<string, PartyRequest> _partyRequests = [];
    private readonly Queue<WatchTogetherActivity> _activity = [];

    public IReadOnlyCollection<WatchTogetherActivity> PartyActivity => _activity;
    public event Action<WatchTogetherActivity>? PartyActivityReceived;

    public void ApplyRoomSnapshot(WatchTogetherRoomSnapshot snapshot)
    {
        if (_disposed || ClosedReason != null || RoomId != snapshot.RoomId) return;
        // Before the new socket negotiates upgrades, REST and the first frame
        // can project any preparing selection as a provisional lobby.
        if (Capabilities.PartyUpgrades && snapshot.PreparationPending) return;
        if (Room is { } current && snapshot.Generation < current.Generation) return;
        Room = snapshot;
        foreach (var request in _partyRequests.Values) request.Observe();
    }

    public async Task RefreshPartySelectionAsync()
    {
        if (RoomId is not { } roomId || RoomToken is not { } proof) return;
        var version = _socketSnapshotVersion;
        var identity = _apiClient.CaptureIdentityContext();
        try
        {
            var response = await _playbackApi.GetWatchTogetherRoomAsync(roomId, proof);
            if (_apiClient.IsCurrentIdentityContext(identity) && RoomToken == proof && _socketSnapshotVersion == version)
                ApplyRoomSnapshot(response.Room);
        }
        catch { /* The room socket still owns the current selection. */ }
    }

    public Task<bool> SetPartyOptionsAsync(bool? autoAdvance = null, bool? shareControls = null)
    {
        if (!Capabilities.PartyUpgrades || !IsHost || ConnectionState != "connected") return Task.FromResult(false);
        var body = new Dictionary<string, object?> { ["type"] = "party_options" };
        if (autoAdvance.HasValue) body["auto_advance"] = autoAdvance.Value;
        if (shareControls.HasValue)
        {
            body["guest_control_policy"] = shareControls.Value ? "guest_play_pause" : "host_only";
            body["guests_can_seek"] = shareControls.Value;
        }
        return SendWsMessageAsync(body);
    }

    public Task<bool> StartFromBookmarkAsync()
    {
        if (!IsHost || Room is not { Phase: "lobby", SelectionMode: "host_pick", ResumePositionSeconds: > 0 })
            return Task.FromResult(false);
        return SendPartyRequestAsync("party_start", new() { ["resume"] = true });
    }

    public Task<bool> AdvancePartyAsync(string transitionId, string action)
    {
        if (Room is not { SelfCanManageRoom: true, Phase: "playing" } room || action is not ("play_now" or "cancel" or "change"))
            return Task.FromResult(false);
        if (room.UpNext is { } pending ? pending.TransitionId != transitionId : action == "play_now")
            return Task.FromResult(false);
        var generation = _initializationGeneration;
        // A change is a cancel on the wire. Neither the result nor the lobby
        // snapshot alone authorizes opening the picker; either may arrive first.
        bool? LobbyMatches()
        {
            if (generation != _initializationGeneration || ClosedReason != null || Room is not { } current ||
                current.RoomId != room.RoomId || current.SelectedContentId != room.SelectedContentId) return false;
            if (current.Phase == "playing" && current.SelectionRevision == room.SelectionRevision &&
                (current.UpNext == null || current.UpNext.TransitionId == transitionId)) return null;
            return current.Phase == "lobby" && current.SelectionRevision == room.SelectionRevision + 1;
        }
        return SendPartyRequestAsync("advance_action", new() { ["transition_id"] = transitionId, ["action"] = action == "change" ? "cancel" : action },
            action == "change" ? LobbyMatches : null);
    }

    public Task<bool> SetPickerHiddenAsync(bool shared, string contentId, bool hidden)
        => SendPartyRequestAsync(shared ? "hide_together" : "hide_personal", new()
        {
            ["content_id"] = contentId,
            ["hidden"] = hidden,
        });

    public void ReportPartyStarted(string sessionId)
    {
        if (!Capabilities.PartyUpgrades || AttachedSessionId != sessionId) return;
        _ = SendWsMessageAsync(new Dictionary<string, object?> { ["type"] = "party_started", ["session_id"] = sessionId });
    }

    private async Task<bool> SendPartyRequestAsync(string action, Dictionary<string, object?> body, Func<bool?>? selection = null)
    {
        if (_disposed || ClosedReason != null || !Capabilities.PartyUpgrades || ConnectionState != "connected" ||
            _ws is not { State: WebSocketState.Open } socket) return false;
        var requestId = Guid.NewGuid().ToString("N");
        var request = new PartyRequest(action, selection);
        _partyRequests.Add(requestId, request);
        body["type"] = action;
        body["request_id"] = requestId;
        try
        {
            if (!await SendWsMessageAsync(body, socket)) return false;
            return await request.Completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException) { return false; }
        finally { _partyRequests.Remove(requestId); }
    }

    private void CompletePartyRequest(JsonElement frame)
    {
        if (!frame.TryGetProperty("request_id", out var id) || id.GetString() is not { } requestId ||
            !_partyRequests.TryGetValue(requestId, out var request) ||
            !frame.TryGetProperty("action", out var action) || action.GetString() != request.Action ||
            !frame.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return;
        request.Observe(ok.GetBoolean());
    }

    private void RetirePartyRequests()
    {
        foreach (var request in _partyRequests.Values) request.Completion.TrySetResult(false);
    }

    private void ReceivePartyActivity(JsonElement frame)
    {
        if (!Capabilities.PartyUpgrades || Room == null) return;
        var activity = frame.Deserialize<WatchTogetherActivity>(SnakeJsonOptions);
        if (activity == null || string.IsNullOrEmpty(activity.EventId) || string.IsNullOrEmpty(activity.ActorName) ||
            activity.Action is not ("joined" or "left" or "play" or "pause" or "seek" or "skip_intro" or "skip_recap") ||
            _activity.Any(previous => previous.EventId == activity.EventId)) return;
        _activity.Enqueue(activity);
        while (_activity.Count > 24) _activity.Dequeue();
        PartyActivityReceived?.Invoke(activity);
        OnPropertyChanged(nameof(PartyActivity));
    }
}
