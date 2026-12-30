using System.Collections.ObjectModel;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Helpers;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.ViewModels;

// Two ViewModels backing the current Silo Watch Party page pair.

/// <summary>
/// Backs <c>WatchTogetherJoinPage</c> — create a new room or join an existing one
/// by room code / invite token. On success, the page navigates to the room page
/// passing the (room_id, room_access_token) tuple.
/// </summary>
public partial class WatchTogetherJoinViewModel : ObservableObject
{
    private readonly PlaybackApi _playbackApi;

    public WatchTogetherJoinViewModel(PlaybackApi playbackApi)
    {
        _playbackApi = playbackApi;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanJoin))]
    private string _roomCode = "";
    [ObservableProperty] private string _selectionMode = "host_pick"; // host_pick | vote
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanJoin))]
    private bool _isBusy;
    [ObservableProperty] private string? _errorMessage;

    public bool CanJoin => !IsBusy && !string.IsNullOrWhiteSpace(RoomCode);

    /// <summary>Set by the page after a successful create/join so it can navigate.</summary>
    [ObservableProperty] private WatchTogetherRoomResponse? _lastResponse;

    [RelayCommand]
    private async Task CreateRoomAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            LastResponse = await _playbackApi.CreateWatchTogetherRoomAsync(SelectionMode);
        }
        catch (ApiException ex)
        {
            SetLocalizedError(() => ApiProblemText.Display(ex));
        }
        catch (Exception)
        {
            SetLocalizedError(() => WatchPartyText.Get("web.watchTogether.hub.createFailed", "Failed to create room."));
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task JoinByCodeAsync()
    {
        if (IsBusy) return;
        var code = RoomCode?.Trim().Replace(" ", "").Replace("-", "").ToUpperInvariant();
        if (string.IsNullOrEmpty(code))
        {
            // No upstream key for an empty code; English fallback.
            SetLocalizedError(() => "Enter a room code.");
            return;
        }
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            LastResponse = await _playbackApi.JoinWatchTogetherRoomAsync(code, null);
        }
        catch (Exception ex)
        {
            SetJoinFailure(ex);
        }
        finally { IsBusy = false; }
    }

    public async Task JoinByInviteTokenAsync(string inviteToken)
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            LastResponse = await _playbackApi.JoinWatchTogetherRoomAsync(null, inviteToken);
        }
        catch (Exception ex)
        {
            SetJoinFailure(ex);
        }
        finally { IsBusy = false; }
    }
}

/// <summary>
/// Backs <c>WatchTogetherRoomPage</c>. Owns the room REST refresh cycle, suggestion
/// list, and a dedicated WebSocket client connected to
/// <c>/api/v2/watch-together/rooms/{roomId}/ws</c> that streams room state updates.
/// </summary>
///
/// <remarks>
/// The room page registers this VM with <c>WatchTogetherCoordinator</c>, which starts
/// native playback and applies synchronized transport commands through PlayerService.
/// </remarks>
public partial class WatchTogetherRoomViewModel : ObservableObject, IDisposable
{
    private readonly PlaybackApi _playbackApi;
    private readonly SiloApiClient _apiClient;
    private readonly DispatcherQueue? _dispatcher;

    // One owner for the lifetime of a worker, including every socket it reconnects.
    private sealed record RoomOwner(ApiIdentityContext Identity, string Id, string Proof, CancellationToken Cancellation);
    private volatile RoomOwner? _roomOwner;
    private volatile ClientWebSocket? _ws;
    private CancellationTokenSource? _wsCts;
    private Task? _wsRunTask;
    private readonly SemaphoreSlim _wsLifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _wsSendGate = new(1, 1);
    private bool _disposed;
    private long _initializationGeneration;
    private long _adoptableInitializationGeneration;
    private ApiRequestContext? _initializationAuthority;
    private bool OwnsRoom(RoomOwner owner) => !_disposed && !owner.Cancellation.IsCancellationRequested
        && ReferenceEquals(_roomOwner, owner) && RoomId == owner.Id && RoomToken == owner.Proof;
    private bool IsCurrentOwner(RoomOwner owner) => OwnsRoom(owner) && _apiClient.IsCurrentIdentityContext(owner.Identity);
    internal bool CanAdoptRoom => !_disposed && ClosedReason == null
        && _adoptableInitializationGeneration == _initializationGeneration
        && (_roomOwner is { } owner ? IsCurrentOwner(owner)
            : _initializationAuthority is not { } authority || _apiClient.IsCurrentContext(authority));
    private Microsoft.UI.Xaml.DispatcherTimer? _pingTimer;

