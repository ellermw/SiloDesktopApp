using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using SiloPlayer.Views.Admin.Tv;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;

/// <summary>
/// Live > Settings through its production registration, the real Admin shell and its nested Frame: the placeholders and the loaded form, the
/// question before restricting access in its three states, a conflict, the tie preview with its example and with a live tie, the default buffer,
/// a read that failed and a server without Live. Dispatch SILO_NATIVE_TEST_ONLY=admin-live-settings.
/// </summary>
internal static class AdminLiveTvSettingsNativeFixture
{
    private const string Settings = "/api/v2/admin/tv/settings";
    private static readonly int[] Widths = [1440, 560];
    private static readonly List<string> Failures = [];

    private sealed class Server : HttpMessageHandler
    {
        public readonly JsonObject Stored = new()
        {
            ["enabled"] = true, ["live_enabled"] = true, ["timeshift_window_seconds"] = 1800, ["access_mode"] = "everyone",
            ["show_source_groups"] = true, ["live_tie_break"] = "fewest_viewers", ["unrated_live_channel_count"] = 40,
            ["guide_rated_live_channel_count"] = 0,
            ["restricted_access"] = new JsonObject { ["accounts"] = 3, ["administrators"] = 1 },
        };
        public int Version = 1, SettingsStatus = 200, AccountStatus = 200;
        public bool Tied, ImmediateReply;
        public string Buffer = "0";
        public TaskCompletionSource? LoadGate, AccountGate, BufferGate;
        public readonly ConcurrentQueue<string> Writes = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!ImmediateReply) await Task.Yield();
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            if (path == Settings)
            {
                if (request.Method == HttpMethod.Get)
                {
                    if (LoadGate is { } gate) await gate.Task.WaitAsync(ct);
                    return SettingsStatus == 200 ? Json(Stored.ToJsonString(), $"\"s{Version}\"") : Problem(SettingsStatus);
                }
                var ifMatch = request.Headers.TryGetValues("If-Match", out var values) ? string.Join(",", values) : "";
                Writes.Enqueue("PATCH " + ifMatch + " " + body);
                if (ifMatch != $"\"s{Version}\"") return Problem(412);
                foreach (var (name, value) in JsonNode.Parse(body)!.AsObject()) Stored[name] = value?.DeepClone();
                Version++;
                return Json(Stored.ToJsonString(), $"\"s{Version}\"");
            }
            if (path == "/api/v2/admin/users")
            {
                if (AccountGate is { } gate) await gate.Task.WaitAsync(ct);
                if (AccountStatus != 200) return Problem(AccountStatus);
                var accounts = string.Join(",", Enumerable.Range(1, 11).Select(id => $$"""{"id":"{{id}}","username":"viewer-{{id}}","enabled":true}"""));
                return Json("{\"items\":[" + accounts + ",{\"id\":\"12\",\"enabled\":false}],\"page\":{\"has_more\":false}}");
            }
            if (path == "/api/v2/admin/settings/effective")
                return Json($$"""{"defaults.tv.live_buffer_seconds":"{{Buffer}}"}""", "\"general-1\"");
            if (path == "/api/v2/admin/settings" && request.Method == HttpMethod.Put)
            {
                Writes.Enqueue("PUT " + body);
                if (BufferGate is { } gate) await gate.Task.WaitAsync(ct);
                Buffer = JsonNode.Parse(body)!["values"]!["defaults.tv.live_buffer_seconds"]!.GetValue<string>();
                return Json($$"""{"values":{"defaults.tv.live_buffer_seconds":"{{Buffer}}"},"restart_required":false}""", "\"general-2\"");
            }
            if (path == "/api/v2/admin/tv/sources") return Json("""{"items":[{"id":"src-1","name":"Rooftop antenna"}]}""");
            if (path == "/api/v2/admin/tv/streams")
                return Json(!Tied ? """{"ingests":[],"viewers":[],"resting":[],"first_to_stop":[]}""" : """
                    {"ingests":[{"id":"in-1","started_at":"2026-12-10T19:00:00Z"},{"id":"in-2","started_at":"2026-12-10T20:30:00Z"}],
                     "viewers":[{"ingest_id":"in-1","channel_name":"Harbour Movies Around The Clock With A Very Long Channel Name"},
                                {"ingest_id":"in-1","channel_name":"Harbour Movies Around The Clock With A Very Long Channel Name"},
                                {"ingest_id":"in-2","channel_name":"Meadow Kids"}],
                     "resting":[],"first_to_stop":[{"source_id":"src-1","tied_ingest_ids":["in-1","in-2"],"fewest_viewers_ingest_id":"in-2","oldest_ingest_id":"in-1"}]}
                    """);
            return Json("{}");
        }

        private static HttpResponseMessage Json(string body, string? etag = null, HttpStatusCode code = HttpStatusCode.OK)
        {
            var response = new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (etag != null) response.Headers.TryAddWithoutValidation("ETag", etag);
            return response;
        }

        private static HttpResponseMessage Problem(int code) =>
            Json($$"""{"type":"refused","title":"Refused","status":{{code}}}""", null, (HttpStatusCode)code);
    }

    internal static async Task RunAsync(Window window)
    {
        var server = new Server { LoadGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var http = new HttpClient(server);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth);
        var toast = new ToastService();
        var settings = new SettingsService(Program.ResultDirectory);
        var theme = new ThemeService(settings, new SettingsApi(client));
        var accessibility = new AccessibilityService(settings, theme);

        ServiceProvider Build()
        {
            var services = new ServiceCollection().AddSingleton(client).AddSingleton(authority).AddSingleton(new AdminMonitorApi(client))
                .AddSingleton(_ => new IssueStatusStore(new IssuesApi(client), client, auth))
                // A navigation service of its own: one that already shows the Admin shell would not open it again.
                .AddSingleton(new NavigationService()).AddSingleton(toast).AddSingleton(settings).AddSingleton(accessibility)
                .AddAdminPlugins().AddAdminLiveTvSettings();
            // The account pages belong to other parts of the app: here they are blank. The other Live pages are not registered.
            foreach (var route in new[] { AdminRoute.Users, AdminRoute.AccessGroups })
                services.AddSingleton(new AdminPageRegistration(route, typeof(Page)));
            return services.BuildServiceProvider();
        }

        await using var services = Build();
        await using var fresh = Build();
        await using var older = Build();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = field.GetValue(null);
        var previousContent = window.Content;
        var previousName = DocumentTitle.AppName;
        theme.ApplyTheme("midnight-cinema");
        var toasts = new ToastContainer();
        var host = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        var outer = new Frame();
        host.Children.Add(outer);
        host.Children.Add(toasts);
        var request = new AdminRouteRequest(AdminRoute.LiveTvSettings);
        AdminShellPage shell = null!;
        Frame inner = null!;
        AdminLiveTvSettingsPage Page() => (AdminLiveTvSettingsPage)inner.Content;

        async Task EnterAsync(ServiceProvider provider)
        {
            field.SetValue(null, provider);
            outer.Content = null;
            outer = new Frame();
            host.Children[0] = outer;
            provider.GetRequiredService<NavigationService>().Frame = outer;
            Check(AdminShellPage.TryOpenHref("/admin/settings/live-tv")?.Kind == AdminRouteResolutionKind.Route,
                "Live Settings opens by its address through the production registration");
            await Until(() => outer.Content is AdminShellPage, "Admin shell");
            shell = (AdminShellPage)outer.Content;
            inner = (Frame)typeof(AdminShellPage).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell)!;
        }

        try
        {
            window.AppWindow.ResizeClient(new(1440, 900));
            window.Content = host;
            toast.Register(toasts, host.DispatcherQueue);
            await EnterAsync(services);

            // The placeholders.
            await Until(() => inner.Content is AdminLiveTvSettingsPage && Page().IsLoaded && Find<FrameworkElement>(Page(), "LiveTvGeneral")?.ActualHeight > 0, "placeholders");
            var page = Page();
            Check(!Shown(page, "LiveTvPlayback") && !Shown(page, "LiveTvSourceFull"), "the groups below wait for the settings");
            Check(Find<ToggleSwitch>(page, "LiveTvEnabled") is { IsEnabled: false, Opacity: 0 } && Find<ComboBox>(page, "LiveTvAccess") is { IsEnabled: false, Opacity: 0 },
                "switches and choices are covered while the settings load");
            var before = new Dictionary<int, Rect[]>();
            foreach (var width in Widths)
            {
                await ResizeAsync(window, host, width);
                before[width] = Regions(page);
                await CaptureAsync(host, $"admin-live-settings-loading-{width}.png");
            }
            await ResizeAsync(window, host, 1440);
            server.LoadGate.SetResult();
            server.LoadGate = null;
            await Until(() => page.Controller?.State is { Loading: false, BufferSeconds: not null, Sources: not null }
                && Find<ToggleSwitch>(page, "LiveTvEnabled") is { IsEnabled: true, Opacity: 1 } && Shown(page, "LiveTvTieCard_1"), "loaded form");
            foreach (var width in Widths)
            {
                await ResizeAsync(window, host, width);
                var after = Regions(page);
                Check(before[width].Zip(after).All(pair => Same(pair.First, pair.Second)),
                    $"the header, General and the access row keep their places at {width}: {string.Join(" ", before[width])} -> {string.Join(" ", after)}");
                await CaptureAsync(host, $"admin-live-settings-{width}.png");
                Find<ScrollViewer>(page, "LiveTvScroll")!.ChangeView(null, 100000, null, true);
                await Task.Delay(200);
                await CaptureAsync(host, $"admin-live-settings-bottom-{width}.png");
                Find<ScrollViewer>(page, "LiveTvScroll")!.ChangeView(null, 0, null, true);
                await Task.Delay(100);
            }
            await ResizeAsync(window, host, 1440);
            Check(SidebarHas(shell, "Live"), "the sidebar has the Live topic");
            Check(Text(page, "LiveTvUnrated").Contains("40 enabled live channels have no rating") && Shown(page, "LiveTvGuideUnrated"),
                "channels without a rating are explained, with the line about a guide without ratings");
            Check(Links(page).Contains("Users") && Links(page).Contains("Access Groups"), "Users and Access Groups are links");
            Check(!Links(page).Any(link => link is "channels" or "collections" or "tuners and playlists" or "Open Channels") &&
                AllText(page).Contains("Manage channels and collections.") && AllText(page).Contains("Manage tuners and playlists."),
                "pages this build does not have are named without a link");
            Check(Find<ComboBox>(page, "LiveTvBuffer")!.Items.Cast<ComboBoxItem>().Select(item => (string)item.Content)
                .SequenceEqual(["Automatic", "5 seconds extra", "10 seconds extra"]), "the default buffer offers the three amounts");
            Check(Find<TextBox>(page, "LiveTvRewind")!.Text == "30" && !Shown(page, "LiveTvSave"), "stored seconds show as minutes and nothing is staged");
            Check(Text(page, "LiveTvPreviewTitle") == "Nothing is tied right now. For example:" &&
                Text(page, "LiveTvTieName_0") == "Channel A" && Text(page, "LiveTvTieStatus_1") == "Would stop first" &&
                Text(page, "LiveTvWhy") == "Channel B stops because it has the fewest viewers.", "the example shows while nothing is tied");

            // The default buffer is a general setting and saves at once.
            server.BufferGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Find<ComboBox>(page, "LiveTvBuffer")!.SelectedIndex = 1;
            await Until(() => server.Writes.Any(write => write.StartsWith("PUT ", StringComparison.Ordinal)), "pending buffer write");
            Check(page.RequiresLeaveConfirmation && !await page.CanLeaveAsync(), "both departure checks hold the pending buffer write");
            AdminShellPage.Open(new(AdminRoute.Dashboard));
            await Task.Yield();
            Check(inner.Content == page && page.Controller?.State.Owner?.IsCurrent == true, "navigation did not cancel the buffer write");
            server.BufferGate.SetResult();
            await Until(() => page.Controller!.State is { BufferSeconds: 5, BufferSaving: false } && HasText(toasts, "Saved the default for profiles"), "buffer saved");
            Check(server.Writes.Contains("""PUT {"values":{"defaults.tv.live_buffer_seconds":"5"}}""") && !Shown(page, "LiveTvSave"),
                "the buffer is written by itself and is not part of the save bar");

            // Rewind off hides the duration; an impossible duration cannot be saved.
            Find<ToggleSwitch>(page, "LiveTvTimeshift")!.IsOn = false;
            await Until(() => !Shown(page, "LiveTvRewind") && Shown(page, "LiveTvSave"), "rewind off");
            Find<ToggleSwitch>(page, "LiveTvTimeshift")!.IsOn = true;
            await Until(() => Shown(page, "LiveTvRewind") && !Shown(page, "LiveTvSave"), "rewind back to stored");
            Check(true, "turning rewind off and on again leaves nothing to save");
            Find<TextBox>(page, "LiveTvRewind")!.Text = "61";
            await Until(() => Shown(page, "LiveTvRewindError") && Find<Button>(page, "LiveTvSave") is { IsEnabled: false }, "invalid minutes");
            Check(Text(page, "LiveTvRewindError") == "Enter a whole number from 1 to 60.", "an impossible duration is named and Save is off");
            Find<ScrollViewer>(page, "LiveTvScroll")!.ChangeView(null, 420, null, true);
            await Task.Delay(200);
            await CaptureAsync(host, "admin-live-settings-invalid-1440.png");
            Find<ScrollViewer>(page, "LiveTvScroll")!.ChangeView(null, 0, null, true);
            Click(page, "LiveTvDiscard");
            await Until(() => !Shown(page, "LiveTvSave") && Find<TextBox>(page, "LiveTvRewind")!.Text == "30", "discarded");

            // Restricting asks first: counting, failed, then the answer.
            var accountGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.AccountGate = accountGate;
            server.AccountStatus = 503;
            Find<TextBox>(page, "LiveTvRewind")!.Text = "15";
            Find<ComboBox>(page, "LiveTvAccess")!.SelectedIndex = 1;
            await Until(() => Shown(page, "LiveTvSave"), "restriction staged");
            Click(page, "LiveTvSave");
            await Until(() => Dialog(host) is { IsLoaded: true } open && AllText(open).Contains("Counting accounts with Live access…"), "counting");
            var dialog = Dialog(host)!;
            await Task.Delay(400);
            var counting = DialogSize(dialog);
            Check(DialogButton(dialog, "Restrict access") is { IsEnabled: false }, "the confirmation is off while the accounts are counted");
            await CaptureAsync(dialog, "admin-live-settings-restrict-counting.png");
            server.AccountGate = null;
            accountGate.SetResult();
            await Until(() => AllText(dialog).Contains("Could not count accounts with Live access.") && DialogButton(dialog, "Try again") is { IsEnabled: true }, "count failed");
            await Task.Delay(100);
            var failed = DialogSize(dialog);
            await CaptureAsync(dialog, "admin-live-settings-restrict-failed.png");
            server.AccountStatus = 200;
            server.ImmediateReply = true;
            var retry = DialogButton(dialog, "Try again");
            dialog.PrimaryButtonClick += (sender, args) =>
            {
                if (sender.PrimaryButtonText == "Try again")
                    Check(args.Cancel && !sender.IsPrimaryButtonEnabled, "retry disables the primary action before the next render");
            };
            Invoke(retry);
            // Queue a second activation if the automation peer has not dispatched the first yet.
            if (retry.IsEnabled) Invoke(retry);
            await Until(() => AllText(dialog).Contains("7 of 11 accounts will lose access to Live.") && DialogButton(dialog, "Restrict access") is { IsEnabled: true }, "counted");
            server.ImmediateReply = false;
            Check(Dialog(host) == dialog && !server.Writes.Any(write => write.StartsWith("PATCH", StringComparison.Ordinal)),
                "repeated retry activation does not confirm the new impact");
            await Task.Delay(100);
            var counted = DialogSize(dialog);
            Check(Math.Abs(counting.Height - counted.Height) < 1 && Math.Abs(failed.Height - counted.Height) < 1 && Math.Abs(counting.Width - counted.Width) < 1,
                $"the question keeps its size from counting to answered: {counting} {failed} {counted}");
            Check(AllText(dialog).Contains("3 accounts keep access via group, account, or profile permissions. Verify that each includes channels.") &&
                AllText(dialog).Contains("1 administrator keeps access automatically.") && Links(dialog).Contains("View accounts"),
                "the answer says who loses and who keeps access, with a link to the accounts");
            await CaptureAsync(dialog, "admin-live-settings-restrict.png");
            await ResizeAsync(window, host, 560);
            await Task.Delay(200);
            await CaptureAsync(dialog, "admin-live-settings-restrict-560.png");
            await ResizeAsync(window, host, 1440);
            var review = Find<TextBlock>(dialog, "LiveTvRestrictText")!;
            var peer = FrameworkElementAutomationPeer.FromElement(review) ?? FrameworkElementAutomationPeer.CreatePeerForElement(review);
            peer.GetChildren().Select(child => child.GetPattern(PatternInterface.Invoke)).OfType<IInvokeProvider>().Single().Invoke();
            await Until(() => Shown(dialog, "LiveTvEnabledAccounts"), "account review");
            var accounts = Find<ListView>(dialog, "LiveTvEnabledAccounts")!;
            Check(accounts.Items.Count == 11 && accounts.Items[0].ToString() == "viewer-1", "review shows the enabled accounts counted");
            Check(accounts.ItemContainerTransitions is not { Count: > 0 }, "the reviewed accounts appear in place, with no item transitions");
            Invoke(DialogButton(dialog, "Cancel"));
            // The popup leaves before the page has its answer; a press in between would be dropped.
            await Until(() => Dialog(host) == null && Released(Page()), "cancelled");
            Check(!server.Writes.Any(write => write.StartsWith("PATCH", StringComparison.Ordinal)), "Cancel saves nothing");
            Check(inner.Content == page && page.Controller!.State is { Changes: 2, NeedsConfirmation: true, MinutesText: "15" },
                "reviewing accounts preserves the restriction and rewind draft");
            Find<TextBox>(page, "LiveTvRewind")!.Text = "30";
            server.Tied = true;
            Click(page, "LiveTvSave");
            await Until(() => Dialog(host) is { IsLoaded: true } open && DialogButton(open, "Restrict access") is { IsEnabled: true }, "asked again");
            await Task.Delay(400);
            Invoke(DialogButton(Dialog(host)!, "Restrict access"));
            await Until(() => Dialog(host) == null && HasText(toasts, "Live is restricted to permitted profiles.") && !Shown(page, "LiveTvSave"), "restricted");
            Check(server.Writes.Contains("""PATCH "s1" {"access_mode":"restricted"}"""), "only the access mode is saved, against the read validator");

            // Another administrator wrote meanwhile.
            await Until(() => Text(page, "LiveTvPreviewTitle").Contains("Rooftop antenna"), "tie before conflict");
            server.Stored["live_enabled"] = false;
            server.Version++;
            Find<TextBox>(page, "LiveTvRewind")!.Text = "12";
            await Until(() => Find<Button>(page, "LiveTvSave") is { IsEnabled: true }, "rewind staged");
            Click(page, "LiveTvSave");
            await Until(() => Shown(page, "LiveTvReloaded") && Find<ToggleSwitch>(page, "LiveTvSources")?.IsOn == false, "reapplied");
            Check(Find<TextBox>(page, "LiveTvRewind")!.Text == "12" && Shown(page, "LiveTvSave"), "the edit stays on the newer settings, to be saved again");
            Check(page.Controller!.State.Streams == null && Text(page, "LiveTvTieName_0") == "Channel A", "disabling live in a conflict clears the real tie");
            Find<ScrollViewer>(page, "LiveTvScroll")!.ChangeView(null, 100000, null, true);
            await Task.Delay(200);
            await CaptureAsync(host, "admin-live-settings-conflict-1440.png");
            Find<ScrollViewer>(page, "LiveTvScroll")!.ChangeView(null, 0, null, true);

            // Leaving with a staged change asks first.
            AdminShellPage.Open(new(AdminRoute.Dashboard));
            await Until(() => Dialog(host, "") is { IsLoaded: true }, "discard question");
            // A dialog hidden before it has finished opening never answers its ShowAsync.
            await Task.Delay(400);
            Invoke(DialogButton(Dialog(host, "")!, "Cancel"));
            await Until(() => Dialog(host, "") == null && Released(Page()), "stayed");
            Check(inner.Content is AdminLiveTvSettingsPage && Page().Controller!.State.Changes == 1, "Cancel keeps the page and its change");
            Click(page, "LiveTvSave");
            await Until(() => !Shown(page, "LiveTvSave"), "saved after the conflict");
            Check(server.Writes.Contains("""PATCH "s3" {"timeshift_window_seconds":720}"""), "the second save carries only the edit and the new validator");

            // A tie as the server says it, on a page opened again: the last answer is drawn at once.
            await Group("the tie on a page opened again", async () =>
            {
            server.Stored["live_enabled"] = true;
            server.Version++;
            server.Tied = true;
            // The blank account pages above only give the links a target; leaving goes to a real page.
            AdminShellPage.Open(new(AdminRoute.Dashboard));
            await Until(() => inner.Content is AdminDashboardPage, "left");
            server.LoadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            AdminShellPage.Open(request);
            await Until(() => inner.Content is AdminLiveTvSettingsPage { IsLoaded: true } current && Find<ToggleSwitch>(current, "LiveTvEnabled") is { IsEnabled: true, Opacity: 1 }, "cached form");
            Check(true, "a page opened again is filled before the settings answer");
            server.LoadGate.SetResult();
            server.LoadGate = null;
            page = Page();
            await Until(() => Text(page, "LiveTvPreviewTitle").Contains("Rooftop antenna"), "live tie");
            Check(Text(page, "LiveTvWhy") == "Meadow Kids stops because it has the fewest viewers." && Text(page, "LiveTvTieStatus_1") == "Would stop first"
                && Text(page, "LiveTvTieFacts_0").StartsWith("2 viewers · Started at ", StringComparison.Ordinal), "the tie names the channel the server would stop");
            Find<ScrollViewer>(page, "LiveTvScroll")!.ChangeView(null, 100000, null, true);
            await Task.Delay(250);
            var cards = new[] { Bounds(page, "LiveTvTieCard_0"), Bounds(page, "LiveTvTieCard_1") };
            await CaptureAsync(host, "admin-live-settings-tie.png");
            Find<ComboBox>(page, "LiveTvTie")!.SelectedIndex = 1;
            await Until(() => Text(page, "LiveTvTieStatus_0") == "Would stop first", "started first");
            await Task.Delay(100);
            Check(Text(page, "LiveTvWhy").EndsWith("stops because it started first. This interrupts 2 viewers.", StringComparison.Ordinal)
                && Math.Abs(cards[0].Width - Bounds(page, "LiveTvTieCard_0").Width) < 1 && Math.Abs(cards[0].Height - Bounds(page, "LiveTvTieCard_0").Height) < 1,
                "the other choice rewrites the same two cards");
            foreach (var width in Widths)
            {
                await ResizeAsync(window, host, width);
                Find<ScrollViewer>(page, "LiveTvScroll")!.ChangeView(null, 100000, null, true);
                await Task.Delay(250);
                var a = Bounds(page, "LiveTvTieCard_0");
                var b = Bounds(page, "LiveTvTieCard_1");
                Check(width >= 640 ? Math.Abs(a.Y - b.Y) < 1 && b.X > a.Right : b.Y > a.Bottom, $"the cards are {(width >= 640 ? "side by side" : "stacked")} at {width}");
                await CaptureAsync(host, $"admin-live-settings-tie-{width}.png");
            }
            await ResizeAsync(window, host, 1440);
            Click(page, "LiveTvDiscard");
            await Until(() => !Shown(page, "LiveTvSave"), "tie discarded");

            });

            // A first read that fails.
            await Group("a first read that fails", async () =>
            {
            server.LoadGate?.TrySetResult();
            server.LoadGate = null;
            server.SettingsStatus = 503;
            await EnterAsync(fresh);
            await Until(() => inner.Content is AdminLiveTvSettingsPage { IsLoaded: true } current && Shown(current, "LiveTvLoadError"), "load error");
            page = Page();
            Check(!Shown(page, "LiveTvGeneral") && AllText(page).Contains("Could not load settings. Reload the page to try again."), "the form is not drawn without settings");
            await CaptureAsync(host, "admin-live-settings-error-1440.png");
            server.SettingsStatus = 200;
            Click(page, "LiveTvRetry");
            await Until(() => Shown(page, "LiveTvGeneral") && !Shown(page, "LiveTvLoadError") && Shown(page, "LiveTvPlayback"), "retried");
            Check(true, "Try again reads the settings without leaving the page");

            });

            // A server without Live administration.
            await Group("a server without Live", async () =>
            {
            server.SettingsStatus = 404;
            await EnterAsync(older);
            await Until(() => inner.Content is AdminDashboardPage && !AdminShellPage.CanOpen(request), "unsupported server");
            await Task.Delay(200);
            Check(!SidebarHas(shell, "Live") && !AdminShellPage.CreateRegistry().IsVisible(request.Route), "a server without Live has no entry and the page does not open");
            });
        }
        finally
        {
            server.LoadGate?.TrySetResult();
            server.AccountGate?.TrySetResult();
            server.BufferGate?.TrySetResult();
            toast.Unregister();
            outer.Content = null;
            window.Content = previousContent;
            field.SetValue(null, previous);
            DocumentTitle.SetServerName(previousName);
        }
        if (Failures.Count > 0) throw new InvalidOperationException("Live settings fixture failures: " + string.Join("; ", Failures));
    }

    // The later parts stand alone: one that fails is reported and the next still runs.
    private static async Task Group(string name, Func<Task> body)
    {
        try { await body(); }
        catch (Exception error) { Check(false, name + " threw " + error.GetType().Name + ": " + error.Message); }
    }

    // What is drawn from the placeholder state on: the body's left edge and width, the General group and the access mode row.
    private static Rect[] Regions(AdminLiveTvSettingsPage page)
    {
        var general = Bounds(page, "LiveTvGeneral");
        var mode = Bounds(page, "LiveTvAccess");
        var access = Bounds(page, "LiveTvAccessGroup");
        return [general, new(mode.X, mode.Y, mode.Width, mode.Height), new(access.X, access.Y, access.Width, 0)];
    }

    private static bool Same(Rect a, Rect b) => Math.Abs(a.X - b.X) < 1.5 && Math.Abs(a.Y - b.Y) < 1.5 && Math.Abs(a.Width - b.Width) < 1.5 && Math.Abs(a.Height - b.Height) < 1.5;

    private static Rect Bounds(FrameworkElement root, string id)
    {
        var element = Find<FrameworkElement>(root, id) ?? throw new InvalidOperationException(id + " missing");
        return element.TransformToVisual(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    }

    private static async Task ResizeAsync(Window window, Grid host, int width)
    {
        window.AppWindow.ResizeClient(new(width, 900));
        await Task.Delay(250);
        host.UpdateLayout();
    }

    private static ContentDialog? Dialog(FrameworkElement host, string id = "LiveTvRestrictDialog") => host.XamlRoot == null ? null
        : VisualTreeHelper.GetOpenPopupsForXamlRoot(host.XamlRoot).SelectMany(popup => Visuals(popup.Child)).OfType<ContentDialog>()
            .FirstOrDefault(dialog => AutomationProperties.GetAutomationId(dialog) == id);

    private static bool Released(AdminLiveTvSettingsPage page) =>
        typeof(AdminLiveTvSettingsPage).GetField("_dialog", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page) == null;

    private static Size DialogSize(ContentDialog dialog)
    {
        var surface = Visuals(dialog).OfType<FrameworkElement>().First(element => element.Name == "BackgroundElement");
        return new(surface.ActualWidth, surface.ActualHeight);
    }

    private static Button DialogButton(ContentDialog dialog, string text) =>
        Visuals(dialog).OfType<Button>().FirstOrDefault(button => button.Content?.ToString() == text) ?? new Button { IsEnabled = false };

    private static bool Visible(DependencyObject element)
    {
        for (DependencyObject? current = element; current != null; current = VisualTreeHelper.GetParent(current))
            if (current is UIElement { Visibility: Visibility.Collapsed } or UIElement { Opacity: 0 }) return false;
        return true;
    }

    private static string Words(TextBlock text) => text.Inlines.Count == 0 ? text.Text : string.Concat(text.Inlines.Select(inline => inline switch
    {
        Run run => run.Text,
        Hyperlink link => string.Concat(link.Inlines.OfType<Run>().Select(run => run.Text)),
        _ => "",
    }));

    private static string AllText(DependencyObject root) => string.Join("\n", Visuals(root).OfType<TextBlock>().Where(Visible).Select(Words));

    private static IReadOnlyList<string> Links(DependencyObject root) => Visuals(root).OfType<TextBlock>().Where(Visible)
        .SelectMany(text => text.Inlines.OfType<Hyperlink>()).Select(link => string.Concat(link.Inlines.OfType<Run>().Select(run => run.Text))).ToArray();

    private static string Text(DependencyObject root, string id) => Find<TextBlock>(root, id) is { } text ? Words(text) : "";

    private static bool HasText(DependencyObject root, string label) => Visuals(root).OfType<TextBlock>().Any(text => Words(text) == label);

    private static bool SidebarHas(AdminShellPage shell, string name) =>
        Visuals(shell).OfType<Button>().Any(button => button.IsLoaded && AutomationProperties.GetName(button) == name);

    private static void Click(DependencyObject root, string id) => Invoke(Find<Button>(root, id) ?? throw new InvalidOperationException(id + " missing"));
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private static bool Shown(DependencyObject root, string id)
    {
        var element = Find<FrameworkElement>(root, id);
        if (element is not { IsLoaded: true, ActualHeight: > 0 }) return false;
        for (DependencyObject? current = element; current != null; current = VisualTreeHelper.GetParent(current))
            if (current is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }

    private static T? Find<T>(DependencyObject root, string id) where T : FrameworkElement =>
        Visuals(root).OfType<T>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id);

    private static IEnumerable<DependencyObject> Visuals(DependencyObject? root)
    {
        if (root == null) yield break;
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Visuals(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static async Task Until(Func<bool> ready, string description)
    {
        for (var elapsed = 0; elapsed < 8000 && !ready(); elapsed += 25) await Task.Delay(25);
        if (!ready()) throw new InvalidOperationException("Live settings fixture timed out waiting for " + description);
    }

    private static async Task CaptureAsync(FrameworkElement root, string name)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(root);
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, name + " rendered");
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight,
            96, 96, (await bitmap.GetPixelsAsync()).ToArray());
        await encoder.FlushAsync();
    }

    private static void Check(bool condition, string label)
    {
        Program.Log((condition ? "PASS: " : "FAIL: ") + label);
        if (!condition) Failures.Add(label);
    }
}
