using Microsoft.UI.Xaml.Media;
using SiloPlayer.Services;
using SiloPlayer.Views.WrappedStory;

namespace SiloPlayer;

// Silo Wrapped lies over the whole shell, and its seasonal card comes up by itself: both have to know what else is there.
public sealed partial class MainWindow
{
    internal bool IsPlaybackShown => _playerService.IsLoading || _playerService.State is PlayerState.Expanded or PlayerState.Fullscreen;

    /// <summary>Nothing but the page <paramref name="page"/> is in front of the viewer: no playback, no dialog, no menu.</summary>
    internal bool IsQuietFor(FrameworkElement page)
    {
        if (_windowClosed || !IsShellWindowVisible || page is not { IsLoaded: true, XamlRoot: { } root } || !IsInFrame(page)) return false;
        if (NavView.IsPaneOpen && NavView.PaneDisplayMode != NavigationViewPaneDisplayMode.Left) return false;
        if (IsPlaybackShown || WrappedOverlay.IsAnyOpen || _activeGlobalSearch != null || _liveOverlayCount > 0) return false;
        if (ContentFrame.Content is Views.Admin.AdminShellPage { HasOpenMonitorOverlay: true }) return false;
        foreach (var layer in new FrameworkElement[] { LoadingOverlay, PlayingNextOverlay, AudiobookNowListeningControl })
            if (layer.Visibility == Visibility.Visible) return false;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
            if (popup.Child is not ToolTip) return false;
        return true;
    }

    // A page of the admin shell stands in that shell's own frame.
    private bool IsInFrame(DependencyObject? element)
    {
        for (; element != null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, ContentFrame.Content)) return true;
        return false;
    }
}
