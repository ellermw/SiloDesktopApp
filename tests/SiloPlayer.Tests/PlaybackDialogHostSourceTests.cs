namespace SiloPlayer.Tests;

/// <summary>
/// A playback dialog follows the mpv window without wrapping that foreign HWND in an AppWindow: with the wrapper,
/// Microsoft.UI.Windowing failed fast (0xE0464645) whenever the video moved partly outside every display while a dialog
/// was open, for example when the viewer dragged the player's title bar past a screen edge. Behavior: native
/// native-subtitle-dialogs (API move and title-bar drag, partly off-display).
/// </summary>
public sealed class PlaybackDialogHostSourceTests
{
    [Fact]
    public void ADialogFollowsTheVideoThroughItsOwnWindowMessagesNotAnAppWindow()
    {
        var host = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Services", "PlaybackDialogHost.cs"));
        var video = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Services", "MpvVideoWindow.cs"));
        Assert.DoesNotContain("AppWindow.GetFromWindowId(", host, StringComparison.Ordinal);
        Assert.Contains("var playerSurface = MpvVideoWindow.FromHandle(videoHwnd);", host, StringComparison.Ordinal);
        Assert.Contains("if (playerSurface != null) playerSurface.SurfaceChanged += FollowPlayerSurface;", host, StringComparison.Ordinal);
        Assert.Contains("if (playerSurface != null) playerSurface.SurfaceChanged -= FollowPlayerSurface;", host, StringComparison.Ordinal);
        // The surface event is the video window's own WM_SHOWWINDOW/WM_WINDOWPOSCHANGED, the same moves and resizes the
        // AppWindow reported.
        Assert.Contains("if (msg is 0x0018 or 0x0047)", video, StringComparison.Ordinal);
        Assert.Contains("internal static MpvVideoWindow? FromHandle(IntPtr hwnd)", video, StringComparison.Ordinal);
        // The modal window itself stays a WinUI window that still reports its own changes.
        Assert.Contains("modalWindow.Changed += FollowVideo;", host, StringComparison.Ordinal);
    }

    /// <summary>
    /// When the video spans displays, each other display gets a scrim. Enumerating DisplayArea.FindAll() from C# throws
    /// InvalidCastException, which the video window's message handler swallowed, so no scrim appeared. Behavior: native
    /// native-subtitle-dialogs (oversized playback window).
    /// </summary>
    [Fact]
    public void ScrimsReadEveryDisplayByIndex()
    {
        var host = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Services", "PlaybackDialogHost.cs"));
        Assert.DoesNotContain("in DisplayArea.FindAll()", host, StringComparison.Ordinal);
        Assert.Contains("var areas = DisplayArea.FindAll();", host, StringComparison.Ordinal);
        Assert.Contains("for (var index = 0; index < areas.Count; index++)", host, StringComparison.Ordinal);
        Assert.Contains("var screen = areas[index].OuterBounds;", host, StringComparison.Ordinal);
        // A strip narrower than Windows' minimum window size keeps its exact width instead of spilling onto the
        // dialog's display.
        Assert.Contains("0x0024 /* WM_GETMINMAXINFO */ => AllowNarrowScrim(hwnd, wParam, lParam),", host, StringComparison.Ordinal);
        Assert.Contains("Marshal.WriteInt32(lParam, 24, 1); // MINMAXINFO.ptMinTrackSize.x", host, StringComparison.Ordinal);
        Assert.Contains("Marshal.WriteInt32(lParam, 28, 1); // MINMAXINFO.ptMinTrackSize.y", host, StringComparison.Ordinal);
    }
}
