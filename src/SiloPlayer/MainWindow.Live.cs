using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Controls.Live;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Services;

namespace SiloPlayer;

// Live TV in the shell (AppSidebar.tsx showLiveTV, Layout.tsx): the sidebar's entry and the narrow header's button, the events
// the page's reads follow, and whether anybody can see the page.
public sealed partial class MainWindow
{
    private LiveTvCapabilityStore? _liveTv;
    private TvReadCoordinator? _liveReads;
    private IDisposable? _liveSubscription;

    /// <summary>Live is in this build once something can play a channel; until then nothing about it is asked or shown.</summary>
    private void InitializeLive()
    {
        if (App.Services.GetService<ILivePage>() == null || App.Services.GetService<ILiveChannelPlayer>() == null) return;
        _liveTv = App.Services.GetService<LiveTvCapabilityStore>();
        _liveReads = App.Services.GetService<TvReadCoordinator>();
        if (_liveTv == null) return;
        MobileLiveButton.Content = LiveIcon.Create("tv", 20, (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryForegroundBrush"]);
        // Every new answer, and one that was another viewer's and is forgotten. It is false until the server says so.
        _liveTv.Changed += OnLiveTvChanged;
    }

    private void ReleaseLive()
    {
        CloseLiveDock();
        if (_liveTv != null) _liveTv.Changed -= OnLiveTvChanged;
        ReleaseLiveSubscription();
    }

    private void OnLiveTvChanged() => DispatcherQueue.TryEnqueue(() => { if (!_windowClosed) UpdateLiveNavItem(); });

    /// <summary>A server without live TV answers so without an error, and the entry stays away. So it does when nobody can say.</summary>
    private async Task RefreshLiveNavItemAsync(string shellKey, CancellationToken cancellationToken)
    {
        if (_liveTv == null) return;
        try { await _liveTv.GetAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        catch { }
        if (IsCurrentShellHydration(shellKey, cancellationToken)) UpdateLiveNavItem();
    }

    private void UpdateLiveNavItem()
    {
        if (_liveTv == null) return;
        if (_liveDockGuide != null && _liveTv.Current is { IsAvailable: false }) LeaveLiveDockGuide();
        var available = _liveTv.IsAvailable;
        LiveNavItem.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        MobileLiveButton.Visibility = available && ContentFrame.Content is not LivePage ? Visibility.Visible : Visibility.Collapsed;
        // The server tells of its on and off switch too, so it is listened to while live TV is off. One that has no such
        // channel is not asked for it.
        if (_notificationSubscription != null && _liveTv.Current is { State: not Core.Models.Tv.TvCapabilities.Unsupported })
            _liveSubscription ??= _eventChannel.Subscribe("tv");
        if (available) _ = App.Services.GetService<LivePageHost>()?.PrepareAsync();
        SyncLiveActivity();
        if (ContentFrame.Content is LivePage live)
        {
            live.RoomChanged -= OnLiveRoomChanged;
            live.RoomChanged += OnLiveRoomChanged;
        }
    }

    /// <summary>The page went to the Full Guide, or from it: the sidebar gives its room, or has it back.</summary>
    private void OnLiveRoomChanged()
    {
        if (ContentFrame.Content is not LivePage live || _sidebarPresentation.IsDetail == live.WantsRoom) return;
        _sidebarPresentation.Navigate(live.WantsRoom);
        if (CanExposeAuthenticatedNavigation) ApplyResponsiveShellLayout();
    }

    private void ReleaseLiveSubscription()
    {
        _liveSubscription?.Dispose();
        _liveSubscription = null;
    }

    private static void OpenLive() => App.Services.GetService<ILivePage>()?.Open(null, null);

    private void MobileLive_Click(object sender, RoutedEventArgs e) => OpenLive();

    private void CatchUpLiveDock()
    {
        if (_liveDockGuide is { } guide && _apiClient.IsCurrentIdentityContext(_liveDockOwner))
        {
            if (_liveTv is { Current: null } capability)
                _ = RunShellWorkAsync("live_dock_capability", () => capability.GetAsync());
            _ = RunShellWorkAsync("live_dock_catch_up", guide.CatchUpAfterReconnectAsync);
        }
    }

    /// <summary>Nothing is read for a window nobody sees, nor for the page while a picture covers it.</summary>
    private void SyncLiveActivity()
    {
        if (_liveReads != null) _liveReads.WindowShown = IsShellWindowVisible;
        // Nor while the guide beside a docked channel stands in its place.
        if (ContentFrame.Content is LivePage live) live.SetShown(_liveDockGuide == null && !_stoppingLiveDockGuide && (IsHomeVisible || !IsShellWindowVisible));
    }
}
