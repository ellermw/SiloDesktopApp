using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SiloPlayer.Services;

/// <summary>
/// A native Win32 popup window for mpv GPU-accelerated rendering.
/// Completely separate from the WinUI 3 compositor — no airspace conflicts.
/// mpv renders directly via D3D11 with vo=gpu, zero frame copies.
/// </summary>
public sealed class MpvVideoWindow : IDisposable
{
    private IntPtr _hwnd;
    private IntPtr _parentHwnd;
    private bool _disposed;
    private readonly object _visibilityGate = new();
    private object? _visibilityOwner;
    private const string ClassName = "SiloMpvHost";
    private const int ErrorClassAlreadyExists = 1410;
    private static readonly ConcurrentDictionary<IntPtr, MpvVideoWindow> s_windows = new();
    private static readonly WndProcDelegate s_wndProc = StaticWndProc;
    private static readonly object s_classRegistrationLock = new();
    private static bool _classRegistered;

    // Win32 constants
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080; // Hide from taskbar
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_NOCOPYBITS = 0x0100;
    private const uint SWP_NOSENDCHANGING = 0x0400;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;

    public event Action? EscapeRequested;
    public event Action? MinimizeRequested;
    public event Action? FullscreenToggleRequested;
    public event Action? ExpandRequested;
    internal event Action? SurfaceChanged;
    internal event Func<int, bool>? DockKey;
    internal bool UsesTouchInput { get; private set; }
    internal bool IsRetiring { get; private set; }

    /// <summary>The live playback surface behind <paramref name="hwnd"/>, so owned layers can follow it without wrapping it.</summary>
    internal static MpvVideoWindow? FromHandle(IntPtr hwnd) => s_windows.TryGetValue(hwnd, out var window) ? window : null;

    internal void SetTouchInput(bool touch)
    {
        if (UsesTouchInput == touch) return;
        UsesTouchInput = touch;
        _mpv?.SendScriptMessage("osc-pointer-mode", touch ? "touch" : "mouse");
    }