    public WatchTogetherRoomViewModel(PlaybackApi playbackApi, SiloApiClient apiClient)
    {
        _playbackApi = playbackApi;
        _apiClient = apiClient;
        _dispatcher = App.MainWindowInstance?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
    }

    [ObservableProperty] private string? _roomId;
    [ObservableProperty] private string? _roomToken;
    [ObservableProperty] private WatchTogetherRoomSnapshot? _room;
    [ObservableProperty] private string _connectionState = "disconnected"; // disconnected | connecting | connected
    [ObservableProperty] private string? _closedReason;
    [ObservableProperty] private string? _noticeMessage;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private bool _isBusy;

    public ObservableCollection<WatchTogetherSuggestion> Suggestions { get; } = [];

    /// <summary>
    /// Fired when a <c>transport_command</c> frame arrives from the server. The
    /// callback is dispatched to the UI thread with the other room-state changes.
    /// Payload carries action (play/pause/seek),
    /// target position, and the session it applies to.
    /// </summary>
    public event Action<WatchTogetherTransportCommand>? TransportCommandReceived;

    /// <summary>Session ID attached to this room (if any). Set by <see cref="AttachSession"/>.</summary>
    public string? AttachedSessionId { get; private set; }

    /// <summary>
    /// Goes true when the room transitions to phase=playing on a NEW selection_revision,
    /// signalling the coordinator that synchronized native playback should start.
    /// Consumers should read and clear via <see cref="AcknowledgePlaybackStart"/>.
    /// </summary>
    public bool ShouldAutoStartPlayback { get; private set; }
    public int LastAutoStartRevision { get; private set; } = -1;

    public bool IsHost => Room?.SelfCanManageRoom == true;
    public bool IsVoteMode => Room?.SelectionMode == "vote";
    public bool IsPlaying => Room?.Phase == "playing";
    public bool HasRoom => Room != null;
    public string DisplayCode => Room?.Code ?? RoomId ?? "";
    public int MemberCount => Room?.MemberCount ?? 0;

    public void AcknowledgePlaybackStart()
    {
        ShouldAutoStartPlayback = false;
    }

    partial void OnRoomChanged(WatchTogetherRoomSnapshot? value)
    {
        OnPropertyChanged(nameof(IsHost));
        OnPropertyChanged(nameof(IsVoteMode));
        OnPropertyChanged(nameof(IsPlaying));
        OnPropertyChanged(nameof(HasRoom));
        OnPropertyChanged(nameof(DisplayCode));
        OnPropertyChanged(nameof(MemberCount));
        UpdateSuggestionPermissions(Suggestions);

        if (value != null && value.Phase == "playing"
            && !string.IsNullOrEmpty(value.SelectedContentId)
            && value.SelectionRevision != LastAutoStartRevision)
        {
            LastAutoStartRevision = value.SelectionRevision;
            ShouldAutoStartPlayback = true;
        }
    }

    /// <summary>Initialize for a specific room and kick off the initial REST fetch + WS connect.</summary>
    public Task InitializeAsync(string roomId, string roomToken)
        => InitializeCoreAsync(roomId, roomToken, static () => true);

    internal Task InitializeCurrentJoinAsync(string roomId, string roomToken, Func<bool> ownsJoin)
        => InitializeCoreAsync(roomId, roomToken, ownsJoin);

