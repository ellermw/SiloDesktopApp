using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Views;

/// <summary>
/// Your Devices: subtitle brightness for one device (official <c>DeviceSettings</c>, #5994). Listed only on a server at
/// settings revision 32 or newer, through the device definitions. Change brightness opens the shared dialog; Save
/// writes this device's row, and Reset, offered only when the device has its own row, clears it.
/// </summary>
public sealed partial class SettingsPage
{
    /// <summary>
    /// Official #5994 <c>DeviceSettings</c>: when the device's settings cannot be read, say why (a timeout reads as the
    /// server not answering) and offer Retry instead of leaving the device without controls.
    /// </summary>
    private Border DeviceSettingsLoadError(Exception error, int generation, Func<Task> reload)
    {
        var surface = SettingsSurface();
        var stack = (StackPanel)surface.Child;
        stack.Spacing = 12;
        var text = new TextBlock { Text = ViewModels.IssuesPageGate.ErrorText(error), FontSize = 14, TextWrapping = TextWrapping.Wrap, Foreground = PrimaryBrush() };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(text, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        stack.Children.Add(text);
        var retry = new Button
        {
            Content = L("common.retry", "Retry"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Style = (Style)Application.Current.Resources["OutlineButtonStyle"],
        };
        retry.Click += async (_, _) =>
        {
            if (generation != _deviceDetailGeneration) return;
            retry.IsEnabled = false;
            await reload();
        };
        stack.Children.Add(retry);
        return surface;
    }

    private void AddDeviceBrightnessButton(Border group, SettingsApi api, UserDevice device,
        IReadOnlyDictionary<string, ContractEffectiveSettingEntry> values, DeviceSettingDefinition definition, Action<int> changeWrites)
    {
        var key = definition.Key;
        var row = SettingsRow(definition.Label, definition.Description, out var controls);
        AddChangedHereIndicator(row, controls, api, device, values, key, changeWrites);
        var button = new Button { Content = L("web.settings.device.changeBrightness", "Change brightness") };
        button.Click += async (_, _) =>
        {
            // Official: the dialog opens only once the device's value has loaded.
            if (!values.TryGetValue(key, out var entry)) return;
            var context = api.CaptureContext();
            var deviceRow = string.Equals(entry.Scope, "profile_device", StringComparison.OrdinalIgnoreCase);
            var dialog = new SubtitleBrightnessDialog(
                L("settingsManifest.playback.subtitle_brightness.label", "Subtitle brightness"),
                SubtitleBrightness.Parse(entry.Value),
                value => api.SetContractSettingValueAsync(context, key, "profile_device", value.ToWire(), device.DeviceId, device.ProfileId),
                deviceRow
                    ? async () =>
                    {
                        // An override already gone (404) means the reset is done.
                        try { await api.DeleteContractSettingValueAsync(context, key, "profile_device", device.DeviceId, device.ProfileId); }
                        catch (ApiException ex) when (ex.StatusCode == 404) { }
                    }
                    : null,
                L("web.settings.device.saveFailed", "Couldn't save"),
                L("web.settings.device.settingResetFailed", "Couldn't reset"))
            {
                XamlRoot = XamlRoot,
            };
            await dialog.ShowAsync();
            if (dialog.Changed && api.IsCurrentContext(context)
                && (DevicesContentHost.Visibility == Visibility.Visible || DevicesPanel.Visibility == Visibility.Visible))
                await LoadDevicesAsync();
        };
        controls.Children.Add(button);
        ((StackPanel)group.Child).Children.Add(row);
    }
}
