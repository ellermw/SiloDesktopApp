using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

internal static partial class EpisodeOrderDialogNativeFixture
{
    // Post only to the owned fixture window. No global keyboard or pointer input.
    [DllImport("user32.dll", EntryPoint = "GetFocus")]
    private static extern nint ArrangerGetFocus();
    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static extern uint ArrangerGetWindowThreadProcessId(nint target, out uint process);
    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ArrangerPostMessage(nint target, uint message, nuint parameter, nint flags);
    [DllImport("user32.dll", EntryPoint = "GetKeyboardState")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ArrangerGetKeyboardState([Out] byte[] keys);
    [DllImport("user32.dll", EntryPoint = "SetKeyboardState")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ArrangerSetKeyboardState(byte[] keys);

    private static nint ArrangerKeyTarget()
    {
        var target = ArrangerGetFocus();
        ArrangerGetWindowThreadProcessId(target, out var process);
        Check(target != 0 && process == (uint)Environment.ProcessId, "Arranger keyboard target is outside the fixture process.");
        return target;
    }

    private static bool ArrangerContains(DependencyObject root, object? item)
    {
        for (var node = item as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
            if (ReferenceEquals(node, root)) return true;
        return false;
    }

    private static async Task ArrangerFocusAsync(Control control)
    {
        await Until(() => control.IsLoaded && control.IsEnabled && control.IsTabStop &&
            (ReferenceEquals(FocusManager.GetFocusedElement(control.XamlRoot), control) ||
                control.Focus(FocusState.Keyboard) && ReferenceEquals(FocusManager.GetFocusedElement(control.XamlRoot), control)),
            "keyboard focus on " + Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(control));
    }

    private static async Task ArrangerKeyAsync(Control control, VirtualKey key, VirtualKey modifier = VirtualKey.None)
    {
        await ArrangerFocusAsync(control);
        var target = ArrangerKeyTarget();
        var systemKey = modifier == VirtualKey.Menu;
        var original = new byte[256];
        var modified = modifier != VirtualKey.None;
        if (modified)
        {
            Check(ArrangerGetKeyboardState(original), "Could not read the fixture thread's keyboard state.");
            var keys = (byte[])original.Clone();
            keys[(int)modifier] |= 0x80;
            Check(ArrangerSetKeyboardState(keys), "Could not set the fixture thread's modifier state.");
        }

        var delivered = false;
        void Arrived(object sender, KeyRoutedEventArgs args)
        {
            if (args.Key == key) delivered = true;
        }
        control.PreviewKeyDown += Arrived;
        try
        {
            Check(ArrangerPostMessage(target, systemKey ? 0x0104u : 0x0100u, (nuint)key, systemKey ? 0x20000001 : 1)
                && ArrangerPostMessage(target, systemKey ? 0x0105u : 0x0101u, (nuint)key,
                    unchecked((nint)(systemKey ? 0xE0000001u : 0xC0000001u))), "Could not post a key to the fixture window.");
            await Until(() => delivered || systemKey && Desc<ComboBox>(control.XamlRoot.Content)
                .Any(combo => combo.IsDropDownOpen), $"native {modifier}+{key} on {Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(control)}");
            await Task.Delay(30);
        }
        finally
        {
            control.PreviewKeyDown -= Arrived;
            if (modified) ArrangerSetKeyboardState(original);
        }
    }

    private static async Task ArrangerTextAsync(TextBox input, string value)
    {
        await ArrangerKeyAsync(input, VirtualKey.Home);
        input.SelectAll();
        var hwnd = ArrangerKeyTarget();
        foreach (var character in value)
            Check(ArrangerPostMessage(hwnd, 0x0102, character, 1), "Could not post text to the owned rename field.");
        await Until(() => input.Text == value, "posted characters in rename field");
    }
}