    private async Task InitializeCoreAsync(string roomId, string roomToken, Func<bool> ownsJoin)
    {
        if (_disposed || !ownsJoin()) return;
        var generation = ++_initializationGeneration;
        var authority = _apiClient.CaptureContext();
        _roomOwner = null;
        _initializationAuthority = authority;
        _adoptableInitializationGeneration = generation;
        bool IsCurrent() => !_disposed && generation == _initializationGeneration && ownsJoin()
            && _apiClient.IsCurrentContext(authority) && RoomId == roomId && RoomToken == roomToken;
        if (RoomId != roomId)
        {
            RoomClock.Reset();
            Room = null;
            _activity.Clear();
            LastAutoStartRevision = -1;
            ShouldAutoStartPlayback = false;
        }
        RoomId = roomId;
        RoomToken = roomToken;
        ErrorMessage = null;
        ClosedReason = null;

        try
        {
            var detail = await _playbackApi.GetWatchTogetherRoomAsync(roomId, roomToken);
            if (!IsCurrent()) return;
            ApplyRoomSnapshot(detail.Room);
        }
        catch (ApiException ex) when (ex.StatusCode == 404 || ex.StatusCode == 410)
        {
            if (!IsCurrent()) return;
            ClosedReason = ex.StatusCode == 410 ? "room_closed" : "not_found";
        }
        catch (Exception ex)
        {
            if (!IsCurrent()) return;
            SetLocalizedError(() => ex is ApiException api ? ApiProblemText.Display(api) : WatchPartyText.Get("web.watchTogether.room.unavailable", "Room is unavailable."));
        }

        if (!IsCurrent()) return;
        try
        {
            var list = await _playbackApi.ListWatchTogetherSuggestionsAsync(roomId, roomToken);
            if (!IsCurrent()) return;
            Suggestions.Clear();
            UpdateSuggestionPermissions(list.Suggestions);
            foreach (var s in list.Suggestions) Suggestions.Add(s);
        }
        catch
        {
            // Non-fatal — suggestions may be empty or vote-mode-off.
        }

        if (IsCurrent()) await RestartWebSocketAsync(IsCurrent);
    }

    [RelayCommand]
    private Task TogglePolicyAsync() => RunPlaybackPanelMutationAsync("toggle-policy");

    [RelayCommand]
    private Task CloseRoomAsync() => RunPlaybackPanelMutationAsync("end", allowPendingInitialization: true);

    public async Task VoteAsync(string suggestionId)
    {
        if (string.IsNullOrEmpty(RoomId) || string.IsNullOrEmpty(RoomToken)) return;
        try
        {
            var resp = await _playbackApi.VoteWatchTogetherSuggestionAsync(RoomId, RoomToken, suggestionId);
            ReplaceSuggestions(resp.Suggestions);
        }
        catch (Exception ex) { SetLocalizedError(WatchPartyText.ActionFailure("web.watchTogether.room.voteFailed", "Vote failed", ex)); }
    }

    public async Task UnvoteAsync(string suggestionId)
    {
        if (string.IsNullOrEmpty(RoomId) || string.IsNullOrEmpty(RoomToken)) return;
        try
        {
            var resp = await _playbackApi.UnvoteWatchTogetherSuggestionAsync(RoomId, RoomToken, suggestionId);
            ReplaceSuggestions(resp.Suggestions);
        }
        catch (Exception ex) { SetLocalizedError(WatchPartyText.ActionFailure("web.watchTogether.room.voteFailed", "Vote failed", ex)); }
    }

    public async Task DeleteSuggestionAsync(string suggestionId)
    {
        if (string.IsNullOrEmpty(RoomId) || string.IsNullOrEmpty(RoomToken)) return;
        try
        {
            var response = await _playbackApi.DeleteWatchTogetherSuggestionAsync(RoomId, RoomToken, suggestionId);
            ReplaceSuggestions(response.Suggestions);
        }
        catch (Exception ex) { SetLocalizedError(WatchPartyText.ActionFailure("web.watchTogether.room.removeFailed", "Could not remove that", ex)); }
    }

    public async Task PromoteSuggestionAsync(string suggestionId)
    {
        if (string.IsNullOrEmpty(RoomId) || string.IsNullOrEmpty(RoomToken)) return;
        try
        {
            var resp = await _playbackApi.PromoteWatchTogetherSuggestionAsync(RoomId, RoomToken, suggestionId);
            ApplyRoomSnapshot(resp.Room);
        }
        catch (Exception ex) { SetLocalizedError(WatchPartyText.ActionFailure("web.watchTogether.actions.promoteFailed", "Could not start that suggestion", ex)); }
    }

