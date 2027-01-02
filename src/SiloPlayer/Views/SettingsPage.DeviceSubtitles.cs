using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Views;

/// <summary>
/// Your Devices: how the settings that choose a subtitle track depend on each other (official <c>DeviceSettingGroups</c>,
/// 592fda18). A language nothing would use is dimmed, a missing one is pointed out, and Always on asks for one first.
/// </summary>
public sealed partial class SettingsPage
{
    /// <summary>What applies on the device. A setting the server did not send stays unknown, so it neither dims nor asks.</summary>
    private static DeviceSubtitleSelection DeviceSubtitlesInEffect(IReadOnlyDictionary<string, ContractEffectiveSettingEntry> values)
    {
        string? Read(string key) => values.TryGetValue(key, out var entry) ? DeviceSettingDefinition.Scalar(entry.Value) : null;
        return new(Read(DeviceSubtitleSettings.ModeKey), Read(DeviceSubtitleSettings.LanguageKey));
    }

    private static void AddSubtitleLanguageNote(StackPanel copy, StackPanel controls)
    {
        var note = new TextBlock
        {
            Text = L("settings.subtitles.chooseLanguageNote", "Choose a preferred subtitle language. Without one, only forced subtitles can appear."),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["WarningLabelBrush"],
        };
        AutomationProperties.SetAutomationId(note, "DeviceSubtitleLanguageNote");
        // Under the label and the description, above where the value comes from.
        copy.Children.Insert(Math.Min(2, copy.Children.Count), note);
        foreach (var editor in controls.Children.OfType<ComboBox>()) AutomationProperties.GetDescribedBy(editor).Add(note);
    }

    /// <summary>Asks for the language Always on needs and saves both for this device. Returns whether the device must be read again.</summary>
    private async Task<bool> ChooseDeviceSubtitleLanguageAsync(SettingsApi api, UserDevice device, ApiRequestContext context,
        int generation, IReadOnlyList<string> suggestions, Action<int> changeWrites)
    {
        bool Current() => generation == _deviceDetailGeneration && api.IsCurrentContext(context);
        if (!Current() || XamlRoot == null) return false;
        var reconcile = false;
        var dialog = new ChooseSubtitleLanguageDialog(suggestions, async language =>
        {
            try { await api.SaveDeviceAlwaysOnSubtitlesAsync(context, device, language); }
            catch (Exception error) when (!SettingSaveReconciler.IsDefinitiveRejection(error))
            {
                reconcile = true;
                throw;
            }
        }, () => !reconcile && Current(), L("web.settings.device.saveFailed", "Couldn't save"))
        {
            XamlRoot = XamlRoot,
        };
        // WinUI refuses a second dialog while another is open. Nothing was asked then, and nothing is written.
        changeWrites(1);
        try { await dialog.ShowAsync(); }
        catch (System.Runtime.InteropServices.COMException) { return false; }
        finally { changeWrites(-1); }
        // Even a failed save may have reached the server, so show what it holds.
        return dialog.Attempted && Current();
    }
}
