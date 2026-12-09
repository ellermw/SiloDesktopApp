using System.Text.Json;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Views.Admin.AdminUserResourceUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// A profile's subtitle brightness override on one device (official #5994 <c>AdminSubtitleBrightnessDialog</c>): the shared
/// brightness dialog, starting from the override or, without one, from what the device inherits. Save writes the whole
/// value as the device override; Reset is offered only for an existing override. Only on a server whose settings contract
/// has the key (revision 32).
/// </summary>
public sealed partial class AdminDevicesPage
{
    private const string SubtitleBrightnessKey = SubtitlePreferences.BrightnessKey;

    private async Task EditBrightnessAsync(string profile)
    {
        if (_subtitleBusy || !Supports(SubtitleBrightnessKey)) return;
        var owner = Session.Owner; var revision = _detailRevision; var user = _device.Text("user_id"); var device = _device.Text("device_id");
        // Like the subtitle editor, the subtitle buttons wait until the dialog has closed and the read after its save has landed: a press
        // made before then would belong to the detail that read replaces and open nothing.
        SetSubtitleBusy(true);
        try
        {
            await _host.CustomDialogAsync(() =>
            {
                if (!TargetCurrent(owner, revision, profile) || !Supports(SubtitleBrightnessKey)) return null;
                var current = DeviceOverrides.FirstOrDefault(x => x.Text("profile_id") == profile && x.Text("key") == SubtitleBrightnessKey);
                var isOverride = current.ValueKind == JsonValueKind.Object;
                SubtitleBrightness value;
                if (isOverride && current.Member("value") is { } stored) value = SubtitleBrightness.Parse(stored);
                else
                {
                    var profileName = Tabs().FirstOrDefault(x => x.Id == profile)?.Name ?? profile;
                    value = AdminDevicePresentation.Definition(SubtitleBrightnessKey) is { } definition
                        ? SubtitleBrightness.Parse(AdminDevicePresentation.Inherited(definition, profile, profileName, _values).Raw)
                        : SubtitleBrightness.Default;
                }
                return new SubtitleBrightnessDialog(T("web.admin.devices.subtitleBrightnessTitle"), value,
                    next => WriteBrightnessAsync(owner, revision, profile, user, device, next),
                    isOverride ? () => ResetBrightnessAsync(owner, revision, profile, user, device) : null)
                {
                    XamlRoot = XamlRoot,
                };
            },
            async dialog =>
            {
                if (((SubtitleBrightnessDialog)dialog).Changed && TargetCurrent(owner, revision, profile)) await RefreshAfterWriteAsync(owner);
            },
            stillCurrent: () => TargetCurrent(owner, revision, profile));
        }
        finally { SetSubtitleBusy(false); }
    }

    private async Task WriteBrightnessAsync(MonitorAuthorityLease? owner, long revision, string profile, string user, string device, SubtitleBrightness value)
    {
        if (!TargetCurrent(owner, revision, profile)) throw new MonitorAuthorityRetiredException();
        if (!Supports(SubtitleBrightnessKey)) throw new InvalidOperationException("Setting is unavailable");
        using var typed = JsonDocument.Parse(value.ToJson());
        // A refusal is reported by the page and leaves the dialog open with the edit, as the official dialog does.
        if (!await Session.WriteAsync(async lease =>
        {
            var stored = await _api.SetDeviceSettingAsync(lease, user, profile, device, SubtitleBrightnessKey, typed.RootElement);
            ApplyOverrideChange(owner, user, rows => AdminDevicePresentation.UpsertOverride(rows, stored));
        })) throw new InvalidOperationException(Session.Error ?? "The brightness was not saved.");
    }

    private async Task ResetBrightnessAsync(MonitorAuthorityLease? owner, long revision, string profile, string user, string device)
    {
        if (!TargetCurrent(owner, revision, profile)) throw new MonitorAuthorityRetiredException();
        if (!Supports(SubtitleBrightnessKey)) throw new InvalidOperationException("Setting is unavailable");
        if (!await Session.WriteAsync(async lease =>
        {
            await _api.DeleteDeviceSettingAsync(lease, user, profile, device, SubtitleBrightnessKey);
            ApplyOverrideChange(owner, user, rows => AdminDevicePresentation.RemoveOverride(rows, profile, device, SubtitleBrightnessKey));
        })) throw new InvalidOperationException(Session.Error ?? "The override was not reset.");
    }
}