    private void ReplaceSuggestions(List<WatchTogetherSuggestion> next)
    {
        UpdateSuggestionPermissions(next);
        Suggestions.Clear();
        foreach (var s in next) Suggestions.Add(s);
    }

    private void UpdateSuggestionPermissions(IEnumerable<WatchTogetherSuggestion> suggestions)
    {
        var profileId = _apiClient.ProfileId;
        foreach (var suggestion in suggestions)
        {
            suggestion.CanPromote = IsHost;
            suggestion.CanVote = IsVoteMode;
            suggestion.CanDelete = IsHost
                || (!string.IsNullOrWhiteSpace(profileId)
                    && string.Equals(suggestion.SuggesterProfileId, profileId, StringComparison.Ordinal));
        }
    }

    public WatchTogetherCapabilities Capabilities { get; private set; } = new();
    public async Task LoadCapabilitiesAsync()
    {
        try { Capabilities = await _playbackApi.GetWatchTogetherCapabilitiesAsync(); }
        catch { Capabilities = new(); }
    }
    public Task SetLobbyReadyAsync(bool ready)
    {
        if (!Capabilities.LobbyReady || Room?.Phase != "lobby" || string.IsNullOrWhiteSpace(Room.SelectedContentId) || ConnectionState != "connected")
        { SetLocalizedError(() => "Reconnect to the room before changing readiness."); return Task.CompletedTask; }
        return SendWsMessageAsync(new Dictionary<string, object?> { ["type"] = "lobby_ready", ["ready"] = ready });
    }
    public async Task StartStagedAsync()
    {
        if (IsBusy || !IsHost || Room?.Phase != "lobby" || string.IsNullOrWhiteSpace(Room.SelectedContentId) || !Capabilities.StagedSelection) return;
        IsBusy = true; ErrorMessage = null;
        try { ApplyRoomSnapshot((await _playbackApi.StartWatchTogetherRoomPlaybackAsync(RoomId!)).Room); }
        catch (Exception ex) { SetLocalizedError(WatchPartyText.ActionFailure("web.watchTogether.actions.startFailed", "Could not start playback", ex)); }
        finally { IsBusy = false; }
    }
    public async Task ChangeSelectionModeAsync(string mode)
    {
        if (IsBusy || !IsHost || Room?.Phase != "lobby" || !Capabilities.SelectionModeSwitch) return;
        IsBusy = true; ErrorMessage = null;
        try { ApplyRoomSnapshot((await _playbackApi.UpdateWatchTogetherSelectionModeAsync(RoomId!, mode)).Room); UpdateSuggestionPermissions(Suggestions); }
        catch (Exception ex) { SetLocalizedError(WatchPartyText.ActionFailure("web.watchTogether.actions.modeFailed", "Could not change how the room picks", ex)); }
        finally { IsBusy = false; }
    }

    // ===== Playback sync (outbound messages) =====

    /// <summary>
    /// Announce to the room that this session is attached. Required before the
    /// server will route inbound <c>transport_command</c> frames. Called once
    /// when playback starts and the user is inside a room. Safe to call before
    /// the WS connects — queued message is not retained, but an attach triggered
    /// by PlayerService happens well after room join, so the WS is normally open.
    /// </summary>
    public void AttachSession(string sessionId)
    {
        AttachedSessionId = sessionId;
        _ = SendWsMessageAsync(new Dictionary<string, object?>
        {
            ["type"] = "attach_session",
            ["session_id"] = sessionId,
        });
    }

    public void DetachSession()
    {
        AttachedSessionId = null;
        // No explicit detach message — the server reconciles when the session
        // ends server-side. (Matches upstream useWatchTogetherPlaybackSync.)
    }

    /// <summary>
    /// Broadcast a transport request (play/pause/seek) to the room. Server
    /// adjudicates (host-only policy blocks guests) and echoes back a
    /// <c>transport_command</c> that all peers will apply via
    /// <see cref="TransportCommandReceived"/>.
    /// </summary>
    public void RequestTransport(string action, double positionSeconds, bool isPaused, string? intent = null)
    {
        if (string.IsNullOrEmpty(AttachedSessionId)) return;
        if (ConnectionState != "connected") return;
        if (Room is not { Phase: "playing", UpNext: null, PreparationPending: false } ||
            (action == "seek" ? !Room.CanSeek : !Room.SelfCanControlTransport)) return;
        var message = new Dictionary<string, object?>
        {
            ["type"] = "transport_request",
            ["action"] = action,
            ["position_seconds"] = positionSeconds,
            ["is_paused"] = isPaused,
        };
        if (Capabilities.PartyUpgrades && intent is ("skip_intro" or "skip_recap")) message["intent"] = intent;
        _ = SendWsMessageAsync(message);
    }

