using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

/// <summary>Keys for the schedule section, posted to the fixture's own window alone, and its open menus.</summary>
internal static partial class AdminTvScheduleNativeFixture
{
    /// <summary>The window is the one of this program that takes keys. No other program loses them.</summary>
    private static void Activate(Window window)
    {
        var host = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (GetAncestor(GetFocus(), 2) != host) SetActiveWindow(host);
    }

    /// <summary>A key on whatever has focus in the window. It never reaches another program.</summary>
    private static async Task KeyAsync(Window window, VirtualKey key, Func<bool> took, string label)
    {
        var host = WinRT.Interop.WindowNative.GetWindowHandle(window);
        Activate(window);
        await Until(() => GetAncestor(GetFocus(), 2) == host, "the window takes the keys");
        var target = GetFocus();
        // The arrows, Home and End are extended keys.
        nint extended = key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down or VirtualKey.Home or VirtualKey.End ? 0x01000001 : 1;
        PostMessageW(target, 0x0100, (nuint)(int)key, extended);
        PostMessageW(target, 0x0101, (nuint)(int)key, extended | unchecked((nint)0xC0000000u));
        await Task.Delay(80);
        await Until(took, key + ": " + label, 4000);
        await Task.Delay(60);
    }

    private static string FocusedId(FrameworkElement root) => FocusManager.GetFocusedElement(root.XamlRoot) is DependencyObject focused ? AutomationProperties.GetAutomationId(focused) : "";

    private static bool Under(DependencyObject? at, DependencyObject ancestor)
    {
        for (; at != null; at = VisualTreeHelper.GetParent(at)) if (ReferenceEquals(at, ancestor)) return true;
        return false;
    }

    private static T InPopup<T>(FrameworkElement root, string id) where T : FrameworkElement =>
        Popups(root).Select(popup => Find<T>(popup, id)).FirstOrDefault(found => found != null) ?? throw new InvalidOperationException("Not in an open menu: " + id);

    /// <summary>Ticks a line of an open menu, as a screen reader does.</summary>
    private static async Task ToggleAsync(FrameworkElement root, string id)
    {
        ((IToggleProvider)FrameworkElementAutomationPeer.CreatePeerForElement(InPopup<ToggleButton>(root, id)).GetPattern(PatternInterface.Toggle)).Toggle();
        await Task.Delay(80);
    }

    [DllImport("user32.dll")] private static extern nint GetFocus();
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint which);
    [DllImport("user32.dll")] private static extern nint SetActiveWindow(nint window);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, uint message, nuint key, nint position);
}
