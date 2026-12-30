using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls.Live;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Services;
using SiloPlayer.Services.LiveTv;
using Windows.System;
using Windows.UI.Core;

namespace SiloPlayer;

// A channel that keeps playing while the viewer browses (WebUI TVWatch.tsx, live-tv.css .tv-browse): its bar is a row of
// the shell above whatever page is shown, the picture stands at the bar's start, and browsing puts the Live page under
// it. The player is minimized meanwhile (PlayerService.LiveTvDock.cs).
public sealed partial class MainWindow
{
    private LiveDockBar? _liveDockBar;
    private LiveChannelPlayback? _liveDockChannel;
    private ILiveDock? _liveDockGuide;
    private ApiIdentityContext _liveDockOwner;
    private long _liveDockNavigation;
    private bool _stoppingLiveDockGuide;
    private KeyEventHandler? _liveDockKeys;
    private (Windows.Foundation.Rect Room, bool Covered)? _liveDockPlaced;
    // The pane lies over the page rather than beside it.
    private bool _liveDockPaneOver;
    private long _liveDockPaneModeToken;
    private long _liveDockPaneVisibilityToken;
    private int _liveOverlayCount;
    private long _liveDockPaneRenderingUntil;

    private void SyncLiveDock(PlayerState state)
    {
        if (state != PlayerState.Minimized || _playerService.LiveChannel is not { } channel)
        {
            CloseLiveDock();
            return;
        }
        if (ReferenceEquals(_liveDockChannel, channel)) return;
        CloseLiveDock();
        var bar = _liveDockBar = new LiveDockBar();
        _liveDockChannel = channel;
        _liveDockPaneOver = NavView.IsPaneOpen && NavView.PaneDisplayMode != NavigationViewPaneDisplayMode.Left;
        bar.PlayPausePressed += _playerService.RequestUserPauseToggle;
        bar.ReturnPressed += _playerService.Expand;
        bar.StopPressed += StopLiveDock;
        bar.LayoutUpdated += OnLiveDockLayout;
        bar.Loaded += (_, _) =>
        {
            if (ReferenceEquals(_liveDockBar, bar)) bar.ReturnButton.Focus(FocusState.Programmatic);
        };
        RootGrid.SizeChanged += OnLiveDockWindowSized;
        NavView.PaneOpening += OnLiveDockPaneOpening;
        NavView.PaneOpened += OnLiveDockPaneSettled;
        NavView.PaneClosed += OnLiveDockPaneClosed;
        _liveDockPaneModeToken = NavView.RegisterPropertyChangedCallback(NavigationView.PaneDisplayModeProperty, OnLiveDockPaneModeChanged);
        _liveDockPaneVisibilityToken = NavView.RegisterPropertyChangedCallback(NavigationView.IsPaneVisibleProperty, (_, _) => FollowLiveDockPaneComposition());
        channel.DockChanged += ShowLiveDock;
        _playerService.PauseChanged += OnLiveDockPauseChanged;
        _liveDockKeys = OnLiveDockKeyDown;
        RootGrid.AddHandler(UIElement.KeyDownEvent, _liveDockKeys, false);
        FitLiveDock();
        ShowLiveDock();
        LiveDockRow.Child = bar;
        LiveDockRow.Visibility = Visibility.Visible;
        // The keys may still be the video window's, which is a small picture now.
        if (_playerService.IsPlaybackSurfaceForeground) Activate();
        if (_playerService.LiveDockGuide is { } browse) OpenLiveDockGuide(browse);
        FollowLiveDockPaneComposition();
    }

    private void CloseLiveDock()
    {
        if (_liveDockBar is not { } bar) return;
        CloseLiveDockGuide();
        _liveDockBar = null;
        if (_liveDockChannel is { } channel) channel.DockChanged -= ShowLiveDock;
        _liveDockChannel = null;
        _liveDockPlaced = null;
        StopFollowingLiveDockPaneComposition();
        bar.LayoutUpdated -= OnLiveDockLayout;
        RootGrid.SizeChanged -= OnLiveDockWindowSized;
        NavView.PaneOpening -= OnLiveDockPaneOpening;
        NavView.PaneOpened -= OnLiveDockPaneSettled;
        NavView.PaneClosed -= OnLiveDockPaneClosed;
        NavView.UnregisterPropertyChangedCallback(NavigationView.PaneDisplayModeProperty, _liveDockPaneModeToken);
        NavView.UnregisterPropertyChangedCallback(NavigationView.IsPaneVisibleProperty, _liveDockPaneVisibilityToken);
        _playerService.PauseChanged -= OnLiveDockPauseChanged;
        if (_liveDockKeys != null) RootGrid.RemoveHandler(UIElement.KeyDownEvent, _liveDockKeys);
        _liveDockKeys = null;
        LiveDockRow.Visibility = Visibility.Collapsed;
        LiveDockRow.Child = null;
        LiveDockRow.Margin = new Thickness(0);
        PlaceActivityButton();
    }