    /// <summary>Periodic state report. Sent 1.5s-ish by the coordinator so the
    /// server can track each client's playhead for drift detection and lagging-
    /// guest policy. Matches upstream <c>useWatchTogetherPlaybackSync</c>
    /// <c>state_report</c>.</summary>
    public void ReportState(double positionSeconds, bool isPaused, string? commandId = null)
    {
        if (string.IsNullOrEmpty(AttachedSessionId)) return;
        if (ConnectionState != "connected") return;
        _ = SendWsMessageAsync(new Dictionary<string, object?>
        {
            ["type"] = "state_report",
            ["command_id"] = commandId,
            ["session_id"] = AttachedSessionId,
            ["position_seconds"] = positionSeconds,
            ["is_paused"] = isPaused,
        });
    }

    /// <summary>Signal that the local client has loaded the content and is ready
    /// to play. Sent once when room phase is "waiting" and playback buffered up.</summary>
    public void ReportReady(double positionSeconds, bool isPaused, string? commandId = null)
    {
        if (string.IsNullOrEmpty(AttachedSessionId)) return;
        if (ConnectionState != "connected") return;
        _ = SendWsMessageAsync(new Dictionary<string, object?>
        {
            ["type"] = "ready",
            ["command_id"] = commandId,
            ["session_id"] = AttachedSessionId,
            ["position_seconds"] = Math.Max(0, positionSeconds),
            ["is_paused"] = isPaused,
        });
    }

    /// <summary>Signal that local playback stalled for buffering. Server may
    /// pause other clients until this one catches up (depends on room policy).</summary>
    public void ReportBuffering(double positionSeconds, bool isPaused)
    {
        if (string.IsNullOrEmpty(AttachedSessionId)) return;
        if (ConnectionState != "connected") return;
        _ = SendWsMessageAsync(new Dictionary<string, object?>
        {
            ["type"] = "buffering",
            ["session_id"] = AttachedSessionId,
            ["position_seconds"] = Math.Max(0, positionSeconds),
            ["is_paused"] = isPaused,
        });
    }

    /// <summary>
    /// Minimum-RTT room clock, retained across socket reconnects for this room.
    /// </summary>
    public WatchPartyRoomClock RoomClock { get; } = new();
    public double ServerTimeOffsetMs => RoomClock.OffsetMilliseconds;

    private void StartClockPings(ClientWebSocket ws)
    {
        _pingTimer?.Stop();
        RoomClock.BeginConnection();
        _pingTimer = new() { Interval = TimeSpan.FromMilliseconds(RoomClock.PingDelayMilliseconds) };
        void Ping()
        {
            if (_disposed || !ReferenceEquals(ws, _ws) || ws.State != WebSocketState.Open) return;
            _ = SendWsMessageAsync(new Dictionary<string, object?>
            {
                ["type"] = "ping", ["client_sent_at"] = DateTimeOffset.UtcNow.ToString("O"),
            }, ws);
        }
        _pingTimer.Tick += (_, _) => Ping();
        Ping();
        _pingTimer.Start();
    }

    private void RecordClockPong(JsonElement frame, DateTimeOffset receivedAt)
    {
        static bool Timestamp(JsonElement root, string name, out DateTimeOffset value)
        {
            value = default;
            return root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(field.GetString(), out value);
        }
        if (!Timestamp(frame, "client_sent_at", out var sent) ||
            !Timestamp(frame, "server_received_at", out var received) ||
            !Timestamp(frame, "server_sent_at", out var replied)) return;
        var delay = RoomClock.PingDelayMilliseconds;
        if (!RoomClock.RecordSample(sent.ToUnixTimeMilliseconds(), received.ToUnixTimeMilliseconds(),
                replied.ToUnixTimeMilliseconds(), receivedAt.ToUnixTimeMilliseconds())) return;
        if (_pingTimer != null && delay != RoomClock.PingDelayMilliseconds)
        {
            _pingTimer.Stop();
            _pingTimer.Interval = TimeSpan.FromMilliseconds(RoomClock.PingDelayMilliseconds);
            _pingTimer.Start();
        }
    }

