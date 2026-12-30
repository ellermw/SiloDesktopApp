using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

namespace SiloPlayer.Services;

public sealed partial class WatchTogetherCoordinator
{
    private bool _confirmingSoloPlayback;
    private (string? Phase, string? ContentId, int? LibraryId, string? Mode)? _rememberedParty;
    private long _lastPartyPresence;
    internal Func<SiloApiClient, AuthService, Task<RecentPartyStore.Entry?>> ReadRecentPartyAsync { get; init; } =
        static async (client, auth) => (await RecentPartyStore.ReadAsync(client, auth)).FirstOrDefault();
    internal Func<XamlRoot?> ConfirmationRoot { get; init; } = static () => App.MainWindowInstance?.Content.XamlRoot;

    public async Task<bool> ConfirmSoloPlaybackAsync(CancellationToken cancellationToken, Func<bool>? ownsIntent = null)
    {
        var room = ActiveRoom;
        if (room is { Capabilities.PartyUpgrades: false }) return true;
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var identity = client.CaptureIdentityContext();
        bool Current() => !cancellationToken.IsCancellationRequested && ownsIntent?.Invoke() != false &&
            client.IsCurrentIdentityContext(identity) && ReferenceEquals(room, ActiveRoom);
        var stored = room?.Room?.Phase == "playing" ? null : await ReadRecentPartyAsync(client, _auth);
        if (!Current()) return false;
        var recent = room == null ? stored : null;
        if (room == null && (recent is not { Phase: "lobby" or "playing", Left: false } ||
            DateTimeOffset.UtcNow - recent.VisitedAt > TimeSpan.FromMinutes(30))) return true;
        // The socket can restage or start playback while history is being read.
        var snapshot = room?.Room;
        if (room != null && (snapshot == null || room.ClosedReason != null)) return true;
        var phase = snapshot?.Phase ?? recent?.Phase;
        var title = snapshot == null
            ? (string.IsNullOrEmpty(recent?.TitleContentId) ? null : recent.Title)
            : stored != null && stored.RoomId == snapshot.RoomId && stored.Token == room?.RoomToken
                ? stored.ForSelection(snapshot).Title : null;
        if (_confirmingSoloPlayback || ConfirmationRoot() is not { } root) return false;
        var host = (snapshot?.SelfRole ?? recent?.Role) == "host";
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = AppStrings.Get("web.player.room.leave", fallback: "Leave Watch Party"),
            Content = phase != "playing"
                ? string.Join(" · ", new[]
                {
                    AppStrings.Get("web.watchTogether.hub.codeLabel", fallback: "Room code"), snapshot?.Code ?? recent?.Code,
                    title,
                }.Where(part => !string.IsNullOrEmpty(part)))
                : host
                    ? AppStrings.Get("web.watchTogether.room.hostFooter", fallback: "If you drop, the room waits 2 minutes for you before it ends.")
                    : AppStrings.Get("web.watchTogether.playing.guestNote", fallback: "Playback keeps going for the others. Rejoining puts you at the room's position."),
            PrimaryButtonText = AppStrings.Get("watchParty.soloGuard.confirm", fallback: "Leave and play"),
            CloseButtonText = AppStrings.Get("common.cancel", fallback: "Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        _confirmingSoloPlayback = true;
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !Current()) return false;
            if (room != null)
            {
                bool OwnsRoom() => Current() && room.RoomId == snapshot?.RoomId;
                if (!OwnsRoom()) return false;
                await RememberPartyPresenceAsync(room, left: true, canCommit: OwnsRoom);
                if (!OwnsRoom()) return false;
                ClearActiveRoom();
            }
            else if (recent != null)
            {
                var latest = await ReadRecentPartyAsync(client, _auth);
                if (!Current() || latest?.RoomId != recent.RoomId ||
                    latest.Token != recent.Token) return false;
                await RecentPartyStore.MarkPresenceAsync(client, _auth, recent.RoomId, recent.Token, left: true, canCommit: Current);
                if (!Current()) return false;
            }
            if (cancellationToken.IsCancellationRequested || ownsIntent?.Invoke() == false || !client.IsCurrentIdentityContext(identity)) return false;
            return true;
        }
        finally { _confirmingSoloPlayback = false; }
    }

    private Task RememberPartyPresenceAsync(WatchTogetherRoomViewModel room, string? phase = null, bool? left = null, Func<bool>? canCommit = null)
        => room.Capabilities.PartyUpgrades && room.RoomId is { } id && room.RoomToken is { } proof
            ? RecentPartyStore.MarkPresenceAsync(App.Services.GetRequiredService<SiloApiClient>(), _auth, id, proof, phase, left, canCommit, room.Room)
            : Task.CompletedTask;

    public async Task LeavePartyAsync(WatchTogetherRoomViewModel room)
    {
        if (!ReferenceEquals(ActiveRoom, room)) return;
        var close = room.Capabilities.PartyUpgrades && _playerService.IsWatchTogetherPlayback;
        var remember = RememberPartyPresenceAsync(room, left: true);
        ClearActiveRoom();
        if (close) await _playerService.CloseAsync();
        await remember;
    }

    internal async Task SendTitleToPartyAsync(WatchTogetherRoomViewModel owner, string contentId, string type,
        string title, string? subtitle, string? posterUrl, int? libraryId, int? fileId, bool suggest,
        XamlRoot? root, Func<bool> ownsSource, string? shownTitle = null)
    {
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var authority = client.CaptureContext();
        var roomId = owner.RoomId;
        var proof = owner.RoomToken;
        bool Current() => ownsSource() && client.IsCurrentContext(authority) && ReferenceEquals(owner, ActiveRoom) &&
            owner.RoomId == roomId && owner.RoomToken == proof && owner.ClosedReason == null;
        if (!Current() || string.IsNullOrEmpty(roomId) || string.IsNullOrEmpty(proof) || owner.Room is not { } snapshot) return;
        if (!suggest && (!owner.IsHost || owner.IsVoteMode)) return;
        if (!suggest && snapshot.Phase == "playing")
        {
            if (root == null) return;
            var confirmation = new ContentDialog
            {
                XamlRoot = root,
                Title = AppStrings.Get("web.detail.actions.playInRoom", new Dictionary<string, object?> { ["code"] = snapshot.Code }, $"Play in {snapshot.Code}"),
                Content = AppStrings.Get("web.watchTogether.playing.hostNote", fallback: "Change what everyone is watching?"),
                PrimaryButtonText = AppStrings.Get("web.watchTogether.voting.playForEveryone", new Dictionary<string, object?> { ["title"] = shownTitle ?? title }, $"Play {shownTitle ?? title} for everyone"),
                CloseButtonText = AppStrings.Get("common.cancel", fallback: "Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await confirmation.ShowAsync() != ContentDialogResult.Primary || !Current() ||
                owner.Room?.SelectionRevision != snapshot.SelectionRevision || owner.Room.Phase != "playing" ||
                !owner.IsHost || owner.IsVoteMode) return;
        }

        var api = App.Services.GetRequiredService<PlaybackApi>();
        if (suggest)
        {
            await api.CreateWatchTogetherSuggestionAsync(roomId, proof, contentId, type, title, subtitle, posterUrl);
            if (Current()) App.Services.GetRequiredService<ToastService>().Success(
                AppStrings.Get("web.watchTogether.detail.suggestedTo", new Dictionary<string, object?> { ["code"] = snapshot.Code }, $"Suggested to {snapshot.Code}"),
                AppStrings.Get("web.watchTogether.detail.openRoom", fallback: "Open room"), () =>
                {
                    if (ReferenceEquals(owner, ActiveRoom) && owner.RoomToken == proof) OpenPartyRoom(roomId, proof);
                    return Task.CompletedTask;
                });
            return;
        }

        var response = snapshot.Phase == "playing"
            ? await api.SelectWatchTogetherRoomItemAsync(roomId, contentId, fileId, libraryId, expectedContext: authority)
            : await api.StageWatchTogetherRoomItemAsync(roomId, contentId, fileId, libraryId);
        if (!Current()) return;
        owner.ApplyRoomSnapshot(response.Room);
        OpenPartyRoom(roomId, proof);
    }

    private static void OpenPartyRoom(string roomId, string proof) =>
        App.Services.GetRequiredService<NavigationService>().Navigate<WatchTogetherRoomPage>(new WatchTogetherRoomNavigationArgs
        {
            RoomId = roomId,
            RoomAccessToken = proof,
        });

    private void UpdateCountdown()
    {
        var owner = _activeRoom;
        if (_countdown is not { } transition || owner?.Room is not { Phase: "playing" } room)
        {
            _playerService.SetWatchPartyCountdown(null);
            return;
        }

        var releasing = room.UpNext == null;
        var wall = DateTimeOffset.UtcNow;
        var now = Now;
        if (releasing && owner.RoomClock.ExecutionTime(room.AnchorUpdatedAt, wall, now) <= now)
        {
            _countdown = null;
            _playerService.SetWatchPartyCountdown(null);
            return;
        }

        var connected = owner.ConnectionState == "connected";
        var seconds = (int)Math.Clamp(Math.Ceiling((transition.StartsAt - wall).TotalSeconds - owner.ServerTimeOffsetMs / 1000), 0, int.MaxValue);
        var title = _playerService.ContentId == room.SelectedContentId ? _playerService.Title : "";
        _playerService.SetWatchPartyCountdown(new(transition.TransitionId, title, seconds,
            transition.ReadyCount, transition.ParticipantCount, room.SelfCanManageRoom, connected, releasing));
    }

    private void OnPartyActivity(WatchTogetherActivity activity)
    {
        if (EnsureCurrentAuthority() && _playerService.IsWatchTogetherPlayback)
            _playerService.ShowWatchPartyNotice(FormatActivity(activity));
    }

    internal static string FormatActivity(WatchTogetherActivity activity)
    {
        var name = activity.ActorName;
        var position = TimeSpan.FromSeconds(Math.Clamp(activity.PositionSeconds.GetValueOrDefault(), 0, int.MaxValue));
        var time = position.TotalHours >= 1 ? position.ToString(@"h\:mm\:ss") : position.ToString(@"m\:ss");
        var (key, text) = activity.Action switch
        {
            "joined" => ("joined", $"{name} joined"),
            "left" => ("left", $"{name} left"),
            "play" => ("play", $"{name} resumed playback"),
            "pause" => ("pause", $"{name} paused"),
            "seek" => ("seek", $"{name} jumped to {time}"),
            "skip_intro" => ("skipIntro", $"{name} skipped the intro"),
            _ => ("skipRecap", $"{name} skipped the recap"),
        };
        return AppStrings.Get($"watchParty.activity.{key}", new Dictionary<string, object?> { ["name"] = name, ["time"] = time }, text);
    }

    public async Task RunCountdownActionAsync(WatchTogetherRoomViewModel owner, string transitionId, string action)
    {
        if (!EnsureCurrentAuthority() || !ReferenceEquals(owner, _activeRoom) ||
            _countdown?.TransitionId != transitionId || owner.Room is not { } snapshot) return;
        if (action == "back")
        {
            if (owner.RoomToken is not { } roomProof) return;
            CancelRoomStart();
            ResetPreparationRetry();
            if (_playerService.IsWatchTogetherPlayback) await _playerService.CloseAsync();
            if (ReferenceEquals(owner, ActiveRoom) && owner.RoomId == snapshot.RoomId &&
                owner.RoomToken == roomProof && owner.ClosedReason == null &&
                owner.Room?.SelectionRevision == snapshot.SelectionRevision)
                OpenPartyRoom(snapshot.RoomId, roomProof);
            return;
        }

        var token = owner.RoomToken;
        if (!await owner.AdvancePartyAsync(transitionId, action))
        {
            if (ReferenceEquals(owner, ActiveRoom) && owner.RoomToken == token && owner.ClosedReason == null)
                await owner.RefreshPartySelectionAsync();
            return;
        }
        if (action == "change" && EnsureCurrentAuthority() && ReferenceEquals(owner, ActiveRoom) && owner.ClosedReason == null &&
            owner.RoomId == snapshot.RoomId && owner.RoomToken == token &&
            owner.Room is { Phase: "lobby" } staged && staged.SelectionRevision == snapshot.SelectionRevision + 1 &&
            staged.SelectedContentId == snapshot.SelectedContentId && owner.RoomToken is { } proof)
        {
            App.Services.GetRequiredService<NavigationService>().Navigate<WatchTogetherRoomPage>(new WatchTogetherRoomNavigationArgs
            {
                RoomId = staged.RoomId,
                RoomAccessToken = proof,
                OpenPicker = true,
            });
        }
    }
}
