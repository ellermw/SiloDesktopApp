using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Views;

public sealed partial class WatchTogetherRoomPage
{
    private readonly DispatcherTimer _countdownTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly HashSet<string> _shownPartyActivity = [];
    private WatchTogetherRoomViewModel? _activityOwner;
    private bool _updatingPartyOptions;
    private int? _shownCountdownSeconds;

    private static string PartyControlsText(WatchTogetherRoomSnapshot room) => room.GuestsCanSeek
        ? T("settingsManifest.watch_party.guest_control_policy.option.guest_play_pause", "Host and guests")
        : room.GuestControlPolicy == "guest_play_pause" ? T("web.player.watchTogether.policy.guestsCanPause", "Guests can pause and resume")
        : T("web.player.watchTogether.policy.hostControls", "Host controls playback");

    private void UpdatePartyUpgrades()
    {
        var room = ViewModel.Room;
        var upgraded = ViewModel.Capabilities.PartyUpgrades && room != null;
        PartyOptionsPanel.Visibility = upgraded ? Visibility.Visible : Visibility.Collapsed;
        ResumeStagedButton.Visibility = upgraded && room is { Phase: "lobby", SelectionMode: "host_pick", ResumePositionSeconds: > 0, SelfCanManageRoom: true }
            ? Visibility.Visible : Visibility.Collapsed;
        var connected = ViewModel.ConnectionState == "connected" && !ViewModel.IsBusy;
        ResumeStagedButton.IsEnabled = connected;
        StartStagedButton.Style = (Style)Application.Current.Resources[ResumeStagedButton.Visibility == Visibility.Visible
            ? "OutlineButtonStyle" : "AccentButtonStyle"];
        if (!upgraded)
        {
            PartyCountdownPanel.Visibility = Visibility.Collapsed;
            return;
        }

        _updatingPartyOptions = true;
        PartyShareControls.Visibility = room!.SelfCanManageRoom ? Visibility.Visible : Visibility.Collapsed;
        PartyShareControls.IsOn = room.GuestsCanSeek;
        PartyShareControls.IsEnabled = connected;
        PartyAutoAdvance.Visibility = room is { SelfCanManageRoom: true, SelectionMode: "host_pick" } ? Visibility.Visible : Visibility.Collapsed;
        PartyAutoAdvance.IsOn = room.AutoAdvance;
        PartyAutoAdvance.IsEnabled = connected;
        var limited = room.GuestControlPolicy == "guest_play_pause" && !room.GuestsCanSeek;
        PartyHostOnlyButton.Visibility = limited && room.SelfCanManageRoom ? Visibility.Visible : Visibility.Collapsed;
        PartyHostOnlyButton.IsEnabled = connected;
        _updatingPartyOptions = false;
        LocalizeText(PartyControlsSummary, () => PartyControlsText(room));
        if (room.ResumePositionSeconds is double resume && resume > 0)
        {
            var time = TimeSpan.FromSeconds(resume).ToString(@"h\:mm\:ss");
            Localize(ResumeStagedButton, "content", () => ResumeStagedButton.Content = T("watchParty.next.resume", $"Resume together at {time}",
                new Dictionary<string, object?> { ["time"] = time }));
        }
        _shownCountdownSeconds = null;
        UpdatePartyCountdown();
    }

    private void UpdatePartyCountdown()
    {
        var transition = ViewModel.Room?.UpNext;
        PartyCountdownPanel.Visibility = transition == null ? Visibility.Collapsed : Visibility.Visible;
        if (transition == null) return;
        var connected = ViewModel.ConnectionState == "connected";
        var seconds = (int)Math.Clamp(Math.Ceiling((transition.StartsAt - DateTimeOffset.UtcNow).TotalSeconds - ViewModel.ServerTimeOffsetMs / 1000), 0, int.MaxValue);
        if (_shownCountdownSeconds != seconds)
        {
            _shownCountdownSeconds = seconds;
            LocalizeText(PartyCountdownStatus, () =>
            {
                var status = !connected ? T("web.watchTogether.connection.connecting", "Connecting…")
                    : seconds == 0 ? T("watchParty.next.preparing", "Preparing playback…")
                    : T("watchParty.next.countdown", $"Starting in {seconds}s", new Dictionary<string, object?> { ["seconds"] = seconds });
                var ready = T("watchParty.next.ready", $"{transition.ReadyCount} of {transition.ParticipantCount} ready",
                    new Dictionary<string, object?> { ["ready"] = transition.ReadyCount, ["total"] = transition.ParticipantCount });
                return $"{status} · {ready}";
            });
        }
        PartyCountdownReadiness.Value = Math.Clamp((double)transition.ReadyCount / Math.Max(1, transition.ParticipantCount), 0, 1);
        PartyPlayNow.Visibility = PartyCancelNext.Visibility = PartyChangeNext.Visibility = ViewModel.IsHost ? Visibility.Visible : Visibility.Collapsed;
        PartyPlayNow.IsEnabled = connected && seconds > 0;
        PartyCancelNext.IsEnabled = PartyChangeNext.IsEnabled = connected;
    }

