using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;
using SiloPlayer.Player;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

/// <summary>Official #5994: subtitle brightness by dynamic range (settings contract revision 32).</summary>
internal static partial class SubtitlePreferencesNativeFixture
{
    private static async Task CheckBrightnessAsync(StackPanel parent, FieldInfo services)
    {
        // A revision-31 server with every other capability: nothing about brightness is shown, read or sent.
        await RunBrightnessCaseAsync(parent, services, 31, async (page, vm, player, server) =>
        {
            Require(((FrameworkElement)page.FindName("SubtitleBrightnessGroup")).Visibility == Visibility.Collapsed
                && ((FrameworkElement)page.FindName("SubtitlePreviewRangeGroup")).Visibility == Visibility.Collapsed, "revision 31 shows no brightness controls");
            var dialog = new SubtitleAppearanceDialog(player.ActiveAuthority) { XamlRoot = parent.XamlRoot };
            var showing = dialog.ShowAsync().AsTask();
            try
            {
                await WaitAsync(() => Field<bool>(dialog, "_loaded"));
                Require(((FrameworkElement)dialog.FindName("BrightnessSection")).Visibility == Visibility.Collapsed, "revision 31 player panel has no Brightness section");
            }
            finally { dialog.Hide(); await showing; }
            Require(server.Seen.All(row => !row.Contains("subtitle_brightness")), "revision 31 is never asked for or sent subtitle brightness");
            await CheckDeviceBrightnessAbsentAsync(page);
            Require(server.Seen.All(row => !row.Contains("subtitle_brightness")), "revision 31 device settings never ask for or send subtitle brightness");
            Program.Log("PASS: subtitle brightness revision 31: no controls, no reads, no writes (Settings, player panel, Your Devices).");
        });

        await RunBrightnessCaseAsync(parent, services, 32, async (page, vm, player, server) =>
        {
            var group = (FrameworkElement)page.FindName("SubtitleBrightnessGroup");
            var preview = (FrameworkElement)((FrameworkElement)page.FindName("SubtitlePreviewRangeGroup")).Parent;
            var previewGroup = (FrameworkElement)preview.Parent;
            NumberBox Box(string name) => (NumberBox)page.FindName(name);
            Require(group.Visibility == Visibility.Visible && ((FrameworkElement)page.FindName("SubtitlePreviewRangeGroup")).Visibility == Visibility.Visible,
                "revision 32 shows the Brightness section and the preview range");
            Require(Box("SubtitleBrightnessSdrBox").Value == 90 && Box("SubtitleBrightnessHdrBox").Value == 100 && Box("SubtitleBrightnessDolbyVisionBox").Value == 60,
                "Settings shows the resolved profile brightness");
            Require((string)((Button)page.FindName("SubtitleSaveButton")).Content == AppStrings.Get("common.save", fallback: "Save"), "Save covers appearance and brightness");
            Require(((FrameworkElement)page.FindName("SubtitleBrightnessDeviceOnlyText")).Visibility == Visibility.Collapsed, "no device-only footer for a profile value");

            // Preview range: the preview dims by the chosen range's draft value.
            Box("SubtitleBrightnessDolbyVisionBox").Value = 40;
            var pills = ((StackPanel)page.FindName("SubtitlePreviewRangePills")).Children.OfType<ToggleButton>().ToList();
            Require(pills.Count == 3, "three preview range choices");
            Field(page, "_subtitlePreviewRange", SubtitleDynamicRange.DolbyVision);
            Invoke(page, "UpdateSubtitlePreview");
            var line = (TextBlock)page.FindName("SubtitlePreviewLine1");
            Require(((SolidColorBrush)line.Foreground).Color.R == 102, $"Dolby Vision preview dims white text to 40% (R={((SolidColorBrush)line.Foreground).Color.R})");
            foreach (var width in new[] { 460, 1440 })
            {
                Layout(page, width);
                await CaptureAsync(previewGroup, $"brightness-preview-{width}.png");
                await CaptureAsync(group, $"brightness-settings-{width}.png");
            }

            // Save sends only the changed range to the row it resolves from; an unchanged appearance is not written.
            server.Writes.Clear();
            await vm.SaveSubtitleAppearanceCommand.ExecuteAsync(null);
            Require(server.Writes.SequenceEqual(["PUT playback.subtitle_brightness profile"]), "Settings brightness save: " + string.Join(", ", server.Writes));
            Require(server.Profile == new SubtitleBrightness(90, 100, 40), "the profile row keeps the untouched ranges: " + server.Profile);

            // A device with its own override keeps it: the edit goes to that row and the footer says so.
            server.Device = new(70, 80, 30);
            await vm.ReloadSubtitlePreferencesAsync(); Invoke(page, "SyncSubtitleAppearanceControls"); Invoke(page, "SyncSubtitleBrightnessControls");
            Require(Box("SubtitleBrightnessHdrBox").Value == 80, "Settings shows the device row's values");
            Require(((FrameworkElement)page.FindName("SubtitleBrightnessDeviceOnlyText")).Visibility == Visibility.Visible, "device-only footer for a device override");
            foreach (var width in new[] { 460, 1440 }) { Layout(page, width); await CaptureAsync(group, $"brightness-settings-device-{width}.png"); }
            Box("SubtitleBrightnessHdrBox").Value = 55;
            server.Writes.Clear();
            await vm.SaveSubtitleAppearanceCommand.ExecuteAsync(null);
            Require(server.Writes.SequenceEqual(["PUT playback.subtitle_brightness profile_device"]) && server.Device == new SubtitleBrightness(70, 55, 30)
                && server.Profile == new SubtitleBrightness(90, 100, 40), "a device override edit stays in the device row with its other ranges");

            // Reset clears brightness rows only (the appearance is not customized here).
            await vm.ReloadSubtitlePreferencesAsync(); Invoke(page, "SyncSubtitleAppearanceControls"); Invoke(page, "SyncSubtitleBrightnessControls");
            Require(((Button)page.FindName("SubtitleResetButton")).Visibility == Visibility.Visible, "customized brightness offers Reset");
            server.Writes.Clear();
            await vm.ResetSubtitleAppearanceCommand.ExecuteAsync(null);
            Require(server.Writes.SequenceEqual(["DELETE playback.subtitle_brightness profile", "DELETE playback.subtitle_brightness profile_device"]),
                "Settings reset: " + string.Join(", ", server.Writes));

            // The player panel: Brightness section, active range, live edit to the right row.
            server.Profile = new(50, 40, 20); server.Device = null;
            await CheckBrightnessPanelAsync(parent, player, server);
            await CheckBrightnessPlayerAsync(player, server);
            await CheckDeviceBrightnessAsync(page, server);
            Program.Log("PASS: subtitle brightness revision 32: Settings section, preview range, device row edit, reset, panel and mpv properties per range.");
        });
    }

