using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Views;

/// <summary>Official #5994: Your Devices subtitle brightness (Change brightness, the dialog, Save and Reset).</summary>
internal static partial class SubtitlePreferencesNativeFixture
{
    private static UserDevice BrightnessDevice() => new()
    {
        DeviceId = "brightness-device", DeviceName = "Fixture PC", DevicePlatform = "Windows", IsCurrentDevice = true,
    };

    private static async Task<StackPanel> LoadBrightnessDeviceAsync(SettingsPage page, StackPanel host, int width)
    {
        // A host of the test's own beside the page: the Devices tab stays closed, so nothing reloads the list under it.
        if (host.Parent == null) ((Panel)page.Parent).Children.Add(host);
        host.Width = width;
        Func<Task>? reload = null;
        reload = () => InvokeAsync(page, "LoadDeviceDetailAsync", BrightnessDevice(), host, reload!, (Action<int>)(_ => { }), (Action<bool>)(_ => { }));
        await reload();
        host.UpdateLayout();
        await WaitAsync(() => !Descendants<ProgressRing>(host).Any(ring => ring.IsActive));
        return host;
    }

    private static void Resize(StackPanel host, int width) { host.Width = width; host.UpdateLayout(); }

    private static Button? ChangeBrightnessButton(StackPanel host) =>
        Descendants<Button>(host).FirstOrDefault(button => Equals(button.Content, "Change brightness"));

    private static async Task CheckDeviceBrightnessAbsentAsync(SettingsPage page)
    {
        var host = new StackPanel();
        try
        {
            await LoadBrightnessDeviceAsync(page, host, 1440);
            Require(Descendants<TextBlock>(host).Any(text => text.Text == "Subtitle appearance"), "revision 31 Your Devices lists the device's subtitle settings");
            Require(ChangeBrightnessButton(host) == null && !Descendants<TextBlock>(host).Any(text => text.Text == "Subtitle brightness"),
                "revision 31 Your Devices has no brightness row");
        }
        finally { ((Panel)page.Parent).Children.Remove(host); }
    }

    private static async Task CheckDeviceBrightnessAsync(SettingsPage page, BrightnessServer server)
    {
        server.Profile = new(90, 100, 60); server.Device = null;
        var host = new StackPanel();
        try { await CheckDeviceBrightnessStepsAsync(page, server, host); }
        finally { ((Panel)page.Parent).Children.Remove(host); }
    }

    private static async Task CheckDeviceBrightnessStepsAsync(SettingsPage page, BrightnessServer server, StackPanel host)
    {
        // The device's settings failing to load explain it and offer Retry.
        server.FailDeviceEffective = true;
        await LoadBrightnessDeviceAsync(page, host, 1440);
        Require(Descendants<TextBlock>(host).Any(text => text.Text == "Something went wrong while loading it. Try again in a moment."), "a failed device read explains itself");
        var retry = Descendants<Button>(host).Single(button => Equals(button.Content, "Retry"));
        await CaptureAsync((FrameworkElement)VisualTreeHelper.GetParent(VisualTreeHelper.GetParent(retry)!)!, "brightness-device-load-error-1440.png");
        server.FailDeviceEffective = false;
        new ButtonAutomationPeer(retry).Invoke();
        await WaitAsync(() => ChangeBrightnessButton(host) != null);
        host.UpdateLayout();

        var button = ChangeBrightnessButton(host);
        Require(button != null && Descendants<TextBlock>(host).Any(text => text.Text == "Subtitle brightness"), "revision 32 Your Devices offers Change brightness");
        // The Subtitles group: the row, its description and the Change brightness button.
        var row = (FrameworkElement)VisualTreeHelper.GetParent(VisualTreeHelper.GetParent(button)!)!;
        var group = VisualTreeHelper.GetParent(VisualTreeHelper.GetParent(row)!) as FrameworkElement ?? row;
        await CaptureAsync(group, "brightness-device-group-1440.png");
        Resize(host, 460);
        await CaptureAsync(group, "brightness-device-group-460.png");
        Resize(host, 1440);

        // The profile value shows; no device row means no Reset.
        var (dialog, showing) = await OpenDeviceBrightnessAsync(page, button!);
        try
        {
            NumberBox Box(SubtitleDynamicRange range) => Descendants<NumberBox>(dialog).Single(box => box.Name == "Brightness" + range + "Box");
            Require(Box(SubtitleDynamicRange.Sdr).Value == 90 && Box(SubtitleDynamicRange.Hdr).Value == 100 && Box(SubtitleDynamicRange.DolbyVision).Value == 60,
                "the dialog shows the device's resolved value");
            Require(string.IsNullOrEmpty(dialog.PrimaryButtonText) && dialog.SecondaryButtonText == "Save", "no Reset without a device row");
            await WaitAsync(() => Descendants<Button>(dialog).Any(button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button) == "Close" && button.ActualWidth > 0));
            if (Descendants<Border>(dialog).FirstOrDefault(border => border.Name == "BackgroundElement") is { } surface)
                await CaptureAsync(surface, "brightness-device-dialog.png");

            // Nothing changed: Save closes without a write.
            server.Writes.Clear();
            Invoke(dialog, "Save");
            await showing.WaitAsync(TimeSpan.FromSeconds(5));
            Require(server.Writes.Count == 0 && !dialog.Changed, "an unchanged Save writes nothing");
        }
        finally { dialog.Hide(); }

