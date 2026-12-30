using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using Windows.Graphics.Imaging;
using Windows.Storage;

/// <summary>Real registration, shell and Frame against a synthetic Silo server. Drives loading, error, empty and populated states, every dialog, and refused, stale and unknown writes.</summary>
internal static partial class AdminHomeSectionsNativeFixture
{
    private sealed class Channel : IAdminRealtimeChannel
    {
        public WebSocketState CurrentState => WebSocketState.Open;
        public event Action<string, JsonElement>? SnapshotReceived;
        public event Action<string, string, JsonElement>? EventReceived;
        public event Action<WebSocketState>? StateChanged;
        public IDisposable Subscribe(params string[] channels) => new Empty();
        public bool TryGetLatestSnapshot(string channel, out JsonElement snapshot) { snapshot = default; return false; }
        private sealed class Empty : IDisposable { public void Dispose() { } }
    }

    private sealed partial class Server : HttpMessageHandler
    {
        internal readonly List<(string Method, string Path, string? Tag, string Body)> Requests = [];
        internal readonly Dictionary<string, JsonObject> Rows = new();
        internal readonly Dictionary<string, List<string>> Orders = new() { ["home"] = ["a", "b", "c"], ["library:1"] = ["la"], ["library:2"] = [], ["library:3"] = [] };
        private readonly Dictionary<string, int> _versions = new();
        private int _order = 1, _created, _settings = 1;
        internal TaskCompletionSource? GateOrder, GateRuleCapabilities;
        internal Func<string, CancellationToken, Task<string>>? FacetSearch;
        internal bool FailLibraries, FailList, FailNextDelete412, LoseNextPatch, ConflictNextPatch, LoseNextCreate, RefuseNextCreate, RefuseNextSetting, RefuseDefaultsFor2, RefuseNextPatchCount, TruncateCollections;
        internal bool FailRuleCapabilities;
        internal string? RefusePatchDetail;
        internal int PreviewStatus;
        internal string NextUpMode = "\"combined\"", NewFirst = "false";