    private void UpdateServerActivity()
    {
        if (!ReferenceEquals(_activityOwner, ViewModel))
        {
            _activityOwner = ViewModel;
            _shownPartyActivity.Clear();
            _activity.Clear();
            _compactActivity = null;
            _previousMembers.Clear();
            _previousSuggestions.Clear();
            _previousRoomActivity = null;
            _previousPhase = _previousSelection = null;
            RenderActivity();
        }
        _shownPartyActivity.IntersectWith(ViewModel.PartyActivity.Select(activity => activity.EventId));
        foreach (var activity in ViewModel.PartyActivity)
            if (_shownPartyActivity.Add(activity.EventId)) AddActivity(() => WatchTogetherCoordinator.FormatActivity(activity));
    }

    private async void PartyShareControls_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_updatingPartyOptions && PartyShareControls.IsLoaded) await SendPartyOptionsAsync(share: PartyShareControls.IsOn);
    }

    private async void PartyAutoAdvance_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_updatingPartyOptions && PartyAutoAdvance.IsLoaded) await SendPartyOptionsAsync(auto: PartyAutoAdvance.IsOn);
    }

    private async void PartyHostOnlyButton_Click(object sender, RoutedEventArgs e) => await SendPartyOptionsAsync(share: false);

    private async Task SendPartyOptionsAsync(bool? auto = null, bool? share = null)
    {
        if (!await ViewModel.SetPartyOptionsAsync(auto, share)) UpdatePartyUpgrades();
    }

    private async void ResumeStagedButton_Click(object sender, RoutedEventArgs e)
    {
        var owner = ViewModel;
        if (owner.IsBusy) return;
        owner.IsBusy = true;
        try
        {
            if (!await owner.StartFromBookmarkAsync()) await owner.RefreshPartySelectionAsync();
        }
        finally { owner.IsBusy = false; }
    }

    private async void PartyPlayNow_Click(object sender, RoutedEventArgs e) => await RunCountdownActionAsync("play_now");
    private async void PartyCancelNext_Click(object sender, RoutedEventArgs e) => await RunCountdownActionAsync("cancel");
    private async void PartyChangeNext_Click(object sender, RoutedEventArgs e) => await RunCountdownActionAsync("change");

    private Task RunCountdownActionAsync(string action) => ViewModel.Room?.UpNext is { } transition
        ? App.Services.GetRequiredService<WatchTogetherCoordinator>().RunCountdownActionAsync(ViewModel, transition.TransitionId, action)
        : Task.CompletedTask;

    private async Task DismissPickerItemAsync(Button button, bool shared, string contentId)
    {
        var owner = ViewModel;
        var generation = _navigationGeneration;
        var coordinator = App.Services.GetRequiredService<WatchTogetherCoordinator>();
        bool Current() => ReferenceEquals(owner, coordinator.ActiveRoom) && owner.ClosedReason == null;
        if (!Current()) return;
        button.IsEnabled = false;
        try
        {
            var accepted = await owner.SetPickerHiddenAsync(shared, contentId, true);
            if (!Current()) return;
            if (generation == _navigationGeneration) await RunHostSearchAsync();
            var toast = App.Services.GetRequiredService<ToastService>();
            if (!accepted)
            {
                toast.Error(T("web.watchTogether.actions.genericFailed", "The room did not confirm the change."));
                return;
            }
            toast.Success(T("watchParty.next.hidden", "Hidden from this row"), T("common.undo", "Undo"), async () =>
            {
                if (!Current()) return;
                if (!await owner.SetPickerHiddenAsync(shared, contentId, false) && Current())
                    toast.Error(T("web.watchTogether.actions.genericFailed", "The room did not confirm the change."));
                if (Current() && generation == _navigationGeneration) await RunHostSearchAsync();
            });
        }
        finally { button.IsEnabled = true; }
    }
}