        // An edit is saved as the whole value to this device's row only.
        (dialog, showing) = await OpenDeviceBrightnessAsync(page, button!);
        try
        {
            var hdr = Descendants<NumberBox>(dialog).Single(box => box.Name == "BrightnessHdrBox");
            hdr.Value = 5;
            Require(hdr.Value == SubtitleBrightness.Minimum && dialog.Draft == new SubtitleBrightness(90, 10, 60), "the dialog keeps the 10% floor: " + dialog.Draft);
            hdr.Value = 55;
            server.Writes.Clear(); server.Seen.Clear();
            Invoke(dialog, "Save");
            await showing.WaitAsync(TimeSpan.FromSeconds(5));
            Require(dialog.Changed && server.Writes.SequenceEqual(["PUT playback.subtitle_brightness profile_device"])
                && server.Seen.Any(row => row.StartsWith("PUT ") && row.Contains("device_id=brightness-device"))
                && server.Device == new SubtitleBrightness(90, 55, 60) && server.Profile == new SubtitleBrightness(90, 100, 60),
                "Save writes the whole value to this device's row: " + string.Join(", ", server.Seen));
        }
        finally { dialog.Hide(); }

        // With a device row, Reset clears it.
        await LoadBrightnessDeviceAsync(page, host, 1440);
        (dialog, showing) = await OpenDeviceBrightnessAsync(page, ChangeBrightnessButton(host)!);
        try
        {
            Require(dialog.PrimaryButtonText == "Reset" && Descendants<NumberBox>(dialog).Single(box => box.Name == "BrightnessHdrBox").Value == 55,
                "a device row shows its value and offers Reset");
            if (Descendants<Border>(dialog).FirstOrDefault(border => border.Name == "BackgroundElement") is { } surface)
                await CaptureAsync(surface, "brightness-device-dialog-reset.png");
            server.Writes.Clear();
            await InvokeAsync(dialog, "SubmitAsync", Field<Func<Task>>(dialog, "_reset"), "Couldn't reset");
            await showing.WaitAsync(TimeSpan.FromSeconds(5));
            Require(server.Writes.SequenceEqual(["DELETE playback.subtitle_brightness profile_device"]) && server.Device == null && server.Profile != null,
                "Reset clears only this device's row: " + string.Join(", ", server.Writes));
        }
        finally { dialog.Hide(); }
        Program.Log("PASS: subtitle brightness Your Devices: Change brightness, values, 10% floor, unchanged Save, device-row Save, Reset only with a device row.");
    }

    private static async Task<(SubtitleBrightnessDialog Dialog, Task Showing)> OpenDeviceBrightnessAsync(SettingsPage page, Button button)
    {
        new ButtonAutomationPeer(button).Invoke();
        SubtitleBrightnessDialog? dialog = null;
        await WaitAsync(() => (dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot)
            .Select(popup => popup.Child as SubtitleBrightnessDialog ?? (popup.Child == null ? null : Descendants<SubtitleBrightnessDialog>(popup.Child).FirstOrDefault()))
            .FirstOrDefault(found => found != null)) != null);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog!.Closed += (_, _) => closed.TrySetResult();
        await Task.Delay(150);
        return (dialog, closed.Task);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
}
