namespace SiloPlayer.Services;

// A channel that goes on playing while the viewer browses (WebUI TVWatch.tsx, docked). The player is minimized: the
// shell stands its bar above the pages (MainWindow.LiveDock.cs), and the picture goes in the room the bar keeps for it.
public partial class PlayerService
{
    private (double X, double Y, double Width, double Height)? _liveDockSlot;
    private bool _liveDockCovered;

    public bool IsLiveDocked => IsLiveTv && State == PlayerState.Minimized;

    /// <summary>The Live page to stand under the bar, as its address; null while the viewer browses the app itself.</summary>
    internal string? LiveDockGuide { get; private set; }

    internal void DockLiveChannel(string? guide = null)
    {
        if (_channel is not { } live || State is not (PlayerState.Expanded or PlayerState.Fullscreen)) return;
        live.CloseList();
        ExitAnyFullscreen();
        LiveDockGuide = guide;
        _liveDockSlot = null;
        _liveDockCovered = false;
        SetState(PlayerState.Minimized);
        LogToFile("state_trace.txt", guide == null ? "Live channel docked" : "Live channel docked with the guide");
    }

    /// <summary>Where the bar keeps room for the picture, in the window's logical pixels.</summary>
    /// <param name="covered">Something of the shell lies over that room: the picture, a window of its own, steps aside.</param>
    internal void PlaceLiveDockPicture(double x, double y, double width, double height, bool covered)
    {
        _liveDockSlot = (x, y, width, height);
        _liveDockCovered = covered;
        if (IsLiveDocked) PositionLiveDockPicture();
    }

    // Until the bar is laid out the picture stays where it is, so nothing stands empty for a frame.
    private void PositionLiveDockPicture()
    {
        if (_videoWindow == null || _liveDockSlot is not { } slot) return;
        if (_liveDockCovered || _videoWindow.IsOwnerMinimized) _videoWindow.Hide();
        else _videoWindow.PlaceInClient(slot.X, slot.Y, slot.Width, slot.Height);
    }

    /// <summary>A channel's controls keep time only while they can be seen, and the keys go back with the picture.</summary>
    private void LiveDockChanging(PlayerState next)
    {
        if (_channel is not { } live || (next == PlayerState.Minimized) == (State == PlayerState.Minimized)) return;
        live.SetControlsShown(next != PlayerState.Minimized);
        if (next != PlayerState.Minimized) _videoWindow?.TakeKeys();
    }
}