    private static async Task CheckBrightnessPanelAsync(StackPanel parent, PlayerService player, BrightnessServer server)
    {
        var dialog = new SubtitleAppearanceDialog(player.ActiveAuthority) { XamlRoot = parent.XamlRoot };
        var showing = dialog.ShowAsync().AsTask();
        try
        {
            await WaitAsync(() => Field<bool>(dialog, "_loaded"));
            Require(((FrameworkElement)dialog.FindName("BrightnessSection")).Visibility == Visibility.Visible, "player panel shows Brightness");
            var chip = (TextBlock)dialog.FindName("BrightnessRangeText");
            Require(chip.Text == "Playing in SDR", "active range chip: " + chip.Text);
            InvokeWith(player, "SetSubtitleDynamicRange", SubtitleDynamicRange.Hdr);
            await WaitAsync(() => chip.Text == "Playing in HDR");
            var content = (FrameworkElement)dialog.Content;
            await CaptureAsync(content, "brightness-panel-wide.png");
            var width = content.Width; content.Width = 340;
            await CaptureAsync(content, "brightness-panel-narrow.png");
            content.Width = width;
            server.Writes.Clear();
            ((NumberBox)dialog.FindName("BrightnessHdrBox")).Value = 25;
            Require(player.ActiveSubtitleBrightness.Hdr == 25, "panel edit reaches the player at once");
            await WaitAsync(() => server.Writes.Count == 1 && Field<int>(dialog, "_brightnessWrites") == 0);
            Require(server.Writes[0] == "PUT playback.subtitle_brightness profile" && server.Profile == new SubtitleBrightness(50, 25, 20),
                "panel saves the edited range to the profile row: " + server.Profile);
        }
        finally { dialog.Hide(); await showing; InvokeWith(player, "SetSubtitleDynamicRange", SubtitleDynamicRange.Sdr); }
    }

