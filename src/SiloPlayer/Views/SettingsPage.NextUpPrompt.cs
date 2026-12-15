using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views;

/// <summary>
/// Show Next Up combines the lead time and, from settings revision 33, Off.
/// Playback and Your Devices use the same choices (official #4503).
/// </summary>
public sealed partial class SettingsPage
{
    private static string NextUpPromptChoiceLabel(int seconds)
    {
        var (key, count) = NextUpPromptTiming.LabelKey(seconds);
        return count is { } n
            ? AppStrings.Get(key, Args(("count", n), ("count_text", n.ToString(AppStrings.FormatCulture))),
                NextUpPromptTiming.EnglishLabel(seconds))
            : AppStrings.Get(key, fallback: NextUpPromptTiming.EnglishLabel(seconds));
    }

    private static void PopulateNextUpChoices(ComboBox combo, bool offerOff, bool enabled, int seconds)
    {
        combo.Items.Clear();
        if (offerOff) combo.Items.Add(new ComboBoxItem { Tag = NextUpPromptTiming.Off, Content = L("settings.off", "Off") });
        foreach (var time in NextUpPromptTiming.Choices)
            combo.Items.Add(new ComboBoxItem { Tag = time.ToString(System.Globalization.CultureInfo.InvariantCulture), Content = NextUpPromptChoiceLabel(time) });
        var tag = enabled ? seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) : NextUpPromptTiming.Off;
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == tag);
        combo.PlaceholderText = combo.SelectedItem is null ? NextUpPromptChoiceLabel(seconds) : "";
    }

    private void BuildNextUpPromptChoices()
    {
        var previous = _refreshingInlineChoices;
        _refreshingInlineChoices = true;
        try
        {
            var current = ViewModel.NextUpPrompt;
            NextUpPromptComboBox.IsEnabled = current != null;
            if (current != null) PopulateNextUpChoices(NextUpPromptComboBox, current.SupportsOff, current.Enabled, current.Seconds);
        }
        finally { _refreshingInlineChoices = previous; }
    }

    private async void NextUpPromptComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingInlineChoices || _suppressEvents || !NextUpPromptComboBox.IsEnabled || ViewModel.NextUpPrompt is null) return;
        if (NextUpPromptComboBox.SelectedItem is ComboBoxItem { Tag: string tag })
            await ViewModel.SaveNextUpPromptAsync(tag);
    }

    private void AddDeviceNextUpRow(Border group, SettingsApi api, UserDevice device,
        IReadOnlyDictionary<string, ContractEffectiveSettingEntry> values, DeviceSettingDefinition definition,
        Func<Task> reload, Action<int> changeWrites)
    {
        var owner = api.CaptureSettingsContext();
        var generation = _deviceDetailGeneration;
        var time = values[NextUpPromptTiming.SettingKey];
        var enabled = values.GetValueOrDefault(NextUpPromptTiming.EnabledKey);
        var writable = enabled != null && enabled.Value.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False &&
            DeviceSettingDisplay.CanWrite(enabled) && DeviceSettingDisplay.CanWrite(time);
        var overrides = NextUpPromptTiming.Keys(true).Where(key => NextUpPromptTiming.OverridesDevice(values.GetValueOrDefault(key))).ToHashSet();
        var title = L("settings.nextUp.title", "Show Next Up");
        var row = SettingsRow(title, L("settingsManifest.playback.next_up_prompt_seconds.description", definition.Description), out var controls);
        row.Tag = "device-value-row";
        var copy = (StackPanel)row.Children[0];
        var prompt = new ComboBox { MinWidth = 220, IsEnabled = writable };
        AutomationProperties.SetName(prompt, title);
        PopulateNextUpChoices(prompt, true, enabled?.Value.ValueKind != System.Text.Json.JsonValueKind.False, NextUpPromptTiming.Parse(time.Value));
        var busy = false;
        async Task ChooseAsync(string? choice)
        {
            bool Current() => generation == _deviceDetailGeneration && api.IsCurrentSettingsContext(owner);
            if (busy || !writable || !Current()) return;
            busy = true;
            changeWrites(1);
            SetSettingsEnabled(row, false);
            try { await api.SaveNextUpChoiceAsync(owner, true, choice, overrides, device); }
            catch (Exception ex) { if (Current()) Toast($"Could not save {title}: {ex.DisplayMessage()}", error: true); }
            finally
            {
                changeWrites(-1);
                if (Current() && group.Parent is StackPanel) await reload();
                busy = false;
            }
        }
        prompt.SelectionChanged += async (_, _) =>
        {
            if (prompt.SelectedItem is ComboBoxItem { Tag: string choice }) await ChooseAsync(choice);
        };
        controls.Children.Add(prompt);
        var ownerLabel = !string.IsNullOrWhiteSpace(device.ProfileName) && device.ProfileId != owner.Request.ProfileId
            ? $"{device.ProfileName}'s" : "your";
        if (overrides.Count > 0)
        {
            copy.Children.Add(SecondaryText(L("web.settings.deviceSettingGroups.changedHere", "Changed here")));
            var reset = new Button { Content = $"Use {ownerLabel} setting", FontSize = 12, IsEnabled = writable };
            reset.Click += async (_, _) => await ChooseAsync(null);
            copy.Children.Add(reset);
        }
        else if (DeviceSettingDisplay.InheritedSource(enabled?.Source == "profile" ? enabled : time, ownerLabel) is { } inherited)
            copy.Children.Add(SecondaryText(inherited));
        ((StackPanel)group.Child).Children.Add(row);
    }
}
