using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Services;

namespace SiloPlayer;

// A way to Live while this build has no Live page: one row that opens the channel last watched. The
// page brings a row of its own, and this one is then never made.
public sealed partial class MainWindow
{
    private NavigationViewItem? _liveChannelNavItem;
    private TvPlaybackGate? _liveGate;

    private void AddLiveChannelEntry()
    {
        if (App.Services.GetService<ILivePage>() != null || App.Services.GetService<TvPlaybackGate>() is not { } gate) return;
        _liveGate = gate;
        _liveChannelNavItem = new NavigationViewItem
        {
            Tag = "LiveChannel", SelectsOnInvoked = false, Visibility = Visibility.Collapsed, Icon = Controls.WebUiIcon.Navigation("tv"),
        };
        Localized.SetContent(_liveChannelNavItem, "web.tv.title");
        NavView.MenuItems.Insert(NavView.MenuItems.IndexOf(CalendarNavItem) + 1, _liveChannelNavItem);
        NavView.ItemInvoked += OnLiveChannelInvoked;
        gate.Changed += OnLiveGateChanged;
    }

    private void RemoveLiveChannelEntry()
    {
        if (_liveGate is { } gate) gate.Changed -= OnLiveGateChanged;
        NavView.ItemInvoked -= OnLiveChannelInvoked;
    }

    private void OnLiveGateChanged() => DispatcherQueue.TryEnqueue(UpdateLiveChannelEntry);

    private void UpdateLiveChannelEntry()
    {
        if (_liveChannelNavItem == null) return;
        _liveChannelNavItem.Visibility = _liveGate?.Current != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateDiscoverHeader();
    }

    /// <summary>The row stays away until the server has said that this profile has live channels.</summary>
    private async Task RefreshLiveChannelEntryAsync(string shellKey, CancellationToken cancellationToken)
    {
        if (_liveGate == null) return;
        try { await _liveGate.ReadAsync(cancellationToken); }
        catch (OperationCanceledException) { return; }
        if (IsCurrentShellHydration(shellKey, cancellationToken)) UpdateLiveChannelEntry();
    }

    private async void OnLiveChannelInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (!ReferenceEquals(args.InvokedItemContainer, _liveChannelNavItem)) return;
        try
        {
            if (!await _playerService.WatchLastChannelAsync())
                App.Services.GetRequiredService<ToastService>().Info(AppStrings.Get("web.tv.player.nothingPlaying.title", null, "Nothing playing right now"));
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            LogNavigationFailure("live_channel", error);
            App.Services.GetRequiredService<ToastService>().Error(AppStrings.Get("web.tv.player.unreachable.title", null, "Can’t reach the channel"));
        }
    }
}