    private async Task<bool> SendWsMessageAsync(IDictionary<string, object?> body, ClientWebSocket? expectedSocket = null)
    {
        var ws = expectedSocket ?? _ws;
        var owner = _roomOwner;
        if (owner == null || ws == null || ws.State != WebSocketState.Open) return false;
        var ct = owner.Cancellation;
        var entered = false;
        try
        {
            await _wsSendGate.WaitAsync(ct);
            entered = true;
            if (!ReferenceEquals(ws, _ws) || ws.State != WebSocketState.Open) return false;
            if (!IsCurrentOwner(owner))
            {
                ws.Abort(); // Wake the receive loop even if the server sends no more frames.
                return false;
            }
            if (body.TryGetValue("session_id", out var session) && session is string sessionId &&
                sessionId != AttachedSessionId) return false;
            var json = JsonSerializer.Serialize(body);
            var bytes = Encoding.UTF8.GetBytes(json);
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            return true;
        }
        catch { return false; }
        finally { if (entered) _wsSendGate.Release(); }
    }

    // ===== WebSocket =====

    private async Task RestartWebSocketAsync(Func<bool> isCurrent)
    {
        await _wsLifecycleGate.WaitAsync();
        try
        {
            await StopWebSocketCoreAsync();
            // Validate the initialization generation *after* capturing the identity.
            var identity = _apiClient.CaptureIdentityContext();
            var roomId = RoomId;
            var proof = RoomToken;
            if (!isCurrent() || string.IsNullOrEmpty(identity.BaseUrl) || string.IsNullOrEmpty(roomId) || string.IsNullOrEmpty(proof)) return;

            var cts = new CancellationTokenSource();
            _wsCts = cts;
            var owner = new RoomOwner(identity, roomId, proof, cts.Token);
            _roomOwner = owner;
            _wsRunTask = Task.Run(() => WebSocketRunLoopAsync(owner));
        }
        finally
        {
            _wsLifecycleGate.Release();
        }
    }

    private async Task StopWebSocketAsync()
    {
        await _wsLifecycleGate.WaitAsync();
        try
        {
            await StopWebSocketCoreAsync();
        }
        finally
        {
            _wsLifecycleGate.Release();
        }
    }