        internal Server()
        {
            Add("a", "Synthetic first", "recently_added", true, "home", null, """{"future_option":{"keep":true}}""");
            Add("b", "Synthetic disabled", "favorites", false, "home", null, "{}");
            Add("c", "Synthetic collection row", "collection", true, "home", null, """{"library_collection_id":"c1"}""");
            Add("la", "Synthetic library row", "recently_added", true, "library", "1", "{}");
        }
        internal void Add(string id, string title, string type, bool enabled, string scope, string? library, string config)
        {
            Rows[id] = JsonNode.Parse($$"""{"id":"{{id}}","scope":"{{scope}}","library_id":{{(library == null ? "null" : "\"" + library + "\"")}},"position":{{Rows.Count}},"section_type":"{{type}}","title":"{{title}}","enabled":{{enabled.ToString().ToLowerInvariant()}},"featured":false,"item_limit":20,"web_only":false,"config":{{config}}}""")!.AsObject();
            _versions[id] = 1;
        }
        private string OrderTag => "\"order-" + _order + "\"";
        private string RowTag(string id) => "\"" + id + "-" + _versions[id] + "\"";
        private static string KeyOf(HttpRequestMessage request) => request.RequestUri!.Query.Contains("scope=library") ? "library:" + (request.RequestUri.Query.Contains("library_id=2") ? "2" : request.RequestUri.Query.Contains("library_id=3") ? "3" : "1") : "home";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            var tag = request.Headers.IfMatch.FirstOrDefault()?.ToString();
            if (request.Method != HttpMethod.Get || path.EndsWith("/settings/effective")) Requests.Add((request.Method.Method, request.RequestUri.PathAndQuery, tag, body));
            else Requests.Add(("GET", request.RequestUri.PathAndQuery, tag, ""));
            if (await OnNowAsync(request, path, tag, body) is { } onNow) return onNow;
            var key = KeyOf(request); var order = Orders[key];
            if (path == "/api/v2/admin/sections/capabilities") return Json("""{"available":true,"preview":true,"reset_profiles":true,"web_only":true}""");
            if (path == "/api/v2/catalog/search/capabilities")
            {
                if (GateRuleCapabilities is { } discovery) await discovery.Task.WaitAsync(ct);
                return FailRuleCapabilities ? Problem(404, "Capabilities unavailable.") : Json("""{"extended_query_rules":true,"facet_value_search":true}""");
            }
            if (path == "/api/v2/catalog/filters/search" && FacetSearch is { } search) return Json(await search(request.RequestUri.Query, ct));
            if (path == "/api/v2/sections/recipes")
                return Json("""
                {"categories":[{"category":"library_staples","recipes":[ {"type":"recently_added","category":"library_staples","presets":[{"key":"recent","display_name":"Recently added","description_short":"The latest titles.","default_params":{}}]}, {"type":"trending_on_server","category":"popular","presets":[{"key":"tr_24h","display_name":"Trending on this server","description_short":"x","default_params":{"window":"24h"}},{"key":"tr_7d","display_name":"Trending this week","description_short":"x","default_params":{"window":"7d"}}]}, {"type":"collection","category":"custom","presets":[{"key":"collection","display_name":"A collection","description_short":"A collection","default_params":{}}]}, {"type":"collection_posters","category":"custom","presets":[{"key":"collection_posters","display_name":"A row of collections","description_short":"x","default_params":{}}]}, {"type":"custom_filter","category":"custom","presets":[{"key":"rules","display_name":"Rules","description_short":"x","default_params":{"filter_type":"movie","sort":"title","order":"asc"}}]}, {"type":"next_up","category":"x","presets":[{"key":"n","display_name":"Next up","description_short":"x","default_params":{}}]}, {"type":"requested_by_you","category":"library_staples","presets":[{"key":"requested_by_you","display_name":"Your Requests","description_short":"x","default_params":{}}]}, {"type":"recently_requested","category":"library_staples","presets":[{"key":"recently_requested","display_name":"Recently Requested","description_short":"x","default_params":{}}]}]}]}
                """);
            if (path == "/api/v2/admin/sections/preview")
            {
                if (PreviewStatus == 422) return Problem(422, "sort is not supported.", type: "validation_failed");
                if (PreviewStatus == 500) return Problem(500, "Synthetic internal detail.", type: "internal_error");
                return Json("""{"items":[{"content_id":"movie:synthetic","title":"Synthetic preview title"}],"total_count":1}""");
            }
            if (path == "/api/v2/admin/collections") return Json((TruncateCollections ? """{"page":{"has_more":true,"next_cursor":"more"},"items":[""" : """{"items":[""") + """{"id":"c1","title":"Synthetic collection","collection_type":"manual","visibility":"visible","library_id":"1","library_ids":["1"],"item_count":3},{"id":"c2","title":"Synthetic smart picks","collection_type":"smart","visibility":"visible","library_id":"2","library_ids":["2"],"item_count":5},{"id":"c3","title":"Synthetic shared list","collection_type":"tmdb_list","visibility":"visible","library_id":"1","library_ids":["1","2"],"item_count":1},{"id":"c4","title":"Synthetic hidden","collection_type":"manual","visibility":"hidden","library_id":"1","library_ids":["1"]}]}""");
            if (path == "/api/v2/admin/collections/c1") return Json("""{"id":"c1","title":"Synthetic collection","visibility":"visible"}""");
            if (path.StartsWith("/api/v2/admin/collections/", StringComparison.Ordinal)) return Problem(404, "Not found.");
            if (path == "/api/v2/libraries") return FailLibraries ? Problem(503, "Synthetic libraries failure.") : Json("""{"items":[{"id":"1","name":"Synthetic Movies","type":"movie"},{"id":"2","name":"Synthetic second movies","type":"movie"},{"id":"3","name":"Synthetic Shows","type":"series"}]}""");
            if (path == "/api/v2/admin/settings/effective") return Json($$"""{"defaults.ui.next_up_mode":{{JsonSerializer.Serialize(NextUpMode)}},"defaults.ui.next_up_new_releases_first":{{JsonSerializer.Serialize(NewFirst)}}}""", "\"settings-" + _settings + "\"");
            if (path == "/api/v2/admin/settings" && request.Method == HttpMethod.Put)
            {
                if (RefuseNextSetting) { RefuseNextSetting = false; return Problem(422, "Next Up mode is not available."); }
                var values = JsonNode.Parse(body)!["values"]!.AsObject();
                if (values["defaults.ui.next_up_mode"] is { } mode) NextUpMode = mode.GetValue<string>();
                if (values["defaults.ui.next_up_new_releases_first"] is { } first) NewFirst = first.GetValue<string>();
                _settings++;
                return Json($$"""{"values":{"defaults.ui.next_up_mode":{{JsonSerializer.Serialize(NextUpMode)}},"defaults.ui.next_up_new_releases_first":{{JsonSerializer.Serialize(NewFirst)}}},"restart_required":false}""", "\"settings-" + _settings + "\"");
            }
            if (path == "/api/v2/admin/sections/order")
            {
                if (GateOrder != null) { var gate = GateOrder; GateOrder = null; await gate.Task; }
                if (request.Method == HttpMethod.Put)
                {
                    if (tag != OrderTag) return Problem(412, "Rows changed.");
                    var ids = JsonNode.Parse(body)!["ordered_ids"]!.AsArray().Select(node => node!.GetValue<string>()).ToList();
                    if (ids.Count != order.Count || ids.Distinct().Count() != ids.Count || ids.Any(id => !order.Contains(id))) return Problem(422, "Order must contain every row.");
                    order.Clear(); order.AddRange(ids); _order++;
                }
                return Json(JsonSerializer.Serialize(new { scope = key == "home" ? "home" : "library", library_id = key == "home" ? null : key[8..], ordered_ids = order }), OrderTag);
            }
            if (path == "/api/v2/admin/sections/defaults")
            {
                if (tag != OrderTag) return Problem(412, "Rows changed.");
                if (RefuseDefaultsFor2 && key == "library:2") return Problem(422, "This page cannot be restored.");
                _order++; return Json(JsonSerializer.Serialize(new { scope = key == "home" ? "home" : "library", library_id = key == "home" ? null : key[8..], ordered_ids = order }), OrderTag);
            }
            if (path == "/api/v2/admin/sections/bulk")
            {
                var payload = JsonNode.Parse(body)!.AsObject(); var ids = payload["library_ids"]!.AsArray();
                foreach (var node in ids) { var id = "copy" + ++_created; var row = payload.DeepClone().AsObject(); var target = node!.GetValue<string>(); row.Remove("library_ids"); row["id"] = id; row["library_id"] = target; row["scope"] = "library"; row["position"] = Orders["library:" + target].Count; row["web_only"] = false; Rows[id] = row; _versions[id] = 1; Orders["library:" + target].Add(id); }
                _order++; return Json("{\"created\":" + ids.Count + "}");
            }
            if (path == "/api/v2/admin/sections")
            {
                if (request.Method == HttpMethod.Post)
                {
                    if (RefuseNextCreate) { RefuseNextCreate = false; return Problem(422, "That row name is not allowed.", ("name_taken", "Choose a different row name.")); }
                    var row = JsonNode.Parse(body)!.AsObject(); var id = "new" + ++_created; row["id"] = id; row["web_only"] ??= false;
                    var target = row["scope"]!.GetValue<string>() == "home" ? "home" : "library:" + row["library_id"]!.GetValue<string>();
                    if (row["scope"]!.GetValue<string>() == "home") row["library_id"] = null;
                    Rows[id] = row; _versions[id] = 1; Orders[target].Add(id); _order++;
                    if (LoseNextCreate) { LoseNextCreate = false; throw new HttpRequestException("Synthetic lost answer after apply"); }
                    return Json(row.ToJsonString(), null, HttpStatusCode.Created);
                }
                if (FailList) return Problem(500, "Synthetic list failure.", null, "internal-error");
                return Json("{\"items\":[" + string.Join(",", order.Select(id => Rows[id].ToJsonString())) + "]}");
            }
            if (path.StartsWith("/api/v2/admin/sections/", StringComparison.Ordinal))
            {
                var id = path.Split('/').Last(); if (!Rows.TryGetValue(id, out var row)) return Problem(404, "Row not found.");
                if (request.Method == HttpMethod.Get) return Json(row.ToJsonString(), RowTag(id));
                if (request.Method == HttpMethod.Patch)
                {
                    if (LoseNextPatch) { LoseNextPatch = false; throw new HttpRequestException("Synthetic lost answer"); }
                    if (RefusePatchDetail != null) { var detail = RefusePatchDetail; RefusePatchDetail = null; return Problem(422, detail); }
                    if (ConflictNextPatch) { ConflictNextPatch = false; _versions[id]++; row["title"] = "Changed on server"; row["item_limit"] = (row["item_limit"]!.GetValue<int>() == 35 ? 36 : 35); _order++; return Problem(412, "Rows changed."); }
                    if (tag != RowTag(id)) return Problem(412, "Rows changed.");
                    foreach (var pair in JsonNode.Parse(body)!.AsObject()) row[pair.Key] = pair.Value?.DeepClone();
                    _versions[id]++; _order++; return Json(row.ToJsonString(), RowTag(id));
                }
                if (request.Method == HttpMethod.Delete)
                {
                    if (FailNextDelete412) { FailNextDelete412 = false; _versions[id]++; return Problem(412, "Rows changed."); }
                    if (tag != RowTag(id)) return Problem(412, "Rows changed.");
                    Rows.Remove(id); foreach (var list in Orders.Values) list.Remove(id); _order++; return new(HttpStatusCode.NoContent);
                }
            }
            return Json(path switch
            {
                "/api/v2/admin/system/build" => """{"display":"synthetic","revision":"fixture","available":true}""",
                "/api/v2/admin/server/status" => """{"restart_required":false,"restart_mark_count":0,"restart_requested":false}""",
                "/api/v2/admin/downloads/preparations" => """{"counts":{"running":0,"queued":0,"retrying":0,"paused":0,"failed_recent":0},"items":[]}""",
                _ => """{"items":[],"page":{"has_more":false}}"""
            });
        }
        private static HttpResponseMessage Json(string body, string? tag = null, HttpStatusCode status = HttpStatusCode.OK)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (tag != null) response.Headers.ETag = EntityTagHeaderValue.Parse(tag); return response;
        }
        private HttpResponseMessage Json(string body) => Json(body, "\"order-" + _order + "\"");
        private static HttpResponseMessage Problem(int status, string detail, (string Code, string Detail)? field = null, string type = "problem") => new((HttpStatusCode)status)
        {
            Content = new StringContent(new JsonObject
            {
                ["type"] = "https://silo.invalid/docs/api/v2/problems/" + type, ["title"] = detail, ["status"] = status, ["detail"] = detail,
                ["errors"] = field == null ? new JsonArray() : new JsonArray(new JsonObject { ["location"] = "body.title", ["code"] = field.Value.Code, ["detail"] = field.Value.Detail })
            }.ToJsonString(), Encoding.UTF8, "application/problem+json")
        };
    }

    internal static async Task RunAsync(Window window)
    {
        _window = window;
        using var server = new Server(); _recent = () => string.Join(" ; ", server.Requests.TakeLast(14).Select(item => item.Method + " " + item.Path + (item.Tag == null ? "" : " " + item.Tag))); using var http = new HttpClient(server); var client = new SiloApiClient(http); client.SetBaseUrl("https://fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client)); auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Synthetic primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth); var monitor = new AdminMonitorApi(client);
        using var store = new ServerActivityStore(monitor, authority, new Channel()); var navigation = new NavigationService(); var homeApi = new HomeApi(client);
        var services = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(authority).AddSingleton(monitor).AddSingleton(store).AddSingleton(homeApi)
            .AddSingleton(navigation).AddSingleton(new ToastService()).AddSingleton(new SettingsService(Program.ResultDirectory)).AddAdminHomeSections();
        await using var provider = services.BuildServiceProvider();
        var global = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var oldServices = global.GetValue(null); var oldContent = window.Content; Frame? outer = null; AdminHomeSectionsPage? page = null; ServiceProvider? withCollections = null;
        // The Home view model a cached Home page would still hold while the admin works here.
        var home = new SiloPlayer.ViewModels.HomeViewModel(homeApi, auth); var homeReloads = 0; var homeObserver = new object();
        WeakReferenceMessenger.Default.Register<SiloPlayer.Messaging.HomePreferenceChanged>(homeObserver, (_, message) => { if (message.ReloadLayout) homeReloads++; });
        try
        {
            global.SetValue(null, provider); outer = new Frame(); window.Content = outer; navigation.Frame = outer;
            Check(AdminShellPage.CanOpen(new(AdminRoute.HomeSections)), "Home sections is registered by the production hook");
            Check(!AdminShellPage.CanOpen(new(AdminRoute.Collections)), "this hook does not register Collections");
            Check(AdminNavigation.SearchGroups("rails", AdminShellPage.CreateRegistry().IsRegistered).SelectMany(group => group.Pages).Any(entry => entry.Route == AdminRoute.HomeSections), "the registered page is reachable through the Admin navigation search");

            // ── Loading, then a failed read with a visible Reload ──
            var gate = new TaskCompletionSource(); server.GateOrder = gate; server.FailList = true;
            Check(AdminShellPage.Open(new(AdminRoute.HomeSections)), "the real shell opens Home sections");
            await Until(() => outer.Content is AdminShellPage);
            var shell = (AdminShellPage)outer.Content; var inner = (Frame)typeof(AdminShellPage).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell)!;
            await Until(() => inner.Content is AdminHomeSectionsPage); page = (AdminHomeSectionsPage)inner.Content;
            Check(inner.ContentTransitions == null || inner.ContentTransitions.Count == 0, "in-place Frame has no slide transition");
            await Until(() => Texts(page).Contains("Loading rows…")); Check(Texts(page).Contains("Loading rows…"), "the loading state says the rows are loading");
            gate.SetResult();
            await Until(() => Find<Button>(page, "HomeSectionsReload") != null);
            Check(Texts(page).Any(text => text.Contains("Synthetic list failure")), "a failed read shows the server's own problem text");
            Check(page.Controller!.State.Snapshot == null && !page.Controller.CanWrite, "a failed read offers no writes");
            Check(Tree(page).OfType<Border>().All(border => border.Visibility != Visibility.Visible || AutomationProperties.GetAutomationId(border) != "HomeSectionsSelectBar"), "a failed read shows no select bar");
            await CaptureAll(window, "home-sections-failed-read");
            server.FailList = false; await Click(page, "HomeSectionsReload"); await Until(() => page.Controller!.CanWrite);
            Check(Find<Button>(page, "HomeSectionsReload") == null, "Reload clears the failed-read alert");

            // ── Populated ──
            await Until(() => Texts(page).Contains("Synthetic disabled")); Check(Texts(page).Contains("Synthetic first"), "the list shows enabled and disabled rows in server order");
            Check(Texts(page).Contains("3 rows · 2 on"), "the summary counts rows and rows that are on");
            Check(Texts(page).Any(text => text.StartsWith("Newest movies and episodes from all libraries · 20 titles", StringComparison.Ordinal)), "a row reads as the official one-line description");
            Check(Texts(page).Any(text => text.Contains("is off. Nobody sees this row.")), "an off row collapses to the official off text");
            CheckRecycledCollapsedRow(Find<ListView>(page, "HomeSectionsRows")!.ItemTemplate);
            await Until(() => Texts(page).Any(text => text.StartsWith("The Synthetic collection collection", StringComparison.Ordinal)), "the collection row names its collection");
            var pills = Tree(page).OfType<ToggleButton>().Where(button => AutomationProperties.GetAutomationId(button).StartsWith("HomeSectionsPage_", StringComparison.Ordinal)).ToList();
            Check(pills.Count == 4 && pills[0].IsChecked == true && pills.Count(button => button.IsChecked == true) == 1, "the page switcher lists Home and each library as pills, Home pressed");
            Check(Find<Border>(page, "HomeSectionsSelectBar") is { Visibility: Visibility.Collapsed }, "the select bar is not shown outside select mode");
            Check(Find<Button>(page, "HomeSectionsAdd")!.IsEnabled, "Add row is enabled once the page can change");
            Check(Tree(page).OfType<ListView>().Any() && Tree(page).OfType<ListView>().All(list => list.ItemContainerTransitions == null || list.ItemContainerTransitions.Count == 0), "no list plays an entrance, add, delete or reorder transition when its rows change");
            long Writes() => server.Requests.Count(item => item.Method != "GET");
            var writesBefore = Writes();
            foreach (var width in new[] { 1440, 1024, 800, 560 })
            {
                await Resize(window, width);
                var narrow = width < 1024; var add = Find<Button>(page, "HomeSectionsAdd")!; var dock = Find<Grid>(page, "HomeSectionsDock")!;
                await Until(() => (dock.Visibility == Visibility.Visible) == narrow && ReferenceEquals(add.Parent, dock) == narrow && Math.Abs(add.Height - (narrow ? 48 : 32)) < .5, "the buttons follow the " + width + "px layout");
                await Settled(window); await Capture(window, "home-sections-list-" + width + ".png");
                Check((dock.Visibility == Visibility.Visible) == narrow && ReferenceEquals(add.Parent, dock) == narrow, "at " + width + "px the buttons are " + (narrow ? "docked at the bottom" : "in the page header"));
                Check(narrow ? Math.Abs(add.Height - 48) < .5 : Math.Abs(add.Height - 32) < .5, "at " + width + "px Add row has its " + (narrow ? "48px dock" : "32px header") + " size");
            }
            Check(Writes() == writesBefore, "changing the width re-renders every row switch without sending a write");
            // Right-to-left page (official #5706): an off row's typed name takes its own direction, sits at the start (right), and the words after it
            // follow to its left, so the words are what is cut when the line is short.
            // The direction is set on the window content, as the app sets it, so the capture draws glyphs the right way round.
            ((FrameworkElement)window.Content).FlowDirection = FlowDirection.RightToLeft;
            try
            {
                foreach (var width in new[] { 1280, 560 })
                {
                    await Resize(window, width); await Settled(window);
                    var line = Tree(page).OfType<Panel>().FirstOrDefault(panel => panel.GetType().Name == "AdminPriorityLine" && panel.ActualWidth > 0);
                    Check(line != null, "rtl-" + width + ": an off row shows its name and the words after it as one priority line");
                    if (line != null)
                    {
                        var name = (TextBlock)line.Children[0]; var rest = (TextBlock)line.Children[1];
                        double LeftEdge(FrameworkElement element) { var map = element.TransformToVisual(null); return Math.Min(map.TransformPoint(new(0, 0)).X, map.TransformPoint(new(element.ActualWidth, 0)).X); } // physical, whichever way the element maps its own x
                        var nameX = LeftEdge(name); var restX = LeftEdge(rest);
                        Check(name.TextReadingOrder == TextReadingOrder.DetectFromContent, "rtl-" + width + ": a typed name takes its own direction");
                        Check(nameX > restX, "rtl-" + width + ": the name is at the start (right) and the words follow to its left (" + nameX.ToString("0") + " > " + restX.ToString("0") + ")");
                        Check(name.ActualWidth >= name.DesiredSize.Width - 1 || rest.ActualWidth < 1, "rtl-" + width + ": the name is kept whole before the words are cut");
                    }
                    await Capture(window, "home-sections-rtl-" + width + ".png");
                }
            }
            finally { ((FrameworkElement)window.Content).FlowDirection = FlowDirection.LeftToRight; await Resize(window, 1280); await Settled(window); }
            await Resize(window, 1280); await Settled(window);
            // Within one breakpoint a resize leaves the header buttons where they are: Add keeps its place and its keyboard focus.
            var headerAdd = Find<Button>(page, "HomeSectionsAdd")!; var headerParent = headerAdd.Parent; var addFocusLost = 0; headerAdd.LostFocus += (_, _) => addFocusLost++;
            headerAdd.Focus(FocusState.Programmatic); await Until(() => IsFocused(page, "HomeSectionsAdd"), "focus on Add");
            var resized = false; SizeChangedEventHandler onResized = (_, _) => resized = true; page.SizeChanged += onResized;
            await Resize(window, 1200); await Until(() => resized, "the page saw its new size"); page.SizeChanged -= onResized; await Settled(window);
            Check(IsFocused(page, "HomeSectionsAdd") && addFocusLost == 0 && ReferenceEquals(headerAdd.Parent, headerParent) && ReferenceEquals(Find<Button>(page, "HomeSectionsAdd"), headerAdd), "a resize within one breakpoint keeps Add in place, with its keyboard focus");
            await Resize(window, 1280);
            int LayoutReads() => server.Requests.Count(item => item.Path == "/api/v2/home/layout");
            await home.LoadCommand.ExecuteAsync(null); await home.LoadCommand.ExecuteAsync(null);
            Check(LayoutReads() == 1 && homeReloads == 0, "the mounted Home keeps its loaded layout while no row changed");

            // ── Quick switch: applied, refused, stale and unknown ──
            await Switch(page, "Synthetic disabled", server); await Until(() => server.Requests.Any(item => item.Method == "PATCH" && item.Path.EndsWith("/b")) && page.Controller!.CanWrite);
            var enable = server.Requests.Last(item => item.Method == "PATCH"); Check(enable.Body == "{\"enabled\":true}" && enable.Tag == "\"b-1\"", "turning a row on sends only enabled, over the version just read");
            Check(Texts(page).Contains("3 rows · 3 on"), "the summary follows the saved value");
            await Until(() => homeReloads > 0, "Home reload message"); await home.LoadCommand.ExecuteAsync(null);
            Check(LayoutReads() == 2, "a saved change makes the mounted Home read its layout again on return");
            server.RefusePatchDetail = "Cannot change this row right now."; var patches = server.Requests.Count(item => item.Method == "PATCH");
            await Switch(page, "Synthetic first", server); await Until(() => Texts(page).Any(text => text.Contains("Cannot change this row right now.")));
            Check(page.Controller!.CanWrite && !page.Controller.State.ReviewRequired, "a definite refusal keeps the page writable");
            await Until(() => Tree(page).OfType<ToggleSwitch>().Any(item => AutomationProperties.GetName(item) == "Synthetic first is on for everyone" && item.IsOn && item.IsLoaded), "switch back on"); Check(Tree(page).OfType<ToggleSwitch>().Any(item => AutomationProperties.GetName(item) == "Synthetic first is on for everyone" && item.IsOn && item.IsLoaded), "the switch follows the saved value after a refusal");
            Check(server.Requests.Count(item => item.Method == "PATCH") == patches + 1, "the refused change was sent once");
            server.ConflictNextPatch = true; await Switch(page, "Synthetic first", server);
            await Until(() => page.Controller!.State.Failure == AdminHomeSectionsFailure.Conflict);
            Check(Texts(page).Any(text => text.StartsWith("These rows changed since you opened this page.", StringComparison.Ordinal)), "a stale version shows the official conflict banner");
            Check(!page.Controller.CanWrite && Find<Button>(page, "HomeSectionsReload") != null, "a stale version blocks writes until Reload");
            await Click(page, "HomeSectionsReload"); await Until(() => page.Controller!.CanWrite && Texts(page).Contains("Changed on server"));
            server.LoseNextPatch = true; patches = server.Requests.Count(item => item.Method == "PATCH");
            await Switch(page, "Synthetic disabled", server); await Until(() => page.Controller!.State.OutcomeUnknown);
            Check(!page.Controller.CanWrite && server.Requests.Count(item => item.Method == "PATCH") == patches + 1, "an unknown outcome is never replayed and blocks writes");
            Check(Texts(page).Any(text => text.StartsWith("The outcome is unknown.", StringComparison.Ordinal)), "the unknown outcome is explained");
            await Click(page, "HomeSectionsReload"); await Until(() => page.Controller!.CanWrite);

            // ── Row-menu preview: validation reason, generic failure, and retry ──
            server.PreviewStatus = 422;
            await Menu(page, "Changed on server", "Preview");
            await DialogTexts(window, "The preview can't show this row: sort is not supported.");
            await Press(window, "Close");
            server.PreviewStatus = 500;
            await Menu(page, "Changed on server", "Preview");
            var failedPreview = await DialogTexts(window, "The preview didn't load. The row still saves.");
            Check(!failedPreview.Any(text => text.Contains("Synthetic internal detail.")), "row-menu preview hides non-validation error details");
            await Press(window, "Close");
            server.PreviewStatus = 0;
            await Menu(page, "Changed on server", "Preview");
            await DialogTexts(window, "Synthetic preview title");
            await Press(window, "Close");

            // ── Row menu: hero and ordering ──
            await Menu(page, "Synthetic collection row", "Move to top"); await Until(() => server.Requests.Any(item => item.Method == "PUT" && item.Path.StartsWith("/api/v2/admin/sections/order")) && page.Controller!.CanWrite);
            var reorder = server.Requests.Last(item => item.Method == "PUT" && item.Path.StartsWith("/api/v2/admin/sections/order"));
            Check(reorder.Tag != null && JsonNode.Parse(reorder.Body)!["ordered_ids"]!.AsArray().Select(node => node!.GetValue<string>()).SequenceEqual(new[] { "c", "a", "b" }), "move to top submits the complete order over the reviewed version");
            await Menu(page, "Changed on server", "Use as hero banner"); await Until(() => server.Requests.Last().Method == "GET" && server.Requests.Any(item => item.Body == "{\"featured\":true}") && page.Controller!.CanWrite);
            await Until(() => Texts(page).Contains("Hero banner"), "hero tag"); Check(Texts(page).Contains("Hero banner"), "the hero row shows its tag");

            // ── Select mode and a batch with one refused row ──
            await PageMenu(page, "Select rows"); await Until(() => Find<CheckBox>(page, "HomeSectionsSelectAll") != null);
            Check(Tree(page).OfType<CheckBox>().Count(box => AutomationProperties.GetName(box).StartsWith("Select ", StringComparison.Ordinal)) >= 3, "select mode shows a labelled checkbox on each row");
            foreach (var title in new[] { "Changed on server", "Synthetic disabled" }) Toggle(Tree(page).OfType<CheckBox>().First(box => AutomationProperties.GetName(box) == "Select " + title));
            await Until(() => Texts(page).Contains("2 selected"));
            Check(Find<Border>(page, "HomeSectionsSelectBar") is { Visibility: Visibility.Visible }, "select mode floats its bar over the page");
            Check(Find<Button>(page, "HomeSectionsSelectDelete") is { IsEnabled: true }, "the bar offers Delete once rows are picked");
            await CaptureAll(window, "home-sections-select-mode");
            server.RefusePatchDetail = null; var before = server.Requests.Count;
            await Click(page, "HomeSectionsSelectTurnOff"); await Until(() => page.Controller!.CanWrite && server.Requests.Skip(before).Count(item => item.Method == "PATCH") == 2);
            Check(server.Requests.Skip(before).Where(item => item.Method == "PATCH").All(item => item.Body == "{\"enabled\":false}"), "turning rows off sends only enabled for each row");
            await Click(page, "HomeSectionsSelectDone"); await Until(() => Find<CheckBox>(page, "HomeSectionsSelectAll") == null && IsFocused(page, "HomeSectionsMore"), "select mode left, focus back on More");

            // ── Delete: stale then confirmed ──
            await Menu(page, "Synthetic collection row", "Delete row…"); var deleteDialog = await DialogTexts(window, "Delete Synthetic collection row?");
            Check(deleteDialog.Any(text => text.StartsWith("The row goes away from Home for everyone.", StringComparison.Ordinal)) && deleteDialog.Contains("This can't be undone."), "the delete dialog says what goes and that it cannot be undone");
            server.FailNextDelete412 = true; await Press(window, "Delete row", closes: false);
            await Until(() => OpenDialogTexts(window).Contains("This row changed since you opened it. Reload it before deleting."));
            Check(server.Requests.Count(item => item.Method == "DELETE") == 1, "a stale delete is sent once and keeps the dialog");
            await Press(window, "Reload row", closes: false); await Until(() => OpenDialogHasButton(window, "Delete row"));
            await Press(window, "Delete row"); await Until(() => page.Controller!.CanWrite && !Texts(page).Contains("Synthetic collection row"));
            Check(server.Requests.Count(item => item.Method == "DELETE") == 2, "the reviewed delete is sent once more only after the explicit reload");

            // ── Restore: toggles, per-page results ──
            await PageMenu(page, "Restore defaults…"); var restore = await DialogTexts(window, "Restore Home to the default rows?");
            Check(restore.Any(text => text.Contains("replaced by Silo's default rows")) && restore.Contains("Resetting profiles isn't available on this server.") == false, "the restore dialog names what is replaced");
            ToggleByName(window, "Also restore every library page"); ToggleByName(window, "Also reset every profile's Home and library pages");
            await Until(() => OpenDialogTexts(window).Contains("Restore Home and every library page to the default rows?"));
            server.RefuseDefaultsFor2 = true; before = server.Requests.Count; await Press(window, "Restore defaults");
            await Until(() => page.Controller!.CanWrite && server.Requests.Skip(before).Count(item => item.Method == "PUT" && item.Path.StartsWith("/api/v2/admin/sections/defaults")) == 4);
            Check(server.Requests.Skip(before).Where(item => item.Path.StartsWith("/api/v2/admin/sections/defaults")).All(item => item.Body == "{\"reset_profiles\":true}"), "every restore sends reset_profiles and its own page version");
            server.RefuseDefaultsFor2 = false;

            // ── Add row: pick, preview, refused, unknown ──
            await Click(page, "HomeSectionsAdd"); await Until(() => Find<Button>(page, "HomeSectionKind_recently_added") != null);
            Check(Find<Button>(page, "HomeSectionKind_next_up") == null, "kinds no longer offered for new rows are not in the picker");
            await CaptureAll(window, "home-sections-add-picker");
            await OnPageTagAsync(window, page);
            var railEntries = Tree(page).OfType<Button>().Where(button => AutomationProperties.GetAutomationId(button).StartsWith("HomeSectionCategory_", StringComparison.Ordinal)).ToList();
            Check(railEntries.Count >= 2, "the picker's rail lists each group of kinds");
            var railId = AutomationProperties.GetAutomationId(railEntries[1]); railEntries[1].Focus(FocusState.Programmatic); await Until(() => IsFocused(page, railId), "focus on a rail entry");
            Invoke(railEntries[1]); await Until(() => IsFocused(page, railId) && Find<Button>(page, railId) is { IsLoaded: true } rebuilt && !ReferenceEquals(rebuilt, railEntries[1]), "the rebuilt rail entry holds focus");
            Check(IsFocused(page, railId) && !ReferenceEquals(Find<Button>(page, railId), railEntries[1]), "choosing a group rebuilds its rail entry and keyboard focus stays on the new one");
            Check(Find<Button>(page, "HomeSectionKind_trending_on_server") != null && Find<Button>(page, "HomeSectionKind_collection") != null, "the picker lists the catalog's kinds");
            // More options stays open while its switches rebuild the form, and a second pick in Add row starts from that kind's own settings.
            await Click(page, "HomeSectionKind_recently_added"); await Until(() => Find<TextBox>(page, "HomeSectionTitle") != null);
            await SetTitle(page, "Synthetic first pick"); Find<Expander>(page, "HomeSectionMoreOptions")!.IsExpanded = true;
            await Until(() => Find<ToggleSwitch>(page, "HomeSectionHero") is { IsLoaded: true }, "hero switch"); Find<ToggleSwitch>(page, "HomeSectionHero")!.IsOn = true;
            await Until(() => Find<ToggleSwitch>(page, "HomeSectionHero") is { IsOn: true, IsLoaded: true } && Find<TextBox>(page, "HomeSectionTitle") is { IsLoaded: true }, "form rebuilt after hero");
            Check(Find<Expander>(page, "HomeSectionMoreOptions")!.IsExpanded, "More options stays open after the Hero switch rebuilds the form");
            Check(!ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), Find<TextBox>(page, "HomeSectionTitle")), "the Hero switch does not move focus to the name");
            await Click(page, "HomeSectionBack"); await Until(() => Find<Button>(page, "HomeSectionKind_trending_on_server") != null);
            await Click(page, "HomeSectionKind_trending_on_server"); await Until(() => Find<TextBox>(page, "HomeSectionTitle") != null && Find<ToggleSwitch>(page, "HomeSectionHero") is { IsLoaded: true }, "second pick");
            Check(Find<TextBox>(page, "HomeSectionTitle")!.Text != "Synthetic first pick" && !Find<ToggleSwitch>(page, "HomeSectionHero")!.IsOn, "a second pick in Add row keeps neither the first pick's name nor its hero choice");
            await Click(page, "HomeSectionBack"); await Until(() => Find<Button>(page, "HomeSectionKind_recently_added") != null);
            await Click(page, "HomeSectionKind_recently_added"); await Until(() => Find<TextBox>(page, "HomeSectionTitle") != null);
            await Until(() => Texts(page).Contains("Synthetic preview title") || Tree(page).OfType<TextBlock>().Any(text => TextOf(text).Contains("titles match") || TextOf(text).Contains("title matches")));
            await Until(() => Find<CheckBox>(page, "HomeSectionLibraryAll") is { IsLoaded: true }, "library filter");
            Check(Find<CheckBox>(page, "HomeSectionLibraryAll")!.IsChecked == true && Find<CheckBox>(page, "HomeSectionLibrary_2") is { IsChecked: false }, "the From filter starts on all libraries and lists each library");
            Find<CheckBox>(page, "HomeSectionLibrary_2")!.Focus(FocusState.Programmatic); await Until(() => IsFocused(page, "HomeSectionLibrary_2"), "focus on the library box");
            Toggle(Find<CheckBox>(page, "HomeSectionLibrary_2")!); await Until(() => Find<CheckBox>(page, "HomeSectionLibraryAll") is { IsChecked: false } && Find<CheckBox>(page, "HomeSectionLibrary_2") is { IsChecked: true, IsLoaded: true }, "library picked");
            await Until(() => IsFocused(page, "HomeSectionLibrary_2"), "focus on the rebuilt library box"); Check(IsFocused(page, "HomeSectionLibrary_2"), "choosing a library keeps keyboard focus on its checkbox through the rebuild");
            Check(Find<Button>(page, "HomeSectionSave")!.IsEnabled, "picking a library keeps the row savable");
            Toggle(Find<CheckBox>(page, "HomeSectionLibrary_2")!); await Until(() => Find<CheckBox>(page, "HomeSectionLibraryAll") is { IsChecked: true }, "back to all libraries");
            await Until(() => IsFocused(page, "HomeSectionLibrary_2"), "focus on the library box after clearing it"); Check(IsFocused(page, "HomeSectionLibrary_2"), "clearing a library keeps keyboard focus on its checkbox too");
            await SetTitle(page, "Synthetic new row"); await CaptureAll(window, "home-sections-add-form");
            server.RefuseNextCreate = true; await Click(page, "HomeSectionSave");
            await Until(() => Texts(page).Any(text => text.Contains("That row name is not allowed.")));
            Check(page.Controller!.CanWrite && Find<Button>(page, "HomeSectionSave")!.IsEnabled, "a refused create shows the server's detail and lets the admin correct and retry");
            await SetTitle(page, "Synthetic new row 2"); await Click(page, "HomeSectionSave"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite);
            var create = server.Requests.Last(item => item.Method == "POST" && item.Path == "/api/v2/admin/sections"); var created = JsonNode.Parse(create.Body)!;
            Check(created["scope"]!.GetValue<string>() == "home" && created["library_id"] == null && created["title"]!.GetValue<string>() == "Synthetic new row 2" && created["position"]!.GetValue<int>() == 2, "create sends the home scope, the name and the bottom position");
            Check(server.Requests.Count(item => item.Method == "POST" && item.Path == "/api/v2/admin/sections") == 2, "the refused create and the corrected one are separate writes");

            await Click(page, "HomeSectionsAdd"); await Until(() => Find<Button>(page, "HomeSectionKind_recently_added") != null);
            await Click(page, "HomeSectionKind_recently_added"); await Until(() => Find<TextBox>(page, "HomeSectionTitle") != null);
            await SetTitle(page, "Unknown applied row"); server.LoseNextCreate = true; var posts = server.Requests.Count(item => item.Method == "POST");
            await Click(page, "HomeSectionSave"); await Until(() => page.Controller!.State.OutcomeUnknown);
            await Until(() => Find<Button>(page, "HomeSectionSave") is { IsEnabled: false }, "save disabled");
            Check(server.Requests.Count(item => item.Method == "POST") == posts + 1 && !Find<Button>(page, "HomeSectionSave")!.IsEnabled, "a lost create answer is never replayed and blocks a duplicate");
            await Click(page, "HomeSectionReviewUnknown"); await Dialog(window, "Discard"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite);
            Check(Texts(page).Contains("Unknown applied row"), "reloading after an unknown create shows the row the server kept");

            // ── Collection pickers: library filter ──
            await Click(page, "HomeSectionsAdd"); await Until(() => Find<Button>(page, "HomeSectionKind_collection") != null);
            await Click(page, "HomeSectionKind_collection"); await Until(() => Find<ComboBox>(page, "HomeSectionCollectionLibrary") is { Visibility: Visibility.Visible }, "library filter");
            await Until(() => Find<Button>(page, "HomeSectionChoice_collections_c3") != null, "collection list");
            Check(Find<Button>(page, "HomeSectionChoice_collections_c4") == null, "a hidden collection is not offered");
            var libraryFilter = Find<ComboBox>(page, "HomeSectionCollectionLibrary")!;
            Check(libraryFilter.Items.OfType<ComboBoxItem>().Select(item => item.Content?.ToString()).SequenceEqual(new[] { "All libraries", "Synthetic Movies", "Synthetic second movies" }), "the library filter lists the libraries that show a collection, by name");
            Check(Texts(page).Contains("Synthetic Movies, Synthetic second movies · Synced list · 1 title"), "a collection reads with its libraries, type and title count");
            libraryFilter.SelectedItem = libraryFilter.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == "2");
            await Until(() => Find<Button>(page, "HomeSectionChoice_collections_c1") == null && Find<Button>(page, "HomeSectionChoice_collections_c2") != null, "library 2 only");
            Check(Find<Button>(page, "HomeSectionChoice_collections_c3") != null, "a collection shown in two libraries stays in either filter");
            await Pill(page, "HomeSectionCollectionKind_smart"); await Until(() => Find<Button>(page, "HomeSectionChoice_collections_c3") == null);
            Check(Find<Button>(page, "HomeSectionChoice_collections_c2") != null, "the type filter narrows within the library");
            await Pill(page, "HomeSectionCollectionKind_manual"); await Until(() => Texts(page).Contains("No collections of this type in this library."), "empty library text");
            Check(Texts(page).Contains("No collections of this type in this library."), "an empty library filter says so");
            await Click(page, "HomeSectionCancel"); await Dialog(window, "Discard"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite);

            // ── Collection picker: a list the server cut short says so, and the marks follow the chosen list ──
            server.TruncateCollections = true;
            await Click(page, "HomeSectionsAdd"); await Until(() => Find<Button>(page, "HomeSectionKind_collection_posters") != null);
            await Click(page, "HomeSectionKind_collection_posters"); await Until(() => Find<Button>(page, "HomeSectionChoice_collections_c1") != null, "collection list");
            await Until(() => Find<TextBlock>(page, "HomeSectionCollectionsTruncated") is { Visibility: Visibility.Visible }, "truncation line");
            Check(TextOf(Find<TextBlock>(page, "HomeSectionCollectionsTruncated")!) == "Only the first 3 collections are listed, so a search can miss some. To add one that is not listed, use “Find collection by ID”." && Find<Button>(page, "HomeSectionFindCollection") != null, "a collection list the server cut short says so and points to Find collection by ID");
            await CaptureAll(window, "home-sections-collection-picker-truncated");
            string Mark(string id) => string.Join("", Tree(Find<Button>(page, "HomeSectionChoice_collections_" + id)!).OfType<TextBlock>().Select(TextOf).Where(text => text is "Add" or "Added"));
            Check(Mark("c1") == "Add" && Mark("c2") == "Add", "collections not in the row read Add");
            await Click(page, "HomeSectionChoice_collections_c1"); await Until(() => Mark("c1") == "Added", "c1 marked");
            Check(Mark("c1") == "Added" && Mark("c2") == "Add", "picking a collection marks its result Added at once");
            await Click(page, "HomeSectionCollectionRemove_0"); await Until(() => Mark("c1") == "Add", "c1 unmarked");
            Check(Mark("c1") == "Add" && Mark("c2") == "Add", "removing it from the row marks its result Add again");
            server.TruncateCollections = false;
            await Click(page, "HomeSectionCancel"); await Dialog(window, "Discard"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite);
            // The rule editor rebuilds its whole host when a library is chosen: the checkbox that was chosen holds focus again once its replacement loads.
            await Click(page, "HomeSectionsAdd"); await Until(() => Find<Button>(page, "HomeSectionKind_custom_filter") != null);
            await Click(page, "HomeSectionKind_custom_filter"); await Until(() => Find<CheckBox>(page, "HomeSectionLibrary_1") is { IsLoaded: true }, "rule editor library filter"); await Settled(window);
            Find<CheckBox>(page, "HomeSectionLibrary_1")!.Focus(FocusState.Programmatic); await Until(() => IsFocused(page, "HomeSectionLibrary_1"), "focus on the rule editor's library box");
            Toggle(Find<CheckBox>(page, "HomeSectionLibrary_1")!); await Until(() => Find<CheckBox>(page, "HomeSectionLibraryAll") is { IsChecked: false } && Find<CheckBox>(page, "HomeSectionLibrary_1") is { IsChecked: true, IsLoaded: true } && IsFocused(page, "HomeSectionLibrary_1"), "rule editor library picked and focused");
            Check(IsFocused(page, "HomeSectionLibrary_1") && Find<CheckBox>(page, "HomeSectionLibrary_1") is { IsChecked: true }, "choosing a library in the rule editor keeps keyboard focus through the rebuild of the rules");
            var canSaveBeforePreview = Find<Button>(page, "HomeSectionSave")!.IsEnabled;
            server.PreviewStatus = 422;
            await Click(page, "HomeSectionPreview");
            await Until(() => Texts(page).Contains("The preview can't show this row: sort is not supported."), "server validation reason in Add row");
            Check(Find<Button>(page, "HomeSectionSave")!.IsEnabled == canSaveBeforePreview, "preview rejection is separate from saving the draft");
            server.PreviewStatus = 500;
            await Click(page, "HomeSectionPreview");
            await Until(() => Texts(page).Contains("The preview didn't load. The row still saves."), "generic preview failure");
            Check(!Texts(page).Any(text => text.Contains("Synthetic internal detail.")), "preview hides non-validation error details");
            server.PreviewStatus = 0;
            await Click(page, "HomeSectionPreview");
            await Until(() => Texts(page).Contains("Synthetic preview title"), "successful retry replaces preview error");
            await Click(page, "HomeSectionCancel"); await Dialog(window, "Discard"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite);

            // ── Edit row: an untouched editor, a stale save, then merge ──
            server.PreviewStatus = 422;
            await Menu(page, "Changed on server", "Edit row…"); await Until(() => Find<TextBox>(page, "HomeSectionTitle") is { IsLoaded: true } && Find<Expander>(page, "HomeSectionMoreOptions") is { IsLoaded: true }, "the form is realized"); await Settled(window);
            await Until(() => Texts(page).Contains("The preview can't show this row: sort is not supported."), "server validation reason in Edit row");
            server.PreviewStatus = 0;
            var writesAtOpen = Writes();
            await Click(page, "HomeSectionCancel"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null, "untouched editor closed without a prompt");
            Check(Writes() == writesAtOpen, "an untouched editor closes without asking and sends nothing");
            await Menu(page, "Changed on server", "Edit row…"); await Until(() => Find<TextBox>(page, "HomeSectionTitle") != null);
            Check(Texts(page).Any(text => text.StartsWith("Changes apply to everyone on Home.", StringComparison.Ordinal)), "Edit row says who the change reaches");
            var editorOrder = Tree(Find<FrameworkElement>(page, "HomeSectionEditor")!).ToList();
            Check(editorOrder.IndexOf(Find<Button>(page, "HomeSectionClose")!) > editorOrder.IndexOf(Find<Button>(page, "HomeSectionCancel")!) && editorOrder.IndexOf(Find<Button>(page, "HomeSectionCancel")!) > editorOrder.IndexOf(Find<TextBox>(page, "HomeSectionTitle")!), "the close button comes after the form and the footer in tab order, as in the official dialog");
            await SetTitle(page, "Edited first");
            // A short window makes the form scroll; the admin has scrolled to its end when the save turns out stale.
            await Resize(window, 1280, 420); await Settled(window);
            var formScroll = Ancestor<ScrollViewer>(Find<TextBox>(page, "HomeSectionTitle")!)!;
            await Until(() => formScroll.ScrollableHeight > 0, "the form scrolls in a short window");
            formScroll.ChangeView(null, formScroll.ScrollableHeight, null, true); await Until(() => formScroll.VerticalOffset > 0, "the form is scrolled");
            server.ConflictNextPatch = true;
            await Click(page, "HomeSectionSave"); await Until(() => Find<Button>(page, "HomeSectionReloadRow") != null);
            var reloadRow = Find<Button>(page, "HomeSectionReloadRow")!;
            await Until(() => reloadRow.IsLoaded, "the Reload row button is loaded"); await Settled(window);
            var editorBox = Find<FrameworkElement>(page, "HomeSectionEditor")!;
            var reloadBounds = reloadRow.TransformToVisual(editorBox).TransformBounds(new Windows.Foundation.Rect(0, 0, reloadRow.ActualWidth, reloadRow.ActualHeight));
            Check(!IsInside(reloadRow, formScroll), "the Reload row button is not part of the scrolling form");
            Check(Within(reloadRow, editorBox), "after a stale save in a scrolled form the Reload row button is in view, beside the notice (top " + Math.Round(reloadBounds.Top) + ", bottom " + Math.Round(reloadBounds.Bottom) + " of " + Math.Round(editorBox.ActualHeight) + ")");
            Check(Find<Button>(page, "HomeSectionSave") is { IsEnabled: false }, "Save stays blocked until the row is reloaded");
            await Resize(window, 1280); await Settled(window);
            Check(Texts(page).Contains("This row changed since you opened it. Your changes are kept. Reload the row to see what changed, then save again."), "a stale save keeps the draft and explains it");
            await CaptureAll(window, "home-sections-edit-conflict");
            await Click(page, "HomeSectionReloadRow"); await Until(() => Texts(page).Any(text => text.StartsWith("Changed elsewhere:", StringComparison.Ordinal)) && page.Controller!.CanWrite);
            Check(Find<TextBox>(page, "HomeSectionTitle")!.Text == "Edited first", "reloading keeps the fields the admin changed");
            await Click(page, "HomeSectionSave"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite);
            var saved = JsonNode.Parse(server.Requests.Last(item => item.Method == "PATCH" && item.Body.Contains("Edited first")).Body)!;
            Check(saved["title"]!.GetValue<string>() == "Edited first" && saved["config"]!["future_option"]!["keep"]!.GetValue<bool>() && saved["scope"] == null && !saved["enabled"]!.GetValue<bool>() && saved["web_only"] == null, "saving sends the saved values (including the row staying off), keeps unknown config and sends no scope or web_only");

            // ── Next Up defaults ──
            Check(Tree(page).OfType<ToggleSwitch>().Any(item => AutomationProperties.GetAutomationId(item) == "HomeSectionsNewEpisodesFirst"), "the Next Up defaults card shows its controls");
            server.RefuseNextSetting = true; Toggle(Find<ToggleSwitch>(page, "HomeSectionsNewEpisodesFirst")!);
            await Until(() => Texts(page).Any(text => text.Contains("Settings request failed.")), "refused default message"); Check(!Find<ToggleSwitch>(page, "HomeSectionsNewEpisodesFirst")!.IsOn, "a refused default leaves the control on its saved value");
            Toggle(Find<ToggleSwitch>(page, "HomeSectionsNewEpisodesFirst")!); await Until(() => server.NewFirst == "true" && Find<ToggleSwitch>(page, "HomeSectionsNewEpisodesFirst")?.IsEnabled == true);
            Check(server.Requests.Last(item => item.Method == "PUT" && item.Path == "/api/v2/admin/settings").Body.Contains("\"defaults.ui.next_up_new_releases_first\":\"true\""), "a default saves as soon as it changes, over the settings version");

            // ── A library page: empty state, add-to-pages, copies ──
            var writesBeforePages = Writes(); await ChoosePage(page, "2");
            await Until(() => page.Controller!.CanWrite && page.Controller.State.Snapshot?.Scope.LibraryId == "2");
            await Until(() => Texts(page).Contains("No rows on Synthetic second movies yet.") && Texts(page).Contains("These rows show above the full Synthetic second movies grid."), "empty library page");
            await CaptureAll(window, "home-sections-empty");
            Check(Texts(page).Contains("No rows on Synthetic second movies yet."), "an empty page says it has no rows");
            Check(Tree(page).OfType<ToggleButton>().Single(button => AutomationProperties.GetAutomationId(button) == "HomeSectionsPage_2").IsChecked == true, "the chosen library page is the pressed pill"); Check(Texts(page).Contains("These rows show above the full Synthetic second movies grid."), "a library page notes where its rows show");
            await ChoosePage(page, "1");
            await Until(() => page.Controller!.CanWrite && page.Controller.State.Snapshot?.Scope.LibraryId == "1" && Texts(page).Contains("Synthetic library row"));
            Check(Writes() == writesBeforePages && !page.Controller.State.ReviewRequired, "switching pages sends no write: a recycled switch reports its old state and nothing acts on it");
            Check(server.Requests.Any(item => item.Path == "/api/v2/admin/sections?scope=library&library_id=1"), "the library page reads its exact scope");
            // The containers these rows use were recycled by the two page switches: a real toggle still writes, once, to its own row.
            ToggleSwitch? LibrarySwitch() => Tree(page).OfType<ToggleSwitch>().FirstOrDefault(item => AutomationProperties.GetName(item).StartsWith("Synthetic library row is ", StringComparison.Ordinal) && item.IsLoaded);
            await Switch(page, "Synthetic library row", server);
            await Until(() => Writes() == writesBeforePages + 1 && page.Controller!.CanWrite && LibrarySwitch() is { IsOn: false }, "the recycled switch's write and its saved value");
            var recycledWrite = server.Requests.Last(item => item.Method != "GET");
            Check(Writes() == writesBeforePages + 1 && recycledWrite.Method == "PATCH" && recycledWrite.Path.EndsWith("/api/v2/admin/sections/la", StringComparison.Ordinal) && recycledWrite.Body == "{\"enabled\":false}" && recycledWrite.Tag == "\"la-1\"", "a switch toggled after the page switches sends exactly one write, to its own row, with only enabled");
            Check(LibrarySwitch() is { IsOn: false }, "and then shows the saved value");
            await Switch(page, "Synthetic library row", server);
            await Until(() => Writes() == writesBeforePages + 2 && page.Controller!.CanWrite && LibrarySwitch() is { IsOn: true }, "switched back on");
            Check(Writes() == writesBeforePages + 2 && server.Requests.Last(item => item.Method != "GET").Body == "{\"enabled\":true}", "switching it back on is one more write");
            // A switch that belongs to no row yet (its container was missed) is rejected: nothing is sent and it shows the saved value, never one nobody chose.
            var orphan = LibrarySwitch()!; var orphanTag = orphan.Tag; var writesBeforeOrphan = Writes(); orphan.Tag = null; Toggle(orphan);
            await Until(() => orphan.IsOn, "the rejected switch goes back to the saved value"); await Task.Yield();
            Check(orphan.IsOn && Writes() == writesBeforeOrphan, "a rejected switch report sends nothing and leaves the switch on the saved value"); orphan.Tag = orphanTag;
            // Select mode: the recycled row's checkbox selects it, and the bar, the boxes and the delete confirmation agree.
            IEnumerable<string> CheckedBoxes() => Tree(page).OfType<CheckBox>().Where(box => box.IsChecked == true && AutomationProperties.GetAutomationId(box) != "HomeSectionsSelectAll" && AutomationProperties.GetName(box).StartsWith("Select ", StringComparison.Ordinal)).Select(box => AutomationProperties.GetName(box)).ToList();
            CheckBox? RowBox(string title) => Tree(page).OfType<CheckBox>().FirstOrDefault(box => AutomationProperties.GetName(box) == "Select " + title && box.IsLoaded && box.IsEnabled);
            await PageMenu(page, "Select rows"); await Until(() => Find<CheckBox>(page, "HomeSectionsSelectAll") != null && RowBox("Synthetic library row") != null, "row checkbox");
            var libraryBox = RowBox("Synthetic library row")!; Toggle(libraryBox); await Until(() => Texts(page).Contains("1 selected"), "one row selected");
            Check(CheckedBoxes().SequenceEqual(new[] { "Select Synthetic library row" }) && Texts(page).Contains("1 selected"), "selecting the recycled row checks its box and counts one in the bar");
            var boxTag = libraryBox.Tag; libraryBox.Tag = null; Toggle(libraryBox);
            await Until(() => libraryBox.IsChecked == true, "the rejected box goes back to the selection"); await Task.Yield();
            Check(libraryBox.IsChecked == true && Texts(page).Contains("1 selected") && CheckedBoxes().Count() == 1, "a rejected checkbox report leaves the box and the selection together"); libraryBox.Tag = boxTag;
            var deletes = server.Requests.Count(item => item.Method == "DELETE");
            await Click(page, "HomeSectionsSelectDelete"); await DialogTexts(window, "Delete Synthetic library row?"); await Press(window, "Cancel");
            Check(server.Requests.Count(item => item.Method == "DELETE") == deletes && Texts(page).Contains("1 selected"), "the delete confirmation names the one selected row and cancelling sends nothing");
            await Click(page, "HomeSectionsSelectDone"); await Until(() => Find<CheckBox>(page, "HomeSectionsSelectAll") == null && IsFocused(page, "HomeSectionsMore"), "select mode left, focus back on More");
            await Menu(page, "Synthetic library row", "Add to other libraries…"); await DialogTexts(window, "Add Synthetic library row to other libraries");
            ToggleByName(window, "Synthetic second movies"); Check(Tree(PopupRoot(window)).OfType<CheckBox>().Any(box => box.Content?.ToString() == "Synthetic Movies · already here" && !box.IsEnabled), "the page the row is on shows as already here");
            await Press(window, "Add to 1 page"); await Until(() => page.Controller!.CanWrite && server.Requests.Any(item => item.Path == "/api/v2/admin/sections/bulk"));
            var copy = JsonNode.Parse(server.Requests.Last(item => item.Path == "/api/v2/admin/sections/bulk").Body)!;
            Check(copy["library_ids"]!.AsArray().Select(node => node!.GetValue<string>()).SequenceEqual(new[] { "2" }) && !copy["featured"]!.GetValue<bool>() && copy["web_only"] == null, "copying a row is one bulk write of a non-hero copy");
            await Click(page, "HomeSectionsAdd"); await Until(() => Find<Button>(page, "HomeSectionKind_recently_added") != null);
            await Click(page, "HomeSectionKind_recently_added"); await Until(() => Find<ListView>(page, "HomeSectionExtraCopies") != null);
            await SetTitle(page, "Synthetic library bulk"); var copies = Find<ListView>(page, "HomeSectionExtraCopies")!;
            Check(copies.ItemContainerTransitions == null || copies.ItemContainerTransitions.Count == 0, "the pages list in Add row plays no item transitions");
            copies.SelectedItems.Add(copies.Items.OfType<AdminHomeSectionChoice>().First(item => item.Id == "2"));
            await Click(page, "HomeSectionSave"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite);
            var bulk = JsonNode.Parse(server.Requests.Last(item => item.Path == "/api/v2/admin/sections/bulk").Body)!;
            Check(bulk["library_ids"]!.AsArray().Select(node => node!.GetValue<string>()).SequenceEqual(new[] { "1", "2" }) && bulk["title"]!.GetValue<string>() == "Synthetic library bulk", "Add row with other pages is one bulk write including this page");

            // ── The Collections link contract ──
            Check(AdminShellPage.Open(new(AdminRoute.HomeSections, new Dictionary<string, string> { ["page"] = "1", ["add"] = "collection:library:c1", ["return"] = "/admin/collections/c1" })), "an Add as a row link opens the page");
            await Until(() => inner.Content is AdminHomeSectionsPage next && !ReferenceEquals(next, page) && Find<TextBox>(next, "HomeSectionTitle") != null);
            page = (AdminHomeSectionsPage)inner.Content; Check(page.Controller!.State.Snapshot?.Scope.LibraryId == "1", "?page= opens the library page");
            Check(Find<TextBox>(page, "HomeSectionTitle")!.Text == "Synthetic collection", "Add as a row opens Add row on the collection, named after it");
            Check(AutomationProperties.GetName(Find<Button>(page, "HomeSectionBack")!) != "Back to Synthetic collection", "the return link is honoured only where the collection page can open");
            await Click(page, "HomeSectionSave"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite);
            var linked = JsonNode.Parse(server.Requests.Last(item => item.Method == "POST" && item.Path == "/api/v2/admin/sections").Body)!;
            Check(linked["scope"]!.GetValue<string>() == "library" && linked["library_id"]!.GetValue<string>() == "1" && linked["section_type"]!.GetValue<string>() == "collection" && linked["config"]!["library_collection_id"]!.GetValue<string>() == "c1", "the linked collection is added to the linked page as a collection row");
            Check(AdminShellPage.Open(new(AdminRoute.HomeSections, new Dictionary<string, string> { ["page"] = "1", ["edit"] = "la" })), "an Open row link opens the page");
            await Until(() => inner.Content is AdminHomeSectionsPage next && !ReferenceEquals(next, page) && Find<TextBox>(next, "HomeSectionTitle") != null);
            page = (AdminHomeSectionsPage)inner.Content; Check(Find<TextBox>(page, "HomeSectionTitle")!.Text == "Synthetic library row", "Open row opens Edit row on that row");
            await Click(page, "HomeSectionCancel"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null);
            Check(AdminShellPage.Open(new(AdminRoute.HomeSections, new Dictionary<string, string> { ["page"] = "home", ["add"] = "collection:user:x" })), "an invalid link still opens the page");
            await Until(() => inner.Content is AdminHomeSectionsPage next && !ReferenceEquals(next, page) && next.Controller?.CanWrite == true); page = (AdminHomeSectionsPage)inner.Content;
            await Task.Delay(300); Check(Find<FrameworkElement>(page, "HomeSectionEditor") == null, "a personal collection link opens nothing on the admin page");
            Check(AdminShellPage.Open(new(AdminRoute.HomeSections, new Dictionary<string, string> { ["page"] = "home", ["edit"] = "missing-row" })), "a link to a missing row still opens the page");
            await Until(() => inner.Content is AdminHomeSectionsPage next && !ReferenceEquals(next, page) && next.Controller?.CanWrite == true); page = (AdminHomeSectionsPage)inner.Content;
            await Task.Delay(300); Check(Find<FrameworkElement>(page, "HomeSectionEditor") == null, "a link to a missing row opens nothing");
            // A library link waits for the library list; followed against Home it would add the row to the wrong page.
            server.FailLibraries = true; var linkPosts = server.Requests.Count(item => item.Method == "POST" && item.Path == "/api/v2/admin/sections");
            Check(AdminShellPage.Open(new(AdminRoute.HomeSections, new Dictionary<string, string> { ["page"] = "1", ["add"] = "collection:library:c1" })), "a library link opens the page while the library list cannot be read");
            await Until(() => inner.Content is AdminHomeSectionsPage next && !ReferenceEquals(next, page) && Find<Button>(next, "HomeSectionsReload") != null, "libraries failure banner"); page = (AdminHomeSectionsPage)inner.Content;
            await Task.Delay(300); Check(Find<FrameworkElement>(page, "HomeSectionEditor") == null, "a library link opens nothing while the library list could not be read");
            server.FailLibraries = false; await Click(page, "HomeSectionsReload"); await Until(() => Find<TextBox>(page, "HomeSectionTitle") != null, "linked add after reload");
            Check(page.Controller!.State.Snapshot?.Scope.LibraryId == "1" && Find<TextBox>(page, "HomeSectionTitle")!.Text == "Synthetic collection", "after Reload the link opens Add row on the library page it names");
            Check(server.Requests.Count(item => item.Method == "POST" && item.Path == "/api/v2/admin/sections") == linkPosts, "no row was created while the link waited");
            await Click(page, "HomeSectionCancel"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null);

            // ── Back to the collection: a host where the Collections route opens (a stand-in page; Collections has its own fixture) ──
            page.SuspendAdminPage(); outer.Navigate(typeof(Page)); await Until(() => !page.IsLoaded);
            services.AddSingleton(new AdminPageRegistration(AdminRoute.Collections, typeof(Page)));
            withCollections = services.BuildServiceProvider(); global.SetValue(null, withCollections);
            Check(AdminShellPage.Open(new(AdminRoute.HomeSections, new Dictionary<string, string> { ["page"] = "1", ["add"] = "collection:library:c1", ["return"] = "/admin/collections/c1/edit" })), "an Add as a row link with a return path opens the page");
            await Until(() => outer.Content is AdminShellPage, "shell with Collections");
            shell = (AdminShellPage)outer.Content; inner = (Frame)typeof(AdminShellPage).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell)!;
            await Until(() => inner.Content is AdminHomeSectionsPage next && Find<TextBox>(next, "HomeSectionTitle") != null, "linked add with a return path");
            page = (AdminHomeSectionsPage)inner.Content;
            Check(AutomationProperties.GetName(Find<Button>(page, "HomeSectionBack")!) == AdminHomeSectionsText.T("web.home.rows.links.back", new { collection = "Synthetic collection" }), "Back to the collection is offered where the Collections route can open");
            linkPosts = server.Requests.Count(item => item.Method == "POST" && item.Path == "/api/v2/admin/sections");
            await Click(page, "HomeSectionSave"); await Until(() => shell.CurrentRoute == AdminRoute.Collections, "return to the collection after Add row");
            Check(shell.CurrentRequest.Equals(AdminRouteRequest.CollectionEditor("c1")) && inner.Content is not AdminHomeSectionsPage, "a linked Add row goes back to the collection it came from");
            Check(server.Requests.Count(item => item.Method == "POST" && item.Path == "/api/v2/admin/sections") == linkPosts + 1, "the row is created once before going back");
            Check(AdminShellPage.Open(new(AdminRoute.HomeSections)), "Home sections opens again from the collection");
            await Until(() => inner.Content is AdminHomeSectionsPage next && next.Controller?.CanWrite == true, "Home sections after the return"); page = (AdminHomeSectionsPage)inner.Content;
            // A page that was only opened (no write, reload or resize since): the Next Up defaults card is built after the rows are shown, and must be shown itself, not only be in the tree.
            await Until(() => Find<ToggleSwitch>(page, "HomeSectionsNewEpisodesFirst") != null, "the Next Up defaults card on a newly opened page");
            Check(Find<ToggleSwitch>(page, "HomeSectionsNewEpisodesFirst") is { } openedDefault && ShownUpTo(openedDefault, page), "on a newly opened page the Next Up defaults card and every ancestor up to the page are visible");

            // -- The two request rows (#6137): named, described and drawn in the list and in Add row --
            server.Add("mine", "Your requests", "requested_by_you", true, "home", null, "{}"); server.Add("everyone", "Recently requested", "recently_requested", true, "home", null, "{}");
            // Official #6878: a title of the server's own wraps, on or off; a typed name is cut to one line.
            const string longLibrary = "Documentaries, Concert Films and Restored Classics from the Family Archive (Second Floor Shelf)";
            const string libraryPrefix = longLibrary + ", Digital Copy ";
            foreach (var (id, shown, rowLibrary) in new[] { ("inlibrary", true, libraryPrefix + "A"), ("inlibraryoff", false, libraryPrefix + "B") })
            {
                server.Add(id, "Recently Added in " + rowLibrary, "recently_added", shown, "home", null, "{}");
                server.Rows[id]["title_key"] = "home.section.recentlyAddedIn"; server.Rows[id]["title_args"] = new JsonObject { ["library"] = rowLibrary };
            }
            server.Add("typedlong", "A typed name " + longLibrary, "recently_added", true, "home", null, "{}");
            server.Orders["home"].InsertRange(0, ["mine", "everyone", "inlibrary", "inlibraryoff", "typedlong"]);
            await page.Controller!.ReloadAsync(); await Until(() => Texts(page).Contains("Everyone's requests, now in the library · 20 titles"), "request rows listed");
            Check(Texts(page).Contains("Each viewer's requests, now in the library · 20 titles") && Texts(page).Contains("Your requests") && Texts(page).Contains("Recently requested"), "each request row reads as the official one-line description");
            await CaptureAll(window, "home-sections-request-rows");
            foreach (var titleWidth in new[] { 1440, 560, 800 })
            {
                await Resize(window, titleWidth); await Settled(window);
                var typedTitle = Tree(page).OfType<TextBlock>().Single(text => text.Text == "A typed name " + longLibrary && text.ActualWidth > 0);
                foreach (var suffix in new[] { "A", "B" })
                {
                    var expectedTitle = "Recently Added in " + libraryPrefix + suffix;
                    var serverTitle = Tree(page).OfType<TextBlock>().Single(text => text.Text == expectedTitle && text.ActualWidth > 0 && ShownUpTo(text, page));
                    Check(Within(serverTitle, Ancestor<StackPanel>(serverTitle)!), $"at {titleWidth}px the full title ending in {suffix} fits inside the row's title column");
                    if (titleWidth == 800) Check(!serverTitle.IsTextTrimmed && serverTitle.ActualHeight > typedTitle.ActualHeight * 1.5,
                        $"at 800px the server title ending in {suffix} is whole on several lines ({serverTitle.ActualWidth:0}x{serverTitle.ActualHeight:0}, cut {serverTitle.IsTextTrimmed}; typed height {typedTitle.ActualHeight:0})");
                }
                if (titleWidth == 800) Check(typedTitle.IsTextTrimmed && typedTitle.MaxLines == 1, "at 800px a long typed name is cut to one line");
            }
            await Click(page, "HomeSectionsAdd"); await Until(() => Find<Button>(page, "HomeSectionKind_requested_by_you") != null && Find<Button>(page, "HomeSectionKind_recently_requested") != null, "request kinds in Add row");
            Check(AutomationProperties.GetName(Find<Button>(page, "HomeSectionKind_requested_by_you")!) == "Your requests. Each viewer's requests, now in the library.", "Add row names and explains Your requests");
            Check(AutomationProperties.GetName(Find<Button>(page, "HomeSectionKind_recently_requested")!) == "Recently requested. Everyone's requests, now in the library.", "Add row names and explains Recently requested");
            await CaptureAll(window, "home-sections-request-picker");
            await Click(page, "HomeSectionClose"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite, "request picker closed");
            foreach (var id in new[] { "mine", "everyone", "inlibrary", "inlibraryoff", "typedlong" }) { server.Rows.Remove(id); server.Orders["home"].Remove(id); }
            await page.Controller!.ReloadAsync(); await Until(() => !Texts(page).Contains("Your requests"), "request rows gone");

            // ── A name that tries to fake a line or flip the text reads as one plain line; select mode counts what is shown ──
            server.Add("hostile", "Hostile\u2028name\u202E!", "recently_added", true, "home", null, "{}"); server.Orders["home"].Add("hostile");
            await page.Controller!.ReloadAsync(); await Until(() => Tree(page).OfType<Button>().Any(item => AutomationProperties.GetName(item) == "More for Hostile name !" && item.IsLoaded && item.IsEnabled), "hostile row shown");
            await Menu(page, "Hostile name !", "Delete row…"); await DialogTexts(window, "Delete Hostile name !?");
            Check(OpenDialogTexts(window).All(text => text.IndexOf('\u2028') < 0 && text.IndexOf('\u202E') < 0), "a row name with a line separator and a direction override reads as one plain line in the delete title"); await Press(window, "Cancel");
            await PageMenu(page, "Select rows"); await Until(() => Find<CheckBox>(page, "HomeSectionsSelectAll") != null);
            var homeTitles = page.Controller!.State.Snapshot!.Rows.Select(row => AdminHomeSectionsText.OneLine(row.Title)).ToList();
            foreach (var title in homeTitles) { await Until(() => RowBox(title) != null, "checkbox of " + title); Toggle(RowBox(title)!); }
            await Until(() => Texts(page).Contains(homeTitles.Count + " selected"), "every row selected");
            Check(CheckedBoxes().Count() == homeTitles.Count && Texts(page).Contains(homeTitles.Count + " selected"), "the bar counts the boxes that are checked");
            deletes = server.Requests.Count(item => item.Method == "DELETE");
            await Click(page, "HomeSectionsSelectDelete"); await DialogTexts(window, AdminHomeSectionsText.T("web.home.rows.deleteMany.title", AdminHomeSectionsText.Count(homeTitles.Count))); await Press(window, "Cancel");
            Check(server.Requests.Count(item => item.Method == "DELETE") == deletes, "the delete confirmation counts the selected rows and cancelling sends nothing");
            await Click(page, "HomeSectionsSelectDone"); await Until(() => Find<CheckBox>(page, "HomeSectionsSelectAll") == null && IsFocused(page, "HomeSectionsMore"), "select mode left, focus back on More");

            // Change the field while already descending so it cannot rely on a direction change to update the header.
            foreach (var expectedSortField in new[] { "title", "year" })
            {
                var sortId = "sort-" + expectedSortField;
                server.Add(sortId, sortId, "custom_filter", true, "home", null, """{"sort":{"field":"sort_title"}}""");
                server.Orders["home"].Add(sortId);
                Check(AdminShellPage.Open(new(AdminRoute.HomeSections, new Dictionary<string, string> { ["page"] = "home", ["edit"] = sortId })), "open " + sortId);
                await Until(() => inner.Content is AdminHomeSectionsPage next && !ReferenceEquals(next, page) && Find<Expander>(next, "HomeSectionMoreOptions") is { IsLoaded: true }, sortId);
                page = (AdminHomeSectionsPage)inner.Content;
                var sortOptions = Find<Expander>(page, "HomeSectionMoreOptions")!;
                Check(((string)sortOptions.Header).Contains(AdminHomeSectionsText.T("web.home.addRow.params.orderTitleAsc")), "sort_title initially shows ascending title order");
                sortOptions.IsExpanded = true;
                await Until(() => Find<ComboBox>(sortOptions, "HomeSectionRuleDirection") is { IsLoaded: true, SelectedItem: ComboBoxItem { Tag: "asc" } }, "ascending direction");
                var sortDirection = Find<ComboBox>(sortOptions, "HomeSectionRuleDirection")!;
                sortDirection.SelectedItem = sortDirection.Items.OfType<ComboBoxItem>().Single(item => item.Tag is "desc");
                if (expectedSortField == "year")
                {
                    var sortChoice = Find<ComboBox>(sortOptions, "HomeSectionRuleSort")!;
                    sortChoice.SelectedItem = sortChoice.Items.OfType<ComboBoxItem>().Single(item => item.Tag is "year");
                }
                sortOptions.IsExpanded = false;
                await Settled(window);
                Check(!sortOptions.IsExpanded && ShownUpTo(sortOptions, page), sortId + " keeps the original expander visible");
                var collapsedHeader = (string)sortOptions.Header;
                await Click(page, "HomeSectionSave"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite);
                var sentConfig = server.Rows[sortId]["config"]!.AsObject();
                Check(sentConfig["sort"]!["field"]!.GetValue<string>() == expectedSortField && sentConfig["sort"]!["order"]!.GetValue<string>() == "desc" &&
                    collapsedHeader.Contains(" — " + AdminHomeSectionsDescription.RuleSortSummary(sentConfig) + " · "), sortId + " collapsed summary matches the saved sort");
            }

            // Focus asks for common values, not the saved genre, even before a legacy row has been edited.
            var commonDiscovery = server.GateRuleCapabilities = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var commonRequest = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.FacetSearch = (query, _) =>
            {
                commonRequest.TrySetResult(query);
                return Task.FromResult("""{"matches":[],"values":[{"value":"Adventure","count":3}]}""");
            };
            server.Add("legacy-genre", "Legacy genre", "custom_filter", true, "home", null,
                """{"filter_type":"movie","filter_library_id":1,"groups":[{"match":"all","rules":[{"field":"genre","op":"is","value":"Comedy"}]}]}""");
            server.Orders["home"].Add("legacy-genre");
            Check(AdminShellPage.Open(new(AdminRoute.HomeSections, new Dictionary<string, string> { ["page"] = "home", ["edit"] = "legacy-genre" })), "open untouched single-library genre row");
            await Until(() => inner.Content is AdminHomeSectionsPage next && !ReferenceEquals(next, page) && Tree(next).OfType<AutoSuggestBox>().Any(box => box.IsLoaded && box.Text == "Comedy"), "legacy genre picker");
            page = (AdminHomeSectionsPage)inner.Content;
            var untouchedGenre = Tree(page).OfType<AutoSuggestBox>().Single(box => box.Text == "Comedy");
            Check(Tree(untouchedGenre).OfType<TextBox>().First().Focus(FocusState.Programmatic), "focus the saved genre without typing");
            commonDiscovery.SetResult();
            var commonParameters = (await commonRequest.Task.WaitAsync(TimeSpan.FromSeconds(10))).TrimStart('?').Split('&');
            Check(commonParameters.Contains("facet=genre") && commonParameters.Contains("q=") &&
                commonParameters.Where(part => part.StartsWith("library_ids=", StringComparison.Ordinal)).ToArray() is ["library_ids=1"],
                "discovery requests common genres only in the legacy rule's library");
            await Until(() => untouchedGenre.Items.Count == 1 && untouchedGenre.Items[0] is AdminHomeRuleSuggestion { Value: "Adventure" }, "common genre suggestion");
            Check(untouchedGenre.Text == "Comedy", "common suggestions leave the saved genre intact");
            await Click(page, "HomeSectionCancel"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite);

            // Page placement does not scope a rule. Discovery and the first edit must use the same libraries.
            foreach (var (rowId, filters, expectedLibraries) in new (string, string, string[])[]
            {
                ("mixed-genre", "\"library_ids\":[1],\"filter_library_ids\":[3,3],\"filter_library_id\":2", ["library_ids=1", "library_ids=3", "library_ids=2"]),
                ("overlap-genre", "\"library_ids\":[1,2],\"filter_library_ids\":[2,3],\"filter_library_id\":2", ["library_ids=1", "library_ids=3"]),
                ("all-genre", "\"library_ids\":[]", []),
                ("other-genre", "\"library_ids\":[2]", ["library_ids=2"])
            })
            {
                var discovery = server.GateRuleCapabilities = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var onFocus = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                var onEdit = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                server.FacetSearch = (query, _) =>
                {
                    var parts = query.TrimStart('?').Split('&');
                    var ids = parts.Where(part => part.StartsWith("library_ids=", StringComparison.Ordinal)).ToArray();
                    if (parts.Contains("q=")) onFocus.TrySetResult(ids);
                    if (parts.Contains("q=Dr")) onEdit.TrySetResult(ids);
                    return Task.FromResult("""{"matches":[],"values":[]}""");
                };
                server.Add(rowId, rowId, "custom_filter", true, "library", "1",
                    $$"""{"media_scope":"movie",{{filters}},"groups":[{"match":"all","rules":[{"field":"genre","op":"is","value":"Comedy"}]}]}""");
                server.Orders["library:1"].Add(rowId);
                Check(AdminShellPage.Open(new(AdminRoute.HomeSections, new Dictionary<string, string> { ["page"] = "1", ["edit"] = rowId })), "open " + rowId);
                await Until(() => inner.Content is AdminHomeSectionsPage next && !ReferenceEquals(next, page) && Tree(next).OfType<AutoSuggestBox>().Any(box => box.IsLoaded && box.Text == "Comedy"), rowId);
                page = (AdminHomeSectionsPage)inner.Content;
                if (rowId == "overlap-genre")
                {
                    Check(Enumerable.Range(1, 3).All(id => Find<CheckBox>(page, "HomeSectionLibrary_" + id)?.IsChecked == true),
                        "the rule selector shows the union of modern and legacy libraries");
                    Toggle(Find<CheckBox>(page, "HomeSectionLibrary_2")!);
                    await Until(() => Find<CheckBox>(page, "HomeSectionLibrary_2") is { IsLoaded: true, IsChecked: false } &&
                        Tree(page).OfType<AutoSuggestBox>().Any(box => box.IsLoaded && box.Text == "Comedy"), "uncheck the overlapping library");
                    Check(Find<CheckBox>(page, "HomeSectionLibrary_1")?.IsChecked == true && Find<CheckBox>(page, "HomeSectionLibrary_3")?.IsChecked == true &&
                        Find<CheckBox>(page, "HomeSectionLibraryAll")?.IsChecked == false, "only libraries 1 and 3 remain selected");
                }
                var input = Tree(Tree(page).OfType<AutoSuggestBox>().Single(box => box.Text == "Comedy")).OfType<TextBox>().First();
                Check(input.Focus(FocusState.Programmatic), "focus " + rowId);
                discovery.SetResult();
                Check((await onFocus.Task.WaitAsync(TimeSpan.FromSeconds(10))).SequenceEqual(expectedLibraries), rowId + " discovery uses the rule's libraries");
                input.Text = "Dr";
                Check((await onEdit.Task.WaitAsync(TimeSpan.FromSeconds(10))).SequenceEqual(expectedLibraries), rowId + " typing preserves the rule's libraries");
                if (rowId == "overlap-genre")
                {
                    await Click(page, "HomeSectionSave"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite);
                    var savedRuleConfig = server.Rows[rowId]["config"]!.AsObject();
                    Check(savedRuleConfig["library_ids"]?.ToJsonString() == "[1,3]" && !savedRuleConfig.ContainsKey("filter_library_ids") && !savedRuleConfig.ContainsKey("filter_library_id"),
                        "saving the edited rule keeps only the checked libraries in the query definition");
                    continue;
                }
                await Click(page, "HomeSectionCancel"); await Dialog(window, "Discard"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite);
            }

            // A retained genre picker must drop both displayed and in-flight legacy matches on discovery.
            var facetDiscovery = server.GateRuleCapabilities = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var legacyFacet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var scopedFacet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var legacyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var scopedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var legacyReturned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.FacetSearch = async (query, ct) =>
            {
                var parameters = query.TrimStart('?').Split('&');
                if (parameters.Contains("q=D")) return """{"matches":["Documentary"]}""";
                if (!parameters.Contains("facet=genre") || !parameters.Contains("q=Dr")) return "{}";
                var libraries = parameters.Where(part => part.StartsWith("library_ids=", StringComparison.Ordinal)).ToArray();
                if (libraries.Length != 0)
                {
                    if (libraries is ["library_ids=1"]) scopedStarted.TrySetResult();
                    await scopedFacet.Task.WaitAsync(ct);
                    return """{"matches":[],"values":[{"value":"Crime Drama","count":1}]}""";
                }
                legacyStarted.TrySetResult();
                await legacyFacet.Task; // Deliberately return even if the client cancelled the old request.
                legacyReturned.TrySetResult(ct.IsCancellationRequested);
                return """{"matches":["Drama"]}""";
            };
            server.Add("scoped-genre", "Saved genre", "custom_filter", true, "home", null,
                """{"media_scope":"movie","library_ids":[1],"groups":[{"match":"all","rules":[{"field":"genre","op":"is","value":"Comedy"}]}]}""");
            server.Orders["home"].Add("scoped-genre");
            Check(AdminShellPage.Open(new(AdminRoute.HomeSections, new Dictionary<string, string> { ["page"] = "home", ["edit"] = "scoped-genre" })), "open saved genre row");
            await Until(() => inner.Content is AdminHomeSectionsPage next && !ReferenceEquals(next, page) && Tree(next).OfType<AutoSuggestBox>().Any(box => box.IsLoaded && box.Text == "Comedy"), "saved genre picker");
            page = (AdminHomeSectionsPage)inner.Content;
            var genre = Tree(page).OfType<AutoSuggestBox>().Single(box => box.Text == "Comedy");
            var genreInput = Tree(genre).OfType<TextBox>().First();
            bool HasGenre(string value) => genre.Items.Count == 1 && genre.Items[0] is AdminHomeRuleSuggestion suggestion && suggestion.Value == value;
            Check(genreInput.Focus(FocusState.Programmatic), "focus the genre picker before discovery");
            genreInput.Text = "D";
            await Until(() => HasGenre("Documentary"), "legacy genre matches");
            genreInput.Text = "Dr";
            await Until(() => legacyStarted.Task.IsCompleted, "unscoped genre request started");
            facetDiscovery.SetResult();
            await Until(() => scopedStarted.Task.IsCompleted, "discovery repeats the current prefix in library 1");
            Check(genre.IsLoaded && genre.Text == "Dr" && genre.Items.Count == 0 && ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), genreInput), "discovery clears legacy choices without replacing or blurring the input");
            scopedFacet.SetResult();
            await Until(() => HasGenre("Crime Drama"), "ranked scoped genre");
            legacyFacet.SetResult();
            Check(await legacyReturned.Task.WaitAsync(TimeSpan.FromSeconds(10)), "discovery cancelled the unscoped request");
            await Settled(window);
            Check(HasGenre("Crime Drama"), "the late legacy response cannot replace or clear scoped results");
            server.FacetSearch = null;
            await Click(page, "HomeSectionCancel"); await Dialog(window, "Discard"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite);

            // Each link opens a fresh editor, with either a missing keyword flag or a failed capability read.
            foreach (var failed in new[] { false, true })
            {
                server.FailRuleCapabilities = failed;
                var discovery = server.GateRuleCapabilities = failed ? null : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var id = failed ? "keyword-failed" : "keyword-missing";
                server.Add(id, "Saved keyword", "custom_filter", true, "home", null,
                    """{"media_scope":"movie","groups":[{"match":"all","rules":[{"field":"keyword","op":"is","value":"christmas"}]}]}""");
                server.Orders["home"].Add(id);
                Check(AdminShellPage.Open(new(AdminRoute.HomeSections, new Dictionary<string, string> { ["page"] = "home", ["edit"] = id })), "open saved keyword row");
                await Until(() => inner.Content is AdminHomeSectionsPage next && !ReferenceEquals(next, page) && Find<TextBox>(next, "HomeSectionRuleValue_0_0") is { IsLoaded: true }, id);
                page = (AdminHomeSectionsPage)inner.Content;
                var value = Find<TextBox>(page, "HomeSectionRuleValue_0_0")!;
                Check(value.Text == "christmas", id + " shows the saved keyword");
                var edited = false;
                value.TextChanged += (_, _) => edited = true;
                if (discovery != null)
                {
                    Check(value.Focus(FocusState.Programmatic), id + " focuses the keyword before discovery");
                    value.Text = "science ";
                    await Until(() => edited && IsFocused(page, "HomeSectionRuleValue_0_0"), id + " partial keyword edit");
                    value.Select(value.Text.Length, 0);
                    discovery.SetResult();
                }
                await Until(() => failed ? Texts(page).Contains(AdminHomeSectionsText.T("native.homeSections.extendedRuleOptionsAreUnavailableExisting"))
                    : Find<ComboBox>(page, "HomeSectionRuleField_0_0")?.Items.OfType<ComboBoxItem>().Any(item => item.Tag is "decade") == true, id + " discovery settled");
                Check(Find<ComboBox>(page, "HomeSectionRuleField_0_0")?.SelectedItem is ComboBoxItem { Tag: "keyword" } &&
                    Find<ComboBox>(page, "HomeSectionRuleOp_0_0")?.SelectedItem is ComboBoxItem { Tag: "is" }, id + " keeps the saved field and operator");
                edited = false;
                if (discovery != null)
                {
                    Check(ReferenceEquals(value, Find<TextBox>(page, "HomeSectionRuleValue_0_0")) && IsFocused(page, "HomeSectionRuleValue_0_0") &&
                        value.Text == "science " && value.SelectionStart == value.Text.Length && value.SelectionLength == 0, id + " preserves the pending space, focus and caret");
                    value.SelectedText = "fiction";
                }
                else value.Text = "holiday";
                await Until(() => edited, id + " keyword edit");
                await Click(page, "HomeSectionRuleAdd_0");
                await Until(() => Find<ComboBox>(page, "HomeSectionRuleField_0_1") is { IsLoaded: true }, "new rule");
                Check(Find<TextBox>(page, "HomeSectionRuleValue_0_0")?.Text == (failed ? "holiday" : "science fiction"), id + " retains the edit across a rebuild");
                Check(!Find<ComboBox>(page, "HomeSectionRuleField_0_1")!.Items.OfType<ComboBoxItem>().Any(item => item.Tag is "keyword"), id + " hides Keyword on new rules");
                await Click(page, "HomeSectionRuleRemove_0_0");
                await Until(() => Find<ComboBox>(page, "HomeSectionRuleField_0_0")?.SelectedItem is ComboBoxItem { Tag: "genre" } && Find<ComboBox>(page, "HomeSectionRuleField_0_1") == null, id + " removes the keyword");
                await Click(page, "HomeSectionCancel"); await Dialog(window, "Discard"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null && page.Controller!.CanWrite);
            }

            // ── Authority retirement ──
            await Click(page, "HomeSectionsAdd"); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") != null);
            auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "user" }); await Until(() => Find<FrameworkElement>(page, "HomeSectionEditor") == null);
            Check(page.Controller?.State.Snapshot == null, "authority retirement clears rows and closes the editor");
            page.SuspendAdminPage(); outer.Navigate(typeof(Page)); await Until(() => !page.IsLoaded && VisualTreeHelper.GetOpenPopupsForXamlRoot(((FrameworkElement)window.Content).XamlRoot).Count == 0);
        }
        finally
        {
            WeakReferenceMessenger.Default.UnregisterAll(home); WeakReferenceMessenger.Default.UnregisterAll(homeObserver);
            page?.SuspendAdminPage();
            if (outer != null) { outer.Navigate(typeof(Page)); await Until(() => page?.IsLoaded != true); }
            if (window.Content is FrameworkElement root && root.XamlRoot != null) await Until(() => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Count == 0);
            window.Content = oldContent; global.SetValue(null, oldServices);
            if (withCollections != null) await withCollections.DisposeAsync();
        }
        Program.Log("PASS: Home sections native workflow fixture completed against synthetic data only.");
        await RunOnNowAsync(window);
    }

    private static void CheckRecycledCollapsedRow(DataTemplate template)
    {
        static AdminHomeSectionsPage.RowView OffRow(string title)
        {
            var row = new AdminHomeSectionsPage.RowView();
            row.Update(new() { Title = title, SectionType = "favorites", Enabled = false }, false, false, true, false, [], default);
            return row;
        }

        // Drive the same detach/attach sequence as recycling, without depending on which container scrolling reuses.
        var root = (FrameworkElement)template.LoadContent();
        var host = (Border)root.FindName("CollapsedHost");
        var first = OffRow("First off row"); var second = OffRow("Second off row");
        var words = AdminHomeSectionsDescription.CollapsedText();
        foreach (var row in new[] { first, second, first })
        {
            row.AttachRoot(root);
            Check(host.Child is Panel line && line.Children.Count == 2 &&
                line.Children[0] is TextBlock name && name.Text == row.Title &&
                line.Children[1] is TextBlock rest && rest.Text == words &&
                AutomationProperties.GetName(line) == row.Title + words, "the recycled off row displays and announces " + row.Title);
            row.DetachRoot(root);
        }
    }

    private static void Check(bool condition, string message) { Program.Log((condition ? "PASS: " : "FAIL: ") + message); if (!condition) throw new InvalidOperationException(message); }
    private static Window? _window;
    private static Func<string>? _recent;
    private static async Task Until(Func<bool> condition, string? what = null)
    {
        for (var i = 0; i < 400 && !condition(); i++) await Task.Delay(25);
        if (condition()) return;
        // A state that never settles names what the window showed, and is captured, so the failure can be read without a rerun.
        var shown = _window?.Content is DependencyObject root ? string.Join(" | ", Texts(root).Where(text => text.Length > 0).Take(60)) : "";
        try { if (_window != null) await Capture(_window, "home-sections-unsettled.png"); } catch (Exception) { }
        throw new TimeoutException("Home sections fixture state did not settle" + (what == null ? "." : ": " + what) + (shown.Length > 0 ? " Showing: " + shown : "") + (_recent != null ? " Recent requests: " + _recent() : ""));
    }
    private static IEnumerable<DependencyObject> Tree(DependencyObject root)
    { yield return root; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) foreach (var child in Tree(VisualTreeHelper.GetChild(root, i))) yield return child; }
    private static T? Find<T>(DependencyObject root, string id) where T : FrameworkElement => Tree(root).OfType<T>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id);
    private static string TextOf(TextBlock text) => text.Inlines.Count > 0 ? string.Concat(text.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().Select(run => run.Text)) : text.Text;
    private static HashSet<string> Texts(DependencyObject root) => Tree(root).OfType<TextBlock>().Select(TextOf).ToHashSet();
    private static void Invoke(Button? button)
    { Check(button is { IsEnabled: true, IsLoaded: true }, "invoked control is enabled and loaded"); ((IInvokeProvider)new ButtonAutomationPeer(button!).GetPattern(PatternInterface.Invoke)!).Invoke(); }
    // TextChanged is raised after the assignment returns; wait for the page to see it before the next action.
    private static async Task SetTitle(DependencyObject root, string text)
    { Find<TextBox>(root, "HomeSectionTitle")!.Text = text; await Task.Delay(250); }
    private static async Task Click(DependencyObject root, string id)
    {
        await Until(() => Find<Button>(root, id) is { IsEnabled: true, IsLoaded: true }, "button " + id);
        Invoke(Find<Button>(root, id));
    }
    private static void Toggle(ToggleSwitch toggle) { Check(toggle is { IsEnabled: true, IsLoaded: true }, "toggled switch is enabled and loaded"); ((IToggleProvider)new ToggleSwitchAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)!).Toggle(); }
    private static void Toggle(CheckBox box) { Check(box is { IsEnabled: true, IsLoaded: true }, "toggled checkbox is enabled and loaded"); ((IToggleProvider)new CheckBoxAutomationPeer(box).GetPattern(PatternInterface.Toggle)!).Toggle(); }
    private static DependencyObject PopupRoot(Window window) => OpenPopupChildren(window).FirstOrDefault() ?? (DependencyObject)window.Content;
    private static IEnumerable<FrameworkElement> OpenPopupChildren(Window window) =>
        VisualTreeHelper.GetOpenPopupsForXamlRoot(((FrameworkElement)window.Content).XamlRoot).Select(popup => popup.Child).OfType<FrameworkElement>();
    private static HashSet<string> OpenDialogTexts(Window window) => OpenPopupChildren(window).SelectMany(child => Tree(child)).OfType<TextBlock>().Select(TextOf).ToHashSet();
    private static bool OpenDialogHasButton(Window window, string label) => OpenPopupChildren(window).SelectMany(child => Tree(child)).OfType<Button>().Any(button => button.Content?.ToString() == label && button.IsEnabled);
    private static async Task<HashSet<string>> DialogTexts(Window window, string title)
    {
        await Until(() => OpenDialogTexts(window).Contains(title), "dialog " + title);
        return OpenDialogTexts(window);
    }
    private static void ToggleByName(Window window, string name)
    {
        var target = OpenPopupChildren(window).SelectMany(child => Tree(child)).OfType<FrameworkElement>().First(element => AutomationProperties.GetName(element) == name || (element as CheckBox)?.Content?.ToString() == name);
        if (target is ToggleSwitch toggle) Toggle(toggle); else if (target is CheckBox box) Toggle(box); else throw new InvalidOperationException("No toggle named " + name);
    }
    private static async Task Press(Window window, string primary, bool closes = true)
    {
        Button? button = null;
        await Until(() => (button = OpenPopupChildren(window).SelectMany(child => Tree(child)).OfType<Button>().FirstOrDefault(item => item.Content?.ToString() == primary && item.IsEnabled)) != null, "dialog button " + primary);
        Invoke(button);
        if (closes) await Until(() => !OpenPopupChildren(window).SelectMany(child => Tree(child)).OfType<ContentDialog>().Any());
        // The dialog task completes after its closing animation; give the page time to observe it before the next dialog.
        if (closes) await Task.Delay(600);
    }
    private static async Task Dialog(Window window, string primary) => await Press(window, primary);
    private static async Task Switch(AdminHomeSectionsPage page, string row, Server server)
    {
        ToggleSwitch? label = null;
        await Until(() => (label = Tree(page).OfType<ToggleSwitch>().FirstOrDefault(item => AutomationProperties.GetName(item).StartsWith(row + " is ", StringComparison.Ordinal) && item.IsLoaded && item.IsEnabled)) != null, "switch " + row);
        Toggle(label!); await Task.Yield();
    }
    private static async Task Menu(AdminHomeSectionsPage page, string row, string command)
    {
        Button? button = null;
        await Until(() => (button = Tree(page).OfType<Button>().FirstOrDefault(item => AutomationProperties.GetName(item) == "More for " + row && item.IsEnabled && item.IsLoaded)) != null, "row menu " + row);
        Invoke(button);
        await PickMenuItem(page, command);
    }
    private static async Task PageMenu(AdminHomeSectionsPage page, string command) { await Click(page, "HomeSectionsMore"); await PickMenuItem(page, command); }
    private static async Task PickMenuItem(AdminHomeSectionsPage page, string command)
    {
        MenuFlyoutItem? item = null;
        try { await Until(() => (item = VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot).SelectMany(popup => Tree(popup.Child)).OfType<MenuFlyoutItem>().FirstOrDefault(entry => entry.Text == command && entry.IsEnabled)) != null, "menu item " + command); }
        catch (TimeoutException ex)
        {
            var open = VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot).SelectMany(popup => Tree(popup.Child)).OfType<MenuFlyoutItem>().Select(entry => entry.Text + (entry.IsEnabled ? "" : " (disabled)"));
            throw new TimeoutException(ex.Message + " Menu items open: [" + string.Join(" | ", open) + "]", ex);
        }
        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(item!).GetPattern(PatternInterface.Invoke)!).Invoke();
    }
    /// <summary>Chooses a library page by pressing its pill, as UI Automation's toggle does.</summary>
    private static async Task ChoosePage(AdminHomeSectionsPage page, string id) => await Pill(page, "HomeSectionsPage_" + id);
    private static async Task Pill(DependencyObject root, string id)
    {
        ToggleButton? pill = null;
        await Until(() => (pill = Tree(root).OfType<ToggleButton>().FirstOrDefault(button => AutomationProperties.GetAutomationId(button) == id && button.IsLoaded && button.IsEnabled)) != null, "pill " + id);
        ((IToggleProvider)new ToggleButtonAutomationPeer(pill!).GetPattern(PatternInterface.Toggle)!).Toggle();
    }
    /// <summary>One capture of the current state at each width the page is checked at (1440, 1024, 800 and 560), then back to 1280.</summary>
    private static async Task CaptureAll(Window window, string name)
    {
        foreach (var width in new[] { 1440, 1024, 800, 560 }) { await Resize(window, width); await Settled(window); await Capture(window, name + "-" + width + ".png"); }
        await Resize(window, 1280); await Settled(window);
    }
    /// <summary>
    /// The "On Home" tag of an Add row card (official #6140, #6158): captured and measured with the words as shipped, with a long title and with a
    /// long tag. Every case is captured before any of them can fail the run.
    /// </summary>
    private static async Task OnPageTagAsync(Window window, AdminHomeSectionsPage page)
    {
        const string longTitle = "Recently added movies and episodes from every library on this server";
        const string longTag = "On Synthetic documentaries, concerts, stand-up specials and other long-named shelves";
        var faults = new List<string>();
        foreach (var width in new[] { 1440, 560 })
        {
            await Resize(window, width); await Settled(window);
            foreach (var (name, titleText, tagText) in new (string, string?, string?)[] { ("short", null, null), ("long-title", longTitle, null), ("long-tag", null, longTag), ("both-long", longTitle, longTag) })
            {
                var host = (Grid)Find<Button>(page, "HomeSectionKind_recently_added")!.Parent;
                var tag = Tree(host).OfType<Border>().First(border => Tree(border).OfType<TextBlock>().Any(text => text.Text.StartsWith("On ", StringComparison.Ordinal)));
                var tagWords = Tree(tag).OfType<TextBlock>().First(text => text.Text.StartsWith("On ", StringComparison.Ordinal));
                var title = Tree(host).OfType<TextBlock>().First(text => text.FontSize == 14.5);
                var shipped = (title.Text, tagWords.Text);
                if (titleText != null) title.Text = titleText;
                if (tagText != null) tagWords.Text = tagText;
                await Settled(window);
                Windows.Foundation.Rect Bounds(FrameworkElement element) => element.TransformToVisual(host).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
                var words = Bounds(title); var mark = Bounds(tag);
                var at = $"{name} at {width}px: title {words}, tag {mark}, card {host.ActualWidth}x{host.ActualHeight}";
                Program.Log("ON PAGE TAG " + at);
                await MediaParityNativeFixture.CaptureAsync(host, $"home-sections-on-page-{name}-{width}.png");
                if (title.IsTextTrimmed) faults.Add("the title is cut, " + at);
                if (words.Right > mark.Left + .5 && words.Bottom > mark.Top + .5) faults.Add("the tag is over the title, " + at);
                if (mark.Left < 0 || mark.Right > host.ActualWidth - 8 || mark.Height < 21.5) faults.Add("the tag does not sit inside the card at its height, " + at);
                if (name == "short" && Math.Abs(words.Top + words.Height / 2 - (mark.Top + mark.Height / 2)) > 2) faults.Add("a short title and its tag are not on one line, " + at);
                (title.Text, tagWords.Text) = shipped;
            }
        }
        await Resize(window, 1280); await Settled(window);
        Check(faults.Count == 0, "Add row's On Home tag: " + string.Join(" | ", faults));
    }

    private static async Task Resize(Window window, int width, int height = 900)
    {
        await Until(() => window.Content is FrameworkElement { XamlRoot: not null });
        var scale = ((FrameworkElement)window.Content).XamlRoot.RasterizationScale;
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
        // The content is about as tall as the client area: a short window is under 700, a normal one above.
        await Until(() => Math.Abs(((FrameworkElement)window.Content).ActualWidth - width) < 2 && (((FrameworkElement)window.Content).ActualHeight < 700) == (height < 700));
    }

    /// <summary>Waits until the layout stops changing: the same sizes in the visual tree on four checks in a row.</summary>
    private static async Task Settled(Window window)
    {
        var root = (FrameworkElement)window.Content; var last = 0; var calm = 0;
        for (var i = 0; i < 200 && calm < 4; i++)
        {
            root.UpdateLayout();
            var shape = Tree(root).OfType<FrameworkElement>().Take(3000).Aggregate(17, (hash, element) => HashCode.Combine(hash, element.ActualWidth, element.ActualHeight));
            calm = shape == last ? calm + 1 : 0; last = shape; await Task.Delay(20);
        }
    }
    private static bool IsFocused(Page page, string id) => FocusManager.GetFocusedElement(page.XamlRoot) is FrameworkElement focused && AutomationProperties.GetAutomationId(focused) == id;
    private static T? Ancestor<T>(DependencyObject element) where T : DependencyObject { for (var parent = VisualTreeHelper.GetParent(element); parent != null; parent = VisualTreeHelper.GetParent(parent)) if (parent is T found) return found; return null; }
    /// <summary>True when <paramref name="element"/> and every ancestor up to <paramref name="root"/> is visible; a tree walk alone also returns what a collapsed ancestor hides.</summary>
    private static bool ShownUpTo(DependencyObject element, DependencyObject root)
    {
        for (var current = element; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is UIElement { Visibility: not Visibility.Visible }) return false;
            if (ReferenceEquals(current, root)) return true;
        }
        return false;
    }
    private static bool IsInside(DependencyObject element, DependencyObject ancestor) { for (var parent = VisualTreeHelper.GetParent(element); parent != null; parent = VisualTreeHelper.GetParent(parent)) if (ReferenceEquals(parent, ancestor)) return true; return false; }
    /// <summary>True when <paramref name="inner"/> lies wholly inside the box of <paramref name="outer"/>.</summary>
    private static bool Within(FrameworkElement inner, FrameworkElement outer)
    {
        var box = inner.TransformToVisual(outer).TransformBounds(new Windows.Foundation.Rect(0, 0, inner.ActualWidth, inner.ActualHeight));
        return box.Top >= -.5 && box.Left >= -.5 && box.Bottom <= outer.ActualHeight + .5 && box.Right <= outer.ActualWidth + .5;
    }
    private static async Task Capture(Window window, string name)
    {
        var root = (FrameworkElement)window.Content; root.UpdateLayout(); await Task.Delay(100);
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap(); await bitmap.RenderAsync(root); Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, "capture rendered " + name);
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting); using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, (await bitmap.GetPixelsAsync()).ToArray()); await encoder.FlushAsync();
    }
}
