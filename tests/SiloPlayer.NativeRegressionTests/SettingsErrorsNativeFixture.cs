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
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using Windows.Graphics.Imaging;
using Windows.Storage;

/// <summary>
/// Official #6922 on the real Settings page and notification settings: a failed Plex sign-in, email, Discord or webhook request shows
/// the server's problem text or the translated sentence for the action, never exception text or a plex.tv body.
/// The Plex sign-in always fails before a browser would open. Dispatch: SILO_NATIVE_TEST_ONLY=settings-errors.
/// </summary>
internal static class SettingsErrorsNativeFixture
{
    private const string Raw = "No such host is known";
    private const string LongProblem = "Plex could not be reached from the server because its outbound connection was refused; ask the administrator to check the proxy settings and try the sign-in again.";

    internal static async Task RunAsync(StackPanel parent)
    {
        var wire = new Wire();
        using var http = new HttpClient(wire);
        using var plex = new PlexBrowserAuthApi(wire.Plex);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://settings-errors-fixture.invalid");
        var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("fixture-token", "fixture-refresh", 86400);
        auth.SetCurrentUser(new() { Id = "42", Role = "user" });
        auth.SelectProfile("primary-fixture", profile: new() { Id = "primary-fixture", Name = "Primary", IsPrimary = true });
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "settings-errors-settings"));
        var api = new SettingsApi(client);
        var notifications = new NotificationsApi(client);
        var theme = new ThemeService(settings, api);
        var launches = 0;
        var vm = new SettingsViewModel(api, new CatalogApi(client), new AuthApi(client), new HistoryImportApi(client), new WatchProvidersApi(client),
            auth, theme, settings, new AccessibilityService(settings, theme), _ => launches++);
        using var services = new ServiceCollection()
            .AddSingleton(client).AddSingleton(api).AddSingleton(settings).AddSingleton(theme).AddSingleton(vm)
            .AddSingleton(new CatalogApi(client)).AddSingleton(new AuthApi(client)).AddSingleton(new RequestsApi(client)).AddSingleton(auth)
            .AddSingleton(new CardOverlayService(api)).AddSingleton(new UICustomizationService(api)).AddSingleton(new ToastService())
            .AddSingleton(new AccessibilityService(settings, theme)).AddSingleton(plex).AddSingleton(new WebhookSyncApi(client))
            .AddSingleton(notifications).AddTransient(_ => new NotificationSettingsViewModel(notifications, auth))
            .BuildServiceProvider();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = field.GetValue(null);
        field.SetValue(null, services);
        try
        {
            await HistoryImportAsync(parent, vm, wire, () => launches);
            await WebhookSyncAsync(parent, wire);
            await NotificationsAsync(parent, wire, client);
        }
        finally { field.SetValue(null, previous); }
    }

    private static async Task HistoryImportAsync(StackPanel parent, SettingsViewModel vm, Wire wire, Func<int> launches)
    {
        var page = new SettingsPage { Width = 1440, Height = 1500 };
        parent.Children.Add(page);
        try
        {
            await Task.Delay(100);
            Invoke(page, "BuildSettingsOverview");
            Invoke(page, "ShowSettingsDetail", (Button)page.FindName("ImportTab"));
            Invoke(page, "ImportSourceCard_Click", (Button)page.FindName("ImportSourcePlexCard"), new RoutedEventArgs());
            var text = (TextBlock)page.FindName("PlexAuthErrorText");
            var panel = (FrameworkElement)page.FindName("PlexAuthErrorPanel");

            wire.PinMode = "offline";
            await vm.PlexAuthStartCommand.ExecuteAsync(null);
            Invoke(page, "UpdateImportPanelVisibility");
            Check(text.Text == "Failed to start Plex sign-in", "a PIN request that never arrived reads: " + text.Text);

            wire.PinMode = "ok"; wire.CheckOffline = true;
            await vm.PlexAuthStartCommand.ExecuteAsync(null);
            Invoke(page, "UpdateImportPanelVisibility");
            Check(launches() == 1 && text.Text == "Failed to finish Plex sign-in", "a failure after the browser opened reads: " + text.Text);
            Program.Log("PASS: History Import names the Plex step that failed, without exception text.");

            wire.PinMode = "refused";
            await vm.PlexAuthStartCommand.ExecuteAsync(null);
            Invoke(page, "UpdateImportPanelVisibility");
            Check(text.Text == LongProblem, "a server problem reads as sent: " + text.Text);
            foreach (var width in new[] { 1440, 560 })
            {
                page.Width = width; page.UpdateLayout(); panel.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false }); await Task.Delay(200);
                Check(panel.Visibility == Visibility.Visible && text.ActualWidth > 0 && text.ActualWidth <= panel.ActualWidth && !text.IsTextTrimmed
                    && (width == 1440 || text.ActualHeight > 30), $"the long message wraps inside its panel at {width}");
                await Capture(panel, $"settings-errors-history-plex-{width}.png");
            }
            Program.Log("PASS: a server problem shows its own text and wraps inside the error panel.");
        }
        finally { parent.Children.Remove(page); await Task.Delay(100); }
    }

    private static async Task WebhookSyncAsync(StackPanel parent, Wire wire)
    {
        var page = new SettingsPage { Width = 1440, Height = 1500 };
        parent.Children.Add(page);
        try
        {
            await Task.Delay(200);
            Invoke(page, "BuildSettingsOverview");
            Invoke(page, "ShowSettingsDetail", (Button)page.FindName("WebhookSyncTab"));
            await Task.Delay(300);
            var status = (TextBlock)page.FindName("WebhookPlexAuthStatus");
            var button = (Button)page.FindName("WebhookPlexSignInButton");
            var panel = (FrameworkElement)page.FindName("WebhookPlexAuthPanel");
            var profiles = (ComboBox)page.FindName("WebhookDefaultProfileCombo");
            profiles.Items.Add(new ComboBoxItem { Content = "Primary", Tag = "primary-fixture" });
            profiles.SelectedIndex = 0;
            var create = (Button)page.FindName("WebhookCreateConnectionButton");
            var servers = (ComboBox)page.FindName("WebhookPlexServerCombo");
            Invoke(page, "SetWebhookPlexServers", new List<PlexBrowserResource>
            {
                new() { Name = "Previous", ClientIdentifier = "old-server", AccessToken = "old-token" },
            });
            Check(create.IsEnabled, "a discovered server and default profile allow creation");
            var providers = (ComboBox)page.FindName("WebhookProviderCombo");
            providers.SelectedIndex = 1;
            ((TextBox)page.FindName("WebhookManualServerName")).Text = "Manual";
            Invoke(page, "WebhookCreateConnection_Click", create, new RoutedEventArgs());
            await Until(() => wire.ConnectionBody is not null && create.IsEnabled);
            using var body = JsonDocument.Parse(wire.ConnectionBody!);
            Check(body.RootElement.GetProperty("provider").GetString() == "emby" &&
                !body.RootElement.TryGetProperty("access_token", out _) && !body.RootElement.TryGetProperty("base_url", out _) &&
                !body.RootElement.TryGetProperty("server_id", out _), "manual connections never inherit Plex credentials");
            providers.SelectedIndex = 0;
            foreach (var (mode, expected) in new[] { ("offline", "Failed to start Plex sign-in"), ("timeout", "Failed to start Plex sign-in"), ("refused", "Plex request failed with status 401") })
            {
                wire.PlexMode = mode; status.Text = "";
                Invoke(page, "WebhookPlexSignIn_Click", button, new RoutedEventArgs());
                await Until(() => button.IsEnabled && status.Text.Length > 0 && !status.Text.StartsWith("Starting", StringComparison.Ordinal));
                Check(status.Text == expected, $"{mode}: Webhook Sync reads '{status.Text}'");
                Check(!create.IsEnabled && servers.SelectedItem is null && servers.Items.Count == 0, "failed reauthentication retires the previous Plex server");
            }
            foreach (var width in new[] { 1440, 560 })
            {
                page.Width = width; page.UpdateLayout(); panel.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false }); await Task.Delay(200);
                await Capture(panel, $"settings-errors-webhook-plex-{width}.png");
            }
            Program.Log("PASS: Webhook Sync shows the plex.tv status, never its body, and names a sign-in that could not start.");
        }
        finally { parent.Children.Remove(page); await Task.Delay(100); }
    }

    private static async Task NotificationsAsync(StackPanel parent, Wire wire, SiloApiClient client)
    {
        var control = new NotificationSettingsControl { Width = 900 };
        var shell = new Border { Width = 948, Padding = new(24), Background = (Brush)Application.Current.Resources["AppBackgroundBrush"], Child = control };
        parent.Children.Add(shell);
        try
        {
            var vm = control.ViewModel;
            await Until(() => !vm.IsLoading && vm.Webhooks.Count == 1);
            async Task Expect(Func<Task> action, string expected)
            {
                await action();
                Check(vm.ErrorMessage == expected, $"expected '{expected}', got '{vm.ErrorMessage}'");
            }
            vm.EmailAddressInput = "viewer@example.invalid";
            await Expect(vm.RequestEmailAddressAsync, "Failed to queue verification request");
            await Expect(() => vm.StartDiscordLinkAsync(), "Failed to start Discord link");
            await Expect(() => vm.SaveWebhookAsync(null, new() { Name = "New", Url = "https://hook.example.invalid" }), "Failed to create webhook");
            await Expect(() => vm.SaveWebhookAsync("hook-1", new() { Name = "Renamed" }), "Failed to update webhook");
            var reads = wire.WebhookReads;
            var writes = wire.WebhookWrites;
            await Expect(() => vm.ToggleWebhookAsync(vm.Webhooks[0], false), "Failed to update webhook");
            Check(wire.WebhookReads == reads + 1 && wire.WebhookWrites == writes + 1, "an uncertain toggle reads once without replaying the write");
            control.UpdateLayout();
            await Until(() => Descendants(control).OfType<ToggleSwitch>().Any(item => ReferenceEquals(item.Tag, vm.Webhooks[0]) && item.IsOn));
            var toggle = Descendants(control).OfType<ToggleSwitch>().Single(item => ReferenceEquals(item.Tag, vm.Webhooks[0]));
            wire.NextWrite = Wire.Json(HttpStatusCode.Conflict, "{\"detail\":\"Webhook update refused.\"}");
            toggle.IsOn = false;
            await Until(() => !vm.IsBusy && toggle.IsEnabled && vm.ErrorMessage == "Webhook update refused.");
            Check(toggle.IsOn && vm.Webhooks[0].Enabled && wire.WebhookWrites == writes + 2, "refused toggle restores the confirmed switch without a second PUT");
            wire.RefuseWrites = true;
            vm.EmailAddressInput = "viewer@example.invalid";
            await Expect(vm.RequestEmailAddressAsync, "That address is already used.");
            wire.RefuseWrites = false;
            await Expect(() => vm.SaveWebhookAsync(null, new() { Name = "New", Url = "https://hook.example.invalid" }), "Failed to create webhook");
            foreach (var width in new[] { 948, 420 })
            {
                shell.Width = width; control.Width = width - 48; shell.UpdateLayout(); await Task.Delay(300);
                var shown = Descendants(control).OfType<TextBlock>().Where(text => text.Text == vm.ErrorMessage).ToArray();
                Check(shown.Length == 1 && shown[0].ActualWidth > 0, $"the notification settings show the message at {width}");
                await Capture(shell, $"settings-errors-notifications-{width}.png");
            }
            Check(!Descendants(control).OfType<TextBlock>().Any(text => text.Text.Contains(Raw, StringComparison.Ordinal)), "no exception text is shown");
            foreach (var json in new[] { "{}", "{\"url\":\"not a uri\"}", "{\"url\":\"file:///untrusted\"}" })
            {
                wire.NextWrite = Wire.Json(HttpStatusCode.OK, json);
                var launched = false;
                await Expect(() => vm.StartDiscordLinkAsync(_ => Task.FromResult(launched = true)), "Failed to start Discord link");
                Check(!launched, "invalid Discord links cannot reach the browser");
            }
            const string discord = "{\"url\":\"https://approval-fixture.invalid/discord\"}";
            wire.NextWrite = Wire.Json(HttpStatusCode.OK, discord);
            await Expect(() => vm.StartDiscordLinkAsync(_ => Task.FromResult(false)), "Failed to start Discord link");
            wire.NextWrite = Wire.Json(HttpStatusCode.OK, discord);
            await Expect(() => vm.StartDiscordLinkAsync(_ => throw new InvalidOperationException(Raw)), "Failed to start Discord link");
            wire.NextWrite = Task.FromException<HttpResponseMessage>(new TaskCanceledException("Synthetic client timeout."));
            await Expect(() => vm.StartDiscordLinkAsync(), "Failed to start Discord link");

            wire.FailRefresh = true;
            Invoke(control, "SetEmailEditorOpen", true);
            vm.EmailAddressInput = "viewer@example.invalid";
            wire.NextWrite = Wire.Json(HttpStatusCode.OK, "{\"current\":true}");
            await (Task)Invoke(control, "SubmitEmailAddressAsync")!;
            Check(vm.StatusMessage == "Verification request queued." && vm.ErrorMessage == "Couldn’t load preferences." &&
                vm.EmailAddressInput == "" && ((FrameworkElement)control.FindName("EmailAddressEditor")).Visibility == Visibility.Collapsed,
                "a failed read does not invite resending the accepted verification");
            vm.EmailAddressInput = "viewer@example.invalid";
            wire.NextWrite = Wire.Json(HttpStatusCode.OK, "{\"current\":false}");
            await vm.RequestEmailAddressAsync();
            Check(vm.StatusMessage == "This verification request is no longer pending.", "a replay reports the receipt's current state");

            const string reload = "Could not load webhooks.";
            wire.NextWrite = Wire.Json(HttpStatusCode.Created, "{\"id\":\"hook-2\",\"type\":\"generic\",\"name\":\"New\",\"signing_secret\":\"once\"}");
            var created = await vm.SaveWebhookAsync(null, new() { Name = "New", Url = "https://hook.example.invalid" });
            Check(created?.SigningSecret == "once" && vm.ErrorMessage == reload && vm.StatusMessage != null, "create preserves the secret on refresh failure");
            wire.NextWrite = Wire.Json(HttpStatusCode.OK, "{\"id\":\"hook-1\",\"name\":\"Renamed\",\"etag\":\"\\\"v2\\\"\",\"enabled\":true}");
            await Expect(() => vm.SaveWebhookAsync("hook-1", new() { Name = "Renamed" }), reload);
            Check(vm.Webhooks[0].Name == "Renamed", "the confirmed update survives refresh failure");
            wire.NextWrite = Wire.Json(HttpStatusCode.OK, "{\"id\":\"hook-1\",\"name\":\"Renamed\",\"etag\":\"\\\"v3\\\"\",\"enabled\":false}");
            await Expect(() => vm.ToggleWebhookAsync(vm.Webhooks[0], false), reload);
            Check(!vm.Webhooks[0].Enabled, "the confirmed toggle survives refresh failure");

            void CatchUp() => Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true),
                "the same profile reconnects");
            wire.FailRefresh = false;
            reads = wire.WebhookReads;
            var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.NextWrite = pending.Task;
            var creating = vm.SaveWebhookAsync(null, new() { Name = "New", Url = "https://hook.example.invalid" });
            await Until(() => wire.NextWrite is null);
            CatchUp();
            pending.SetResult(await Wire.Json(HttpStatusCode.Created, "{\"id\":\"hook-2\",\"type\":\"generic\",\"name\":\"New\",\"signing_secret\":\"once\"}"));
            Check((await creating)?.SigningSecret == "once" && vm.StatusMessage != null && vm.ErrorMessage is null && wire.WebhookReads == reads + 1,
                "catch-up during creation keeps the one-time secret and refreshes the list");

            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.NextWebhookRead = pending.Task;
            wire.NextWrite = Wire.Json(HttpStatusCode.Created, "{\"id\":\"hook-3\",\"type\":\"generic\",\"name\":\"Third\",\"signing_secret\":\"third\"}");
            creating = vm.SaveWebhookAsync(null, new() { Name = "Third", Url = "https://hook.example.invalid" });
            await Until(() => wire.NextWebhookRead is null);
            CatchUp();
            pending.SetResult(await Wire.Json(HttpStatusCode.OK, "{\"items\":[],\"page\":{\"has_more\":false}}"));
            Check((await creating)?.SigningSecret == "third" && vm.StatusMessage != null && vm.ErrorMessage is null &&
                wire.WebhookReads == reads + 3 && vm.Webhooks.Count == 1, "catch-up during refresh replaces only the stale list read");

            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.NextWrite = pending.Task;
            Invoke(control, "SetEmailEditorOpen", true);
            vm.EmailAddressInput = "viewer@example.invalid";
            var submitting = (Task)Invoke(control, "SubmitEmailAddressAsync")!;
            await Until(() => wire.NextWrite is null);
            CatchUp();
            pending.SetResult(await Wire.Json(HttpStatusCode.OK, "{\"current\":true}"));
            await submitting;
            Check(vm.StatusMessage == "Verification request queued." && vm.ErrorMessage is null && vm.EmailAddressInput == "" &&
                ((FrameworkElement)control.FindName("EmailAddressEditor")).Visibility == Visibility.Collapsed,
                "catch-up preserves an accepted verification and closes the editor");

            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.NextWrite = pending.Task;
            var linking = vm.StartDiscordLinkAsync();
            await Until(() => wire.NextWrite is null);
            CatchUp();
            pending.SetResult(await Wire.Json(HttpStatusCode.Conflict, "{\"detail\":\"Link refused.\"}"));
            Check(await linking is null && vm.ErrorMessage == "Link refused.", "catch-up preserves the current owner's refusal");

            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.NextWrite = pending.Task;
            linking = vm.StartDiscordLinkAsync();
            await Until(() => wire.NextWrite is null);
            client.InvalidateAccessContext();
            pending.SetResult(await Wire.Json(HttpStatusCode.Conflict, "{\"detail\":\"Old profile refusal\"}"));
            Check(await linking is null && vm.ErrorMessage is null, "a retired Discord refusal is silent");
            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.NextWrite = pending.Task;
            vm.EmailAddressInput = "previous@example.invalid";
            var verification = vm.RequestEmailAddressAsync();
            await Until(() => wire.NextWrite is null);
            client.SetProfile("another-profile");
            vm.EmailAddressInput = "current@example.invalid";
            pending.SetResult(await Wire.Json(HttpStatusCode.OK, "{\"current\":true}"));
            Check(!await verification && vm.ErrorMessage is null && vm.StatusMessage is null && vm.EmailAddressInput == "current@example.invalid",
                "a retired verification cannot publish success or clear a new draft");
            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.NextWrite = pending.Task;
            creating = vm.SaveWebhookAsync(null, new() { Name = "Old", Url = "https://hook.example.invalid" });
            await Until(() => wire.NextWrite is null);
            client.SetProfile("primary-fixture");
            pending.SetResult(await Wire.Json(HttpStatusCode.Created, "{\"id\":\"old\",\"signing_secret\":\"private\"}"));
            Check(await creating is null && vm.ErrorMessage is null && vm.StatusMessage is null, "a retired creation cannot expose the previous owner's secret");
            Program.Log("PASS: notification settings name the failed action, and keep the server's own reason.");
        }
        finally { parent.Children.Remove(shell); await Task.Delay(100); }
    }

    private static object? Invoke(object owner, string name, params object?[] args)
        => owner.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(owner, args);
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Until(Func<bool> ready)
    {
        for (var attempt = 0; attempt < 300; attempt++) { if (ready()) return; await Task.Delay(20); }
        throw new InvalidOperationException("Settings errors fixture did not settle.");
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

    private sealed class PlexWire(Wire owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => owner.PlexMode switch
        {
            "offline" => throw new HttpRequestException(Raw + ". (plex.tv:443)"),
            "timeout" => throw new TaskCanceledException("Synthetic client timeout."),
            _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("synthetic plex body") }),
        };
    }

    private sealed class Wire : HttpMessageHandler
    {
        internal readonly PlexWire Plex;
        internal string PlexMode = "offline";
        internal string PinMode = "offline";
        internal bool CheckOffline;
        internal bool RefuseWrites;
        internal bool FailRefresh;
        internal int WebhookReads, WebhookWrites;
        internal Task<HttpResponseMessage>? NextWrite;
        internal Task<HttpResponseMessage>? NextWebhookRead;
        internal string? ConnectionBody;
        internal Wire() => Plex = new(this);

        private async Task<HttpResponseMessage> CaptureConnectionAsync(HttpRequestMessage request)
        {
            ConnectionBody = await request.Content!.ReadAsStringAsync();
            return await Json(HttpStatusCode.Conflict, "{\"detail\":\"Fixture connection refused.\"}");
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/webhook-sync/connections") && request.Method == HttpMethod.Post) return CaptureConnectionAsync(request);
            if (path.EndsWith("/check") && CheckOffline) throw new HttpRequestException(Raw);
            if (path.EndsWith("/pin"))
            {
                if (PinMode == "offline") throw new HttpRequestException(Raw);
                if (PinMode == "refused") return Json(HttpStatusCode.BadGateway, $"{{\"title\":\"Bad gateway\",\"detail\":\"{LongProblem}\"}}");
                return Json(HttpStatusCode.OK, "{\"session_id\":\"fixture\",\"pin_code\":\"FIXTURE\",\"auth_url\":\"https://approval-fixture.invalid\"}");
            }
            if (path.Contains("/notifications/"))
            {
                if (request.Method != HttpMethod.Get)
                {
                    if (path.Contains("/webhooks/")) WebhookWrites++;
                    if (NextWrite is { } response) { NextWrite = null; return response; }
                    if (RefuseWrites) return Json(HttpStatusCode.Conflict, "{\"title\":\"Conflict\",\"detail\":\"That address is already used.\"}");
                    throw new HttpRequestException(Raw);
                }
                if (path.EndsWith("/webhooks"))
                {
                    WebhookReads++;
                    if (NextWebhookRead is { } read) { NextWebhookRead = null; return read; }
                }
                if (FailRefresh && (path.EndsWith("/webhooks") || path.EndsWith("/email-preferences"))) throw new HttpRequestException(Raw);
                if (path.EndsWith("/capabilities"))
                    return Json(HttpStatusCode.OK, "{\"webhooks\":{\"available\":true,\"max_per_profile\":10,\"supported_types\":[\"discord\",\"generic\"]},\"email\":{\"available\":true,\"modes\":[\"off\",\"daily_digest\"],\"digest_hour\":8},\"discord\":{\"available\":true,\"modes\":[\"off\",\"daily_digest\"],\"digest_hour\":8}}");
                if (path.EndsWith("/webhooks"))
                    return Json(HttpStatusCode.OK, "{\"items\":[{\"id\":\"hook-1\",\"etag\":\"\\\"hook-1\\\"\",\"name\":\"Family room\",\"type\":\"discord\",\"url_host\":\"discord.com\",\"enabled\":true,\"notify_next_up\":true,\"notify_requests\":true,\"created_at\":\"2026-12-01T00:00:00Z\"}],\"page\":{\"has_more\":false}}");
                return Json(HttpStatusCode.OK, "{}");
            }
            return Json(HttpStatusCode.OK, "{\"items\":[],\"page\":{\"has_more\":false}}");
        }

        internal static Task<HttpResponseMessage> Json(HttpStatusCode status, string json)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