    private void UpdatePointerMode(uint deviceType)
    {
        if (deviceType == 4) SetTouchInput(true); // IMDT_TOUCH
        else if (deviceType is 2 or 8 or 0x10) SetTouchInput(false); // mouse, pen, or IMDT_TOUCHPAD
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputMessageSource { public uint DeviceType, OriginId; }

    [DllImport("user32.dll")]
    private static extern bool GetCurrentInputMessageSource(out InputMessageSource source);
    private Action? _menuDismissal;
    private uint _consumeMenuPointerUp;
    private long _menuDismissalDoubleClickUntil;

    internal void SetMenuDismissal(Action dismiss) => _menuDismissal = dismiss;

    internal void ClearMenuDismissal(Action dismiss)
    {
        if (_menuDismissal == dismiss) _menuDismissal = null;
    }

    private void DismissMenuPointer(uint buttonDown)
    {
        _consumeMenuPointerUp = buttonDown switch
        {
            0x0204 or 0x0206 => 0x0205, // right
            0x0207 or 0x0209 => 0x0208, // middle
            0x020B or 0x020D => 0x020C, // X button
            _ => 0x0202,               // left (including double click)
        };
        _menuDismissalDoubleClickUntil = Environment.TickCount64 + GetDoubleClickTime();
        _lbuttonDownTicks = 0;
        try { _menuDismissal?.Invoke(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Menu dismissal: {ex.GetType().Name}"); }
    }

    // Reference to mpv for forwarding input events
    private SiloPlayer.Player.MpvPlayer? _mpv;

    // Win32 imports
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int dwExStyle, string lpClassName, string lpWindowName,
        int dwStyle, int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLongW(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern bool NativeShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", EntryPoint = "SetWindowPos")]
    private static extern bool NativeSetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint uFlags);

    internal void SuppressVisibility(object owner)
    {
        lock (_visibilityGate)
        {
            _visibilityOwner = owner;
            Hide();
        }
    }

    internal void ReleaseVisibility(object owner)
    {
        lock (_visibilityGate)
        {
            if (ReferenceEquals(_visibilityOwner, owner))
                _visibilityOwner = null;
        }
    }

    private bool ShowWindow(IntPtr hwnd, int command)
    {
        lock (_visibilityGate)
            return (command == SW_HIDE || _visibilityOwner == null) && NativeShowWindow(hwnd, command);
    }

    private bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags)
    {
        lock (_visibilityGate)
        {
            if (_visibilityOwner != null)
                flags &= ~SWP_SHOWWINDOW;
            return NativeSetWindowPos(hwnd, insertAfter, x, y, width, height, flags);
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    private const uint TME_LEAVE = 0x00000002;

    private static readonly IntPtr IDC_ARROW = new(32512);
    private static readonly IntPtr IDC_SIZEWE = new(32644);

    // Set when TrackMouseEvent is armed; cleared when WM_MOUSELEAVE fires.
    // Ensures we only re-arm after each leave — avoids piling up tracking requests.
    private bool _mouseTracking;
    private POINT? _lastMouseScreenPosition;

    private void ResetMouseScreenPosition()
    {
        _lastMouseScreenPosition = GetCursorPos(out var point) ? point : null;
    }

    private void ForwardMouseMove(int x, int y)
    {
        // Client coordinates change when the popup moves under a stationary
        // cursor. Only a screen-space delta may take ownership from a controller.
        var moved = false;
        if (GetCursorPos(out var point))
        {
            moved = _lastMouseScreenPosition is not { } previous ||
                point.X != previous.X || point.Y != previous.Y;
            _lastMouseScreenPosition = point;
        }
        _mpv?.SendMousePos(x, y);
        _mpv?.SendScriptMessage("osc-mouse-move",
            SiloPlayer.Player.MpvPlayer.FormatCoordinate(x),
            SiloPlayer.Player.MpvPlayer.FormatCoordinate(y), moved ? "true" : "false");
    }

    // Cursor visibility — driven by the Lua OSC. When the controls fade out,
    // Lua sends `silo-cursor-hidden`; PlayerService routes that to
    // SetCursorVisible(false), which makes WM_SETCURSOR return a NULL cursor
    // until the OSC reappears. Mirrors webui's `cursor-none` toggle (16cf2b4).
    private bool _cursorHidden;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static IntPtr StaticWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (!s_windows.TryGetValue(hWnd, out var window))
            return DefWindowProcW(hWnd, msg, wParam, lParam);

        if (msg == 0x0082 /* WM_NCDESTROY */)
        {
            // Thread shutdown can destroy a detached popup after dispatch stops.
            s_windows.TryRemove(hWnd, out _);
            window._hwnd = IntPtr.Zero;
        }

        try
        {
            return window.WndProcInstance(hWnd, msg, wParam, lParam);
        }
        catch (Exception ex)
        {
            // Managed exceptions must never cross the native callback boundary.
            SiloPlayer.Core.Services.LocalLog.AppendLine(
                "native_window_error.txt",
                $"WndProc message 0x{msg:X} failed: {ex}");
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    public IntPtr Hwnd => _hwnd;
    internal Microsoft.UI.Dispatching.DispatcherQueue? Dispatcher { get; private set; }
    internal bool CoversShell => !_isMiniBar && !_isPictureInPicture;

    public void SetMpv(SiloPlayer.Player.MpvPlayer? mpv) => _mpv = mpv;

    /// <summary>
    /// Toggle the Win32 cursor over the mpv video window. The Lua OSC
    /// drives this in lock-step with control bar visibility — controls
    /// fade out → cursor hides; mouse moves or controls reappear →
    /// cursor restored.
    /// </summary>
    public void SetCursorVisible(bool visible)
    {
        bool hide = !visible;
        if (_cursorHidden == hide) return;
        _cursorHidden = hide;
        // Apply immediately if the cursor is currently over our window —
        // SetCursor only takes effect synchronously when we own the
        // message; otherwise the next WM_SETCURSOR will pick up the flag.
        if (_hwnd != IntPtr.Zero)
            SetCursor(hide ? IntPtr.Zero : LoadCursorW(IntPtr.Zero, _sizingCursor ? IDC_SIZEWE : IDC_ARROW));
    }

    private bool _sizingCursor;

    /// <summary>The pointer is over a marker's handle on the seek bar, or drags one: it shows the two-way arrow.</summary>
    internal void SetSizingCursor(bool sizing)
    {
        if (_sizingCursor == sizing) return;
        _sizingCursor = sizing;
        if (_hwnd != IntPtr.Zero && !_cursorHidden) SetCursor(LoadCursorW(IntPtr.Zero, sizing ? IDC_SIZEWE : IDC_ARROW));
    }

    public void Create(IntPtr parentHwnd)
    {
        Dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _parentHwnd = parentHwnd;

        lock (s_classRegistrationLock)
        {
            if (!_classRegistered)
            {
            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                style = 0x0008, // CS_DBLCLKS — enable double-click messages
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_wndProc),
                hInstance = GetModuleHandleW(null),
                hCursor = LoadCursorW(IntPtr.Zero, IDC_ARROW), // Normal arrow cursor
                hbrBackground = IntPtr.Zero, // Black background (mpv will paint over)
                lpszClassName = ClassName
            };

            if (RegisterClassExW(ref wc) == 0)
            {
                var error = Marshal.GetLastWin32Error();
                if (error != ErrorClassAlreadyExists)
                    throw new Win32Exception(error, "Failed to register the mpv video window class.");
            }
                _classRegistered = true;
            }
        }

        // Create an OWNED popup window — owned windows always stay above their owner.
        // WS_EX_TOOLWINDOW hides it from the taskbar.
        // Passing parentHwnd as hWndParent with WS_POPUP creates ownership (not child).
        GetWindowRect(parentHwnd, out var parentRect);

        var hwnd = CreateWindowExW(
            WS_EX_TOOLWINDOW,
            ClassName,
            "Silo Player",
            WS_POPUP | WS_CLIPSIBLINGS | WS_CLIPCHILDREN,
            parentRect.Left, parentRect.Top,
            parentRect.Right - parentRect.Left,
            parentRect.Bottom - parentRect.Top,
            parentHwnd, // Owner — popup stays above this window automatically
            IntPtr.Zero,
            GetModuleHandleW(null),
            IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create the mpv video window.");

        _hwnd = hwnd;
        s_windows[hwnd] = this;

        // DWM normally animates owned-window geometry changes. That makes the
        // popup frame visibly travel through intermediate sizes after mpv has
        // already resized its swap chain. This surface should commit its frame
        // and video together as one fullscreen/windowed snap.
        var disableTransitions = 1;
        _ = DwmSetWindowAttribute(
            hwnd,
            DWMWA_TRANSITIONS_FORCEDISABLED,
            ref disableTransitions,
            Marshal.SizeOf<int>());
    }

    public void Show()
    {
        if (_hwnd == IntPtr.Zero) return;
        _isMiniBar = false;
        if (_isPictureInPicture)
            EnterPictureInPicture();
        else if (_isFullscreen)
            PositionFullscreen(preserveZOrder: true);
        else
            MatchParentPosition();
        ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
    }

    public void EnterFullscreen(bool activate = true)
    {
        if (_hwnd == IntPtr.Zero) return;
        // Fullscreen is a real playback surface, never the post-roll/mini
        // preview. Leaving this stale makes the next mouse-down invoke
        // ExpandRequested instead of forwarding the click to the OSC.
        _isMiniBar = false;
        // Fullscreen can be requested directly from the popup while it is in
        // picture-in-picture. Drop the topmost PiP contract first so the
        // fullscreen window cannot remain above unrelated applications.
        ExitPictureInPicture();
        var monitor = MonitorFromWindow(_hwnd, 2 /*MONITOR_DEFAULTTONEAREST*/);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfoW(monitor, ref mi);
        _fullscreenRect = mi.rcMonitor;
        _isFullscreen = true;
        // Position fullscreen and bring to top, but NOT topmost — topmost
        // forces the player above every other window including file
        // explorer/browsers the user drags over, which is more aggressive
        // than the webui (a normal browser tab). HWND_TOP moves the window
        // to the front of non-topmost windows, same Z-order as any focused
        // window, so clicking away lets other windows cover it naturally.
        var fullscreenFlags = activate
            ? SWP_SHOWWINDOW
            : SWP_SHOWWINDOW | SWP_NOACTIVATE;
        ApplyWindowRect(
            HWND_TOP,
            mi.rcMonitor,
            fullscreenFlags,
            preserveOldClientBits: false);
        if (activate)
            SetForegroundWindow(_hwnd);
        _ = DwmFlush();
        // Re-assert position after 200ms — mpv's internal fullscreen handling
        // may reposition the window after our call.
        var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        System.Threading.Tasks.Task.Delay(200).ContinueWith(_ =>
        {
            dispatcher?.TryEnqueue(() =>
            {
                if (_isFullscreen && _hwnd != IntPtr.Zero)
                {
                    PositionFullscreen(preserveZOrder: true);
                }
            });
        });
    }

    private void PositionFullscreen(bool preserveZOrder)
    {
        if (_hwnd == IntPtr.Zero) return;
        var flags = SWP_NOACTIVATE | SWP_SHOWWINDOW;
        if (preserveZOrder)
            flags |= SWP_NOZORDER;
        ApplyWindowRect(
            preserveZOrder ? IntPtr.Zero : HWND_TOP,
            _fullscreenRect,
            flags,
            preserveOldClientBits: false);
    }

    private RECT _fullscreenRect;

    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);

    public void ExitFullscreen()
    {
        if (_hwnd == IntPtr.Zero) return;
        _isFullscreen = false;
        // Owned window — just reposition to client area, z-order is automatic.
        MatchParentPosition();
        _ = DwmFlush();
    }

    /// <summary>
    /// Returns fullscreen only when this popup entered its native fullscreen
    /// path and its real window rectangle still matches the monitor. The
    /// one-way guard is intentional: the popup can also cover the monitor
    /// because its owner entered main-window fullscreen, which must not be
    /// mistaken for popup fullscreen.
    /// </summary>
    public bool IsFullscreen => SynchronizeFullscreenState();

    public bool SynchronizeFullscreenState()
    {
        if (!_isFullscreen || _hwnd == IntPtr.Zero)
            return false;

        if (!GetWindowRect(_hwnd, out var windowRect))
        {
            _isFullscreen = false;
            return false;
        }

        var monitor = MonitorFromWindow(_hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref monitorInfo))
        {
            _isFullscreen = false;
            return false;
        }

        const int tolerance = 2;
        var actual = Math.Abs(windowRect.Left - monitorInfo.rcMonitor.Left) <= tolerance &&
                     Math.Abs(windowRect.Top - monitorInfo.rcMonitor.Top) <= tolerance &&
                     Math.Abs(windowRect.Right - monitorInfo.rcMonitor.Right) <= tolerance &&
                     Math.Abs(windowRect.Bottom - monitorInfo.rcMonitor.Bottom) <= tolerance;
        if (!actual)
            _isFullscreen = false;
        return actual;
    }
    public bool IsForeground => _hwnd != IntPtr.Zero && GetForegroundWindow() == _hwnd;
    private bool _isFullscreen;
    private bool _isMiniBar;

    // Click-to-pause detection: a "clean" click is a short press with minimal
    // pointer movement. On WM_LBUTTONUP we hand the hit-test to Lua
    // (osc-video-click), which toggles pause iff the point is empty video.
    private long _lbuttonDownTicks;
    private int _lbuttonDownX;
    private int _lbuttonDownY;
    private const int CleanClickMaxMs = 300;
    private const int CleanClickMaxDeltaPx = 5;

    public void Hide()
    {
        if (_hwnd == IntPtr.Zero) return;
        // Hiding a tracked popup does not reliably produce WM_MOUSELEAVE.
        // Discard the old tracking/click state so the next visible playback
        // surface arms a fresh leave notification and cannot inherit an
        // unfinished pointer gesture from Playing Next.
        _mouseTracking = false;
        if (_lbuttonDownTicks > 0)
            ReleaseCapture();
        _lbuttonDownTicks = 0;
        ShowWindow(_hwnd, SW_HIDE);
    }

    /// <summary>
    /// Positions the popup at a specific screen rectangle (for mini-bar thumbnail).
    /// </summary>
    public void PositionAt(int x, int y, int width, int height)
    {
        if (_hwnd == IntPtr.Zero) return;
        _isMiniBar = true;
        ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        SetWindowPos(_hwnd, HWND_TOP, x, y, width, height,
            SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    /// <summary>
    /// Matches the WebUI post-roll preview: a 320x180 logical-pixel video in
    /// the top-left of the app client area with a 24-pixel inset. Positioning
    /// relative to the client area keeps the native popup aligned below the
    /// Windows title bar at every display scale.
    /// </summary>
    public void EnterPostRollPreview()
    {
        if (_hwnd == IntPtr.Zero || _parentHwnd == IntPtr.Zero) return;

        ExitPictureInPicture();
        if (_isFullscreen)
            ExitFullscreen();

        GetClientRect(_parentHwnd, out var client);
        var topLeft = new POINT { X = client.Left, Y = client.Top };
        ClientToScreen(_parentHwnd, ref topLeft);

        var scale = Math.Max(1d, GetDpiForWindow(_parentHwnd) / 96d);
        var bounds = _postRollPreviewBounds ?? (24d, 24d, 320d, 180d);
        PositionAt(topLeft.X + (int)Math.Round(bounds.X * scale), topLeft.Y + (int)Math.Round(bounds.Y * scale),
            (int)Math.Round(bounds.Width * scale), (int)Math.Round(bounds.Height * scale));
    }

    private (double X, double Y, double Width, double Height)? _postRollPreviewBounds;

    /// <summary>Measured shell slot, in owner-client logical pixels; keeps the live owned HWND.</summary>
    public void SetPostRollPreviewBounds(double x, double y, double width, double height)
    {
        if (width > 0 && height > 0) _postRollPreviewBounds = (x, y, width, height);
    }

    /// <summary>
    /// Puts the picture in a slot of the owner's client area, given in its logical pixels: the bar a live channel is
    /// docked in. A press on it expands the player, as on the mini player's picture.
    /// </summary>
    public void PlaceInClient(double x, double y, double width, double height)
    {
        if (_hwnd == IntPtr.Zero || _parentHwnd == IntPtr.Zero) return;
        ExitPictureInPicture();
        if (_isFullscreen) ExitFullscreen();
        var origin = new POINT();
        ClientToScreen(_parentHwnd, ref origin);
        var scale = Math.Max(1d, GetDpiForWindow(_parentHwnd) / 96d);
        // The controls that could have hidden the pointer are gone.
        SetCursorVisible(true);
        PositionAt(origin.X + (int)Math.Round(x * scale), origin.Y + (int)Math.Round(y * scale),
            (int)Math.Round(width * scale), (int)Math.Round(height * scale));
    }

    public bool IsOwnerMinimized => _parentHwnd != IntPtr.Zero && IsIconic(_parentHwnd);

    /// <summary>Gives the video the keyboard, only while the app has it: never from another program.</summary>
    public void TakeKeys()
    {
        if (_hwnd != IntPtr.Zero && _parentHwnd != IntPtr.Zero && GetForegroundWindow() == _parentHwnd)
            SetForegroundWindow(_hwnd);
    }

    public void EnterPictureInPicture()
    {
        if (_hwnd == IntPtr.Zero) return;
        _isMiniBar = false;
        _isPictureInPicture = true;
        var monitor = MonitorFromWindow(_hwnd, 2);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfoW(monitor, ref info);
        var scale = Math.Max(1d, GetDpiForWindow(_hwnd) / 96d);
        var width = (int)Math.Round(480 * scale);
        var height = (int)Math.Round(270 * scale);
        var margin = (int)Math.Round(24 * scale);
        SetWindowPos(_hwnd, HWND_TOPMOST,
            info.rcWork.Right - width - margin,
            info.rcWork.Bottom - height - margin,
            width, height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
    }

    public void ExitPictureInPicture()
    {
        if (_hwnd == IntPtr.Zero || !_isPictureInPicture) return;
        _isPictureInPicture = false;
        SetWindowPos(_hwnd, HWND_NOTOPMOST, 0, 0, 0, 0,
            SWP_NOACTIVATE | 0x0001 /* SWP_NOSIZE */ | 0x0002 /* SWP_NOMOVE */);
    }

    public void MatchParentPosition()
    {
        if (_hwnd == IntPtr.Zero || _parentHwnd == IntPtr.Zero) return;
        _isMiniBar = false;
        ExitPictureInPicture();
        // Use client area (excludes title bar) so the title bar stays visible
        GetClientRect(_parentHwnd, out var client);
        var topLeft = new POINT { X = client.Left, Y = client.Top };
        ClientToScreen(_parentHwnd, ref topLeft);
        // Owned window stays above owner automatically — just reposition
        var target = new RECT
        {
            Left = topLeft.X,
            Top = topLeft.Y,
            Right = topLeft.X + client.Right - client.Left,
            Bottom = topLeft.Y + client.Bottom - client.Top,
        };
        ApplyWindowRect(
            IntPtr.Zero,
            target,
            SWP_NOZORDER | SWP_NOACTIVATE,
            preserveOldClientBits: false);
    }

    /// <summary>
    /// Repositions the playback surface for its current mode. A WinUI owner
    /// SizeChanged event can arrive during a fullscreen transition; matching
    /// the owner unconditionally in that callback momentarily shrinks the
    /// already-fullscreen popup through the owner's intermediate bounds.
    /// </summary>
    public void SynchronizePosition()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        if (_isFullscreen)
            PositionFullscreen(preserveZOrder: true);
        else if (_isPictureInPicture)
            EnterPictureInPicture();
        else
            MatchParentPosition();
    }

    private void ApplyWindowRect(
        IntPtr insertAfter,
        RECT rect,
        uint flags,
        bool preserveOldClientBits)
    {
        if (_hwnd == IntPtr.Zero)
            return;

        if (!preserveOldClientBits)
            flags |= SWP_NOCOPYBITS;

        // Skip WINDOWPOSCHANGING negotiation and send mpv only the committed
        // rectangle through WINDOWPOSCHANGED.
        flags |= SWP_NOSENDCHANGING;
        // The pointer may have been outside the old popup, so its last mouse
        // message is not a baseline for the synthetic move after this resize.
        ResetMouseScreenPosition();
        SetWindowPos(
            _hwnd,
            insertAfter,
            rect.Left,
            rect.Top,
            Math.Max(1, rect.Right - rect.Left),
            Math.Max(1, rect.Bottom - rect.Top),
            flags);
    }

    private bool _isPictureInPicture;

    private IntPtr WndProcInstance(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        // Windows promotes primary touch taps to the mouse messages we already
        // forward to mpv. Read their original device without delivering a tap twice.
        if (msg is 0x0200 or 0x0201 or 0x0246 && GetCurrentInputMessageSource(out var input))
            UpdatePointerMode(input.DeviceType);
        // Eat the activation click before Windows forwards its button-down.
        // Keep its up suppression after the menu's scoped hook is removed.
        if (msg == 0x0021 && _menuDismissal != null)
        {
            DismissMenuPointer((uint)((lParam.ToInt64() >> 16) & 0xFFFF));
            return new IntPtr(2); // MA_ACTIVATEANDEAT
        }
        if (msg is 0x0201 or 0x0203 or 0x0204 or 0x0206 or 0x0207 or 0x0209 or 0x020B or 0x020D
            && _menuDismissal != null)
        {
            DismissMenuPointer(msg);
            return IntPtr.Zero;
        }
        if (msg == 0x0203 && Environment.TickCount64 <= _menuDismissalDoubleClickUntil)
        {
            // Windows can report the second press of the dismissal gesture
            // as a double click after the menu and its hook are already gone.
            _consumeMenuPointerUp = 0x0202;
            _lbuttonDownTicks = 0;
            return IntPtr.Zero;
        }
        if (msg == _consumeMenuPointerUp && _consumeMenuPointerUp != 0)
        {
            _consumeMenuPointerUp = 0;
            _lbuttonDownTicks = 0;
            return IntPtr.Zero;
        }
        if (msg is 0x0018 or 0x0047)
        {
            try { SurfaceChanged?.Invoke(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Menu owner geometry: {ex.GetType().Name}"); }
        }
        const uint WM_MOUSEMOVE = 0x0200;
        const uint WM_LBUTTONDOWN = 0x0201;
        const uint WM_LBUTTONUP = 0x0202;
        const uint WM_LBUTTONDBLCLK = 0x0203;
        const uint WM_RBUTTONUP = 0x0205;
        const uint WM_MOUSEWHEEL = 0x020A;
        const uint WM_MOUSELEAVE = 0x02A3;
        const uint WM_CAPTURECHANGED = 0x0215;
        const uint WM_CANCELMODE = 0x001F;
        const uint WM_SETCURSOR = 0x0020;
        const uint WM_KEYDOWN = 0x0100;

        int loWord(IntPtr lp) => (short)(lp.ToInt64() & 0xFFFF);
        int hiWord(IntPtr lp) => (short)((lp.ToInt64() >> 16) & 0xFFFF);

        // Forward mouse events to mpv — both raw input (for mpv bindings)
        // and script messages (for silo-osc.lua).
        // When embedded with wid=, mpv's mouse-pos property doesn't update from
        // the "mouse" command, so we also send script-messages with coordinates.
        if (msg == WM_MOUSEMOVE)
        {
            int x = loWord(lParam), y = hiWord(lParam);
            ForwardMouseMove(x, y);

            // Arm TrackMouseEvent so we get a single WM_MOUSELEAVE when the cursor
            // leaves this window. Without this, the OSC can stay visible forever
            // if the user flicks the mouse off-window while it's over the bar —
            // the Lua hide timer skips hiding while mouse_in_bar is true.
            if (!_mouseTracking)
            {
                var tme = new TRACKMOUSEEVENT
                {
                    cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                    dwFlags = TME_LEAVE,
                    hwndTrack = hWnd,
                    dwHoverTime = 0,
                };
                if (TrackMouseEvent(ref tme)) _mouseTracking = true;
            }
        }
        else if (msg == WM_MOUSELEAVE)
        {
            _mouseTracking = false;
            _mpv?.SendScriptMessage("osc-mouse-leave");
        }
        else if (msg == WM_SETCURSOR)
        {
            // Only override when the hit-test target is the window's client
            // area (low word of lParam == HTCLIENT == 1). Otherwise let the
            // default proc handle frame/border cursors.
            if ((lParam.ToInt64() & 0xFFFF) == 1 && _cursorHidden)
            {
                SetCursor(IntPtr.Zero);
                return new IntPtr(1); // TRUE — we handled it
            }
            if ((lParam.ToInt64() & 0xFFFF) == 1 && _sizingCursor)
            {
                SetCursor(LoadCursorW(IntPtr.Zero, IDC_SIZEWE));
                return new IntPtr(1);
            }
        }
        else if (msg is WM_LBUTTONDOWN or WM_LBUTTONDBLCLK)
        {
            if (_consumeMenuPointerUp == WM_LBUTTONUP) _consumeMenuPointerUp = 0;
            // In mini-bar mode (small popup), click expands back to full player
            if (_isMiniBar) { ExpandRequested?.Invoke(); return IntPtr.Zero; }

            int x = loWord(lParam), y = hiWord(lParam);
            SetCapture(hWnd); // Capture mouse so we get WM_LBUTTONUP even outside window
            _lbuttonDownTicks = Environment.TickCount64;
            _lbuttonDownX = x;
            _lbuttonDownY = y;
            ForwardMouseMove(x, y);
            // Windows replaces the second down with WM_LBUTTONDBLCLK. Keep capture for
            // slider drags and count both clean releases on the video body so a
            // double-click preserves play/pause while toggling fullscreen.
            _mpv?.SendScriptMessage("osc-mouse-down", SiloPlayer.Player.MpvPlayer.FormatCoordinate(x),
                SiloPlayer.Player.MpvPlayer.FormatCoordinate(y), msg == WM_LBUTTONDBLCLK ? "double" : "single");
            if (msg == WM_LBUTTONDBLCLK)
                _mpv?.SendKeypress("MBTN_LEFT_DBL");
            else
                _mpv?.SendKeydown("MBTN_LEFT");
        }
        else if (msg is WM_CAPTURECHANGED or WM_CANCELMODE && _lbuttonDownTicks != 0)
        {
            _lbuttonDownTicks = 0;
            _mpv?.SendScriptMessage("osc-mouse-cancel");
            _mpv?.SendKeyup("MBTN_LEFT");
        }
        else if (msg == WM_LBUTTONUP)
        {
            // ReleaseCapture sends WM_CAPTURECHANGED synchronously. This release is a commit.
            var downTicks = _lbuttonDownTicks;
            _lbuttonDownTicks = 0;
            ReleaseCapture();
            int x = loWord(lParam), y = hiWord(lParam);
            _mpv?.SendMousePos(x, y);
            _mpv?.SendScriptMessage("osc-mouse-up", SiloPlayer.Player.MpvPlayer.FormatCoordinate(x), SiloPlayer.Player.MpvPlayer.FormatCoordinate(y));
            _mpv?.SendKeyup("MBTN_LEFT");

            // Clean click? Delegate hit-check to Lua which toggles pause if
            // the point isn't on OSC chrome or an open menu overlay.
            long elapsed = Environment.TickCount64 - downTicks;
            int dx = x - _lbuttonDownX, dy = y - _lbuttonDownY;
            if (downTicks > 0
                && elapsed <= CleanClickMaxMs
                && Math.Abs(dx) <= CleanClickMaxDeltaPx
                && Math.Abs(dy) <= CleanClickMaxDeltaPx)
            {
                _mpv?.SendScriptMessage("osc-video-click", SiloPlayer.Player.MpvPlayer.FormatCoordinate(x), SiloPlayer.Player.MpvPlayer.FormatCoordinate(y));
            }
        }
        else if (msg == WM_RBUTTONUP)
        {
            _mpv?.SendKeypress("MBTN_RIGHT");
        }
        else if (msg == WM_MOUSEWHEEL)
        {
            int delta = hiWord(wParam);
            _mpv?.SendKeypress(delta > 0 ? "WHEEL_UP" : "WHEEL_DOWN");
        }
        else if (msg == WM_KEYDOWN)
        {
            int vk = (int)wParam & 0xFF;
            if (DockKey?.Invoke(vk) == true) return IntPtr.Zero;
            bool isRepeat = (lParam.ToInt64() & (1L << 30)) != 0;
            // Escape and controller B belong to the OSC first. The Lua layer
            // closes any active menu/panel and reports an unhandled escape back
            // to the host only when normal fullscreen/back behavior should run.
            // This prevents Escape in fullscreen from leaving a menu stranded
            // while the native window exits fullscreen underneath it.
            const int VK_ESCAPE = 0x1B;
            const int VK_GAMEPAD_B = 0xC4;
            if (vk == VK_ESCAPE || vk == VK_GAMEPAD_B)
            {
                if (!isRepeat)
                {
                    if (_mpv != null)
                        _mpv.SendKeypress("ESC");
                    else
                        EscapeRequested?.Invoke();
                }
                return IntPtr.Zero;
            }
            const int VK_GAMEPAD_A = 0xC3;
            if (vk == VK_GAMEPAD_A)
            {
                if (!isRepeat)
                    _mpv?.SendScriptMessage("osc-controller-activate");
                return IntPtr.Zero;
            }
            var controllerDirection = vk switch
            {
                0xCB or 0xD3 => "up",    // D-pad / left stick up
                0xCC or 0xD4 => "down",  // D-pad / left stick down
                0xCD or 0xD6 => "left",  // D-pad / left stick left
                0xCE or 0xD5 => "right", // D-pad / left stick right
                _ => null,
            };
            if (controllerDirection != null)
            {
                _mpv?.SendScriptMessage("osc-controller-nav", controllerDirection);
                return IntPtr.Zero;
            }
            // Let the OSC's pending native-menu guard own these shortcuts,
            // including the interval before its WinUI window is shown.
            if (vk == 0x4E)
            {
                if (!isRepeat)
                {
                    if (_mpv != null) _mpv.SendKeypress("n");
                    else MinimizeRequested?.Invoke();
                }
                return IntPtr.Zero;
            }
            if (vk == 0x46)
            {
                if (!isRepeat)
                {
                    if (_mpv != null) _mpv.SendKeypress("f");
                    else FullscreenToggleRequested?.Invoke();
                }
                return IntPtr.Zero;
            }
            // C is a discrete toggle. Keep the initial keypress on the usual OSC shortcut path.
            if (isRepeat && vk == 0x43) return IntPtr.Zero;

            // Page Up and Down change a live channel. A held key goes as fast as the player can follow
            // and ends when it is let go, so its repeats say what they are.
            if (isRepeat && vk is 0x21 or 0x22)
            {
                _mpv?.SendScriptMessage("osc-channel-key", vk == 0x21 ? "up" : "down", "true");
                return IntPtr.Zero;
            }

            // Forward all other keys to mpv
            var keyName = VkToMpvKey(vk);
            if (keyName != null) _mpv?.SendKeypress(keyName);
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private static string? VkToMpvKey(int vk) => vk switch
    {
        0x20 => "SPACE",
        0x25 => "LEFT",
        0x26 => "UP",
        0x27 => "RIGHT",
        0x28 => "DOWN",
        0x0D => "ENTER",
        0x09 => "TAB",
        0x08 => "BS",
        0x2E => "DEL",
        0x24 => "HOME",
        0x23 => "END",
        0x21 => "PGUP",
        0x22 => "PGDWN",
        0x70 => "F1", 0x71 => "F2", 0x72 => "F3", 0x73 => "F4",
        0x74 => "F5", 0x75 => "F6", 0x76 => "F7", 0x77 => "F8",
        0x78 => "F9", 0x79 => "F10", 0x7A => "F11", 0x7B => "F12",
        0x46 => null, // F key — handled directly in WndProc, not forwarded to mpv
        >= 0x41 and <= 0x5A => ((char)vk).ToString().ToLower(), // A-Z
        >= 0x30 and <= 0x39 => ((char)vk).ToString(), // 0-9
        >= 0x60 and <= 0x69 => ((char)(vk - 0x30)).ToString(), // 0-9 of the number pad
        _ => null
    };

    internal void HideForRetirement()
    {
        SetMpv(null);
        _isFullscreen = false; // Cancel the delayed fullscreen position reassertion.
        if (!IsRetiring)
        {
            // Close the owned XAML windows even when the hidden video HWND
            // must stay alive until the renderer finishes with it.
            IsRetiring = true;
            NotifySurfaceEnding();
        }
        Hide();
    }

    // A timed-out renderer still owns this HWND. Break WS_POPUP ownership so
    // closing the shell cannot destroy it while the cleanup worker is running.
    internal void DetachRetiredOwner()
    {
        if (_hwnd == IntPtr.Zero) return;
        HideForRetirement();
        const int GWLP_HWNDPARENT = -8;
        var previous = IntPtr.Size == 8
            ? SetWindowLongPtrW(_hwnd, GWLP_HWNDPARENT, IntPtr.Zero)
            : new IntPtr(SetWindowLongW(_hwnd, GWLP_HWNDPARENT, 0));
        if (previous == IntPtr.Zero && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot detach the retiring video window.");
        _parentHwnd = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var hwnd = _hwnd;
        _hwnd = IntPtr.Zero;
        IsRetiring = true;
        NotifySurfaceEnding();
        _menuDismissal = null;
        SurfaceChanged = null;
        if (hwnd != IntPtr.Zero)
        {
            s_windows.TryRemove(hwnd, out _);
            DestroyWindow(hwnd);
        }
    }

    private void NotifySurfaceEnding()
    {
        if (SurfaceChanged is not { } handlers) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Playback surface retirement: {ex.GetType().Name}"); }
        }
    }
}
