using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Views.Admin.AdminUserResourceUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// How the settings that choose a subtitle track depend on each other in a device's rows (official <c>deviceOverrides.tsx</c>,
/// 592fda18): a language nothing would use is dimmed, a missing one is pointed out, and Always on asks for one first.
/// </summary>
public sealed partial class AdminDevicesPage
{
    /// <summary>
    /// The profile's behavior and language on this device: its override, else the value it inherits. An override that stores
    /// null is a choice of no language, so it is never replaced by the inherited one.
    /// </summary>
    private DeviceSubtitleSelection SubtitlesInEffect(ProfileTab tab, IReadOnlyDictionary<string, JsonElement> overrides)
    {
        string? Read(string key) => overrides.TryGetValue(key, out var row) ? AdminDevicePresentation.ValueString(row.Member("value"))
            : AdminDevicePresentation.Definition(key, _contractRevision) is { } definition
                ? AdminDevicePresentation.Inherited(definition, tab.Id, tab.Name, _values).Raw : null;
        return new(Read(DeviceSubtitleSettings.ModeKey), Read(DeviceSubtitleSettings.LanguageKey));
    }

    private static TextBlock SubtitleLanguageNote()
    {
        var note = Text(AppStrings.Get("settings.subtitles.chooseLanguageNote"), 13);
        note.LineHeight = 21; note.Margin = new(0, 4, 0, 0); note.Foreground = Brush("WarningLabelBrush");
        AutomationProperties.SetAutomationId(note, "DeviceSubtitleLanguageNote");
        return note;
    }

    /// <summary>Asks for the language Always on needs, then writes both. Closing the prompt leaves the behavior as it was and writes nothing.</summary>
    private async Task ChooseSubtitleLanguageAsync(MonitorAuthorityLease? owner, long revision, string profile, ComboBox behavior, string shown)
    {
        // Let the open list close first, then show the stored behavior again: nothing has changed yet.
        await Task.Yield();
        behavior.SelectedItem = behavior.Items.OfType<ComboBoxItem>().FirstOrDefault(x => (string)x.Tag == shown);
        bool Current() => TargetCurrent(owner, revision, profile);
        if (_subtitleBusy || !Current() || Session.Busy || Session.NeedsReview) return;
        var user = _device.Text("user_id"); var device = _device.Text("device_id");
        // Like the subtitle editors, the subtitle buttons wait until the prompt has closed and the read after its save has landed.
        SetSubtitleBusy(true);
        try
        {
            await _host.CustomDialogAsync(() => !Current() ? null : new ChooseSubtitleLanguageDialog([],
                    language => WriteAlwaysOnAsync(owner, revision, profile, user, device, language), Current,
                    () => Session.Error ?? AppStrings.Get("web.settings.device.saveFailed", fallback: "Couldn't save"),
                    // A write that may have reached the server locks the page until it is reloaded, so the prompt does not stay over it.
                    _ => Session.NeedsReview)
                {
                    XamlRoot = XamlRoot,
                },
                async dialog =>
                {
                    if (!((ChooseSubtitleLanguageDialog)dialog).Saved || !Current()) return;
                    _pendingFocus = "DeviceSetting_" + DeviceSubtitleSettings.ModeKey; _pendingState = FocusState.Programmatic;
                    await RefreshAfterWriteAsync(owner);
                },
                stillCurrent: Current);
        }
        finally { SetSubtitleBusy(false); }
    }

    private async Task WriteAlwaysOnAsync(MonitorAuthorityLease? owner, long revision, string profile, string user, string device, string language)
    {
        if (!TargetCurrent(owner, revision, profile)) throw new MonitorAuthorityRetiredException();
        // The page reports a refusal and the prompt stays open, as the official one does.
        var capabilities = await Session.ReadAsync("subtitle-writes", lease => _api.GroupCapabilitiesAsync(lease));
        if (!TargetCurrent(owner, revision, profile)) throw new MonitorAuthorityRetiredException();
        if (capabilities.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(Session.Error ?? "Could not check subtitle settings support.");
        if (!await Session.WriteAsync(lease => _api.SetDeviceAlwaysOnSubtitlesAsync(lease, user, profile, device, language, capabilities.Flag("settings_batch"),
                stored => ApplyOverrideChange(owner, user, rows => AdminDevicePresentation.UpsertOverride(rows, stored)))))
            throw new InvalidOperationException(Session.Error ?? "The subtitle language was not saved.");
    }
}