    private async Task StopWebSocketCoreAsync()
    {
        var cts = _wsCts;
        var runTask = _wsRunTask;
        var ws = _ws;
        _wsCts = null;
        _wsRunTask = null;
        _ws = null;

        await RunOnUiThreadAsync(() => { _pingTimer?.Stop(); _pingTimer = null; });

        try { cts?.Cancel(); } catch { }
        try { ws?.Abort(); } catch { }

        if (runTask != null)
        {
            try { await runTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch { }
        }

        ws?.Dispose();
        cts?.Dispose();
        SetConnectionState("disconnected");
    }

    private async Task WebSocketRunLoopAsync(RoomOwner owner)
    {
        var ct = owner.Cancellation;
        int? refusal = null;
        var backoffMs = 500;
        // Permission changes and token renewal leave the account and profile intact.
        while (IsCurrentOwner(owner))
        {
            long? connectedAt = null;
            int? closeCode = null;
            try
            {
                closeCode = await ConnectAndRunOnceAsync(owner, () => connectedAt = System.Diagnostics.Stopwatch.GetTimestamp());
            }
            catch (OperationCanceledException) when (!IsCurrentOwner(owner)) { break; }
            catch (ApiException ex) when (WatchPartyReconnect.Ends(ex.StatusCode,
                _apiClient.GetAccessTokenForIdentity(owner.Identity) != null, ex.RefreshReplayRejected))
            {
                refusal = ex.StatusCode;
                break;
            }
            catch { /* swallow; reconnect with backoff */ }
            if (!IsCurrentOwner(owner)) break;
            // 4002 credential_invalid: the sign-in, account or profile behind this room connection is
            // gone, so it must not mint another ticket with it (official socket_close.go).
            if (SiloPlayer.Core.Services.RealtimeCloseCodes.EndsCredential(closeCode)) break;
            backoffMs = SiloPlayer.Core.Services.ReconnectBackoff.AfterConnection(backoffMs, 500,
                connectedAt is { } openedAt ? System.Diagnostics.Stopwatch.GetElapsedTime(openedAt) : TimeSpan.Zero);
            // 4004 authority_unavailable: the server could not recheck the credential; back off.
            backoffMs = Math.Max(backoffMs,
                (int)SiloPlayer.Core.Services.RealtimeCloseCodes.MinimumReconnectDelay(closeCode).TotalMilliseconds);

            if (!string.IsNullOrEmpty(ClosedReason)) break;
            try { await Task.Delay(backoffMs, ct); } catch { return; }
            backoffMs = Math.Min(backoffMs * 2, 5_000);
        }
        await RunOnUiThreadAsync(() =>
        {
            if (!OwnsRoom(owner)) return;
            SetConnectionState("disconnected");
            if (refusal is 404 or 410 && IsCurrentOwner(owner))
            {
                Room = null;
                ClosedReason = refusal == 410 ? "room_closed" : "not_found";
            }
        });
    }

    /// <summary>Runs one room connection; returns the server's close code when it closed the socket.</summary>
    private async Task<int?> ConnectAndRunOnceAsync(RoomOwner owner, Action? onConnected = null)
    {
        var ct = owner.Cancellation;
        var wsUrl = owner.Identity.BaseUrl
            .Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase)
            .Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase)
            .TrimEnd('/');
        wsUrl += $"/api/v2/watch-together/rooms/{Uri.EscapeDataString(owner.Id)}/ws";
        var ticket = await _playbackApi.CreateRoomControlTicketAsync(owner.Identity, owner.Id, owner.Proof, ct);
        await RunOnUiThreadAsync(() => { if (IsCurrentOwner(owner)) ConnectionState = "connecting"; });
        if (!IsCurrentOwner(owner)) return null;
        var ws = new ClientWebSocket();
        InstalledClientVersion.ApplyTo(ws.Options);
        ws.Options.AddSubProtocol(ticket.Protocol);
        ws.Options.AddSubProtocol("silo.ticket." + ticket.Ticket);
        _ws = ws;
        try
        {
            await ws.ConnectAsync(new Uri(wsUrl), ct);
            if (!IsCurrentOwner(owner) || !ReferenceEquals(_ws, ws)) return null;
            if (ws.SubProtocol != ticket.Protocol) throw new InvalidOperationException("Room socket protocol was not negotiated.");
            onConnected?.Invoke();
            if (Capabilities.PartyUpgrades && !await SendWsMessageAsync(new Dictionary<string, object?>
                { ["type"] = "party_features", ["preparation"] = true }, ws)) return null;
            await RunOnUiThreadAsync(() =>
            {
                if (!IsCurrentOwner(owner) || !ReferenceEquals(_ws, ws)) return;
                ConnectionState = "connected";
                StartClockPings(ws);
            });

            var buffer = new byte[16 * 1024];
            using var message = new MemoryStream();

            while (IsCurrentOwner(owner) && ws.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result;
                try
                {
                    result = await ws.ReceiveAsync(buffer, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch { return null; }

                if (result.MessageType == WebSocketMessageType.Close) return (int?)result.CloseStatus;

                if (message.Length + result.Count > 16 * 1024 * 1024) return null;
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                var receivedAt = DateTimeOffset.UtcNow;

                var json = Encoding.UTF8.GetString(message.GetBuffer(), 0, checked((int)message.Length));
                message.SetLength(0);

                await RunOnUiThreadAsync(() =>
                {
                    if (ReferenceEquals(_ws, ws) && IsCurrentOwner(owner))
                        HandleFrameAt(json, receivedAt);
                });
            }
            return null;
        }
        finally
        {
            if (ReferenceEquals(_ws, ws))
            {
                await RunOnUiThreadAsync(() =>
                {
                    _pingTimer?.Stop();
                    _pingTimer = null;
                    if (IsCurrentOwner(owner) && ClosedReason == null) SetConnectionState("reconnecting");
                });
                _ws = null;
            }
            try { ws.Abort(); } catch { }
            ws.Dispose();
        }
    }

    private void SetConnectionState(string value)
    {
        void Apply()
        {
            if (value != "connected") RetirePartyRequests();
            ConnectionState = value;
        }
        if (_dispatcher == null || _dispatcher.HasThreadAccess)
        {
            Apply();
            return;
        }

        _dispatcher.TryEnqueue(Apply);
    }

    private Task RunOnUiThreadAsync(Action action)
    {
        if (_dispatcher == null || _dispatcher.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher.TryEnqueue(() =>
            {
                try
                {
                    action();
                    completion.TrySetResult();
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            }))
        {
            completion.TrySetResult();
        }

        return completion.Task;
    }

    private void HandleFrameAt(string json, DateTimeOffset receivedAt)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl)) return;
            var type = typeEl.GetString();
            switch (type)
            {
                case "snapshot":
                    if (root.TryGetProperty("room", out var roomEl))
                    {
                        var snap = JsonSerializer.Deserialize<WatchTogetherRoomSnapshot>(
                            roomEl.GetRawText(), SnakeJsonOptions);
                        if (snap != null) { ApplyRoomSnapshot(snap); _socketSnapshotVersion++; }
                    }
                    break;
                case "suggestions_update":
                    if (root.TryGetProperty("suggestions", out var sugEl))
                    {
                        var next = JsonSerializer.Deserialize<List<WatchTogetherSuggestion>>(
                            sugEl.GetRawText(), SnakeJsonOptions);
                        if (next != null)
                        {
                            // Preserve voted_by_me locally — the server broadcast strips it.
                            var myVotes = new HashSet<string>(
                                Suggestions.Where(s => s.VotedByMe).Select(s => s.Id));
                            foreach (var s in next)
                                s.VotedByMe = myVotes.Contains(s.Id);
                            ReplaceSuggestions(next);
                        }
                    }
                    break;
                case "room_closed":
                    Room = null;
                    ClosedReason = root.TryGetProperty("reason", out var reasonEl)
                        ? (reasonEl.GetString() ?? "room_closed")
                        : "room_closed";
                    break;
                case "transport_command":
                    try
                    {
                        var cmd = JsonSerializer.Deserialize<WatchTogetherTransportCommand>(
                            (root.TryGetProperty("command", out var command) ? command : root).GetRawText(), SnakeJsonOptions);
                        if (cmd != null && !string.IsNullOrEmpty(cmd.Action))
                        {
                            TransportCommandReceived?.Invoke(cmd);
                        }
                    }
                    catch { /* malformed — ignore */ }
                    break;
                case "error":
                    // A server-worded message is shown as sent; otherwise the keyed generic failure.
                    if (root.TryGetProperty("message", out var error) && error.GetString() is { } serverMessage) ErrorMessage = serverMessage;
                    else SetLocalizedError(() => WatchPartyText.Get("web.watchTogether.actions.genericFailed", "Something went wrong"));
                    break;
                case "pong":
                    RecordClockPong(root, receivedAt);
                    break;
                case "party_result":
                    CompletePartyRequest(root);
                    break;
                case "room_activity":
                    ReceivePartyActivity(root);
                    break;
            }
        }
        catch { /* ignore malformed frames */ }
    }

    private static readonly JsonSerializerOptions SnakeJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ++_initializationGeneration;
        _pingTimer?.Stop();
        _pingTimer = null;

        var cts = _wsCts;
        var runTask = _wsRunTask;
        var ws = _ws;
        _wsCts = null;
        _wsRunTask = null;
        _ws = null;

        try { cts?.Cancel(); } catch { }
        try { ws?.Abort(); } catch { }
        SetConnectionState("disconnected");
        _ = DisposeWebSocketResourcesAfterRunAsync(runTask, ws, cts);
    }

    private static async Task DisposeWebSocketResourcesAfterRunAsync(
        Task? runTask,
        ClientWebSocket? ws,
        CancellationTokenSource? cts)
    {
        if (runTask != null)
        {
            try { await runTask.ConfigureAwait(false); }
            catch { }
        }
        ws?.Dispose();
        cts?.Dispose();
    }
}
