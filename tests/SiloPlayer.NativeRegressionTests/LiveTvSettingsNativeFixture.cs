using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;

/// <summary>
/// Official #7062 on the real Settings page: the Live group at the foot of Playback and the TV rows of a device's page, for a
/// server that has them, one before them and a profile without Live TV. Dispatch: SILO_NATIVE_TEST_ONLY=live-tv-settings.
/// </summary>
internal static class LiveTvSettingsNativeFixture
{
    private const string Full = """{"state":"available","allowed":true,"supported_modes":["scheduled","live"],"live_buffer_default_seconds":5,"revision":"1"}""";

    internal static async Task RunAsync(StackPanel parent)
    {
        parent.RequestedTheme = ElementTheme.Dark;
        await OlderServerAsync(parent);
        await ProfileGroupAsync(parent);
        await ReconciliationAsync(parent);
        await CrossSurfaceAsync(parent);
        await DevicePageAsync(parent);
    }

    private static async Task OlderServerAsync(StackPanel parent)
    {
        using var host = new Host(new Wire { Capability = null });
        var (page, shell) = Show(parent, 1440);
        try
        {
            await Until(() => host.Wire.CapabilityReads == 1);
            await Task.Delay(400);
            Check(Card(page).Visibility == Visibility.Collapsed, "a server without Live TV shows no Live group");
            Check(!host.Wire.EffectiveReads.Any(read => read.Contains("tv.", StringComparison.Ordinal)), "no TV setting is asked for");
            Invoke(page, "ShowSettingsDetail", (Button)page.FindName("PlaybackTab"));
            await Task.Delay(200);
            Check(host.Wire.CapabilityReads == 1, "the missing route is asked once");
            Program.Log("PASS: a server without the TV routes has no Live group and is asked once.");
        }
        finally { parent.Children.Remove(shell); await Task.Delay(100); }
    }

