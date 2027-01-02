using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Views;

/// <summary>Official 592fda18: Your Devices subtitle behavior, language and fallback, with the language prompt for Always on.</summary>
internal static partial class SubtitlePreferencesNativeFixture
{
    private const string DeviceModeKey = DeviceSubtitleSettings.ModeKey, DeviceLanguageKey = DeviceSubtitleSettings.LanguageKey,
        DeviceFallbackKey = DeviceSubtitleSettings.FallbackKey, DeviceForcedKey = DeviceSubtitleSettings.ForcedKey;

    private static async Task CheckDeviceSelectionAsync(StackPanel parent, FieldInfo services)
    {
        foreach (var revision in new[] { 39, 40 })
            await RunBrightnessCaseAsync(parent, services, revision, async (page, _, _, server) =>
            {
                var store = new SelectionStore(revision);
                server.Respond = store.RespondAsync;
                var host = new StackPanel { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
                try
                {
                    if (revision < 40) await CheckOlderDeviceSelectionAsync(page, host, store);
                    else await CheckCurrentDeviceSelectionAsync(page, host, store);
                    await CheckUnconfirmedSelectionAsync(page, host, store, revision >= 40,
                        ((IServiceProvider)services.GetValue(null)!).GetRequiredService<ToastService>());
                }
                finally { ((Panel)page.Parent).Children.Remove(host); server.Respond = null; }
            });
    }

    private static string[] SelectionLabels(StackPanel host) => Descendants<TextBlock>(host).Select(text => text.Text).Where(text => text is
        "Preferred subtitle language" or "Fallback subtitle language" or "Show forced subtitles").ToArray();
    // The list is empty for a moment while the device is read again.
    private static ComboBox? FindBehaviorCombo(StackPanel host) => Descendants<ComboBox>(host)
        .FirstOrDefault(combo => combo.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, "always")));
    private static ComboBox BehaviorCombo(StackPanel host) => FindBehaviorCombo(host) ?? throw new InvalidOperationException("Subtitle preferences: no subtitle behavior row");
    private static FrameworkElement SelectionGroup(StackPanel host)
    {
        DependencyObject element = BehaviorCombo(host);
        // The picker, its column, the row, the group's rows, the group.
        for (var level = 0; level < 4; level++) element = VisualTreeHelper.GetParent(element);
        return (FrameworkElement)element;
    }
    private static ComboBox[] LanguageCombos(StackPanel host) => Descendants<ComboBox>(host)
        .Where(combo => combo.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, "ja"))).ToArray();
    private static string? SelectedTag(ComboBox? combo) => (combo?.SelectedItem as ComboBoxItem)?.Tag as string;
    private static bool HasLanguageNote(StackPanel host) => Descendants<TextBlock>(host)
        .Any(text => AutomationProperties.GetAutomationId(text) == "DeviceSubtitleLanguageNote");

    private static async Task<(ChooseSubtitleLanguageDialog Dialog, Task Closed)> PickAlwaysOnAsync(SettingsPage page, StackPanel host)
    {
        var behavior = BehaviorCombo(host);
        behavior.SelectedItem = behavior.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "always"));
        ChooseSubtitleLanguageDialog? dialog = null;
        await WaitAsync(() => (dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot)
            .Select(popup => popup.Child as ChooseSubtitleLanguageDialog ?? (popup.Child == null ? null : Descendants<ChooseSubtitleLanguageDialog>(popup.Child).FirstOrDefault()))
            .FirstOrDefault(found => found != null)) != null);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog!.Closed += (_, _) => closed.TrySetResult();
        await Task.Delay(250);
        return (dialog, closed.Task);
    }

    private static void Choose(ChooseSubtitleLanguageDialog dialog, string tag) =>
        new ButtonAutomationPeer(Descendants<Button>(dialog).Single(button => Equals(button.Tag, tag))).Invoke();

    private static async Task CheckOlderDeviceSelectionAsync(SettingsPage page, StackPanel host, SelectionStore store)
    {
        await LoadBrightnessDeviceAsync(page, host, 1440);
        Require(!SelectionLabels(host).Contains("Fallback subtitle language") && LanguageCombos(host).Length == 1, "revision 39 offers no fallback language");
        var (dialog, closed) = await PickAlwaysOnAsync(page, host);
        Choose(dialog, "ja");
        await closed.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitAsync(() => SelectedTag(FindBehaviorCombo(host)) == "always");
        Require(store.Writes.SequenceEqual([$"PUT {DeviceLanguageKey} \"ja\"", $"PUT {DeviceModeKey} \"always\""]),
            "an older server stores the language before Always on: " + string.Join(", ", store.Writes));
        Require(!store.AskedForFallback, "revision 39 is never asked for or sent the fallback language");
        Program.Log("PASS: device subtitle selection revision 39: no fallback row, read or write; the language is stored before Always on.");
    }

    private static async Task CheckUnconfirmedSelectionAsync(SettingsPage page, StackPanel host, SelectionStore store, bool batch, ToastService toasts)
    {
        store.Device.Clear();
        store.Profile[DeviceLanguageKey] = JsonValue.Create("und");
        await LoadBrightnessDeviceAsync(page, host, 1440);
        Require(HasLanguageNote(host), "an inherited und still needs a preferred language");
        var before = BehaviorCombo(host);
        var writes = store.Writes.Count;
        var reads = store.DeviceReads;
        var container = new ToastContainer();
        toasts.Register(container, page.DispatcherQueue);
        var parent = (Panel)page.Parent;
        parent.Children.Add(container);
        try
        {
            var (dialog, closed) = await PickAlwaysOnAsync(page, host);
            store.FailNextPut = batch ? "batch" : DeviceModeKey;
            Choose(dialog, "ja");
            await closed.WaitAsync(TimeSpan.FromSeconds(5));
            var message = AppStrings.Get("web.settings.device.saveFailed", fallback: "Couldn't save");
            await WaitAsync(() => Descendants<TextBlock>(container).Any(text => text.Text == message));
            await WaitAsync(() => store.DeviceReads > reads && FindBehaviorCombo(host) is { } current && current != before && SelectedTag(current) == "auto");
            Require(!dialog.Saved && store.Writes.Count == writes + (batch ? 1 : 2), "an uncertain save closes with an error and is not replayed");
            Require(batch ? HasLanguageNote(host) : SelectedTag(LanguageCombos(host)[0]) == "ja",
                "the re-read shows unchanged batch values or only the language stored on the older server");
        }
        finally { toasts.Unregister(); parent.Children.Remove(container); }
    }

    private static async Task CheckCurrentDeviceSelectionAsync(SettingsPage page, StackPanel host, SelectionStore store)
    {
        await LoadBrightnessDeviceAsync(page, host, 1440);
        var labels = SelectionLabels(host);
        Require(ReferenceEquals(Descendants<ComboBox>(host).First(), BehaviorCombo(host))
            && labels.SequenceEqual(["Preferred subtitle language", "Fallback subtitle language", "Show forced subtitles"]),
            "behavior, language, fallback and forced stand in order: " + string.Join(", ", labels));
        var languages = LanguageCombos(host);
        Require(languages.Length == 2 && languages[0].IsEnabled && !languages[1].IsEnabled && HasLanguageNote(host), "a missing language is pointed out and its fallback dimmed");
        var group = SelectionGroup(host);
        await CaptureAsync(group, "device-subtitles-none-1440.png");
        Resize(host, 460); await CaptureAsync(group, "device-subtitles-none-460.png"); Resize(host, 1440);

        // Closing the prompt leaves the behavior as it was and writes nothing.
        var (dialog, closed) = await PickAlwaysOnAsync(page, host);
        Require(SelectedTag(BehaviorCombo(host)) == "auto" && !Descendants<Button>(dialog).Any(button => Equals(button.Tag, "")), "the stored behavior stays shown, and the prompt offers no None");
        if (Descendants<Border>(dialog).FirstOrDefault(border => border.Name == "BackgroundElement") is { } surface) await CaptureAsync(surface, "device-subtitles-prompt.png");
        dialog.Hide(); await closed.WaitAsync(TimeSpan.FromSeconds(5)); await Task.Delay(150);
        Require(store.Writes.Count == 0 && SelectedTag(BehaviorCombo(host)) == "auto", "closing the prompt writes nothing");

        // A refused save keeps the prompt open; the next choice stores both in one request.
        (dialog, closed) = await PickAlwaysOnAsync(page, host);
        store.RefuseNext = true;
        Choose(dialog, "ja");
        await WaitAsync(() => store.Writes.Count == 1 && Descendants<Button>(dialog).Single(button => Equals(button.Tag, "fr")).IsEnabled);
        Require(!closed.IsCompleted && dialog.Attempted && !dialog.Saved, "a refused save keeps the prompt open");
        var other = Descendants<Button>(dialog).Single(button => AutomationProperties.GetAutomationId(button) == "SubtitleLanguageOther");
        new ButtonAutomationPeer(other).Invoke(); await Task.Delay(100);
        var code = Descendants<TextBox>(dialog).Single(box => AutomationProperties.GetAutomationId(box) == "SubtitleLanguageCode");
        var use = Descendants<Button>(dialog).Single(button => AutomationProperties.GetAutomationId(button) == "SubtitleLanguageUse");
        code.Text = "not a language"; await WaitAsync(() => !use.IsEnabled);
        foreach (var tag in new[] { "und", "UND" })
        {
            code.Text = "ja"; await WaitAsync(() => use.IsEnabled);
            code.Text = tag; await WaitAsync(() => !use.IsEnabled);
        }
        code.Text = "es-MX"; await WaitAsync(() => use.IsEnabled);
        var entry = Descendants<Border>(dialog).First(border => border.Name == "BackgroundElement");
        await CaptureAsync(entry, "device-subtitles-prompt-code.png");
        var cancel = Descendants<Button>(dialog).Single(button => AutomationProperties.GetAutomationId(button) == "SubtitleLanguageCancelCode");
        foreach (var action in new[] { use, cancel })
        {
            var corner = action.TransformToVisual(entry).TransformPoint(new Windows.Foundation.Point());
            Require(action.ActualWidth > 0 && corner.X >= 0 && corner.X + action.ActualWidth <= entry.ActualWidth &&
                corner.Y >= 0 && corner.Y + action.ActualHeight <= entry.ActualHeight, "the whole code action fits inside the prompt");
        }
        new ButtonAutomationPeer(use).Invoke();
        await closed.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitAsync(() => SelectedTag(FindBehaviorCombo(host)) == "always");
        Require(store.Writes.Count == 2 && store.Writes[1] == $"BATCH {DeviceLanguageKey} \"es-MX\", {DeviceModeKey} \"always\"",
            "one request stores both for the device: " + string.Join("; ", store.Writes));
        languages = LanguageCombos(host);
        Require(SelectedTag(languages[0]) == "es-MX" && languages[1].IsEnabled && !HasLanguageNote(host), "the rows show the stored language and the fallback applies");

        // None on the device is its own choice, not the profile's language. Off dims both languages, and each can still be cleared.
        store.Profile[DeviceLanguageKey] = JsonValue.Create("en"); store.Device[DeviceLanguageKey] = null; store.Device[DeviceModeKey] = JsonValue.Create("auto");
        await LoadBrightnessDeviceAsync(page, host, 1440);
        Require(SelectedTag(LanguageCombos(host)[0]) == "" && HasLanguageNote(host), "a stored None is not replaced by the profile's language");
        store.Device[DeviceModeKey] = JsonValue.Create("off"); store.Device[DeviceFallbackKey] = JsonValue.Create("fr");
        await LoadBrightnessDeviceAsync(page, host, 1440);
        Require(LanguageCombos(host).All(combo => !combo.IsEnabled) && BehaviorCombo(host).IsEnabled && !HasLanguageNote(host), "Off uses no language");
        var resets = Descendants<Button>(host).Where(button => Equals(button.Content, "Use your setting")).ToArray();
        Require(resets.Length == 3 && resets.All(button => button.IsEnabled), "an unused choice can still be cleared");
        await CaptureAsync(SelectionGroup(host), "device-subtitles-off-1440.png");
        Program.Log("PASS: device subtitle selection revision 40: order, note, dimming, prompt closed without a write, refused save, one batch write, stored None and Off.");
    }

    private sealed class SelectionStore(int revision)
    {
        public readonly Dictionary<string, JsonNode?> Profile = [], Device = [];
        public readonly List<string> Writes = [];
        public bool RefuseNext, AskedForFallback;
        public string? FailNextPut;
        public int DeviceReads;
        private static readonly Dictionary<string, string> Defaults = new()
        {
            [DeviceModeKey] = "\"auto\"", [DeviceLanguageKey] = "null", [DeviceFallbackKey] = "null", [DeviceForcedKey] = "true",
        };

        public async Task<HttpResponseMessage?> RespondAsync(HttpRequestMessage request)
        {
            var uri = request.RequestUri!;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync();
            if ((Uri.UnescapeDataString(uri.PathAndQuery) + body).Contains(DeviceFallbackKey)) AskedForFallback = true;
            if (uri.AbsolutePath.EndsWith("/contract/capabilities"))
                return Json(JsonSerializer.Serialize(new { api_version = 1, manifest_revision = revision, supports_batched_effective = true, supports_idempotent_writes = true, supports_batched_writes = revision >= 40 }));
            if (uri.AbsolutePath.EndsWith("/values/effective"))
            {
                if (!uri.Query.Contains("device_id=")) return null;
                DeviceReads++;
                var items = new JsonArray();
                foreach (var key in Defaults.Keys.Where(key => uri.Query.Contains("keys=" + key)))
                {
                    var source = Device.ContainsKey(key) ? "profile_device" : Profile.ContainsKey(key) ? "profile" : "default";
                    var value = source == "profile_device" ? Device[key] : source == "profile" ? Profile[key] : JsonNode.Parse(Defaults[key]);
                    items.Add(new JsonObject { ["key"] = key, ["source"] = source, ["scope"] = source == "default" ? null : source, ["value"] = value?.DeepClone() });
                }
                return Json(new JsonObject { ["items"] = items }.ToJsonString());
            }
            if (request.Method != HttpMethod.Put || !uri.AbsolutePath.Contains("/settings/values/")) return null;
            var name = Uri.UnescapeDataString(uri.Segments.Last());
            var entries = name == "batch" ? JsonNode.Parse(body)!["entries"]!.AsArray().OfType<JsonObject>().ToArray()
                : [new JsonObject { ["key"] = name, ["value"] = JsonNode.Parse(body)!["value"]?.DeepClone() }];
            Writes.Add((name == "batch" ? "BATCH " : "PUT ") + string.Join(", ", entries.Select(entry => entry["key"]!.GetValue<string>() + " " + (entry["value"]?.ToJsonString() ?? "null"))));
            if (RefuseNext) { RefuseNext = false; return new(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("{}") }; }
            if (name == FailNextPut) { FailNextPut = null; return new(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") }; }
            foreach (var entry in entries) Device[entry["key"]!.GetValue<string>()] = entry["value"]?.DeepClone();
            return Json("""{"items":[]}""");
        }
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
