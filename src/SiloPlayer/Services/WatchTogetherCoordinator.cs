using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace SiloPlayer.Services;

/// <summary>UI adapter around the deterministic room sync controller. The room socket
/// owns transport authority; standalone playback never enters this controller.</summary>
public sealed partial class WatchTogetherCoordinator
{
    private readonly PlayerService _playerService;
    private readonly DispatcherQueue _dispatcher;
    private readonly WatchPartySyncController _sync;
    private readonly DispatcherTimer _timer;
    private readonly AuthService _auth;
    private (long Generation, string? Profile)? _roomAuthority;
    private WatchTogetherRoomViewModel? _activeRoom;
    private long _roomJoinGeneration;
    private (long Generation, string? Profile, string Server)? _joinAuthority;
    private string? _attachedSessionId;
    private CancellationTokenSource? _roomStart;
    private int? _startingRevision;
    private int? _failedPreparationRevision;
    private string? _retryPreparation;
    private string? _retriedPreparation;
    private WatchTogetherTransition? _countdown;
    private int? _countdownRevision;
    private WatchPartyPreparation? _selectionPreparation;
    private static long Now => Environment.TickCount64;

    public WatchTogetherCoordinator(PlayerService playerService)
    {
        _playerService = playerService;
        _dispatcher = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("WatchTogetherCoordinator must be constructed on the UI thread.");
        _sync = new(new NativePlayback(playerService), SendRoomMessage);
        _sync.Notice += message =>
        {
            if (!EnsureCurrentAuthority()) return;
            if (_activeRoom != null) _activeRoom.NoticeMessage = message;
            playerService.ShowWatchPartyNotice(message);
        };
        _sync.LowerQualityRequested += () =>
        {
            if (EnsureCurrentAuthority()) playerService.OfferWatchPartyLowerQuality();
        };
        _sync.ClosePlaybackRequested += session =>
        {
            if (!EnsureCurrentAuthority()) return;
            if (session != _attachedSessionId || playerService.Manager?.SessionId != session) return;
            NotifyPlaybackEnded();
            _ = playerService.CloseAsync(); // Close captures final progress before releasing the matching session.
        };
        _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) =>
        {
            if (!EnsureCurrentAuthority()) return;
            _sync.Tick(Now, DateTimeOffset.UtcNow);
            _playerService.UpdateRoomSeekDisplay();
            UpdateCountdown();
            if (_activeRoom is { ConnectionState: "connected", Room.Phase: "playing" } owner && Now - _lastPartyPresence >= 900_000)
            {
                _lastPartyPresence = Now;
                _ = RememberPartyPresenceAsync(owner, "playing");
            }
        };
        var auth = App.Services.GetRequiredService<AuthService>();
        _auth = auth;
        // A refused token refresh raises these from a pool thread. The room view model and the
        // DispatcherTimer below belong to the UI thread, where a call from elsewhere throws and
        // leaves the cleanup half done.
        auth.LoggedOut += () => Dispatch(ClearActiveRoom);
        auth.ProfileVerificationRequired += () => Dispatch(ClearActiveRoom);
        auth.UserChanged += () => Dispatch(() => EnsureCurrentAuthority());
        playerService.SessionStarted += session => Dispatch(() => NotifyPlaybackStarted(session));
        playerService.ContentLoaded += () => Dispatch(PushWatchTogetherOverlay);
        playerService.WatchTogetherActionRequested += OnWatchTogetherActionRequested;
        playerService.RoomTransportRequested += RequestTransport;
        playerService.RoomSourceFallback = BeginRoomSourceFallback;
        playerService.PlaybackEnded += () => Dispatch(NotifyPlaybackEnded);
        playerService.StateChanged += state =>
        {
            if (state == PlayerState.Idle) Dispatch(NotifyPlaybackEnded);
        };
    }

    private void Dispatch(Action action)
    {
        if (_dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }

    public WatchTogetherRoomViewModel? ActiveRoom { get { EnsureCurrentAuthority(); return _activeRoom; } }
    public event Action<string>? PlaybackStartRequested;

    private bool EnsureCurrentAuthority()
    {
        if (_playerService.HasRemoteAuthority)
        {
            if (_activeRoom != null) ClearActiveRoom();
            return false;
        }
        if (_activeRoom == null) return false;
        if (_roomAuthority == (_auth.SessionGeneration, _auth.SelectedProfileId)) return true;
        ClearActiveRoom();
        return false;
    }

    public long BeginRoomJoin()
    {
        _joinAuthority = (_auth.SessionGeneration, _auth.SelectedProfileId, _auth.ConfiguredServerUrl);
        return ++_roomJoinGeneration;
    }

    public bool IsCurrentRoomJoin(long generation) => generation == _roomJoinGeneration
        && !_playerService.HasRemoteAuthority
        && _joinAuthority == (_auth.SessionGeneration, _auth.SelectedProfileId, _auth.ConfiguredServerUrl);

    public bool TryAdoptRoom(WatchTogetherRoomViewModel room, long generation)
    {
        if (!IsCurrentRoomJoin(generation) || !room.CanAdoptRoom) return false;
        SetActiveRoom(room);
        return ReferenceEquals(_activeRoom, room);
    }

    public void SetActiveRoom(WatchTogetherRoomViewModel room)
    {
        InvalidatePendingJoin();
        if (_playerService.HasRemoteAuthority)
        {
            if (_activeRoom != null) ClearActiveRoom();
            return;
        }
        if (ReferenceEquals(_activeRoom, room)) return;
        ClearActiveRoom();
        _activeRoom = room;
        _lastPartyPresence = Now;
        _playerService.RoomSeekPosition = () => EnsureCurrentAuthority() ? _sync.InputSeekPosition(Now) : null;
        _playerService.RoomPlaybackStartPosition = () => EnsureCurrentAuthority() ? _sync.StartupPosition(Now) : null;
        _roomAuthority = (_auth.SessionGeneration, _auth.SelectedProfileId);
        room.TransportCommandReceived += OnTransportCommandReceived;
        room.PartyActivityReceived += OnPartyActivity;
        room.PropertyChanged += OnRoomPropertyChanged;
        _sync.SetSnapshot(room.Room, room.Capabilities.PartyUpgrades);
        _sync.SetConnected(room.ConnectionState == "connected", Now);
        _timer.Start();
        if (room.Room is { Phase: "playing", UpNext: null } && room.Room.SelectedContentId == _playerService.ContentId &&
            _playerService.Manager?.SessionId is { } session &&
            (room.Room.SelectedFileId == null || room.Room.SelectedFileId == _playerService.ActiveMediaFileId))
        {
            NotifyPlaybackStarted(session);
            room.AcknowledgePlaybackStart();
        }
        ObserveRoom(); // Initial REST snapshot may already be playing before registration.
    }

    public void ClearActiveRoom()
    {
        InvalidatePendingJoin();
        if (_activeRoom != null)
        {
            _activeRoom.TransportCommandReceived -= OnTransportCommandReceived;
            _activeRoom.PartyActivityReceived -= OnPartyActivity;
            _activeRoom.PropertyChanged -= OnRoomPropertyChanged;
            _activeRoom.DetachSession();
            _activeRoom.Dispose();
        }
        _activeRoom = null;
        CancelRoomStart();
        ResetPreparationRetry();
        _countdown = null;
        _countdownRevision = null;
        _selectionPreparation = null;
        _rememberedParty = null;
        _playerService.RoomSeekPosition = null;
        _playerService.RoomPlaybackStartPosition = null;
        _roomAuthority = null;
        _attachedSessionId = null;
        _sync.SetSession(null);
        _sync.SetSnapshot(null);
        _sync.SetConnected(false, Now);
        _timer.Stop();
        _playerService.SetWatchTogetherPlayback(false);
        _playerService.SetWatchTogetherOverlay(null);
        _playerService.SetWatchPartyCountdown(null);
    }

    private void InvalidatePendingJoin()
    {
        ++_roomJoinGeneration;
        _joinAuthority = null;
    }

    public void NotifyPlaybackStarted(string sessionId)
    {
        if (!EnsureCurrentAuthority()) return;
        if (_activeRoom?.Room is not { Phase: "playing" } room ||
            room.SelectedContentId != _playerService.ContentId ||
            room.SelectedFileId is { } file && file != _playerService.ActiveMediaFileId) return;
        _attachedSessionId = sessionId;
        ObservePreparationRelease(room);
        _playerService.SetWatchTogetherPlayback(true);
        _sync.SetSession(sessionId, _playerService.Manager?.RoomPreparationPending == true);
        PushWatchTogetherOverlay();
    }

    internal bool IsAttachedTo(string sessionId) => _attachedSessionId == sessionId;

    public void NotifyPlaybackEnded()
    {
        if (_playerService.HasRemoteAuthority)
        {
            if (_activeRoom != null) ClearActiveRoom();
            return;
        }
        _activeRoom?.DetachSession();
        _attachedSessionId = null;
        _sync.SetSession(null);
        _playerService.SetWatchTogetherPlayback(false);
    }

    public void RequestTransport(string action, double positionSeconds, bool isPaused)
    {
        if (!EnsureCurrentAuthority()) return;
        _sync.RequestTransport(action, positionSeconds, isPaused, Now);
        _playerService.UpdateRoomSeekDisplay();
    }

    private void OnRoomPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!EnsureCurrentAuthority()) return;
        if (e.PropertyName == nameof(WatchTogetherRoomViewModel.ConnectionState))
        {
            _sync.SetConnected(_activeRoom?.ConnectionState == "connected", Now);
            if (_activeRoom is { ConnectionState: "connected" } && _retryPreparation != null) ObserveRoom();
            else PushWatchTogetherOverlay();
        }
        else if (e.PropertyName == nameof(WatchTogetherRoomViewModel.Room)) ObserveRoom();
        else if (e.PropertyName == nameof(WatchTogetherRoomViewModel.ClosedReason) && _activeRoom?.ClosedReason != null)
        {
            CancelRoomStart();
            _sync.SetSnapshot(null);
            _ = RememberPartyPresenceAsync(_activeRoom, "ended");
        }
        else if (e.PropertyName == nameof(WatchTogetherRoomViewModel.ErrorMessage) && _activeRoom?.ErrorMessage is { } error)
            _playerService.ShowWatchPartyNotice(error);
    }

    private void ObserveRoom()
    {
        if (!EnsureCurrentAuthority()) return;
        var viewModel = _activeRoom;
        if (viewModel == null) return;
        var room = viewModel.Room;
        if (room != null && _rememberedParty != (room.Phase, room.SelectedContentId, room.SelectedLibraryId, room.SelectionMode))
        {
            var adopting = _rememberedParty == null;
            _rememberedParty = (room.Phase, room.SelectedContentId, room.SelectedLibraryId, room.SelectionMode);
            _lastPartyPresence = Now;
            _ = RememberPartyPresenceAsync(viewModel, room.Phase, left: adopting ? false : null);
        }
        if (room is not { Phase: "playing" } || room.SelectionRevision != _startingRevision) CancelRoomStart();
        if (room is not { Phase: "playing" } || room.SelectionRevision != _failedPreparationRevision && _failedPreparationRevision != null)
            ResetPreparationRetry();
        if (room?.UpNext is { } next)
        {
            _countdown = next;
            _countdownRevision = room.SelectionRevision;
            _selectionPreparation = new(room.RoomId, next.TransitionId);
        }
        else if (room is not { Phase: "playing" } || room.SelectionRevision != _countdownRevision)
        {
            _countdown = null;
            _countdownRevision = null;
            _selectionPreparation = null;
        }
        if (room != null) ObservePreparationRelease(room);
        _sync.SetSnapshot(room, viewModel.Capabilities.PartyUpgrades);
        PushWatchTogetherOverlay();
        UpdateCountdown();
        if (room is { Phase: "playing", SelectedContentId: { } contentId } && _roomStart == null &&
            (viewModel.ShouldAutoStartPlayback || room.SelectionRevision == _failedPreparationRevision &&
                (room.UpNext == null || viewModel.ConnectionState == "connected" && room.UpNext.TransitionId == _retryPreparation)))
        {
            viewModel.AcknowledgePlaybackStart();
            _failedPreparationRevision = null;
            _retryPreparation = null;
            _playerService.SetWatchTogetherPlayback(true);
            if (PlaybackStartRequested != null) PlaybackStartRequested.Invoke(contentId);
            else _ = StartRoomPlaybackAsync(viewModel, contentId);
        }
    }

    private void ObservePreparationRelease(WatchTogetherRoomSnapshot room)
    {
        if (room is { Phase: "playing", UpNext: null } && room.SelectionRevision == _countdownRevision && _selectionPreparation != null)
            _playerService.Manager?.MarkRoomPreparationReleased(_selectionPreparation);
    }

    private void ResetPreparationRetry()
    {
        _failedPreparationRevision = null;
        _retryPreparation = null;
        _retriedPreparation = null;
    }

    public async Task StartRoomPlaybackAsync(WatchTogetherRoomViewModel owner, string contentId)
    {
        if (!EnsureCurrentAuthority() || !ReferenceEquals(owner, _activeRoom) ||
            owner.Room is not { Phase: "playing" } room || room.SelectedContentId != contentId) return;
        if (_roomStart != null && _startingRevision == room.SelectionRevision) return;
        CancelRoomStart();
        using var start = new CancellationTokenSource();
        _roomStart = start;
        _startingRevision = room.SelectionRevision;
        var preparation = owner.Capabilities.PartyUpgrades && room.UpNext is { } transition
            ? new WatchPartyPreparation(room.RoomId, transition.TransitionId) : null;
        try
        {
            _playerService.SetWatchTogetherPlayback(true);
            await _playerService.PlayAsync(contentId, fileId: room.SelectedFileId, libraryId: room.SelectedLibraryId,
                startPositionOverride: room.AnchorPositionSeconds, cancellationToken: start.Token,
                watchPartyPreparation: preparation, roomPlayback: true);
        }
        catch (OperationCanceledException) when (start.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (start.IsCancellationRequested || !ReferenceEquals(_activeRoom, owner) || owner.ClosedReason != null) return;
            if (preparation != null)
            {
                // A failed preparation still needs a normal start on release.
                // Retry a connectivity conflict once, after refreshing this
                // selection. A newer selection or an actual stop cancels us.
                _failedPreparationRevision = room.SelectionRevision;
                if (error is ApiException { StatusCode: 409 } && _retriedPreparation != preparation.TransitionId)
                {
                    _retriedPreparation = _retryPreparation = preparation.TransitionId;
                    await owner.RefreshPartySelectionAsync();
                    return;
                }
            }
            owner.SetLocalizedError(WatchPartyText.ActionFailure("web.watchTogether.actions.startFailed", "Could not start playback", error));
        }
        finally
        {
            if (ReferenceEquals(_roomStart, start))
            {
                _roomStart = null;
                _startingRevision = null;
                if (_failedPreparationRevision == room.SelectionRevision && owner.ClosedReason == null &&
                    ReferenceEquals(owner, _activeRoom)) ObserveRoom();
            }
        }
    }

    private void CancelRoomStart()
    {
        _roomStart?.Cancel();
        _roomStart = null;
        _startingRevision = null;
    }

    private void PushWatchTogetherOverlay()
    {
        if (!EnsureCurrentAuthority()) return;
        _playerService.SetWatchTogetherOverlay(_activeRoom?.Room, _activeRoom?.ConnectionState ?? "disconnected",
            _activeRoom?.Capabilities.PartyUpgrades == true);
    }

    private void SendRoomMessage(WatchPartyMessage message)
    {
        if (!EnsureCurrentAuthority()) return;
        var room = _activeRoom;
        if (room == null) return;
        switch (message.Type)
        {
            case "attach_session": room.AttachSession(message.SessionId!); break;
            case "transport_request": room.RequestTransport(message.Action!, message.PositionSeconds, message.IsPaused, message.Intent); break;
            case "party_started":
                _playerService.Manager?.MarkRoomPlaybackStarted(message.SessionId!);
                room.ReportPartyStarted(message.SessionId!);
                break;
            case "ready": room.ReportReady(message.PositionSeconds, message.IsPaused, message.CommandId); break;
            case "buffering": room.ReportBuffering(message.PositionSeconds, message.IsPaused); break;
            case "state_report": room.ReportState(message.PositionSeconds, message.IsPaused, message.CommandId); break;
        }
    }

    private void OnTransportCommandReceived(WatchTogetherTransportCommand command)
    {
        if (!EnsureCurrentAuthority()) return;
        _sync.QueueCommand(command, _activeRoom!.RoomClock, DateTimeOffset.UtcNow, Now);
        _sync.Tick(Now, DateTimeOffset.UtcNow);
        _playerService.UpdateRoomSeekDisplay();
    }

    private void OnWatchTogetherActionRequested(string action)
    {
        if (!EnsureCurrentAuthority()) return;
        if (_activeRoom is not { } room) return;
        if (action.StartsWith("countdown:", StringComparison.Ordinal))
        {
            var parts = action.Split(':');
            if (parts.Length == 3) _ = RunCountdownActionAsync(room, parts[2], parts[1]);
            return;
        }
        _ = InvokePlaybackPanelActionAsync(room, action);
    }

    public async Task InvokePlaybackPanelActionAsync(WatchTogetherRoomViewModel room, string action, Func<bool>? ownsPlayback = null)
    {
        var roomId = room.Room?.RoomId;
        bool Current() => EnsureCurrentAuthority() && ReferenceEquals(room, _activeRoom)
            && room.Room?.RoomId == roomId && ownsPlayback?.Invoke() != false;
        if (!Current() || room.IsBusy) return;
        if (action == "lower-quality")
        {
            await _playerService.AcceptWatchPartyLowerQualityAsync();
            return;
        }
        if (room.Room?.SelfCanManageRoom != true) return;
        switch (action)
        {
            case "invite": CopyInvite(room.Room); break;
            case "party-controls": await room.SetPartyOptionsAsync(shareControls: !room.Room.GuestsCanSeek); break;
            case "party-host-only": await room.SetPartyOptionsAsync(shareControls: false); break;
            case "party-auto": await room.SetPartyOptionsAsync(autoAdvance: !room.Room.AutoAdvance); break;
            case "toggle-policy": case "stop": case "end":
                await room.InvokePlaybackPanelMutationAsync(action, Current);
                break;
        }
    }

    private sealed class NativePlayback(PlayerService service) : IWatchPartyPlayback
    {
        public double Position => service.Position;
        public double Duration => service.Duration;
        public bool Paused => service.IsPaused;
        public bool Buffering => service.IsBufferingForCache;
        public bool Busy => service.IsLoading || service.IsSwitchingContent || service.IsNativeSeeking;
        public bool Loaded => !service.HasRemoteAuthority && service.Mpv != null && service.Duration > 0;
        public double Rate
        {
            get => service.NativePlaybackRate;
            set { if (!service.HasRemoteAuthority) service.NativePlaybackRate = value; }
        }
        public string Quality => service.ActiveQualityTier;
        public bool CanSeekLocally(double target) => !service.HasRemoteAuthority && service.CanSeekRoomTargetLocally(target);
        public bool IsTargetBuffered(double target) => !service.HasRemoteAuthority && service.IsRoomTargetBuffered(target);
        public bool IsRangeBuffered(double from, double to) => !service.HasRemoteAuthority && service.IsRoomRangeBuffered(from, to);
        public void Seek(double target) { if (!service.HasRemoteAuthority) service.SeekRoomTarget(target); }
        public void SetPaused(bool paused) { if (!service.HasRemoteAuthority) service.SetPaused(paused); }
    }
    internal static void CopyInvite(WatchTogetherRoomSnapshot room)
    {
        try
        {
            var invite = room.InvitePath;
            if (string.IsNullOrWhiteSpace(invite))
                invite = room.Code;
            else if (!Uri.TryCreate(invite, UriKind.Absolute, out _))
            {
                var apiBase = App.Services.GetRequiredService<SiloApiClient>().BaseUrl;
                var origin = new Uri(apiBase).GetLeftPart(UriPartial.Authority);
                invite = new Uri(new Uri(origin), invite).ToString();
            }

            var package = new DataPackage();
            package.SetText(invite ?? room.Code);
            Clipboard.SetContent(package);
        }
        catch
        {
            // Clipboard may be unavailable while Windows is switching secure desktops.
        }
    }


}
