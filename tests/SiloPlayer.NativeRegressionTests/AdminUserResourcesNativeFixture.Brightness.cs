using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Views.Admin;

/// <summary>
/// Official #5994 (165d89ec9) in Admin Devices: a profile's subtitle brightness on one device is changed with the shared brightness dialog,
/// starting from the override or the inherited value, with Reset only for an override. A server below settings revision 32 shows no row,
/// no editor and not even a stored override of the key. Synthetic values only.
/// </summary>
internal static partial class AdminUserResourcesNativeFixture
{
    private const string BrightnessKey = "playback.subtitle_brightness";

    private static async Task BrightnessAsync(Context c)
    {
        var s = c.Server;
        var devicePath = AdminRouteRequest.Device("7", "desktop").WithQuery("profile", "p7");
        NumberBox Box(ContentDialog dialog, string range) => All(dialog).OfType<NumberBox>().Single(x => x.Name == "Brightness" + range + "Box");
        Button Secondary(ContentDialog dialog) => All(dialog).OfType<Button>().First(x => x.Name == "SecondaryButton");
        bool PrimaryShown(ContentDialog dialog) => All(dialog).OfType<Button>().Any(x => x.Name == "PrimaryButton" && x.Visibility == Visibility.Visible && x.ActualWidth > 0);
        string Label(string id) => All((Button)Find<Button>(c.Devices, id)).OfType<TextBlock>().Select(x => x.Text).FirstOrDefault(x => x.Length > 0) ?? "";

        await ScenarioAsync(c, "devices: subtitle brightness is not offered below settings revision 32", async () =>
        {
            s.Reset(); s.Revision = 31;
            s.Values.Add(AdminUserResourcesFakeServer.Obj("""{"key":"playback.subtitle_brightness","scope":"profile_device","profile_id":"p7","device_id":"desktop","value":{"sdr":50,"hdr":50,"dolbyVision":50}}"""));
            await c.OpenAsync(devicePath, "Device detail (revision 31)");
            await Until(() => All(c.Frame).OfType<AdminDevicesPage>().Any() && Has(c.Devices, "DeviceSetting_player.hdr_enabled") && Has(c.Devices, "DeviceEdit_" + SubtitleKey), "the detail rendered");
            Check(!Has(c.Devices, "DeviceEdit_" + BrightnessKey) && !Has(c.Devices, "DeviceReset_" + BrightnessKey) && !HasText(c.Devices, BrightnessKey),
                "no brightness row, editor or Reset, even for an override the server stored");
            Check(HasText(c.Devices, T("web.admin.devices.settingsScope.overrides") + "  3"), "the hidden override is not counted");
            Check(s.Count("PUT", ValuesPath) == 0 && s.Count("DELETE", ValuesPath) == 0, "nothing was written");
            await CaptureAsync(c.Frame, "admin-device-brightness-revision31-1440.png");
        });

        await ScenarioAsync(c, "devices: subtitle brightness inherits, saves the whole value as the override and resets", async () =>
        {
            s.Reset(); s.Revision = 32;
            s.Values.Add(AdminUserResourcesFakeServer.Obj("""{"key":"playback.subtitle_brightness","scope":"profile","profile_id":"p7","value":{"sdr":80,"hdr":60,"dolbyVision":40}}"""));
            await c.OpenAsync(devicePath, "Device detail (revision 32)");
            await Until(() => All(c.Frame).OfType<AdminDevicesPage>().Any() && Has(c.Devices, "DeviceEdit_" + BrightnessKey), "the brightness row offers its editor");
            Check(Label("DeviceEdit_" + BrightnessKey) == T("web.settings.device.changeBrightness") && T("web.settings.device.changeBrightness") == "Change brightness",
                "the row's button says Change brightness");
            Check(!Has(c.Devices, "DeviceReset_" + BrightnessKey), "an inherited value has no row Reset");
            Find<Button>(c.Devices, "DeviceEdit_" + BrightnessKey).StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .4 });
            await Task.Delay(300);
            foreach (var width in new[] { 1440, 800 })
            {
                c.Window.AppWindow.ResizeClient(new(width, 900)); await Until(() => Math.Abs(c.Frame.ActualWidth - width) < 1, $"device width is {width}px");
                Find<Button>(c.Devices, "DeviceEdit_" + BrightnessKey).StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .4 });
                await Task.Delay(300);
                await CaptureAsync(c.Frame, $"admin-device-brightness-row-{width}.png");
            }
            c.Window.AppWindow.ResizeClient(new(1440, 900)); await Task.Delay(200);

            await OpenDialogAsync(c, () => Find<Button>(c.Devices, "DeviceEdit_" + BrightnessKey), "the brightness dialog opened");
            var dialog = Dialog(c.Frame)!;
            Check(dialog is SubtitleBrightnessDialog && ((TextBlock)dialog.Title).Text == T("web.admin.devices.subtitleBrightnessTitle") && T("web.admin.devices.subtitleBrightnessTitle") == "Subtitle brightness",
                "the shared brightness dialog is titled Subtitle brightness");
            Check(Box(dialog, "Sdr").Value == 80 && Box(dialog, "Hdr").Value == 60 && Box(dialog, "DolbyVision").Value == 40, "it starts from the inherited profile value");
            Check(!PrimaryShown(dialog) && string.IsNullOrEmpty(dialog.PrimaryButtonText), "no Reset without an override");
            await CaptureAsync(dialog, "admin-device-brightness-dialog-inherited.png");
            Click(Secondary(dialog)); await GoneAsync(c, "an unchanged Save closes the dialog");
            Check(s.Count("PUT", ValuesPath) == 0, "an unchanged Save writes nothing");

            await OpenDialogAsync(c, () => Find<Button>(c.Devices, "DeviceEdit_" + BrightnessKey), "the brightness dialog opened again");
            dialog = Dialog(c.Frame)!;
            Box(dialog, "Hdr").Value = 35; Box(dialog, "DolbyVision").Value = 3; await Task.Delay(150);
            Check(Box(dialog, "DolbyVision").Value == 10, "the value cannot go below 10%");
            Click(Secondary(dialog));
            await Until(() => s.Count("PUT", ValuesPath + BrightnessKey) == 1 && Dialog(c.Frame) == null, "Save writes once and closes");
            var put = s.Last("PUT", ValuesPath + BrightnessKey)!;
            var value = JsonNode.Parse(put.Body)!["value"]!;
            Check(put.Query == "?scope=profile_device&profile_id=p7&device_id=desktop" && value["sdr"]!.GetValue<int>() == 80 && value["hdr"]!.GetValue<int>() == 35 && value["dolbyVision"]!.GetValue<int>() == 10,
                "the write is the whole value as this device's override");
            await Until(() => Has(c.Devices, "DeviceReset_" + BrightnessKey) && !c.Devices.Session.Busy, "the page re-reads and shows the override");

            await OpenDialogAsync(c, () => Find<Button>(c.Devices, "DeviceEdit_" + BrightnessKey), "the brightness dialog opened on the override");
            dialog = Dialog(c.Frame)!;
            Check(Box(dialog, "Sdr").Value == 80 && Box(dialog, "Hdr").Value == 35 && Box(dialog, "DolbyVision").Value == 10, "it starts from the override");
            Check(PrimaryShown(dialog) && dialog.PrimaryButtonText == "Reset", "an override offers Reset");
            await CaptureAsync(dialog, "admin-device-brightness-dialog-override.png");
            s.Fail("PUT", ValuesPath + BrightnessKey, 422, ProblemBody("That value is not allowed."));
            Box(dialog, "Sdr").Value = 70; Click(Secondary(dialog));
            await Until(() => HasText(c.Devices, "That value is not allowed.") && Secondary(dialog).IsEnabled, "a refused save is reported by the page");
            Check(Dialog(c.Frame) == dialog && Box(dialog, "Sdr").Value == 70 && s.Count("PUT", ValuesPath + BrightnessKey) == 2, "the dialog stays open with the edit and the refusal is not repeated");
            Click(Primary(dialog));
            await Until(() => s.Count("DELETE", ValuesPath + BrightnessKey) == 1 && Dialog(c.Frame) == null, "Reset deletes the override once and closes");
            await Until(() => !Has(c.Devices, "DeviceReset_" + BrightnessKey) && Has(c.Devices, "DeviceEdit_" + BrightnessKey) && !c.Devices.Session.Busy, "the row is inherited again");
            await OpenDialogAsync(c, () => Find<Button>(c.Devices, "DeviceEdit_" + BrightnessKey), "the brightness dialog opened after the reset");
            dialog = Dialog(c.Frame)!;
            Check(Box(dialog, "Hdr").Value == 60 && !PrimaryShown(dialog), "after the reset it shows the inherited value without Reset");
            dialog.Hide(); await GoneAsync(c, "the dialog closed");
        });
    }
}
