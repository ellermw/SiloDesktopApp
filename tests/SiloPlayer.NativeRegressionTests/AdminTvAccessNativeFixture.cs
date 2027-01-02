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
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;

/// <summary>
/// The Live access parts in their real hosts: the access group cards and page, an account's Access and limits tab and a profile's Live access
/// dialog, through the production registrations and the real Admin shell, against made-up Live routes laid over the synthetic servers of the
/// Access Groups and Users fixtures. Nothing takes the mouse. Dispatch SILO_NATIVE_TEST_ONLY=admin-tv-access.
/// </summary>
internal static class AdminTvAccessNativeFixture
{
    private static readonly List<string> Failures = [];

    private static void Check(bool value, string text)
    {
        Program.Log((value ? "PASS: " : "FAIL: ") + text);
        if (!value) Failures.Add(text);
    }

    private static async Task Until(Func<bool> condition, string label, int milliseconds = 10000)
    {
        bool Holds() { try { return condition(); } catch (InvalidOperationException) { return false; } }
        for (var waited = 0; waited < milliseconds && !Holds(); waited += 25) await Task.Delay(25);
        if (!Holds()) throw new InvalidOperationException("Timed out: " + label);
    }

    private static async Task Step(string name, Func<Task> body)
    {
        Program.Log("GROUP: " + name);
        try { await body(); }
        catch (Exception error)
        {
            Check(false, name + " threw " + error.GetType().Name + ": " + error.Message + " " +
                string.Join(" | ", (error.StackTrace ?? "").Split('\n').Take(4).Select(line => line.Trim())));
        }
    }

