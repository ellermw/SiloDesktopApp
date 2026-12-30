using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace SiloPlayer.Services.Companion;

/// <summary>Which corners of a companion window are round.</summary>
internal enum CompanionCorners { All, Start, Top }

/// <summary>
/// A window of the video for one part of the companion. Its native region is the part's own outline, so nothing square shows
/// around it, and it stays empty until the content was laid out once, so the part appears whole and in place. It is hidden and
/// shown again during a play instead of being built again.
/// </summary>
internal abstract class CompanionSurface : IDisposable
{
    private readonly Window _window;
    private readonly FrameworkElement _content;
    private readonly SubclassProc? _subclass;
    private readonly IntPtr _hwnd;
    private RectInt32 _bounds;
    private (int Width, int Height, int Radius, CompanionCorners Corners) _outline, _applied;
    private bool _laidOut, _nativeClosed;

    /// <param name="activates">False for a window that takes clicks without taking the keyboard from the video.</param>
    protected CompanionSurface(MpvVideoWindow owner, FrameworkElement content, string title, bool activates)
    {
        Owner = owner;
        _content = content;
        _window = new Window { Content = content, Title = "Silo Desktop Player — " + title };
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        SetWindowLongPtrW(_hwnd, -8, owner.Hwnd);
        if (_window.AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
        }
        // As the player's menus: a tool window without the classic frame a presenter can retain.
        var extended = (GetWindowLongPtrW(_hwnd, -20).ToInt64() | 0x80 | (activates ? 0 : 0x08000000L)) & ~0x00060301L;
        SetWindowLongPtrW(_hwnd, -20, new IntPtr(extended));
        SetWindowLongPtrW(_hwnd, -16, new IntPtr(GetWindowLongPtrW(_hwnd, -16).ToInt64() & ~0x00C40000L));
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0237);
        var noBorder = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE; XAML supplies the outline.
        DwmSetWindowAttribute(_hwnd, 34, ref noBorder, sizeof(int));
        var still = 1; // DWMWA_TRANSITIONS_FORCEDISABLED: it opens where it stays.
        DwmSetWindowAttribute(_hwnd, 3, ref still, sizeof(int));
        SetWindowRgn(_hwnd, CreateRectRgn(0, 0, 0, 0), false);
        if (!activates)
        {
            _subclass = WindowProc;
            if (!SetWindowSubclass(_hwnd, _subclass, 1, 0)) throw new Win32Exception();
        }
        _window.Closed += OnClosed;
        content.Loaded += OnLoaded;
    }

    protected MpvVideoWindow Owner { get; }
    internal bool Shown { get; private set; }
    internal bool Closed => _nativeClosed;
    internal bool IsForeground => GetForegroundWindow() == _hwnd;

    /// <summary>The window that owns the video: with it, every window of the player.</summary>
    internal static IntPtr OwnerOf(IntPtr video) => GetWindow(video, 4) is var owner && owner != IntPtr.Zero ? owner : video;

    /// <summary>The video's frame in screen pixels, and its scale.</summary>
    protected bool TryGetVideo(out RectInt32 video, out double scale)
    {
        video = default; scale = 1;
        if (Owner.Hwnd == IntPtr.Zero || !GetWindowRect(Owner.Hwnd, out var rect)) return false;
        video = new RectInt32(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        scale = Math.Max(96, GetDpiForWindow(Owner.Hwnd)) / 96d;
        return video.Width > 0 && video.Height > 0;
    }

    /// <summary>Puts the window where the part belongs over the video of this moment.</summary>
    internal abstract void Place();

    protected void Move(RectInt32 bounds)
    {
        if (_nativeClosed || bounds.Equals(_bounds)) return;
        _bounds = bounds;
        _window.AppWindow.MoveAndResize(bounds);
    }

    /// <summary>Cuts the window to its rounded outline, in pixels from its own corner.</summary>
    protected void Outline(int width, int height, int radius, CompanionCorners corners)
    {
        _outline = (Math.Max(1, width), Math.Max(1, height), radius, corners);
        ApplyOutline();
    }

    private void ApplyOutline()
    {
        if (_nativeClosed || !_laidOut || _outline.Width == 0 || _outline == _applied) return;
        var (width, height, radius, corners) = _outline;
        var diameter = 2 * radius;
        // Corners at an edge of the video are square: the round ones there lie outside the window.
        var region = CreateRoundRectRgn(0, 0, width + 1 + (corners == CompanionCorners.Start ? diameter : 0),
            height + 1 + (corners == CompanionCorners.Top ? diameter : 0), diameter, diameter);
        if (region == IntPtr.Zero) return;
        if (SetWindowRgn(_hwnd, region, true) == 0) DeleteObject(region);
        else _applied = _outline;
    }

    /// <param name="activate">Also takes the keyboard. Only for an action of the viewer in the player.</param>
    internal void Show(bool activate)
    {
        if (_nativeClosed) return;
        Place();
        if (!Shown || activate) _window.AppWindow.Show(activate);
        Shown = true;
    }

    internal void Hide()
    {
        if (!Shown || _nativeClosed) return;
        Shown = false;
        _window.AppWindow.Hide();
    }

    /// <summary>Gives the keyboard back to the video.</summary>
    internal void ReturnToVideo()
    {
        if (Owner.Hwnd != IntPtr.Zero) SetForegroundWindow(Owner.Hwnd);
    }

    protected virtual void OnLaidOut() { }
    protected virtual void OnNativeClosed() { }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        _laidOut = true;
        OnLaidOut();
        ApplyOutline();
    }

    private IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, nuint id, nuint data) =>
        message == 0x0021 /* WM_MOUSEACTIVATE */ ? new IntPtr(3) /* MA_NOACTIVATE */ : DefSubclassProc(hwnd, message, wParam, lParam);

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _nativeClosed = true;
        Shown = false;
        _window.Closed -= OnClosed;
        OnNativeClosed();
    }

    public virtual void Dispose()
    {
        _content.Loaded -= OnLoaded;
        if (_nativeClosed) return;
        if (_subclass != null) RemoveWindowSubclass(_hwnd, _subclass, 1);
        _window.Closed -= OnClosed;
        _window.Close();
        _nativeClosed = true;
        Shown = false;
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr SubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, nuint id, nuint data);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