    private static async Task ProfileGroupAsync(StackPanel parent)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new Host(new Wire { Capability = Full, CapabilityHold = release.Task });
        var (page, shell) = Show(parent, 1440);
        try
        {
            var card = Card(page);
            var panel = (StackPanel)page.FindName("PlaybackPanel");
            var combo = (ComboBox)page.FindName("LiveTvBufferComboBox");
            var toggle = (ToggleSwitch)page.FindName("LiveTvLogosToggle");
            await Until(() => host.Wire.CapabilityReads == 1);
            await Task.Delay(700);
            Check(card.Visibility == Visibility.Collapsed && ReferenceEquals(panel.Children[^1], card), "the group is absent until the answers are in, and is last");
            var above = panel.Children.OfType<FrameworkElement>().Where(child => child != card && child.Visibility == Visibility.Visible).ToArray();
            var before = above.Select(child => Bounds(child, panel)).ToArray();

            release.SetResult();
            await Until(() => card.Visibility == Visibility.Visible);
            page.UpdateLayout();
            await Task.Delay(300);
            Check(above.Select(child => Bounds(child, panel)).SequenceEqual(before), "nothing above the group moved when it appeared");
            Check(Bounds(card, panel).Top >= before.Max(bounds => bounds.Bottom), "the group is below what was on screen");
            Check(Items(combo).SequenceEqual(["Server default (5 seconds extra)", "Automatic", "5 seconds extra", "10 seconds extra"]),
                "buffer choices: " + string.Join(" | ", Items(combo)));
            Check(Selected(combo) == "Server default (5 seconds extra)" && combo.IsEnabled, "a profile with no choice of its own takes the server's: " + Selected(combo));
            Check(toggle.IsOn && toggle.IsEnabled, "logos are on until the profile turns them off");
            var neighbour = above.OfType<Border>().Last(border => border.Child is Grid { Children.Count: 2 });
            var mine = (FrameworkElement)((Grid)card.Child).Children[1];
            var theirs = (FrameworkElement)((Grid)neighbour.Child).Children[1];
            Check(Math.Abs(Bounds(mine, panel).Left - Bounds(theirs, panel).Left) < .5 && Math.Abs(mine.ActualWidth - theirs.ActualWidth) < .5,
                "the rows sit in the same column as the neighbouring groups");
            var row = (FrameworkElement)page.FindName("LiveTvBufferRow");
            Check(Math.Abs(combo.ActualWidth - 280) < .5 && Math.Abs(Bounds(combo, row).Right - row.ActualWidth) < 1, "the select is 280 wide at the right");
            var longest = new TextBlock { Text = LiveTvSettings.ServerDefaultLabel(10), FontSize = combo.FontSize, FontFamily = combo.FontFamily };
            longest.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Check(longest.DesiredSize.Width + combo.Padding.Left + combo.Padding.Right + 32 <= combo.ActualWidth, $"the longest choice fits the select: {longest.DesiredSize.Width}");
            card.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            await Task.Delay(300);
            await Capture(shell, "live-tv-settings-1440.png");
            Program.Log("PASS: the Live group appears once at the foot of Playback without moving anything.");

            var shown = Bounds(card, panel);
            combo.SelectedItem = Item(combo, "10 seconds extra");
            await Until(() => host.Wire.Writes.Count == 1 && combo.IsEnabled && host.Wire.EffectiveReads.Count == 2);
            Check(host.Wire.Writes[0] == ("PUT", "tv.live_buffer_seconds", "profile", """{"value":10}"""), "saved for the profile: " + host.Wire.Writes[0]);
            Check(Selected(combo) == "10 seconds extra" && card.Visibility == Visibility.Visible && Bounds(card, panel) == shown, "the choice shows in place");

            combo.SelectedItem = Item(combo, "Server default (5 seconds extra)");
            await Until(() => host.Wire.Writes.Count == 3 && combo.IsEnabled && Selected(combo) == "Server default (5 seconds extra)");
            Check(host.Wire.Writes[1] == ("DELETE", "tv.live_buffer_seconds", "profile", "") && host.Wire.Writes[2] == ("DELETE", "tv.live_buffer_seconds", "profile_device", ""),
                "the server's default deletes the profile's value and this device's");

            toggle.IsOn = false;
            await Until(() => host.Wire.Writes.Count == 4 && toggle.IsEnabled && host.Wire.EffectiveReads.Count == 4);
            Check(host.Wire.Writes[3] == ("PUT", "tv.on_screen_logos", "profile", """{"value":false}""") && !toggle.IsOn, "logos turned off for the profile");

            host.Wire.RefuseWrites = true;
            combo.SelectedItem = Item(combo, "Automatic");
            await Until(() => host.Wire.Writes.Count == 5 && combo.IsEnabled && Selected(combo) == "Server default (5 seconds extra)");
            toggle.IsOn = true;
            await Until(() => host.Wire.Writes.Count == 6 && toggle.IsEnabled && !toggle.IsOn);
            await Task.Delay(200);
            Check(host.Wire.Writes.Count == 6, "a refused save is neither repeated nor undone by a second write");
            host.Wire.RefuseWrites = false;
            Program.Log("PASS: choices are written for the profile, the server's default deletes them, and a refused save goes back.");

            // An amount this build does not offer, chosen for this device elsewhere.
            host.Wire.Stored[("tv.live_buffer_seconds", "profile_device")] = "7";
            Invoke(page, "ShowSettingsDetail", (Button)page.FindName("PlaybackTab"));
            await Until(() => Selected(combo) == "7 seconds extra");
            Check(Items(combo).SequenceEqual(["Server default (5 seconds extra)", "Automatic", "5 seconds extra", "7 seconds extra", "10 seconds extra"]),
                "the stored amount is kept among the choices: " + string.Join(" | ", Items(combo)));
            Check(host.Wire.CapabilityReads == 1, "the capability document is kept");

            page.Width = shell.Width = 560;
            page.UpdateLayout();
            await Task.Delay(500);
            card.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            await Task.Delay(300);
            var label = ((Grid)row).Children[0] as FrameworkElement;
            Check(Bounds(combo, row).Top >= Bounds(label!, row).Bottom && Math.Abs(combo.ActualWidth - row.ActualWidth) < 1, "narrow: the select stacks below its text");
            Check(Bounds(card, panel).Right <= panel.ActualWidth + .5, "narrow: the group stays inside the page");
            await Capture(shell, "live-tv-settings-560.png");

            combo.SelectedItem = Item(combo, "10 seconds extra");
            await Until(() => host.Wire.Writes.Count == 8 && combo.IsEnabled && Selected(combo) == "10 seconds extra");
            Check(host.Wire.Writes[7] == ("DELETE", "tv.live_buffer_seconds", "profile_device", ""), "the device's own amount no longer stands in front");
            Program.Log("PASS: an unknown stored amount is shown and kept, and the group stacks in a narrow window.");
        }
        finally { parent.Children.Remove(shell); await Task.Delay(100); }
    }

    private static async Task ReconciliationAsync(StackPanel parent)
    {
        using var host = new Host(new Wire { Capability = Full });
        var wire = host.Wire;
        wire.Stored[(LiveTvSettings.BufferKey, "profile")] = "5";
        wire.Stored[(LiveTvSettings.BufferKey, "profile_device")] = "10";
        var (page, shell) = Show(parent, 1440);
        try
        {
            var combo = (ComboBox)page.FindName("LiveTvBufferComboBox");
            var toggle = (ToggleSwitch)page.FindName("LiveTvLogosToggle");
            var retry = (Button)page.FindName("LiveTvRetryButton");
            await Until(() => Selected(combo) == "10 seconds extra" && toggle.IsEnabled);
            Check(host.Client.TryInvalidateAccessContext(host.Client.CaptureContext(), out _, transportCatchUp: true), "simulate reconnect");
            wire.FailEffective = true;
            toggle.IsOn = false;
            await Until(() => retry.Visibility == Visibility.Visible);
            Check(wire.Stored[(LiveTvSettings.LogosKey, "profile")] == "false" && !toggle.IsEnabled && Card(page).Visibility == Visibility.Visible,
                "the first edit after reconnect committed, but the failed refresh is not authoritative");
            wire.FailEffective = false;
            Invoke(page, "LiveTvRetryButton_Click", retry, new RoutedEventArgs());
            await Until(() => toggle.IsEnabled && !toggle.IsOn);

            wire.FailEffective = true;
            combo.SelectedItem = Item(combo, "Server default (5 seconds extra)");
            await Until(() => retry.Visibility == Visibility.Visible);
            Check(!combo.IsEnabled && !wire.Stored.Keys.Any(pair => pair.Key == LiveTvSettings.BufferKey),
                "both deletes committed without restoring the obsolete device source");
            wire.FailEffective = false;
            Invoke(page, "LiveTvRetryButton_Click", retry, new RoutedEventArgs());
            await Until(() => combo.IsEnabled && Selected(combo) == "Server default (5 seconds extra)");
            Check(wire.Writes.Count == 3, "retry only reads");

            var reads = wire.EffectiveReads.Count;
            var fault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.EffectiveHold = fault.Task;
            var retired = (Task)Invoke(page, "LoadLiveTvSettingsAsync")!;
            await Until(() => wire.EffectiveReads.Count > reads);
            fault.SetException(new ApiException("fixture", "retired read", 500));
            // Cancel on this dispatcher turn, before the faulted read resumes on the UI thread.
            Invoke(page, "CancelLiveTvSettingsRead");
            wire.EffectiveHold = null;
            await (Task)Invoke(page, "LoadLiveTvSettingsAsync")!;
            await retired;
            Check(toggle.IsEnabled && !toggle.IsOn && retry.Visibility == Visibility.Collapsed, "a late fault cannot replace the new read");

            host.Client.InvalidateAccessContext();
            toggle.IsOn = true;
            await Until(() => toggle.IsEnabled && !toggle.IsOn);
            Check(wire.Writes.Count == 3, "permission changes do not authorize a stale edit");
            Program.Log("PASS: failed TV reconciliation, retry, transport catch-up, permission changes and retired faults.");
        }
        finally { parent.Children.Remove(shell); await Task.Delay(100); }
    }

    private static async Task CrossSurfaceAsync(StackPanel parent)
    {
        var put = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new Host(new Wire { Capability = Full, ProfileHold = put.Task });
        var wire = host.Wire;
        var deviceKey = (LiveTvSettings.BufferKey, "profile_device");
        wire.Stored[deviceKey] = "10";
        var (page, shell) = Show(parent, 1440);
        var rows = new StackPanel { Width = 900 };
        parent.Children.Add(rows);
        try
        {
            var combo = (ComboBox)page.FindName("LiveTvBufferComboBox");
            await Until(() => Selected(combo) == "10 seconds extra");
            combo.SelectedItem = Item(combo, "5 seconds extra");
            await Until(() => wire.Writes.Count == 1);
            Invoke(page, "ShowSettingsOverview");
            var device = new UserDevice { DeviceId = "here", IsCurrentDevice = true, DevicePlatform = "windows", ProfileId = "primary-fixture" };
            var detail = (Task)Invoke(page, "LoadDeviceDetailAsync", device, rows, (Func<Task>)(() => Task.CompletedTask),
                (Action<int>)(_ => { }), (Action<bool>)(_ => { }))!;
            await Task.Yield();
            Check(!detail.IsCompleted && wire.EffectiveReads.Count == 1, "device detail waits for the profile PUT and override DELETE");
            put.SetResult();
            await detail;
            rows.UpdateLayout();
            var deviceCombo = Descendants(rows).OfType<ComboBox>().Single();
            Check(Selected(deviceCombo) == "5 seconds extra" && !wire.Stored.ContainsKey(deviceKey), "device sees completed profile save");
            deviceCombo.SelectedItem = Item(deviceCombo, "10 seconds extra");
            await Until(() => wire.Stored.GetValueOrDefault(deviceKey) == "10");

            wire.EffectiveHold = read.Task;
            Invoke(page, "ShowSettingsDetail", (Button)page.FindName("PlaybackTab"));
            await Until(() => wire.EffectiveReads.Count == 3);
            Check(!combo.IsEnabled, "the retained profile choice cannot be edited during the replacement read");
            combo.SelectedItem = Item(combo, "Automatic");
            Check(wire.Writes.Count == 3, "a stale selection cannot write");
            read.SetResult();
            await Until(() => combo.IsEnabled && Selected(combo) == "10 seconds extra");
            combo.SelectedItem = Item(combo, "Automatic");
            await Until(() => combo.IsEnabled && wire.Writes.Count == 5);
            Check(!wire.Stored.ContainsKey(deviceKey) && Selected(combo) == "Automatic", "the fresh device source causes the override to be cleared");
            Program.Log("PASS: Live TV device and profile changes respect pending writes and fresh override sources.");
        }
        finally
        {
            put.TrySetResult(); read.TrySetResult();
            parent.Children.Remove(rows); parent.Children.Remove(shell); await Task.Delay(100);
        }
    }

    private static async Task DevicePageAsync(StackPanel parent)
    {
        var device = new UserDevice { DeviceId = "living-room", DeviceName = "Living room PC", DevicePlatform = "windows", ProfileId = "primary-fixture" };
        async Task<(StackPanel Rows, Border Shell)> LoadAsync()
        {
            var page = new SettingsPage();
            var rows = new StackPanel { Spacing = 16, Width = 900 };
            var shell = new Border { Width = 948, Padding = new(24), Background = (Brush)Application.Current.Resources["AppBackgroundBrush"], Child = rows };
            parent.Children.Add(shell);
            await (Task)Invoke(page, "LoadDeviceDetailAsync", device, rows, (Func<Task>)(() => Task.CompletedTask),
                (Action<int>)(_ => { }), (Action<bool>)(_ => { }))!;
            shell.UpdateLayout();
            await Task.Delay(400);
            return (rows, shell);
        }

        using (var host = new Host(new Wire { Capability = Full }))
        {
            var (rows, shell) = await LoadAsync();
            try
            {
                var texts = Descendants(rows).OfType<TextBlock>().Select(text => text.Text).ToArray();
                Check(texts.Contains("Live TV buffer") && texts.Contains("Channel logos on screen") && texts.Contains("Server default") && texts.Contains("Picture"),
                    "the device's page has both TV rows: " + string.Join(" | ", texts));
                var combo = Descendants(rows).OfType<ComboBox>().Single();
                Check(Items(combo).SequenceEqual(["Automatic", "5 seconds extra", "10 seconds extra"]) && Selected(combo) == "Automatic", "device buffer choices");
                await Capture(shell, "live-tv-settings-device.png");
                combo.SelectedItem = Item(combo, "10 seconds extra");
                await Until(() => host.Wire.Writes.Count == 1);
                Check(host.Wire.Writes[0] == ("PUT", "tv.live_buffer_seconds", "profile_device", """{"value":10}"""), "saved for the device: " + host.Wire.Writes[0]);
                Program.Log("PASS: a device's page overrides the buffer and the logos.");
            }
            finally { parent.Children.Remove(shell); await Task.Delay(100); }
        }

        foreach (var (capability, revision, buffer, logos) in new[]
        {
            (Capability: (string?)"""{"state":"disabled","allowed":false,"supported_modes":[]}""", Revision: 39, Buffer: false, Logos: false),
            (Capability: """{"state":"available","allowed":true,"supported_modes":["scheduled"]}""", Revision: 39, Buffer: false, Logos: true),
            (Capability: Full, Revision: 38, Buffer: false, Logos: false),
        })
        {
            using var host = new Host(new Wire { Capability = capability, ManifestRevision = revision });
            var (rows, shell) = await LoadAsync();
            try
            {
                var texts = Descendants(rows).OfType<TextBlock>().Select(text => text.Text).ToArray();
                var asked = string.Join('&', host.Wire.EffectiveReads);
                Check(texts.Contains("Picture") && texts.Contains("Live TV buffer") == buffer && texts.Contains("Channel logos on screen") == logos
                    && asked.Contains("tv.live_buffer_seconds", StringComparison.Ordinal) == buffer && asked.Contains("tv.on_screen_logos", StringComparison.Ordinal) == logos,
                    $"device rows for revision {revision} and {capability}");
                Check(revision >= 39 || host.Wire.CapabilityReads == 0, "an older settings contract asks nothing about TV");
            }
            finally { parent.Children.Remove(shell); await Task.Delay(100); }
        }
        Program.Log("PASS: a device's page leaves out what the profile or the server does not offer.");
    }

    private static (SettingsPage Page, Border Shell) Show(StackPanel parent, double width)
    {
        var page = new SettingsPage { Width = width, Height = 900 };
        var shell = new Border { Width = width, Background = (Brush)Application.Current.Resources["AppBackgroundBrush"], Child = page };
        parent.Children.Add(shell);
        page.UpdateLayout();
        Invoke(page, "BuildSettingsOverview");
        Invoke(page, "ShowSettingsDetail", (Button)page.FindName("PlaybackTab"));
        return (page, shell);
    }

    private static Border Card(SettingsPage page) => (Border)page.FindName("LiveTvSettingsCard");
    private static Rect Bounds(FrameworkElement element, UIElement relativeTo)
        => element.TransformToVisual(relativeTo).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    private static string[] Items(ComboBox combo) => combo.Items.OfType<ComboBoxItem>().Select(item => (string)item.Content).ToArray();
    private static ComboBoxItem Item(ComboBox combo, string content) => combo.Items.OfType<ComboBoxItem>().Single(item => (string)item.Content == content);
    private static string? Selected(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Content as string;

    private static object? Invoke(object owner, string name, params object?[] args)
        => owner.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(owner, args);
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Until(Func<bool> ready)
    {
        for (var attempt = 0; attempt < 300; attempt++) { if (ready()) return; await Task.Delay(20); }
        throw new InvalidOperationException("Live TV settings fixture did not settle.");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var next in Descendants(child)) yield return next;
        }
    }

    private static async Task Capture(FrameworkElement element, string name)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        var pixels = (await bitmap.GetPixelsAsync()).ToArray();
        var folder = await StorageFolder.GetFolderFromPathAsync(Program.ResultDirectory);
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
    }

    /// <summary>The app's services over one wire, put back when disposed.</summary>
    private sealed class Host : IDisposable
    {
        private static readonly FieldInfo Field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        private readonly object? _previous;
        private readonly HttpClient _http;
        private readonly ServiceProvider _services;
        internal Wire Wire { get; }
        internal SiloApiClient Client => _services.GetRequiredService<SiloApiClient>();

        internal Host(Wire wire)
        {
            Wire = wire;
            _http = new HttpClient(wire);
            var client = new SiloApiClient(_http);
            client.SetBaseUrl("https://live-tv-settings-fixture.invalid");
            var auth = new AuthService(client, new AuthApi(client));
            auth.SetTokens("fixture-token", "fixture-refresh", 86400);
            auth.SetCurrentUser(new() { Id = "42", Role = "user" });
            auth.SelectProfile("primary-fixture", profile: new() { Id = "primary-fixture", Name = "Primary", IsPrimary = true });
            var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "live-tv-settings-settings"));
            var api = new SettingsApi(client);
            var theme = new ThemeService(settings, api);
            var vm = new SettingsViewModel(api, new CatalogApi(client), new AuthApi(client), new HistoryImportApi(client), new WatchProvidersApi(client),
                auth, theme, settings, new AccessibilityService(settings, theme), _ => { });
            var tv = new TvPlaybackApi(client);
            _services = new ServiceCollection()
                .AddSingleton(client).AddSingleton(api).AddSingleton(settings).AddSingleton(theme).AddSingleton(vm)
                .AddSingleton(new CatalogApi(client)).AddSingleton(new AuthApi(client)).AddSingleton(new RequestsApi(client)).AddSingleton(auth)
                .AddSingleton(new CardOverlayService(api)).AddSingleton(new UICustomizationService(api)).AddSingleton(new ToastService())
                .AddSingleton(new AccessibilityService(settings, theme)).AddSingleton(new WebhookSyncApi(client))
                .AddSingleton(tv).AddSingleton(new TvPlaybackGate(client, tv))
                .BuildServiceProvider();
            _previous = Field.GetValue(null);
            Field.SetValue(null, _services);
        }

        public void Dispose()
        {
            Field.SetValue(null, _previous);
            _services.Dispose();
            _http.Dispose();
        }
    }

    private sealed class Wire : HttpMessageHandler
    {
        /// <summary>The TV capability document; null is a server without the route.</summary>
        internal string? Capability;
        internal Task? CapabilityHold;
        internal Task? ProfileHold;
        internal Task? EffectiveHold;
        internal bool FailEffective;
        internal int ManifestRevision = 39;
        internal bool RefuseWrites;
        internal int CapabilityReads;
        internal readonly List<string> EffectiveReads = [];
        internal readonly List<(string Method, string Key, string Scope, string Body)> Writes = [];
        internal readonly Dictionary<(string Key, string Scope), string> Stored = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            if (path == "/api/v2/tv/capabilities")
            {
                CapabilityReads++;
                if (CapabilityHold != null) await CapabilityHold;
                return Capability == null ? Json(HttpStatusCode.NotFound, "{\"title\":\"Not found\"}") : Json(HttpStatusCode.OK, Capability);
            }
            if (path == "/api/v2/settings/contract/capabilities")
                return Json(HttpStatusCode.OK, $$"""{"api_version":1,"manifest_revision":{{ManifestRevision}},"supports_batched_effective":true,"supports_idempotent_writes":true,"client_families":["desktop"]}""");
            if (path == "/api/v2/settings/values/effective")
            {
                EffectiveReads.Add(query);
                if (EffectiveHold != null) await EffectiveHold;
                if (FailEffective) return Json(HttpStatusCode.InternalServerError, "{\"title\":\"Fixture read failure\"}");
                var items = query.TrimStart('?').Split('&').Where(part => part.StartsWith("keys=", StringComparison.Ordinal)).Select(part => part[5..])
                    .Where(key => key.StartsWith("tv.", StringComparison.Ordinal) || key == "player.hdr_enabled")
                    .Select(Effective);
                return Json(HttpStatusCode.OK, "{\"items\":[" + string.Join(',', items) + "],\"revision\":1}");
            }
            if (path.StartsWith("/api/v2/settings/values/", StringComparison.Ordinal) && request.Method != HttpMethod.Get)
            {
                var key = path["/api/v2/settings/values/".Length..];
                var scope = query.TrimStart('?').Split('&').Single(part => part.StartsWith("scope=", StringComparison.Ordinal))[6..];
                var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
                Writes.Add((request.Method.Method, key, scope, body));
                if (scope == "profile" && ProfileHold != null) await ProfileHold;
                if (RefuseWrites) return Json(HttpStatusCode.InternalServerError, "{\"title\":\"Fixture refusal\"}");
                if (request.Method == HttpMethod.Put) Stored[(key, scope)] = JsonDocument.Parse(body).RootElement.GetProperty("value").GetRawText();
                else if (!Stored.Remove((key, scope))) return Json(HttpStatusCode.NotFound, "{\"title\":\"Not found\"}");
                return Json(HttpStatusCode.OK, "{}");
            }
            return Json(HttpStatusCode.OK, "{\"items\":[],\"page\":{\"has_more\":false}}");
        }

        private string Effective(string key)
        {
            var (value, source) = Stored.TryGetValue((key, "profile_device"), out var device) ? (device, "profile_device")
                : Stored.TryGetValue((key, "profile"), out var profile) ? (profile, "profile")
                : (key == "tv.live_buffer_seconds" ? "0" : "true", "default");
            return $$"""{"key":"{{key}}","value":{{value}},"source":"{{source}}","scope":"{{source}}"}""";
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json)
            => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
