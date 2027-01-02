using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

/// <summary>
/// Official 592fda18 in Admin Devices: behavior, language, fallback and forced subtitles stand together, a language nothing would use is
/// dimmed, a missing one is pointed out, and Always on asks for a language and stores both at once. Synthetic values only.
/// </summary>
internal static partial class AdminUserResourcesNativeFixture
{
    private static async Task SubtitleSelectionAsync(Context c)
    {
        const string mode = DeviceSubtitleSettings.ModeKey, language = DeviceSubtitleSettings.LanguageKey,
            fallback = DeviceSubtitleSettings.FallbackKey, forced = DeviceSubtitleSettings.ForcedKey, noteId = "DeviceSubtitleLanguageNote";
        var s = c.Server;
        var devicePath = AdminRouteRequest.Device("7", "desktop").WithQuery("profile", "p7");
        void Store(string key, string scope, string? value)
        {
            var row = new JsonObject { ["key"] = key, ["scope"] = scope, ["profile_id"] = "p7", ["value"] = value, ["updated_at"] = "2026-11-01T00:00:00Z" };
            if (scope == "profile_device") row["device_id"] = "desktop";
            s.Values.Add(row);
        }
        ComboBox Select(string key) => Find<ComboBox>(c.Devices, "DeviceSetting_" + key);
        string? Shown(string key) => (Select(key).SelectedItem as ComboBoxItem)?.Tag as string;
        string[] subtitleRows = [mode, language, fallback, forced];
        string[] Order() => All(c.Devices).OfType<Control>().Select(x => AutomationProperties.GetAutomationId(x).Replace("DeviceSetting_", "", StringComparison.Ordinal))
            .Where(x => subtitleRows.Contains(x)).ToArray();
        async Task ShowRowsAsync(string capture)
        {
            Select(language).StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .5 });
            await Task.Delay(300); await CaptureAsync(c.Frame, capture);
        }
        async Task<ChooseSubtitleLanguageDialog> PickAlwaysOnAsync(string label)
        {
            SelectTag(Select(mode), "always");
            await Until(() => Dialog(c.Frame) is ChooseSubtitleLanguageDialog, label);
            await Task.Delay(250);
            return (ChooseSubtitleLanguageDialog)Dialog(c.Frame)!;
        }
        Button Choice(ContentDialog dialog, string tag) => All(dialog).OfType<Button>().Single(x => Equals(x.Tag, tag));

        await ScenarioAsync(c, "devices: the fallback subtitle language is not offered below settings revision 40", async () =>
        {
            s.Reset(); s.Revision = 39; Store(fallback, "profile_device", "fr");
            await c.OpenAsync(devicePath, "Device detail (revision 39)");
            await Until(() => Has(c.Devices, "DeviceSetting_" + language), "the subtitle rows show");
            Check(!HasText(c.Devices, fallback) && !Has(c.Devices, "DeviceSetting_" + fallback) && !Has(c.Devices, "DeviceReset_" + fallback),
                "no fallback row, control or Reset, even for an override the server stored");
            Check(Order().SequenceEqual([mode, language, forced]), "the older settings still stand in order: " + string.Join(", ", Order()));
            var dialog = await PickAlwaysOnAsync("Always on asks for a language on an older server too");
            Click(Choice(dialog, "ja"));
            await Until(() => Dialog(c.Frame) == null && !c.Devices.Session.Busy && Has(c.Devices, "DeviceReset_" + mode), "the older server stored the choice");
            var puts = s.Calls.Where(x => x.Method == "PUT" && x.Path.StartsWith(ValuesPath, StringComparison.Ordinal)).Select(x => x.Path[ValuesPath.Length..]).ToArray();
            Check(puts.SequenceEqual([language, mode]), "an older server receives only the language then Always on: " + string.Join(", ", puts));
            Check(s.Calls.All(x => x.Method == "GET" || !(x.Path + x.Query + x.Body).Contains(fallback, StringComparison.Ordinal)), "the older server is never sent the fallback key");
        });

        await ScenarioAsync(c, "devices: Always on asks for a subtitle language, and closing the prompt writes nothing", async () =>
        {
            s.Reset(); s.Revision = 40;
            await c.OpenAsync(devicePath, "Device detail (revision 40)");
            await Until(() => Has(c.Devices, "DeviceSetting_" + fallback), "the fallback row shows");
            Check(Order().SequenceEqual([mode, language, fallback, forced]), "behavior, language, fallback, forced: " + string.Join(", ", Order()));
            Check(Shown(mode) == "auto" && Shown(language) == "" && Has(c.Devices, noteId), "no language applies, and the row says so");
            Check(Select(language).IsEnabled && !Select(fallback).IsEnabled, "a fallback without a preferred language is dimmed");
            foreach (var width in new[] { 1440, 800 })
            {
                c.Window.AppWindow.ResizeClient(new(width, 900)); await Until(() => Math.Abs(c.Frame.ActualWidth - width) < 1, $"device width is {width}px");
                await ShowRowsAsync($"admin-device-subtitles-none-{width}.png");
            }
            var dialog = await PickAlwaysOnAsync("picking Always on opens the prompt");
            Check(((TextBlock)dialog.Title).Text == "Choose a subtitle language" && Shown(mode) == "auto", "the behavior stays as it was while the prompt is open");
            Check(!All(dialog).OfType<Button>().Any(x => Equals(x.Tag, "")), "the prompt offers no None");
            await CaptureAsync(dialog, "admin-device-subtitles-prompt.png");
            dialog.Hide(); await GoneAsync(c, "the prompt closed");
            Check(Shown(mode) == "auto" && s.Count("PUT", ValuesPath) == 0 && s.Count("DELETE", ValuesPath) == 0, "closing the prompt writes nothing");

            dialog = await PickAlwaysOnAsync("the prompt opened again");
            s.Fail("PUT", ValuesPath + "batch", 422, ProblemBody("That language is not allowed."));
            Click(Choice(dialog, "ja"));
            await Until(() => HasText(c.Devices, "That language is not allowed.") && Choice(dialog, "fr").IsEnabled, "a refused save is reported by the page");
            await Until(() => Find<TextBlock>(dialog, "SubtitleLanguageSaveError") is { Visibility: Visibility.Visible, ActualHeight: > 0 } error &&
                error.Text.Contains("That language is not allowed.", StringComparison.Ordinal), "the active prompt shows the refusal above the scrolled page");
            Check(Dialog(c.Frame) == dialog && s.Count("PUT", ValuesPath) == 1, "the prompt stays open and nothing is repeated");
            Click(Choice(dialog, "fr"));
            await Until(() => Dialog(c.Frame) == null && !c.Devices.Session.Busy && Has(c.Devices, "DeviceReset_" + language), "the choice is stored");
            var entries = JsonNode.Parse(s.Last("PUT", ValuesPath)!.Body)!["entries"]!.AsArray();
            Check(s.Count("PUT", ValuesPath) == 2 && s.Last("PUT", ValuesPath)!.Path.EndsWith("/batch", StringComparison.Ordinal) && entries.Count == 2 &&
                entries.All(x => x!["scope"]!.GetValue<string>() == "profile_device" && x["profile_id"]!.GetValue<string>() == "p7" && x["device_id"]!.GetValue<string>() == "desktop"),
                "one request stores both for this profile on this device");
            await Until(() => Shown(mode) == "always" && Shown(language) == "fr" && Select(fallback).IsEnabled && !Has(c.Devices, noteId), "the rows show the stored choice and the fallback applies");
            c.Window.AppWindow.ResizeClient(new(1440, 900)); await Task.Delay(200);
            await ShowRowsAsync("admin-device-subtitles-always.png");
        });

        await ScenarioAsync(c, "devices: cancelling the language chooser drains a settled device change", async () =>
        {
            s.Reset(); s.Revision = 40; Store(language, "profile", "UND");
            await c.OpenAsync(devicePath, "Device detail (inherited UND)");
            await Until(() => Has(c.Devices, noteId) && !Select(fallback).IsEnabled, "inherited UND needs a language");
            var dialog = await PickAlwaysOnAsync("Always on asks rather than using UND");
            var fleetReads = s.Count("GET", "/admin/devices");
            var valueReads = s.Count("GET", "/settings/values");
            Store(language, "profile_device", "fr");
            s.Devices[0]!["override_count"] = 4;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var observation = c.Devices.GetType().GetField("_deviceCountObservation", flags)!.GetValue(c.Devices)!;
            observation.GetType().GetMethod("OnEvent", flags)!.Invoke(observation,
                ["user_settings", "user_settings.changed", JsonSerializer.SerializeToElement(new { scope = "profile_device" })]);
            await Until(() => s.Count("GET", "/admin/devices") > fleetReads, "the event settled while the prompt was open");
            Check(s.Count("GET", "/settings/values") == valueReads, "no detail refresh replaces the editor's rows");
            dialog.Hide(); await GoneAsync(c, "the chooser was cancelled");
            await Until(() => s.Count("GET", "/settings/values") > valueReads && Shown(language) == "fr" &&
                HasText(Find<FrameworkElement>(c.Devices, "DeviceSettingsScope_overrides"), "  4"), "one event updates the override count and language after cancellation");
            Check(s.Count("PUT", ValuesPath) == 0, "cancelling the stale prompt sent nothing");
        });

        await ScenarioAsync(c, "devices: a stored None is the device's own choice, and Off dims both languages but not Reset", async () =>
        {
            s.Reset(); s.Revision = 40; Store(language, "profile", "en"); Store(language, "profile_device", null);
            await c.OpenAsync(devicePath, "Device detail (stored None)");
            await Until(() => Has(c.Devices, "DeviceReset_" + language), "the None override shows as an override");
            Check(Shown(language) == "" && Has(c.Devices, noteId) && !Select(fallback).IsEnabled, "the profile's English is not used on this device");

            s.Reset(); s.Revision = 40; Store(mode, "profile_device", "off"); Store(language, "profile_device", "en"); Store(fallback, "profile_device", "fr");
            await c.OpenAsync(devicePath, "Device detail (subtitles off)");
            await Until(() => Has(c.Devices, "DeviceReset_" + fallback), "the subtitle overrides show");
            Check(!Select(language).IsEnabled && !Select(fallback).IsEnabled && Select(mode).IsEnabled && !Has(c.Devices, noteId), "Off uses no language");
            Check(Find<Button>(c.Devices, "DeviceReset_" + language).IsEnabled && Find<Button>(c.Devices, "DeviceReset_" + fallback).IsEnabled, "an unused override can still be reset");
            await ShowRowsAsync("admin-device-subtitles-off.png");
        });
    }
}