    private void OnLiveDockWindowSized(object sender, SizeChangedEventArgs e) => FitLiveDock();

    private void FitLiveDock()
    {
        if (_liveDockBar == null) return;
        var layout = LiveDockLayout.For(RootGrid.ActualWidth, RootGrid.ActualHeight);
        _liveDockBar.Fit(layout);
        PlaceActivityButton();
    }

    private void ShowLiveDock()
    {
        if (_liveDockBar == null || _liveDockChannel is not { } channel) return;
        var facts = channel.Dock;
        _liveDockBar.Show(facts, facts.Paused ?? _playerService.IsPaused);
        if (facts.ChannelId.Length > 0) _liveDockGuide?.SetChannel(facts.ChannelId);
    }

    private void OnLiveDockPauseChanged(bool paused) => DispatcherQueue.TryEnqueue(ShowLiveDock);

    private void OnLiveDockLayout(object? sender, object e)
    {
        // Under the narrow shell's header card the bar keeps its distance.
        var gap = MobileShellHeader.Visibility == Visibility.Visible ? 8 : 0;
        if (LiveDockRow.Margin.Top != gap) LiveDockRow.Margin = new Thickness(0, gap, 0, 0);
        PlaceLiveDockPicture();
    }

    /// <summary>Tells the player where the bar keeps room for the picture, when that has moved.</summary>
    private void PlaceLiveDockPicture()
    {
        if (_liveDockBar?.Picture is not { ActualWidth: > 0, ActualHeight: > 0 } picture) return;
        var room = picture.TransformToVisual(null).TransformBounds(new(0, 0, picture.ActualWidth, picture.ActualHeight));
        // The picture is a window of its own: it steps aside for what would lie over its room.
        var covered = _liveDockPaneOver || _activeGlobalSearch != null || _liveOverlayCount > 0;
        if (_liveDockPlaced == (room, covered)) return;
        _liveDockPlaced = (room, covered);
        _playerService.PlaceLiveDockPicture(room.X, room.Y, room.Width, room.Height, covered);
    }

    // Live sheets can open another dialog. Both own the scrim, even if the bar is replaced meanwhile.
    internal Action? CoverLiveDockPicture(XamlRoot root)
    {
        if (root != RootGrid.XamlRoot) return null;
        _liveOverlayCount++;
        PlaceLiveDockPicture();
        return () =>
        {
            _liveOverlayCount--;
            PlaceLiveDockPicture();
        };
    }

    private void OnLiveDockPaneModeChanged(DependencyObject sender, DependencyProperty property)
    {
        // Inline needs no PaneClosed. Otherwise keep covering until the closing animation finishes.
        if (NavView.PaneDisplayMode == NavigationViewPaneDisplayMode.Left) _liveDockPaneOver = false;
        else if (NavView.IsPaneOpen) _liveDockPaneOver = true;
        PlaceLiveDockPicture();
        FollowLiveDockPaneComposition();
    }

    private void FollowLiveDockPaneComposition()
    {
        if (_liveDockBar == null) return;
        // SplitView moves the content in composition after XAML's last LayoutUpdated.
        // Follow that short transition too so the separate HWND reaches the final slot.
        if (_liveDockPaneRenderingUntil == 0) CompositionTarget.Rendering += OnLiveDockPaneRendering;
        _liveDockPaneRenderingUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
    }

    private void OnLiveDockPaneRendering(object? sender, object args)
    {
        PlaceLiveDockPicture();
        if (Stopwatch.GetTimestamp() >= _liveDockPaneRenderingUntil) StopFollowingLiveDockPaneComposition();
    }

    private void StopFollowingLiveDockPaneComposition()
    {
        if (_liveDockPaneRenderingUntil == 0) return;
        CompositionTarget.Rendering -= OnLiveDockPaneRendering;
        _liveDockPaneRenderingUntil = 0;
    }

    private void OnLiveDockPaneOpening(NavigationView sender, object args)
    {
        _liveDockPaneOver = sender.PaneDisplayMode != NavigationViewPaneDisplayMode.Left;
        PlaceLiveDockPicture();
        FollowLiveDockPaneComposition();
    }

    private void OnLiveDockPaneSettled(NavigationView sender, object args) => FollowLiveDockPaneComposition();