    /// <summary>The administrator's Live routes, made up. Everything else goes to the server the host page's own fixture uses.</summary>
    private sealed class Tv(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private const string Root = "/api/v2/admin/tv";
        private readonly object _gate = new();
        private readonly Dictionary<string, (JsonArray Entries, int Version)> _sets = new(StringComparer.Ordinal);
        internal readonly List<(string Path, string Body, string IfMatch)> Puts = [];
        internal string Mode = "restricted";
        internal bool Absent, LiveEnabled = true, RefuseNext, LoseNextResponse, LaterGroup, FailAccountRead;
        internal TaskCompletionSource? Hold, HoldPut, HoldGroup, HoldSettings;
        internal readonly TaskCompletionSource PutStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ConflictRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal static JsonObject Entry(string kind, string? id = null, int channels = 12)
        {
            var target = new JsonObject { ["kind"] = kind };
            var entry = new JsonObject { ["target"] = target, ["channels"] = channels, ["granted_at"] = "2026-12-01T00:00:00Z" };
            if (kind is "source" or "source_group") { target["source_id"] = id; entry["source_name"] = id == "10" ? "Rooftop antenna" : "Made-up playlist"; }
            if (kind == "source_group") target["group"] = "Sport";
            if (kind == "collection") { target["collection_id"] = id; entry["collection_name"] = id == "3" ? "Kids" : "Evening news"; }
            return entry;
        }

        internal void Set(string subject, params JsonObject[] entries)
        {
            lock (_gate)
            {
                var path = Root + "/access/" + subject;
                var version = _sets.TryGetValue(path, out var held) ? held.Version + 1 : 1;
                _sets[path] = (new JsonArray(entries.Select(entry => (JsonNode?)entry.DeepClone()).ToArray()), version);
            }
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK, string? etag = null)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (etag != null) response.Headers.TryAddWithoutValidation("ETag", etag);
            return response;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (LaterGroup && path == "/api/v2/admin/access-groups")
                return Json("""{"items":[{"id":"g2","name":"Guests"}],"page":{"has_more":true,"next_cursor":"more"}}""");
            if (!path.StartsWith(Root + "/", StringComparison.Ordinal)) return await base.SendAsync(request, ct);
            if (Absent) return Json("{}", HttpStatusCode.NotFound);
            var query = request.RequestUri.Query;
            if (path == Root + "/settings" && HoldSettings is { } settings) await settings.Task.WaitAsync(ct);
            if (path == Root + "/settings")
                return Json(new JsonObject { ["enabled"] = true, ["live_enabled"] = LiveEnabled, ["access_mode"] = Mode, ["timeshift_window_seconds"] = 1800, ["scratch_max_bytes"] = 1 }.ToJsonString(), etag: "\"s1\"");
            if (path == Root + "/sources") return Json("""{"items":[{"id":"10","name":"Rooftop antenna"},{"id":"11","name":"Made-up playlist"}]}""");
            if (path == Root + "/collections") return Json("""{"items":[{"id":"3","name":"Kids"},{"id":"4","name":"Evening news"}]}""");
            if (path.EndsWith("/groups", StringComparison.Ordinal) && path.StartsWith(Root + "/sources/", StringComparison.Ordinal))
                return Json("""{"items":[{"name":"","channel_count":1},{"name":"Sport","channel_count":4},{"name":"News","channel_count":2}],"page":{"has_more":false}}""");
            if (path == Root + "/channels") return Json("""{"items":[{"id":"41","name":"Four","number":"4.1"},{"id":"42","name":"Made-up channel with a long name that goes on","number":"102"}],"page":{"has_more":false}}""");
            if (path == Root + "/access/explain")
            {
                const string via = """[{"subject":{"kind":"user","name":"Target"},"target":{"kind":"collection","collection_id":"3"}}]""";
                return Json(query.Contains("channel_id=", StringComparison.Ordinal)
                    ? """{"mode":"restricted","user":{"id":"2","name":"Target","administrator":false},"profile":{"id":"p3","name":"Second","child":true},"allowed":true,"channels":12,"allowances":[],"channel":{"id":"41","name":"Four","number":"4.1","source_id":"10","visible":false,"rules":[{"rule":"profile","result":"pass"},{"rule":"channel_state","result":"pass","reason":"enabled"},{"rule":"access_mode","result":"pass","reason":"allowance","via":VIA},{"rule":"child","result":"deny","reason":"not_granted"},{"rule":"rating","result":"skipped"}]}}""".Replace("VIA", via)
                    : """{"mode":"restricted","user":{"id":"2","name":"Target","administrator":false},"profile":{"id":"p3","name":"Second","child":true},"allowed":true,"channels":12,"allowances":VIA}""".Replace("VIA", via));
            }
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            if (request.Method == HttpMethod.Put && HoldPut is { } put)
            {
                PutStarted.TrySetResult();
                await put.Task.WaitAsync(ct);
            }
            if (request.Method == HttpMethod.Get && path.Contains("/access/groups/") && HoldGroup is { } group)
            {
                ConflictRead.TrySetResult();
                await group.Task.WaitAsync(ct);
            }
            if (request.Method == HttpMethod.Get && FailAccountRead && path == Root + "/access/users/2")
                return Json("{}", HttpStatusCode.ServiceUnavailable);
            if (request.Method == HttpMethod.Get && Hold is { } hold) await hold.Task.WaitAsync(ct);
            lock (_gate)
            {
                if (!_sets.ContainsKey(path)) _sets[path] = ([], 1);
                if (request.Method == HttpMethod.Put)
                {
                    var ifMatch = request.Headers.TryGetValues("If-Match", out var values) ? values.Single() : "";
                    Puts.Add((path, body, ifMatch));
                    if (RefuseNext)
                    {
                        RefuseNext = false;
                        return Json("""{"type":"https://silo.example/docs/api/v2/problems/validation_failed","title":"Validation failed","status":422,"errors":[{"location":"body.allowances[0]","code":"not_found","detail":"This collection no longer exists"}]}""", HttpStatusCode.UnprocessableEntity);
                    }
                    if (ifMatch != $"\"v{_sets[path].Version}\"") return Json("{}", HttpStatusCode.PreconditionFailed);
                    var entries = JsonNode.Parse(body)!["allowances"]!.AsArray().Select(target => (JsonNode?)Entry(target!["kind"]!.GetValue<string>(),
                        (target["source_id"] ?? target["collection_id"])?.GetValue<string>())).ToArray();
                    _sets[path] = (new JsonArray(entries), _sets[path].Version + 1);
                    if (LoseNextResponse) { LoseNextResponse = false; throw new HttpRequestException(); }
                }
                var set = _sets[path];
                var kind = path.Contains("/profiles/", StringComparison.Ordinal) ? "profile" : path.Contains("/users/", StringComparison.Ordinal) ? "user" : "group";
                var answer = new JsonObject
                {
                    ["subject"] = new JsonObject { ["kind"] = kind, ["name"] = "Made-up", ["child"] = path.EndsWith("/profiles/p3", StringComparison.Ordinal) },
                    ["mode"] = Mode, ["allowances"] = set.Entries.DeepClone(),
                };
                return Json(answer.ToJsonString(), etag: $"\"v{set.Version}\"");
            }
        }
    }

    // ── Tree, controls and captures ─────────────────────────────────────────────────────────────────

    private static IEnumerable<DependencyObject> All(DependencyObject parent)
    {
        yield return parent;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in All(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }

    private static IEnumerable<FrameworkElement> Popups(FrameworkElement root) => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
        .Where(popup => popup.Child is FrameworkElement).Select(popup => (FrameworkElement)popup.Child);
    private static IEnumerable<DependencyObject> InPopups(FrameworkElement root) => Popups(root).SelectMany(All);
    private static T? TryFind<T>(DependencyObject root, string id) where T : DependencyObject =>
        All(root).OfType<T>().FirstOrDefault(x => AutomationProperties.GetAutomationId(x) == id);
    private static T Find<T>(DependencyObject root, string id) where T : DependencyObject => TryFind<T>(root, id) ?? throw new InvalidOperationException("Missing control " + id);
    private static bool Shown(FrameworkElement? element)
    {
        if (element is not { ActualHeight: > 0 }) return false;
        for (DependencyObject? node = element; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }
    private static bool HasText(DependencyObject root, string text) => All(root).OfType<TextBlock>().Any(x => Shown(x) && Read(x).Contains(text, StringComparison.Ordinal));
    private static string Read(TextBlock block) => block.Text.Length > 0 ? block.Text
        : string.Concat(block.Inlines.Select(inline => inline is Microsoft.UI.Xaml.Documents.Run run ? run.Text
            : inline is Microsoft.UI.Xaml.Documents.Hyperlink link ? string.Concat(link.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().Select(part => part.Text)) : ""));
    private static ContentDialog? Dialog(FrameworkElement root) => InPopups(root).OfType<ContentDialog>().FirstOrDefault();
    private static Rect Bounds(FrameworkElement element, UIElement within) => element.TransformToVisual(within).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static async Task Click(Button button)
    {
        await Until(() => button.IsEnabled, "button usable: " + AutomationProperties.GetAutomationId(button));
        ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(button)).Invoke();
        await Task.Delay(120);
    }

    private static async Task Toggle(ToggleButton button)
    {
        ((IToggleProvider)FrameworkElementAutomationPeer.CreatePeerForElement(button)).Toggle();
        await Task.Delay(150);
    }

    /// <summary>Opens a picker's list and takes one option of it, as a click on the option does.</summary>
    private static async Task PickAsync(FrameworkElement root, Button button, AdminTvAccessOption option, string? capture = null)
    {
        await Click(button);
        var id = AutomationProperties.GetAutomationId(button);
        await Until(() => InPopups(root).OfType<ListView>().Any(list => AutomationProperties.GetAutomationId(list) == id + "_List" && list.Items.Count > 0 && list.Visibility == Visibility.Visible),
            "the list of " + id);
        Check(InPopups(root).OfType<ListView>().Single(list => AutomationProperties.GetAutomationId(list) == id + "_List").ItemContainerTransitions is not { Count: > 0 },
            id + ": the options appear in place, with no item transitions");
        await Task.Delay(150);
        if (capture != null)
        {
            var presenter = InPopups(root).OfType<FlyoutPresenter>().First();
            var before = presenter.ActualHeight;
            // The presenter itself draws empty; what it holds draws.
            await CaptureAsync((FrameworkElement)presenter.Content, capture);
            Check(before > 300, id + ": the list is at its full size (" + before + ")");
        }
        var picker = button.Tag;
        picker.GetType().GetMethod("Pick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(picker, [option]);
        await Until(() => !InPopups(root).OfType<ListView>().Any(), "the list closes");
    }

    private static async Task CaptureAsync(FrameworkElement element, string name)
    {
        element.UpdateLayout();
        await Task.Delay(100);
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, name + " rendered");
        if (bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0) return;
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96,
            (await bitmap.GetPixelsAsync()).ToArray());
        await encoder.FlushAsync();
    }

    private static async Task ResizeAsync(Window window, int width, int height = 900)
    {
        var scale = window.Content?.XamlRoot?.RasterizationScale ?? 1;
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
        await Until(() => Math.Abs((window.Content?.XamlRoot?.Size.Width ?? 0) - width) < 2, "window of " + width);
        await Task.Delay(300);
    }

    private static async Task RevealAsync(FrameworkElement element)
    {
        element.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        await Task.Delay(200);
    }

    /// <summary>Everything the card shows lies inside it.</summary>
    private static void CheckInside(FrameworkElement card, string label)
    {
        var out_ = All(card).OfType<Control>().Where(control => control is Button or ComboBox && Shown(control))
            .Select(control => (control, Box: Bounds(control, card))).Where(x => x.Box.Left < -0.5 || x.Box.Right > card.ActualWidth + 0.5)
            .Select(x => AutomationProperties.GetAutomationId(x.control) + " " + x.Box).ToArray();
        Check(out_.Length == 0, label + ": every control lies inside the card " + string.Join("; ", out_));
    }

    // ── Run ─────────────────────────────────────────────────────────────────────────────────────────

    internal static async Task RunAsync(Window window)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousServices = field.GetValue(null);
        var previousContent = window.Content;
        try
        {
            await ResizeAsync(window, 1440);
            await Step("access groups", () => GroupsAsync(window, field));
            await Step("account and profile", () => AccountAsync(window, field));
            await Step("older server", () => OlderServerAsync(window, field));
        }
        finally
        {
            window.Content = previousContent;
            field.SetValue(null, previousServices);
        }
        if (Failures.Count > 0) throw new InvalidOperationException(Failures.Count + " check(s) failed: " + string.Join("; ", Failures));
        Program.Log("PASS: Admin Live access native fixture complete (synthetic data).");
    }

    private sealed class Session : IDisposable
    {
        internal required Tv Server;
        internal required HttpClient Http;
        internal required SiloApiClient Client;
        internal required AuthService Auth;
        internal required AdminMonitorAuthority Authority;
        internal required NavigationService Navigation;

        internal static Session Open(HttpMessageHandler inner, string origin)
        {
            var server = new Tv(inner);
            var http = new HttpClient(server);
            var client = new SiloApiClient(http);
            client.SetBaseUrl(origin);
            var auth = new AuthService(client, new AuthApi(client));
            auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
            auth.SetCurrentUser(new UserInfo { Id = "1", Username = "Owner", Role = "admin" });
            auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
            return new() { Server = server, Http = http, Client = client, Auth = auth, Authority = new AdminMonitorAuthority(client, auth), Navigation = new NavigationService() };
        }

        public void Dispose()
        {
            Authority.Dispose();
            Auth.Dispose();
            Http.Dispose();
        }
    }

    private static async Task LeaveAsync(Frame frame)
    {
        if (Popups(frame).Any() && Dialog(frame) is { } open) open.Hide();
        var owned = All(frame).OfType<Page>().Where(page => page is IAdminPageSuspension).ToArray();
        foreach (var page in owned.OfType<IAdminPageSuspension>()) page.SuspendAdminPage();
        frame.Navigate(typeof(Page));
        await Until(() => owned.All(page => !page.IsLoaded) && Dialog(frame) == null, "the pages are left");
    }

    private static ServiceProvider GroupServices(Session session, SettingsService settings, SettingsApi settingsApi, PlayerService player) =>
        new ServiceCollection().AddSingleton(session.Client).AddSingleton(session.Auth).AddSingleton(session.Authority)
            .AddSingleton(new AdminMonitorApi(session.Client)).AddSingleton(session.Navigation).AddSingleton(new ToastService())
            .AddSingleton(settings).AddSingleton(settingsApi).AddSingleton(player).AddAdminUserResources().AddAdminTvAccess().BuildServiceProvider();

    private static async Task GroupsAsync(Window window, FieldInfo field)
    {
        var groups = new AdminUserResourcesFakeServer();
        using var session = Session.Open(groups, "https://fixture.invalid");
        var server = session.Server;
        var settingsApi = new SettingsApi(session.Client);
        var settings = new SettingsService(Program.ResultDirectory);
        using var player = new PlayerService(new PlaybackApi(session.Client), new CatalogApi(session.Client), session.Auth, session.Client, settings, settingsApi);
        await using var services = GroupServices(session, settings, settingsApi, player);
        field.SetValue(null, services);
        var frame = new Frame();
        window.Content = frame;
        session.Navigation.Frame = frame;
        AdminAccessGroupsPage Page() => All(frame).OfType<AdminAccessGroupsPage>().Single(page => page.IsLoaded);
        Border Chip(string id) => Find<Border>(Page(), "GroupCardLive_" + id);
        string Words(string id) => ((TextBlock)Chip(id).Child).Text;
        async Task OpenAsync(AdminRouteRequest request)
        {
            AdminShellPage.Open(new AdminRouteRequest(AdminRoute.Devices));
            await Task.Delay(250);
            Check(AdminShellPage.Open(request), "opens " + request.Href);
        }

        try
        {
            server.Mode = "everyone";
            server.HoldSettings = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Check(AdminShellPage.Open(new(AdminRoute.AccessGroups)), "the groups open in the Admin shell");
            await Until(() => TryFind<Button>(Page(), "GroupCard_2") != null, "groups render before the optional Live probe");
            server.HoldSettings.SetResult();
            await Until(() => Chip("2").Opacity == 1 && Words("3") == "Live: all channels", "open access on the cards");
            Check(Words("2") == "Live: all channels", "open to everyone: each card says all channels");
            await CaptureAsync(Page(), "live-groups-open-1440.png");

            server.Mode = "restricted";
            server.Set("groups/2", Tv.Entry("source", "10"), Tv.Entry("collection", "3"));
            server.Set("groups/3");
            server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await OpenAsync(new(AdminRoute.AccessGroups));
            await Until(() => Chip("2").ActualHeight > 0, "the cards while the allowances are read");
            await Task.Delay(300);
            var placeholder = new[] { "2", "3" }.Select(id => Bounds(Find<Button>(Page(), "GroupCard_" + id), Page())).ToArray();
            Check(Chip("2").Opacity == 0 && Chip("3").Opacity == 0, "restricted: the fact keeps its place unseen while it is read");
            server.Hold.SetResult();
            server.Hold = null;
            await Until(() => Chip("2").Opacity == 1 && Chip("3").Opacity == 1, "the facts arrive");
            Check(Words("2") == "Live: 2 permissions" && Words("3") == "No Live", "restricted: the cards count the permissions (" + Words("2") + ", " + Words("3") + ")");
            await Task.Delay(200);
            var loaded = new[] { "2", "3" }.Select(id => Bounds(Find<Button>(Page(), "GroupCard_" + id), Page())).ToArray();
            // The cards of a row share its height, so neither the Live fact nor a group's own limit moves a card's edges here.
            Check(placeholder.Zip(loaded).All(pair => Math.Abs(pair.First.Y - pair.Second.Y) < 0.5 && Math.Abs(pair.First.Height - pair.Second.Height) < 0.5),
                "the group cards keep their places when the Live facts arrive (" + placeholder[0] + " " + placeholder[1] + " -> " + loaded[0] + " " + loaded[1] + ")");
            await CaptureAsync(Page(), "live-groups-restricted-1440.png");

            server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await OpenAsync(AdminRouteRequest.AccessGroup("3"));
            await Until(() => TryFind<FrameworkElement>(Page(), "LiveAccess_group") is { ActualHeight: > 0 }, "the card holds its place");
            await Task.Delay(300);
            var card = Find<FrameworkElement>(Page(), "LiveAccess_group");
            var body = (FrameworkElement)Page().Content;
            double Top(FrameworkElement element) => Bounds(element, (UIElement)((ScrollViewer)body).Content).Y;
            var downloads = Top(Find<FrameworkElement>(Page(), "GroupDownloads"));
            var top = Top(card);
            Check(downloads < top && top < Top(Find<FrameworkElement>(Page(), "GroupRequests")), "the card stands between Downloads and Requests");
            await RevealAsync(card);
            await CaptureAsync(card, "live-group-card-loading-1440.png");
            top = Top(card);
            server.Hold.SetResult();
            server.Hold = null;
            await Until(() => HasText(card, "No permissions added."), "the group's permissions");
            Check(Math.Abs(Top(card) - top) < 0.5, "the card stays where its placeholder was");
            Check(HasText(card, "Channels available to accounts in this group when Live is restricted.") && !HasText(card, "open to everyone"), "the group's description, without the open-access notice");
            Check(!HasText(card, "standard live streams"), "no stream note where the server names no stream limit");

            var add = Find<Button>(card, "LiveAccess_group_Add");
            Check(!add.IsEnabled, "Add waits for a source");
            await PickAsync(frame, Find<Button>(card, "LiveAccess_group_Source"), new("10", "Rooftop antenna"), "live-group-source-list-1440.png");
            await Click(add);
            await Until(() => server.Puts.Count == 1 && HasText(card, "All channels in Rooftop antenna") && HasText(card, "12 channels"), "the first permission is saved");
            Check(server.Puts[0].Body == """{"allowances":[{"kind":"source","source_id":"10"}]}""" && server.Puts[0].IfMatch == "\"v1\"", "adding saves the whole set under its validator");
            await Until(() => add.Content as string == "Already allowed" && !add.IsEnabled, "the same source reads as already allowed");

            Find<ComboBox>(card, "LiveAccess_group_Kind").SelectedIndex = 2;
            await Until(() => TryFind<Button>(card, "LiveAccess_group_Group") is { IsLoaded: true }, "the group picker");
            await PickAsync(frame, Find<Button>(card, "LiveAccess_group_Group"), new("Sport", "Sport"));
            await Click(add);
            await Until(() => server.Puts.Count == 2 && HasText(card, "Sport in Rooftop antenna"), "a source group is saved");
            Find<ComboBox>(card, "LiveAccess_group_Kind").SelectedIndex = 0;
            await Click(add);
            await Until(() => server.Puts.Count == 3 && HasText(card, "All channels are already included."), "all channels beside others says so");
            await RevealAsync(card);
            await CaptureAsync(card, "live-group-card-1440.png");
            await Click(Find<Button>(card, "LiveAccess_group_Remove_all___"));
            await Until(() => server.Puts.Count == 4 && !HasText(card, "All channels are already included."), "removing saves at once");

            // Another administrator changes the set; this one adds to what they had read.
            server.Set("groups/3", Tv.Entry("source", "11"));
            var delete = Find<Button>(Page(), "GroupDelete");
            Check(delete.IsEnabled, "Delete group is usable while the card is saved");
            server.HoldPut = new(TaskCreationOptions.RunContinuationsAsynchronously);
            server.HoldGroup = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await Click(add);
            await Until(() => server.PutStarted.Task.IsCompleted, "the permission PUT starts");
            Check(Page().RequiresLeaveConfirmation && !await Page().CanLeaveAsync() && Dialog(frame) == null, "no discard while saving");
            server.HoldPut.SetResult();
            await Until(() => server.ConflictRead.Task.IsCompleted, "conflict readback starts");
            Check(Page().RequiresLeaveConfirmation && !await Page().CanLeaveAsync() && Dialog(frame) == null, "no discard while reconciling");
            server.HoldGroup.SetResult();
            await Until(() => Shown(TryFind<Button>(card, "LiveAccess_group_Save")) && HasText(card, "Unsaved edits kept: All channels."), "the change is laid over the latest set");
            Check(HasText(card, "Reloaded latest values for:") && HasText(card, "All channels in Made-up playlist"), "what the other administrator changed is said");
            Check(!delete.IsEnabled, "Delete group is off while the card has unsaved changes");
            await RevealAsync(card);
            await CaptureAsync(card, "live-group-conflict-1440.png");

            var page = Page();
            AdminShellPage.Open(new(AdminRoute.AccessGroups));
            await Until(() => Dialog(frame) != null, "leaving asks");
            Check(Dialog(frame)!.Title as string == "Discard unsaved changes?", "leaving with unsaved permissions asks first");
            Dialog(frame)!.Hide();
            await Until(() => Dialog(frame) == null, "the question closes");
            Check(page.IsLoaded && Shown(TryFind<Button>(card, "LiveAccess_group_Save")), "staying keeps the page and the draft");

            await ResizeAsync(window, 560);
            card = Find<FrameworkElement>(Page(), "LiveAccess_group");
            await RevealAsync(card);
            CheckInside(card, "560 wide");
            await CaptureAsync(card, "live-group-conflict-560.png");
            await ResizeAsync(window, 1440);

            card = Find<FrameworkElement>(Page(), "LiveAccess_group");
            await Click(Find<Button>(card, "LiveAccess_group_Save"));
            await Until(() => !Shown(TryFind<Button>(card, "LiveAccess_group_Save")) && Find<Button>(Page(), "GroupDelete").IsEnabled, "Save permissions writes the merged set");

            server.RefuseNext = true;
            Find<ComboBox>(card, "LiveAccess_group_Kind").SelectedIndex = 3;
            await PickAsync(frame, Find<Button>(card, "LiveAccess_group_Collection"), new("3", "Kids"));
            await Click(Find<Button>(card, "LiveAccess_group_Add"));
            await Until(() => Shown(TryFind<TextBlock>(card, "LiveAccess_group_Error")), "a refusal is shown");
            var refusal = Find<TextBlock>(card, "LiveAccess_group_Error").Text;
            Check(refusal.EndsWith(": This collection no longer exists", StringComparison.Ordinal), "the refused target is named (" + refusal + ")");
            await RevealAsync(card);
            await CaptureAsync(card, "live-group-refused-1440.png");
            await Click(Find<Button>(card, "LiveAccess_group_Discard"));
            await Until(() => !Shown(TryFind<TextBlock>(card, "LiveAccess_group_Error")) && !Shown(TryFind<Button>(card, "LiveAccess_group_Discard")), "Discard takes the draft back");

            server.Mode = "everyone";
            groups.Group("2")[AdminAccessGroupBody.LiveStreams] = 2;
            await OpenAsync(AdminRouteRequest.AccessGroup("2"));
            await Until(() => TryFind<FrameworkElement>(Page(), "LiveAccess_group") is { } open && HasText(open, "Live is open to everyone."), "the open-access notice");
            card = Find<FrameworkElement>(Page(), "LiveAccess_group");
            await RevealAsync(card);
            await CaptureAsync(card, "live-group-everyone-1440.png");

            TextBlock StreamNote() => Find<TextBlock>(Page(), "LiveAccess_group_NoStreams");
            var mode = Find<ComboBox>(Page(), "GroupLiveStreams");
            Check(StreamNote().Visibility == Visibility.Collapsed, "a positive stream limit needs no warning");
            mode.SelectedIndex = 0;
            await Until(() => Shown(StreamNote()), "Not allowed shows the warning before saving");

            groups.Group("2")[AdminAccessGroupBody.LiveStreams] = 3;
            groups.TouchGroup("2");
            await Click(Find<Button>(Page(), "GroupSave"));
            await Until(() => Page().Session.NeedsReview, "the group save conflicted");
            await Click(Find<Button>(Page(), "GroupReloadKeepDraft"));
            await Until(() => Find<ComboBox>(Page(), "GroupLiveStreams") is { SelectedIndex: 0 } current && current != mode && Shown(StreamNote()),
                "reload keeps the Not allowed draft and its warning over the server's positive limit");
            Find<ComboBox>(Page(), "GroupLiveStreams").SelectedIndex = 2;
            await Until(() => StreamNote().Visibility == Visibility.Collapsed, "Up to hides the warning before saving");
            await Click(Find<Button>(Page(), "GroupDiscard"));
        }
        finally { await LeaveAsync(frame); }
    }

    private static async Task AccountAsync(Window window, FieldInfo field)
    {
        var users = new AdminUsersNativeFixture.Server { Rich = true };
        using var session = Session.Open(users, "https://fixture.invalid");
        var server = session.Server;
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "tv-access-pictures"));
        await using var services = new ServiceCollection().AddSingleton(session.Client).AddSingleton(session.Auth).AddSingleton(session.Authority)
            .AddSingleton(new AdminMonitorApi(session.Client)).AddSingleton(session.Navigation).AddSingleton(new ToastService())
            .AddSingleton(new SettingsService(Program.ResultDirectory)).AddAdminUsers().AddSingleton(session.Http).AddSingleton(images)
            .AddSingleton<SettingsApi>().AddSingleton<ThemeService>().AddSingleton<AccessibilityService>().AddSingleton(new AuthApi(session.Client))
            .AddAdminTvAccess().BuildServiceProvider();
        field.SetValue(null, services);
        var frame = new Frame();
        window.Content = frame;
        session.Navigation.Frame = frame;
        AdminUsersPage Page() => All(frame).OfType<AdminUsersPage>().Single(page => page.IsLoaded);
        server.Set("groups/g1", Tv.Entry("source", "10"), Tv.Entry("collection", "3", 1));
        server.Set("users/2", Tv.Entry("collection", "4", 0));
        server.Set("users/2/profiles/p3", Tv.Entry("collection", "3"));

        try
        {
            var request = new AdminRouteRequest(AdminRoute.Users, new Dictionary<string, string> { ["tab"] = "access" }) { Segments = ["2"] };
            Check(AdminShellPage.Open(request), "the account opens on Access & limits");
            await Until(() => TryFind<FrameworkElement>(Page(), "LiveAccess_user") is { } found && HasText(found, "No enabled channels") && HasText(found, "From Family")
                && HasText(found, "All channels in Rooftop antenna"), "the account card with its group");
            await Task.Delay(400);
            var card = Find<FrameworkElement>(Page(), "LiveAccess_user");
            Check(HasText(card, "Also allowed for this user") && HasText(card, "Collection: Evening news") && HasText(card, "1 channel"), "the account's own permissions stand apart from the group's");
            var requests = Find<FrameworkElement>(Page(), "UsersAccessRequests");
            var playback = Find<FrameworkElement>(Page(), "UsersAccessPlayback");
            Check(Bounds(card, Page()).Y > Bounds(requests, Page()).Y && Math.Abs(Bounds(card, Page()).X - Bounds(playback, Page()).X) < 1, "the card is last in the right column");
            await RevealAsync(card);
            await CaptureAsync(Page(), "live-account-access-1440.png");

            server.Set("users/2", Tv.Entry("collection", "4"), Tv.Entry("source", "11"));
            Find<ComboBox>(card, "LiveAccess_user_Kind").SelectedIndex = 0;
            await Click(Find<Button>(card, "LiveAccess_user_Add"));
            await Until(() => Shown(TryFind<Button>(card, "LiveAccess_user_Save")), "an unsaved change on the account");
            var locked = (System.Collections.IEnumerable)typeof(AdminUsersPage).GetField("_liveLocked", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Page())!;
            var edits = locked.Cast<Button>().ToArray();
            Check(edits.Length > 0 && edits.All(button => !button.IsEnabled), "the other cards cannot be edited meanwhile (" + edits.Length + ")");

            var overview = Find<Button>(Page(), "UserTab_overview");
            await Click(overview);
            await Until(() => Dialog(frame) != null, "leaving the tab asks");
            var ask = Dialog(frame)!;
            await Task.Delay(300);
            Check(ask.Title as string == "Leave without saving?" && ask.PrimaryButtonText == "Save and continue" && ask.SecondaryButtonText == "Discard" && ask.CloseButtonText == "Keep editing"
                && HasText(ask, "You have 1 unsaved change in Live."), "the question names the card and offers all three");
            await CaptureAsync(ask, "live-account-leave-1440.png");
            ask.Hide();
            await Until(() => Dialog(frame) == null, "the question closes");
            Check(Shown(TryFind<Button>(Page(), "LiveAccess_user_Save")), "Keep editing stays on the tab with the draft");
            await Task.Delay(200);
            await Click(Find<Button>(Page(), "UserTab_overview"));
            await Until(() => Dialog(frame) != null, "asked again");
            await Task.Delay(200);
            await Click(All(Dialog(frame)!).OfType<Button>().First(button => button.Name == "SecondaryButton"));
            await Until(() => Dialog(frame) == null && TryFind<FrameworkElement>(Page(), "LiveAccess_user") == null && HasText(Page(), "Recently watched"), "Discard leaves for the other tab");

            await Click(Find<Button>(Page(), "UserTab_profiles"));
            Button? Menu(string name) => All(Page()).OfType<Button>().FirstOrDefault(button => button.Flyout != null && AutomationProperties.GetName(button).Contains(name, StringComparison.Ordinal));
            await Until(() => Menu("Kids") is { ActualHeight: > 0 }, "the profiles");
            await Task.Delay(300);
            async Task<ContentDialog> OpenProfileAsync(string name)
            {
                var trigger = Menu(name)!;
                trigger.Flyout.ShowAt(trigger);
                await Until(() => InPopups(frame).OfType<Button>().Any(button => AutomationProperties.GetName(button) == "Live access" && button.IsLoaded), "the menu of " + name);
                var rows = InPopups(frame).OfType<Button>().Select(AutomationProperties.GetName).Where(x => x.Length > 0).ToList();
                if (name == "Kids")
                {
                    Check(rows.IndexOf("Live access") >= 0 && rows.IndexOf("Live access") == rows.IndexOf("Delete profile") - 1, "Live access comes directly before Delete (" + string.Join(", ", rows) + ")");
                    await Task.Delay(200);
                    await CaptureAsync((FrameworkElement)InPopups(frame).OfType<FlyoutPresenter>().First().Content, "live-profile-menu-1440.png");
                }
                await Click(InPopups(frame).OfType<Button>().First(button => AutomationProperties.GetName(button) == "Live access"));
                await Until(() => Dialog(frame) is { } shown && TryFind<FrameworkElement>(shown, "LiveAccess_Check") != null, "the Live access dialog of " + name);
                return Dialog(frame)!;
            }

            server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var dialog = await OpenProfileAsync("Kids");
            await Task.Delay(500);
            var size = new Size(Find<FrameworkElement>(dialog, "LiveAccess_profile").ActualWidth, All(dialog).OfType<ScrollViewer>().First(x => x.Height > 0).ActualHeight);
            var buttonsAt = Bounds(All(dialog).OfType<Button>().First(button => button.Name == "CloseButton"), dialog);
            server.Hold.SetResult();
            server.Hold = null;
            await Until(() => HasText(dialog, "Child profiles can only watch channels in collections granted here.") && HasText(dialog, "Collection: Kids"), "a child profile's permissions");
            await Task.Delay(300);
            var after = Bounds(All(dialog).OfType<Button>().First(button => button.Name == "CloseButton"), dialog);
            Check(Math.Abs(after.Y - buttonsAt.Y) < 0.5 && Math.Abs(All(dialog).OfType<ScrollViewer>().First(x => x.Height > 0).ActualHeight - size.Height) < 0.5,
                "the dialog opens at its final size");
            Check(dialog.Title as string == "Live access for Kids", "the dialog names the profile (" + dialog.Title + ")");
            Check(!Shown(TryFind<ComboBox>(dialog, "LiveAccess_profile_Kind")) && Shown(TryFind<Button>(dialog, "LiveAccess_profile_Collection"))
                && !Shown(TryFind<Button>(dialog, "LiveAccess_profile_Source")), "a child profile is offered collections only");

            var check = Find<ToggleButton>(dialog, "LiveAccess_Check");
            await Toggle(check);
            await Until(() => HasText(dialog, "Can access Live (12 channels).") && HasText(dialog, "Matching permissions") && HasText(dialog, "Collection: Kids (via account)"), "the whole lineup is checked");
            await CaptureAsync(dialog, "live-profile-dialog-1440.png");
            await PickAsync(frame, Find<Button>(dialog, "LiveAccess_Channel"), new("41", "Four", "4.1"));
            await Until(() => HasText(dialog, "Cannot see Four.") && HasText(dialog, "Denied") && HasText(dialog, "Not in a granted collection") && HasText(dialog, "Skipped"), "each rule of one channel");
            await RevealAsync(Find<FrameworkElement>(dialog, "LiveAccess_Explanation"));
            await CaptureAsync(dialog, "live-profile-check-1440.png");

            server.Set("users/2/profiles/p3", Tv.Entry("collection", "3"), Tv.Entry("collection", "4"));
            await RevealAsync(Find<FrameworkElement>(dialog, "LiveAccess_profile_Description"));
            await Click(Find<Button>(dialog, "LiveAccess_profile_Remove_collection___3"));
            await Until(() => Shown(TryFind<Button>(dialog, "LiveAccess_profile_Save")), "an unsaved change in the dialog");
            Check(!check.IsEnabled && !Shown(TryFind<FrameworkElement>(dialog, "LiveAccess_Result")), "no check while there are unsaved changes");
            await Click(All(dialog).OfType<Button>().First(button => button.Name == "CloseButton"));
            var confirm = Find<FrameworkElement>(dialog, "LiveAccess_Confirm");
            Check(Dialog(frame) == dialog && Shown(confirm) && HasText(confirm, "Discard unsaved changes?"), "closing with unsaved changes asks");
            await Task.Delay(200);
            var box = Bounds(confirm, dialog);
            var close = Bounds(All(dialog).OfType<Button>().First(button => button.Name == "CloseButton"), dialog);
            var answer = Bounds(Find<Button>(dialog, "LiveAccess_DiscardAndClose"), dialog);
            Check(answer.Bottom <= box.Bottom && box.Bottom <= close.Top, "the question and its answers are in view above Close (" + box + " " + answer + " " + close + ")");
            await CaptureAsync(dialog, "live-profile-discard-1440.png");
            await ResizeAsync(window, 560);
            CheckInside(Find<FrameworkElement>(dialog, "LiveAccess_profile"), "the dialog's card after narrowing");
            await ResizeAsync(window, 1440);
            await Click(Find<Button>(dialog, "LiveAccess_DiscardAndClose"));
            await Until(() => Dialog(frame) == null, "Discard closes the dialog");
            await Task.Delay(400);

            await ResizeAsync(window, 560);
            await Until(() => Menu("Primary") is { ActualHeight: > 0 }, "the narrow profiles");
            var primary = await OpenProfileAsync("Primary");
            await Until(() => HasText(primary, "Choose what this profile can watch when Live is restricted.") && HasText(primary, "No permissions added."), "a grown profile's card");
            Check(Shown(TryFind<ComboBox>(primary, "LiveAccess_profile_Kind")), "a grown profile is offered every kind");
            await Task.Delay(300);
            CheckInside(Find<FrameworkElement>(primary, "LiveAccess_profile"), "the dialog at 560");
            await CaptureAsync(primary, "live-profile-dialog-560.png");
            primary.Hide();
            await Until(() => Dialog(frame) == null, "the dialog closes");
            await Task.Delay(500);

            await Click(Find<Button>(Page(), "UserTab_access"));
            await Until(() => TryFind<FrameworkElement>(Page(), "LiveAccess_user") is { } found && HasText(found, "Also allowed for this user"), "the narrow account card");
            Check(!HasText(Page(), "could not display"), "the card is placed again after the tab was left");
            await Task.Delay(300);
            card = Find<FrameworkElement>(Page(), "LiveAccess_user");
            await RevealAsync(card);
            CheckInside(card, "the account card at 560");
            await CaptureAsync(card, "live-account-card-560.png");
            await ResizeAsync(window, 1440);

            card = Find<FrameworkElement>(Page(), "LiveAccess_user");
            server.RefuseNext = true;
            Find<ComboBox>(card, "LiveAccess_user_Kind").SelectedIndex = 0;
            await Click(Find<Button>(card, "LiveAccess_user_Add"));
            await Until(() => Shown(TryFind<TextBlock>(card, "LiveAccess_user_Error")), "the account has a refused draft");
            server.FailAccountRead = true;
            var reload = SiloPlayer.Core.Services.Admin.Users.AdminUsersText.T("admin.native.users.reloadName");
            await Click(All(Page()).OfType<Button>().First(button => AutomationProperties.GetName(button) == reload));
            await Until(() => Shown(TryFind<Button>(card, "LiveAccess_user_ReloadRetry")), "a failed voluntary refresh is shown");
            server.FailAccountRead = false;
            var save = Find<Button>(card, "LiveAccess_user_Save");
            await Until(() => Shown(save) && save.IsEnabled, "a failed refresh still allows a guarded retry");
            var refused = server.Puts.Count;
            server.RefuseNext = true;
            await Click(save);
            await Until(() => server.Puts.Count == refused + 1 && Shown(save), "the retry was refused again");
            Check(server.Puts[^1] == server.Puts[^2], "Save retried the same draft under the confirmed validator");
            var viewAs = SiloPlayer.Core.Services.Admin.Users.AdminUsersText.T("web.admin.users.detail.header.viewAs");
            await Click(All(Page()).OfType<Button>().First(button => AutomationProperties.GetName(button) == viewAs));
            await Until(() => HasText(Page(), "Resolve the pending Live permissions"), "the blocked header action explains how to continue");
            await Click(Find<Button>(Page(), "UserTab_overview"));
            await Until(() => Dialog(frame) is { PrimaryButtonText: "Save and continue" } prompt &&
                All(prompt).OfType<Button>().Any(button => button.Name == "PrimaryButton" && Shown(button)), "the draft can be saved before leaving");
            server.LoseNextResponse = true;
            var puts = server.Puts.Count;
            await Click(All(Dialog(frame)!).OfType<Button>().First(button => button.Name == "PrimaryButton"));
            await Until(() => Dialog(frame) == null && HasText(Page(), "Recently watched"), "verified readback continues to Overview");
            Check(!server.LoseNextResponse && server.Puts.Count == puts + 1, "the committed write was not repeated");

            await Click(Find<Button>(Page(), "UserTab_access"));
            await Until(() => TryFind<Button>(Page(), "LiveAccess_user_Remove_all___") is { IsEnabled: true }, "the saved account grant");
            server.RefuseNext = true;
            await Click(Find<Button>(Page(), "LiveAccess_user_Remove_all___"));
            await Until(() => Shown(TryFind<TextBlock>(Page(), "LiveAccess_user_Error")), "the removal was refused");
            puts = server.Puts.Count;
            var breadcrumb = SiloPlayer.Core.Services.Admin.Users.AdminUsersText.T("web.admin.users.detail.header.breadcrumbUsers");
            await Click(All(Page()).OfType<Button>().First(button => AutomationProperties.GetName(button) == breadcrumb));
            await Until(() => Dialog(frame) is { PrimaryButtonText: "Save and continue" } prompt &&
                All(prompt).OfType<Button>().Any(button => button.Name == "PrimaryButton" && Shown(button)), "the Users breadcrumb offers to save");
            await Click(All(Dialog(frame)!).OfType<Button>().First(button => button.Name == "PrimaryButton"));
            await Until(() => Dialog(frame) == null && Shown(TryFind<Button>(Page(), "UsersTab_users")), "saving returns to the Users list");
            Check(server.Puts.Count == puts + 1 && server.Puts[^1] == server.Puts[^2], "the breadcrumb saved the refused draft exactly once");

            await LeaveAsync(frame);
            server.LaterGroup = true;
            server.Set("groups/g1");
            server.HoldGroup = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Check(AdminShellPage.Open(request), "reopen with membership outside the first page");
            await Until(() => TryFind<FrameworkElement>(Page(), "LiveAccess_user") is { } live && HasText(live, "From g1") &&
                HasText(live, "Collection: Evening news") && server.ConflictRead.Task.IsCompleted, "account loaded before inherited permissions");
            Check(TryFind<Button>(Page(), "LiveAccess_user_Remove_all___") == null, "the saved removal persists on reopening");
            server.HoldGroup.SetResult();
            await Until(() => HasText(Find<FrameworkElement>(Page(), "LiveAccess_user"), "No permissions added."), "empty group replaces the inherited loading skeleton");
        }
        finally { await LeaveAsync(frame); }
    }

    private static async Task OlderServerAsync(Window window, FieldInfo field)
    {
        using var session = Session.Open(new AdminUserResourcesFakeServer(), "https://fixture.invalid");
        session.Server.Absent = true;
        var settingsApi = new SettingsApi(session.Client);
        var settings = new SettingsService(Program.ResultDirectory);
        using var player = new PlayerService(new PlaybackApi(session.Client), new CatalogApi(session.Client), session.Auth, session.Client, settings, settingsApi);
        await using var services = GroupServices(session, settings, settingsApi, player);
        field.SetValue(null, services);
        var frame = new Frame();
        window.Content = frame;
        session.Navigation.Frame = frame;
        try
        {
            Check(AdminShellPage.Open(new(AdminRoute.AccessGroups)), "the groups open on an older server");
            await Until(() => All(frame).OfType<Button>().Any(button => AutomationProperties.GetAutomationId(button) == "GroupCard_2"), "the older server's groups");
            await Task.Delay(400);
            Check(!All(frame).OfType<Border>().Any(border => AutomationProperties.GetAutomationId(border).StartsWith("GroupCardLive_", StringComparison.Ordinal)),
                "an older server's group cards say nothing of Live");
            AdminShellPage.Open(AdminRouteRequest.AccessGroup("2"));
            await Until(() => All(frame).OfType<FrameworkElement>().Any(x => AutomationProperties.GetAutomationId(x) == "GroupRequests"), "the older server's editor");
            await Task.Delay(400);
            Check(!All(frame).OfType<FrameworkElement>().Any(x => AutomationProperties.GetAutomationId(x).StartsWith("LiveAccess_", StringComparison.Ordinal)),
                "and its group page has no Live card");
        }
        finally { await LeaveAsync(frame); }
    }
}
