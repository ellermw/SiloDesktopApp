using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls.Live;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using Windows.System;

namespace SiloPlayer.Services.LiveTv;

/// <summary>
/// The channel list's window. mpv draws in a window of its own that no XAML can be laid over, so the list is a window owned by
/// that one: it stands on the part of it the picture was moved out of, and follows it. It is shown when its first frame is
/// there, in the same moment as the picture moves aside.
/// </summary>
internal sealed class ChannelTrayWindow
{
    private readonly PlayerService _player;
    private readonly MpvVideoWindow _stage;
    private readonly LiveChannelPlayback _live;
    private readonly Window _window;
    private readonly Grid _root;
    private readonly Border _frame;
    private readonly IntPtr _hwnd;
    private readonly Action _dismiss;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _late;
    private (double Right, double Bottom) _taken;
    private bool _positioning, _shown, _revealed, _hidden, _hadFocus, _closed, _nativeClosed;

    internal ChannelTrayWindow(PlayerService player, MpvVideoWindow stage, LiveChannelPlayback live, ChannelListSetup? setup, ILiveDock? dock = null)
    {
        (_player, _stage, _live) = (player, stage, live);
        Dock = dock;
        if (dock == null) Panel = new ChannelListPanel(setup!);
        _frame = new Border { Background = HudColors.Panel, BorderBrush = HudColors.Hairline, Child = dock == null ? Panel : (FrameworkElement)dock.View };
        if (dock != null)
        {
            _frame.KeyDown += (_, args) =>
            {
                if (args.Handled) return;
                if (args.Key is VirtualKey.Escape or VirtualKey.GamepadB) { args.Handled = true; Close(); }
                else if (args.OriginalSource is not TextBox) args.Handled = dock.TryHandleKey((int)args.Key);
            };
        }
        // Black around the round corners of a list under the picture, as mpv leaves the rest of its window.
        _root = new Grid { RequestedTheme = ElementTheme.Dark, Background = LiveUi.Solid(0), Children = { _frame } };
        _window = new Window { Content = _root, Title = "Silo Player" };
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        SetWindowLongPtrW(_hwnd, GwlpHwndParent, stage.Hwnd);
        if (_window.AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
        }
        // As in the playback menus: no taskbar button, and none of the frame the presenter can leave behind.
        SetWindowLongPtrW(_hwnd, GwlExStyle, new IntPtr((GetWindowLongPtrW(_hwnd, GwlExStyle).ToInt64() | WsExToolWindow) & ~(WsExAppWindow | 0x00020301L)));
        SetWindowLongPtrW(_hwnd, GwlStyle, new IntPtr(GetWindowLongPtrW(_hwnd, GwlStyle).ToInt64() & ~0x00C40000L));
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0237); // FRAMECHANGED; no move, size, activation or order.
        Attribute(DwmBorderColor, unchecked((int)0xFFFFFFFE)); // None: the panel draws its own edge.
        Attribute(DwmCorners, 1); // Square: it stands against the window's edges.
        Attribute(DwmNoTransitions, 1);
        _dismiss = Close;
        _late = _root.DispatcherQueue.CreateTimer();
        _late.Interval = TimeSpan.FromMilliseconds(200);
        _late.IsRepeating = false;
        _late.Tick += (_, _) => Reveal();
    }

    internal ChannelListPanel? Panel { get; }
    internal ILiveDock? Dock { get; }
    internal IntPtr Hwnd => _hwnd;
    /// <summary>It is on screen, and the picture beside it.</summary>
    internal bool IsRevealed => _revealed;
    internal event Action? Closed;

    internal void Show()
    {
        Position();
        // Asked for before there is a window to show it in: most answers are there with the first frame.
        Panel?.Start();
        _stage.SetMenuDismissal(_dismiss);
        _stage.SurfaceChanged += OnStageChanged;
        _player.StateChanged += OnPlayerState;
        _window.Closed += OnWindowClosed;
        _root.Loaded += OnLoaded;
        // An empty window would flash before its first frame. A cloaked one is drawn, and takes the keys, unseen.
        Attribute(DwmCloak, 1);
        var foreground = GetForegroundWindow();
        _shown = true;
        // Not from under another app that the viewer has gone to.
        var activate = foreground == _stage.Hwnd || PlaybackDialogHost.IsForegroundOwnedBy(_stage.Hwnd) || foreground == GetWindow(_stage.Hwnd, 4);
        // The cloaked window can take focus immediately. Only the inset waits for Reveal.
        _live.SetBrowsing(true);
        _window.AppWindow.Show(activate);
        if (activate) SetForegroundWindow(_hwnd);
        _late.Start();
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        _root.Loaded -= OnLoaded;
        CompositionTarget.Rendered += OnRendered;
    }

    private void OnRendered(object? sender, object args)
    {
        CompositionTarget.Rendered -= OnRendered;
        Reveal();
    }

    private void Reveal()
    {
        if (_revealed || _closed) return;
        _revealed = true;
        if (Dock != null) _stage.DockKey += Dock.TryHandleKey;
        _late.Stop();
        MakeRoom();
        Attribute(DwmCloak, 0);
    }

    private void MakeRoom()
    {
        if (!_revealed || _closed) return;
        _player.InsetLivePicture(_taken.Right, _taken.Bottom);
        _live.SetBrowsing(true, _taken.Right, _taken.Bottom);
    }

    private void OnPlayerState(PlayerState state)
    {
        // A small player has no room beside its picture.
        if (state is not (PlayerState.Expanded or PlayerState.Fullscreen)) Close();
    }

    private void OnStageChanged()
    {
        if (_closed) return;
        if (_stage.IsRetiring)
        {
            Close();
            return;
        }
        // An owned window stays when its owner is only hidden, as with the app minimized.
        var visible = IsWindowVisible(_stage.Hwnd);
        if (!visible && !_hidden)
        {
            _hidden = true;
            _hadFocus = GetForegroundWindow() == _hwnd;
            _window.AppWindow.Hide();
        }
        else if (visible && _hidden)
        {
            _hidden = false;
            Position();
            _window.AppWindow.Show(_hadFocus);
        }
        else if (visible) Position();
    }

    private void Position()
    {
        // A move to a screen of another scale sizes the window from inside the call.
        if (_positioning || !GetWindowRect(_stage.Hwnd, out var stage)) return;
        _positioning = true;
        try
        {
            var scale = Math.Max(96, GetDpiForWindow(_stage.Hwnd)) / 96d;
            int width = Math.Max(1, stage.Right - stage.Left), height = Math.Max(1, stage.Bottom - stage.Top);
            var at = ChannelListPlacement.For(width / scale, height / scale);
            // The guide needs room for both its channel column and its time lanes.
            var side = Dock == null ? at.Width * scale : Math.Max(at.Width * scale, width * .6);
            var left = at.Under ? 0 : width - Math.Min(width, (int)Math.Round(side));
            var top = at.Under ? (int)Math.Round(at.Y * scale) : 0;
            _frame.BorderThickness = at.Under ? new(0, 1, 0, 0) : new(1, 0, 0, 0);
            _frame.CornerRadius = at.Under ? new(16, 16, 0, 0) : new(0);
            Panel?.Fit(width / scale, height / scale);
            if (!GetWindowRect(_hwnd, out var now) || now.Left != stage.Left + left || now.Top != stage.Top + top || now.Right != stage.Right || now.Bottom != stage.Bottom)
                SetWindowPos(_hwnd, IntPtr.Zero, stage.Left + left, stage.Top + top, width - left, height - top, SwpNoZOrder | SwpNoActivate);
            var taken = at.Under ? (0d, (height - top) / (double)height) : ((width - left) / (double)width, 0d);
            if (taken == _taken) return;
            _taken = taken;
            MakeRoom();
        }
        finally { _positioning = false; }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _nativeClosed = true;
        Close();
    }

    internal void Close()
    {
        if (_closed) return;
        _closed = true;
        _late.Stop();
        CompositionTarget.Rendered -= OnRendered;
        _root.Loaded -= OnLoaded;
        _stage.ClearMenuDismissal(_dismiss);
        _stage.SurfaceChanged -= OnStageChanged;
        _player.StateChanged -= OnPlayerState;
        _window.Closed -= OnWindowClosed;
        var hadFocus = _shown && GetForegroundWindow() == _hwnd;
        if (Dock != null)
        {
            _stage.DockKey -= Dock.TryHandleKey;
            Dock.Dispose();
        }
        Panel?.Dispose();
        _player.InsetLivePicture(0, 0);
        _live.SetBrowsing(false);
        try { if (!_nativeClosed) _window.Close(); }
        finally
        {
            // Back to the controls, which kept the button that opened it; never from under another app.
            var foreground = GetForegroundWindow();
            if (hadFocus && !_stage.IsRetiring && _stage.Hwnd != IntPtr.Zero && (foreground == IntPtr.Zero || foreground == _hwnd || foreground == _stage.Hwnd || foreground == GetWindow(_stage.Hwnd, 4)))
                SetForegroundWindow(_stage.Hwnd);
            Closed?.Invoke();
        }
    }

    private void Attribute(int attribute, int value) => _ = DwmSetWindowAttribute(_hwnd, attribute, ref value, sizeof(int));

    private const int GwlpHwndParent = -8, GwlStyle = -16, GwlExStyle = -20;
    private const long WsExToolWindow = 0x80, WsExAppWindow = 0x40000;
    private const uint SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;
    private const int DwmNoTransitions = 3, DwmCloak = 13, DwmCorners = 33, DwmBorderColor = 34;
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
