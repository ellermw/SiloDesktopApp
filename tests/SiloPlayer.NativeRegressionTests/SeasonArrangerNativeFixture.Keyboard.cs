using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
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
    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint ArrangerMapVirtualKey(uint key, uint mode);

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
        await Until(() => control.IsLoaded && control.IsEnabled &&
            (ReferenceEquals(FocusManager.GetFocusedElement(control.XamlRoot), control) ||
                control.IsTabStop && control.Focus(FocusState.Keyboard) &&
                    ReferenceEquals(FocusManager.GetFocusedElement(control.XamlRoot), control)),
            "keyboard focus on " + Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(control));
    }

    private static async Task ArrangerKeyAsync(Control control, VirtualKey key, VirtualKey modifier = VirtualKey.None,
        Func<bool>? handled = null)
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
            if (modified) Post(modifier, systemKey, down: true);
            Post(key, systemKey, down: true);
            Post(key, systemKey, down: false);
            await Until(() => delivered || handled?.Invoke() == true,
                $"native {modifier}+{key} on {Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(control)}");
            await Task.Delay(30);
        }
        finally
        {
            control.PreviewKeyDown -= Arrived;
            if (modified)
            {
                Post(modifier, systemKey, down: false);
                ArrangerSetKeyboardState(original);
            }
        }
        if (modified) await Task.Delay(30);

        void Post(VirtualKey value, bool system, bool down)
        {
            var message = (system ? 0x0104u : 0x0100u) + (down ? 0u : 1u);
            var scan = ArrangerMapVirtualKey((uint)value, 4);
            var flags = 1u | (scan & 0xff) << 16 | (scan > 0xff ? 0x01000000u : 0u)
                | (system ? 0x20000000u : 0u) | (down ? 0u : 0xC0000000u);
            Check(ArrangerPostMessage(target, message, (nuint)value, unchecked((nint)flags)),
                "Could not post a key to the fixture window.");
        }
    }

    private static async Task ArrangerTextAsync(TextBox input, string value)
    {
        await ArrangerKeyAsync(input, VirtualKey.A, VirtualKey.Control, () => input.SelectionLength == input.Text.Length);
        await Until(() => input.SelectionLength == input.Text.Length, "Ctrl+A selects the current season name");
        var hwnd = ArrangerKeyTarget();
        foreach (var character in value)
            Check(ArrangerPostMessage(hwnd, 0x0102, character, 1), "Could not post text to the owned rename field.");
        await Until(() => input.Text == value, "posted characters in rename field");
    }

    private static async Task CheckArrangerTabCycleAsync(ContentDialog dialog, Control start, params string[] expected)
    {
        await ArrangerFocusAsync(start);
        var root = dialog.XamlRoot;
        var visited = new HashSet<Control>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var step = 0; step < 80 && FocusManager.GetFocusedElement(root) is Control current && visited.Add(current); step++)
        {
            Check(ArrangerContains(dialog, current), "Tab moved focus behind the arranger dialog.");
            ids.Add(AutomationProperties.GetAutomationId(current));
            ids.Add(current.Name);
            await ArrangerKeyAsync(current, VirtualKey.Tab,
                handled: () => !ReferenceEquals(FocusManager.GetFocusedElement(root), current));
            await Until(() => !ReferenceEquals(FocusManager.GetFocusedElement(root), current), "Tab advances within the arranger");
        }
        Check(ReferenceEquals(FocusManager.GetFocusedElement(root), start), "Tab did not wrap inside the arranger.");
        var missing = expected.Where(id => !ids.Contains(id)).ToArray();
        Check(missing.Length == 0, "Tab did not reach: " + string.Join(", ", missing));
    }
}