    private void OnLiveDockPaneClosed(NavigationView sender, object args)
    {
        _liveDockPaneOver = false;
        PlaceLiveDockPicture();
        FollowLiveDockPaneComposition();
    }

    private void OpenLiveDockGuide(string browse)
    {
        if (_liveTv?.Current is { IsAvailable: false }) return;
        if (App.Services.GetService<ILivePage>() is not { } page || _liveDockChannel?.ChannelId is not { } channelId) return;
        _liveDockNavigation++;
        _liveDockOwner = _apiClient.CaptureIdentityContext();
        try
        {
            _liveDockGuide = page.CreateDock(channelId, browse);
            LiveDockGuideHost.Child = (FrameworkElement)_liveDockGuide.View;
        }
        catch (Exception error)
        {
            LogNavigationFailure("live_dock_guide", error);
            _liveDockGuide?.Dispose();
            _liveDockGuide = null;
            return;
        }
        LiveDockGuideHost.Visibility = Visibility.Visible;
        // The page under it keeps what it holds, and takes no keys while nobody sees it.
        ContentFrame.Visibility = Visibility.Collapsed;
        _apiClient.ContextInvalidated += OnLiveDockContextInvalidated;
        SyncLiveActivity();
    }

    private void CloseLiveDockGuide()
    {
        if (_liveDockGuide is not { } guide) return;
        _liveDockGuide = null;
        _apiClient.ContextInvalidated -= OnLiveDockContextInvalidated;
        ContentFrame.Visibility = Visibility.Visible;
        LiveDockGuideHost.Visibility = Visibility.Collapsed;
        LiveDockGuideHost.Child = null;
        guide.Dispose();
        SyncLiveActivity();
    }

    private void OnLiveDockContextInvalidated() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_liveDockGuide != null && !_apiClient.IsCurrentIdentityContext(_liveDockOwner)) LeaveLiveDockGuide();
    });

    // A committed departure or a selection of the covered route supersedes even a Stop still in flight.
    // Removing the bar as part of Stop itself does not.
    private void LeaveLiveDockGuide()
    {
        _liveDockNavigation++;
        CloseLiveDockGuide();
        FollowLiveDockPaneComposition();
    }

    private async void StopLiveDock()
    {
        if (_stoppingLiveDockGuide) return;
        var visit = _liveDockGuide?.CaptureVisit();
        var owner = _liveDockOwner;
        var navigation = _liveDockNavigation;
        // Idle removes the guide before CloseAsync returns. Don't resume a covered Live page with its old choices.
        _stoppingLiveDockGuide = visit != null;
        try
        {
            await _playerService.CloseAsync();
            // With the guide beside the picture, stop leaves for the Live page where the guide was.
            if (visit != null && navigation == _liveDockNavigation && !_windowClosed && !_receiverShutdownStarted
                && _playerService.State == PlayerState.Idle && CanExposeAuthenticatedNavigation && _apiClient.IsCurrentIdentityContext(owner))
                App.Services.GetService<ILivePage>()?.OpenFromDock(visit, owner.ProfileId);
        }
        catch (Exception error)
        {
            LogNavigationFailure("live_dock_stop", error);
        }
        finally
        {
            _stoppingLiveDockGuide = false;
            if (visit != null && !_windowClosed) SyncLiveActivity();
        }
    }

    // Keys nothing else took. Escape goes back to the player; the guide has Page Up, Page Down and the digits.
    private void OnLiveDockKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (FocusManager.GetFocusedElement(RootGrid.XamlRoot) is TextBox or PasswordBox or AutoSuggestBox or RichEditBox or ComboBox or ComboBoxItem) return;
        if (IsKeyHeld(VirtualKey.Control) || IsKeyHeld(VirtualKey.Menu) || IsKeyHeld(VirtualKey.LeftWindows) || IsKeyHeld(VirtualKey.RightWindows)) return;
        if (e.Key == VirtualKey.Escape)
        {
            _playerService.Expand();
            e.Handled = true;
        }
        else if (_liveDockGuide is { } guide)
        {
            var key = (int)e.Key;
            if (e.Key is not (>= VirtualKey.Number0 and <= VirtualKey.Number9 or >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9))
                e.Handled = guide.TryHandleKey(key);
            else if (!IsKeyHeld(VirtualKey.Shift))
            {
                // The guide types the digit itself, once the key's own character has gone by: its search box, which has
                // the keys from then on, would type it a second time.
                e.Handled = true;
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (ReferenceEquals(_liveDockGuide, guide)) guide.TryHandleKey(key);
                });
            }
        }

        static bool IsKeyHeld(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
    }
}