    private static async Task CheckBrightnessPlayerAsync(PlayerService player, BrightnessServer server)
    {
        using var mpv = new MpvPlayer(); mpv.Initialize(16, 16); mpv.SetProperty("ao", "null"); mpv.SetProperty("video", "no");
        int? Peak() => double.TryParse(mpv.GetPropertyText("image-subs-hdr-peak"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var nits) ? (int)Math.Round(nits) : null;
        var baseline = Peak();
        Program.Log($"subtitle brightness mpv: image-subs-hdr-peak default '{mpv.GetPropertyText("image-subs-hdr-peak")}'");
        Field(player, "_mpv", mpv);
        try
        {
            // The resolved profile value is applied by the load path itself (SDR first).
            server.Profile = new(50, 40, 20);
            await InvokeAsync(player, "EnsureSubtitleAppearanceLoadedAsync", CancellationToken.None);
            Invoke(player, "PushResolvedSubtitlePreferences");
            Require(player.ActiveSubtitleBrightness == new SubtitleBrightness(50, 40, 20), "the player resolves the profile brightness: " + player.ActiveSubtitleBrightness);
            var loadedColor = mpv.GetPropertyText("sub-color");
            var context = player.ActiveAuthority.ApiClient.CaptureContext();
            player.ApplySubtitleBrightness(SubtitleBrightness.Default, player.ActiveAuthority, context);
            string[] colorKeys = ["sub-color", "sub-back-color", "sub-border-color", "sub-shadow-color"];
            var full = colorKeys.ToDictionary(key => key, mpv.GetPropertyText);
            Require(string.Equals(loadedColor, SubtitleBrightnessRendering.ScaleColor(full["sub-color"], 50), StringComparison.OrdinalIgnoreCase),
                $"loaded SDR brightness dims sub-color ({loadedColor} from {full["sub-color"]})");
            player.ApplySubtitleBrightness(new SubtitleBrightness(50, 40, 20), player.ActiveAuthority, context);
            foreach (var (range, percent) in new[] { (SubtitleDynamicRange.Hdr, 40), (SubtitleDynamicRange.DolbyVision, 20), (SubtitleDynamicRange.Sdr, 50) })
            {
                InvokeWith(player, "SetSubtitleDynamicRange", range);
                Require(player.ActiveSubtitleDynamicRange == range, "range follows the output");
                foreach (var key in colorKeys)
                {
                    var expected = SubtitleBrightnessRendering.ScaleColor(full[key], percent);
                    Require(string.Equals(mpv.GetPropertyText(key), expected, StringComparison.OrdinalIgnoreCase),
                        $"{range} {key} {mpv.GetPropertyText(key)} == {expected} (alpha kept, RGB at {percent}%)");
                }
                if (baseline is int peak)
                    Require(Peak() == SubtitleBrightnessRendering.ImageSubtitlePeak(peak, percent), $"{range} image-subs-hdr-peak {Peak()} for {percent}%");
                Program.Log($"subtitle brightness mpv {range} {percent}%: sub-color={mpv.GetPropertyText("sub-color")} sub-back-color={mpv.GetPropertyText("sub-back-color")} image-subs-hdr-peak={mpv.GetPropertyText("image-subs-hdr-peak")}");
            }
            Invoke(player, "ResetSubtitlePreferenceSession");
            Require(player.ActiveSubtitleBrightness == SubtitleBrightness.Default
                && colorKeys.All(key => string.Equals(mpv.GetPropertyText(key), full[key], StringComparison.OrdinalIgnoreCase))
                && (baseline is not int start || Peak() == start), "a new session starts at full brightness");
        }
        finally
        {
            Invoke(player, "ResetSubtitlePreferenceSession");
            Field(player, "_mpv", null);
        }
    }

    private static async Task RunBrightnessCaseAsync(StackPanel parent, FieldInfo field, int revision,
        Func<SettingsPage, SettingsViewModel, PlayerService, BrightnessServer, Task> check)
    {
        using var server = new BrightnessServer(revision) { Profile = new(90, 100, 60) };
        using var http = new HttpClient(server);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://subtitle-brightness.invalid"); client.SetProfile("viewer");
        var api = new SettingsApi(client);
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "subtitle-brightness-" + revision));
        var auth = new AuthService(client, new AuthApi(client));
        var theme = new ThemeService(settings, api);
        var vm = new SettingsViewModel(api, new CatalogApi(client), new AuthApi(client), new HistoryImportApi(client),
            new WatchProvidersApi(client), auth, theme, settings, new AccessibilityService(settings, theme));
        using var player = new PlayerService(new PlaybackApi(client), new CatalogApi(client), auth, client, settings, api);
        using var services = new ServiceCollection().AddSingleton(client).AddSingleton(api).AddSingleton(settings)
            .AddSingleton(auth).AddSingleton(vm).AddSingleton(theme).AddSingleton(player).AddSingleton(new PlaybackApi(client))
            .AddSingleton(new CardOverlayService(api)).AddSingleton(new UICustomizationService(api))
            .AddSingleton(new AppLanguagePreference(api))
            .AddSingleton(sp => new AppLocaleCoordinator(sp.GetRequiredService<AppLanguagePreference>(), LocaleService.Shared,
                settings, () => ["en-US"], "en-US", AppLocalization.PostTo(parent.DispatcherQueue)))
            .AddSingleton(new ToastService()).BuildServiceProvider();
        field.SetValue(null, services);
        var page = new SettingsPage { Width = 1440, Height = 1000 };
        parent.Children.Add(page);
        try
        {
            await InvokeAsync(vm, "LoadSubtitleAppearanceAsync");
            Invoke(page, "ShowSettingsDetail", page.FindName("SubtitlesTab"));
            ((StackPanel)page.FindName("SubtitlesPanel")).Visibility = Visibility.Visible;
            Invoke(page, "SyncSubtitleAppearanceControls");
            Layout(page, 1440);
            await check(page, vm, player, server);
        }
        finally { parent.Children.Remove(page); await Task.Delay(150); }
    }

    private static void Layout(FrameworkElement page, int width)
    {
        page.Width = width;
        page.Measure(new Windows.Foundation.Size(width, 1080));
        page.Arrange(new Windows.Foundation.Rect(0, 0, width, 1080)); page.UpdateLayout();
    }

    private static void InvokeWith(object owner, string name, object argument) =>
        owner.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic, [argument.GetType()])!.Invoke(owner, [argument]);

    private sealed class BrightnessServer(int revision) : HttpMessageHandler
    {
        public SubtitleBrightness? Profile, Device;
        public bool FailDeviceEffective;
        public List<string> Writes { get; } = [];
        public List<string> Seen { get; } = [];
        /// <summary>Answers a request before the brightness replies do; null leaves it to them.</summary>
        public Func<HttpRequestMessage, Task<HttpResponseMessage?>>? Respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Seen.Add(request.Method + " " + Uri.UnescapeDataString(uri.PathAndQuery));
            if (Respond != null && await Respond(request) is { } answer) return answer;
            if (uri.AbsolutePath.EndsWith("/contract/capabilities"))
                return Json(JsonSerializer.Serialize(new { api_version = 1, manifest_revision = revision, supports_batched_effective = true, supports_idempotent_writes = true }));
            if (uri.AbsolutePath.EndsWith("/values/effective"))
            {
                if (FailDeviceEffective && uri.Query.Contains("device_id="))
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") };
                var items = new JsonArray
                {
                    new JsonObject { ["key"] = SubtitlePreferences.AppearanceKey, ["source"] = "default", ["value"] = new JsonObject() },
                    new JsonObject { ["key"] = SubtitlePreferences.OffsetKey, ["source"] = "default", ["value"] = 0 },
                };
                if (uri.Query.Contains("subtitle_brightness"))
                {
                    var (value, source) = Device is { } device ? (device, "profile_device") : Profile is { } profile ? (profile, "profile") : (SubtitleBrightness.Default, "default");
                    items.Add(new JsonObject { ["key"] = SubtitlePreferences.BrightnessKey, ["source"] = source, ["scope"] = source == "default" ? null : source, ["value"] = JsonNode.Parse(value.ToJson()) });
                }
                return Json(new JsonObject { ["items"] = items }.ToJsonString());
            }
            if (uri.AbsolutePath.Contains("/settings/values/") && request.Method != HttpMethod.Get)
            {
                var key = Uri.UnescapeDataString(uri.AbsolutePath.Split('/').Last());
                var scope = uri.Query.Contains("scope=profile_device") ? "profile_device" : "profile";
                Writes.Add(request.Method + " " + key + " " + scope);
                if (key != SubtitlePreferences.BrightnessKey) return Json("{}");
                if (request.Method == HttpMethod.Delete)
                {
                    var existed = scope == "profile" ? Profile != null : Device != null;
                    if (scope == "profile") Profile = null; else Device = null;
                    return existed ? new HttpResponseMessage(HttpStatusCode.NoContent)
                        : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
                }
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var value = body.RootElement.GetProperty("value");
                Require(value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == 3, "brightness PUT carries all three ranges");
                var stored = SubtitleBrightness.Parse(value);
                if (scope == "profile") Profile = stored; else Device = stored;
                return Json("{}");
            }
            return Json("""{"items":[]}""");
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
