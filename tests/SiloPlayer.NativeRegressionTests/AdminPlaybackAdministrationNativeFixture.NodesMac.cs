using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;

/// <summary>
/// Official 7fc2ead30: a Mac added from the Add Transcode Node dialog (#6077, #6203, #6166) and path mappings on a transcode node (#6078) on the Nodes page, against an older server first and then a current one.
/// Its own server, client and shell. Every address, command and pairing text here is synthetic.
/// </summary>
internal static partial class AdminPlaybackAdministrationNativeFixture
{
    private const string MacCommand = "curl -fsSL https://fixture.invalid/mac | sh -s -- synthetic-command-", MacPairingText = "silo-pair:synthetic-pairing-text-";
    private sealed class MacServer : HttpMessageHandler
    {
        internal readonly List<(string Method, string Path, string Body)> Requests = [];
        internal readonly Dictionary<string, JsonObject> Rows = new(StringComparer.Ordinal);
        internal bool Current, FailConnections, AddOnConfirm = true; internal string State = "pending"; internal string? Failure; internal int Pairings; internal TaskCompletionSource? HoldCreate;
        internal bool RefusePairing, DropNodeCreate; internal TaskCompletionSource? HoldList, HoldEffective, HoldUpdate;
        internal int Count(string method, string suffix) => Requests.Count(request => request.Method == method && request.Path.EndsWith(suffix, StringComparison.Ordinal));
        internal string BodyOf(string method, string suffix) => Requests.Last(request => request.Method == method && request.Path.EndsWith(suffix, StringComparison.Ordinal)).Body;
        internal MacServer()
        {
            var sampled = DateTimeOffset.UtcNow.ToString("O");
            foreach (var row in new[]
            {
                NodesServer.Row("n-proxy", "Edge proxy", "proxy", ",\"deployment_managed\":false,\"env_managed\":[]"),
                NodesServer.Row("n-mac", "Studio Mac", "transcode", ",\"key_issued\":true,\"deployment_managed\":false,\"env_managed\":[],\"source_access\":\"local\",\"path_mappings\":[{\"server_path\":\"/mnt/media/movies\",\"node_path\":\"/Volumes/media/movies\"},{\"server_path\":\"/mnt/media/tv\",\"node_path\":\"/Volumes/media/tv\"},{\"server_path\":\"/mnt/music\",\"node_path\":\"/Volumes/music\"}],\"capabilities\":{\"resolved\":\"videotoolbox\"},\"last_stats\":{\"sampled_at\":\"" + sampled + "\",\"path_mappings\":{\"count\":3,\"missing\":[1],\"denied\":[2],\"fingerprint\":\"synthetic\"}}"),
                NodesServer.Row("n-gpu", "Rack GPU", "transcode", ",\"key_issued\":true,\"deployment_managed\":false,\"env_managed\":[],\"source_access\":\"local\""),
            }) Rows[row["id"]!.GetValue<string>()] = row;
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath; var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method.Method, path, body));
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries); var id = segments.Length >= 5 && segments[3] == "nodes" ? segments[4] : null;
            if (path.EndsWith("/effective"))
            {
                if (HoldEffective is { } effective) await effective.Task.WaitAsync(ct);
                return Text("{\"playback.hw_accel\":\"auto\"}");
            }
            if (path.EndsWith("/sensitive-status")) return Text("{\"configured\":[],\"managed_by_env\":[]}");
            if (path.EndsWith("/restart-keys")) return Text("{\"keys\":[],\"prefixes\":[]}");
            if (path.EndsWith("/nodes/capabilities")) return Text("{\"allowed\":true,\"state\":\"available\",\"revision\":\"1\",\"drain\":true,\"node_keys\":true,\"source_access\":true,\"summary\":true,\"env_declarations\":true,\"deployment_nodes\":true" + (Current ? ",\"mac_pairing\":true,\"path_mappings\":true" : "") + "}");
            if (path == "/api/v2/system/connections")
            {
                if (FailConnections) return Text("{\"type\":\"internal\",\"status\":500}", HttpStatusCode.InternalServerError);
                return Text("{\"server_id\":\"s\",\"revision\":\"1\",\"state\":\"available\",\"allowed\":true,\"current\":{\"kind\":\"default\"},\"endpoints\":[{\"kind\":\"provider\",\"provider\":\"tailscale\",\"display_name\":\"Tailscale\",\"state\":\"connected\",\"url\":\"https://silo.tail1234.ts.net\"}],\"local_route\":{\"url\":\"http://192.168.1.20:8090\",\"spki_sha256\":\"synthetic-pin=\"}}");
            }
            if (path == "/api/v2/libraries") return Text("{\"items\":[{\"id\":\"1\",\"name\":\"Movies\",\"paths\":[\"/mnt/media/movies\",\"/mnt/media/tv\"]},{\"id\":\"2\",\"name\":\"Music\",\"paths\":[\"/mnt/music\"]}]}");
            if (path == "/api/v2/admin/node-pairings" && request.Method == HttpMethod.Post)
            {
                if (RefusePairing) return Text("{\"type\":\"https://siloserver.org/docs/api/v2/problems/capability_not_configured\",\"title\":\"Capability not configured\",\"status\":409,\"detail\":\"This server build has no macOS node to install.\"}", HttpStatusCode.Conflict);
                if (HoldCreate is { } hold) await hold.Task.WaitAsync(ct);
                Pairings++; State = "pending"; Failure = null; var name = JsonNode.Parse(body)!["name"]!.GetValue<string>();
                return Text("{\"id\":\"pair-" + Pairings + "\",\"state\":\"pending\",\"name\":\"" + JsonEncodedText.Encode(name) + "\",\"core_url\":\"http://192.168.1.20:8090\",\"address_mode\":\"automatic\",\"binary_sha256\":\"00\",\"expires_at\":\"2026-12-10T12:00:00Z\",\"command\":\"" + MacCommand + Pairings + "\",\"pairing_text\":\"" + MacPairingText + Pairings + "\"}", HttpStatusCode.Created);
            }
            if (path.StartsWith("/api/v2/admin/node-pairings/", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Delete) { State = "revoked"; return new(HttpStatusCode.NoContent); }
                if (State == "confirmed" && AddOnConfirm && !Rows.ContainsKey("n-new-mac")) Rows["n-new-mac"] = NodesServer.Row("n-new-mac", "Mac", "transcode", ",\"key_issued\":true,\"deployment_managed\":false,\"env_managed\":[],\"source_access\":\"local\"");
                return Text("{\"id\":\"" + segments[^1] + "\",\"state\":\"" + State + "\",\"name\":\"Mac\",\"core_url\":\"http://192.168.1.20:8090\",\"address_mode\":\"automatic\",\"binary_sha256\":\"00\",\"expires_at\":\"2026-12-10T12:00:00Z\"" + (Failure == null ? "" : ",\"failure\":\"" + Failure + "\"") + "}");
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/nodes"))
            {
                if (HoldList is { } list) await list.Task.WaitAsync(ct);
                return Text("{\"items\":[" + string.Join(",", Rows.Values.Select(Served)) + "]}");
            }
            if (DropNodeCreate && request.Method == HttpMethod.Post && path.EndsWith("/nodes")) throw new HttpRequestException("synthetic lost acknowledgement");
            if (id == null || !Rows.TryGetValue(id, out var row)) return Text("{\"items\":[]}");
            if (request.Method == HttpMethod.Put)
            {
                if (HoldUpdate is { } update) await update.Task.WaitAsync(ct);
                foreach (var property in JsonNode.Parse(body)!.AsObject().ToArray()) row[property.Key] = property.Value?.DeepClone();
                var tag = "\"" + id + "-v" + Requests.Count + "\""; row["config_etag"] = tag; return Text(Served(row), HttpStatusCode.OK, tag);
            }
            if (path.EndsWith("/check")) return Text("{\"healthy\":true,\"active_jobs\":1,\"egress_kbps\":0,\"health_persisted\":true}");
            return Text("{\"items\":[]}");
        }
        // An older server knows nothing of path mappings: its rows carry neither the list nor the node's folder check.
        private string Served(JsonObject row)
        {
            if (Current) return row.ToJsonString();
            var older = row.DeepClone().AsObject(); older.Remove("path_mappings"); (older["last_stats"] as JsonObject)?.Remove("path_mappings"); return older.ToJsonString();
        }
        private static HttpResponseMessage Text(string json, HttpStatusCode status = HttpStatusCode.OK, string? etag = null)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            if (status is HttpStatusCode.OK or HttpStatusCode.Created) response.Headers.ETag = new(etag ?? "\"fixture-settings\""); return response;
        }
    }

    private static async Task NodesMacAsync(Window window)
    {
        const string signedIn = "http://localhost:8090";
        using var server = new MacServer(); using var http = new HttpClient(server); var client = new SiloApiClient(http); client.SetBaseUrl(signedIn);
        using var auth = new AuthService(client, new AuthApi(client)); auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth); var navigation = new NavigationService();
        var collection = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(authority).AddSingleton(new AdminMonitorApi(client)).AddSingleton(navigation).AddSingleton(new ToastService()).AddSingleton(new LoggingDisclosurePreferences(Program.ResultDirectory)).AddSingleton(new SettingsService(Path.Combine(Program.ResultDirectory, "nodes-mac-settings")));
        typeof(SiloPlayer.App).Assembly.GetType("SiloPlayer.Services.AdminConfigureServices")!.GetMethod("Add", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(null, [collection]);
        await using var services = collection.BuildServiceProvider(); var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousServices = field.GetValue(null); var previousContent = window.Content; var outer = new Frame();
        try
        {
            field.SetValue(null, services); window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 1000)); window.Content = outer; navigation.Frame = outer;
            AdminShellPage.TryOpenHref("/admin/nodes"); await Until(() => outer.Content is AdminShellPage, "[nodes mac] Nodes enters the production shell");
            var shell = (AdminShellPage)outer.Content; var inner = (Frame)typeof(AdminShellPage).GetField("_frame", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(shell)!;
            await Until(() => inner.Content?.GetType().Name == "AdminNodesPage" && All(inner).OfType<TextBlock>().Any(t => t.Text == "Studio Mac") && NodeIdle(inner.Content), "[nodes mac] the nodes render");
            var nodes = (FrameworkElement)inner.Content; var texts = () => All(nodes).OfType<TextBlock>().Select(t => t.Text).ToArray();
            bool Has(string id) => All(nodes).OfType<FrameworkElement>().Any(c => AutomationProperties.GetAutomationId(c) == id);
            var controller = () => (AdminPlaybackNodesController)Field(nodes, "_controller")!;
            Diagnose = () => "requests=" + string.Join(" | ", server.Requests.TakeLast(8).Select(r => r.Method + " " + r.Path)) + " texts=" + string.Join(" | ", texts().Where(t => t.Length > 0).Take(30));
            Task CaptureWidths(FrameworkElement target, string name, params int[] widths) => CaptureShowing(target, name, null, 0, widths);
            // A dialog scrolls: bring the part under test into its view at each width before the capture.
            async Task CaptureShowing(FrameworkElement target, string name, FrameworkElement? show, double ratio, params int[] widths)
            {
                foreach (var width in widths)
                {
                    window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, 1000)); await Task.Delay(450);
                    if (show != null) { show.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = ratio }); await Task.Delay(300); }
                    await Capture(target, name + "-" + width + ".png");
                }
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 1000)); await Task.Delay(300);
            }

            // The scroll indicator never covers a control: in a short window, where the form scrolls, every field and kind card ends at or left of it,
            // and they still line up with the dialog's title and command row.
            async Task ClearOfIndicator(ContentDialog shown, string label)
            {
                foreach (var width in new[] { 1440, 560 })
                {
                    window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, 520)); await Task.Delay(500);
                    var scroller = (ScrollViewer)shown.Content;
                    var bar = All(scroller).OfType<ScrollBar>().Single(candidate => candidate.Name == "VerticalScrollBar" && ScrollerOf(candidate) == scroller);
                    var controls = All(scroller).OfType<FrameworkElement>().Where(e => e is TextBox or ComboBox || e is Grid && AutomationProperties.GetAutomationId(e) == "NodeKindPicker")
                        .Where(e => Shown(e) && e.ActualWidth > 0).ToList();
                    double Left(FrameworkElement e) => e.TransformToVisual(shown).TransformPoint(new Windows.Foundation.Point()).X;
                    var indicator = Left(bar); var right = controls.Max(e => Left(e) + e.ActualWidth); var left = controls.Min(Left);
                    var title = All(shown).OfType<ContentControl>().Single(e => e.Name == "Title"); var close = All(shown).OfType<Button>().Single(e => e.Name == "CloseButton");
                    var closeRight = Left(close) + close.ActualWidth;
                    Check(scroller.ScrollableHeight > 0 && bar.ActualWidth > 0 && controls.Count > 0 && right <= indicator + 0.5 && Math.Abs(left - Left(title)) < 1 && Math.Abs(right - closeRight) < 1,
                        $"[nodes mac] {label} at {width}: the scroll indicator covers no control (scrollable {scroller.ScrollableHeight:0}, controls {left:0.#}..{right:0.#}, indicator {indicator:0.#}, title {Left(title):0.#}, Cancel ends {closeRight:0.#})");
                }
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 1000)); await Task.Delay(400);
                ((ScrollViewer)shown.Content).ChangeView(null, 0, null, true); await Task.Delay(100);
            }
            static ScrollViewer? ScrollerOf(DependencyObject node)
            {
                for (var parent = VisualTreeHelper.GetParent(node); parent != null; parent = VisualTreeHelper.GetParent(parent)) if (parent is ScrollViewer scroller) return scroller;
                return null;
            }

            bool Offers(DependencyObject root) => All(root).OfType<FrameworkElement>().Any(e => AutomationProperties.GetAutomationId(e) == "NodeKindPicker");
            // Official #6203: a Mac is added from the Add Transcode Node dialog, which opens on the container choice every time.
            async Task<ContentDialog> OpenMac(string label)
            {
                await OpenDialog(nodes, () => Find<Button>(nodes, "NodesAdd_transcode"), label);
                var opened = (ContentDialog)Field(nodes, "_dialog")!;
                Check(Find<RadioButton>(opened, "NodeKind_container").IsChecked == true && Find<RadioButton>(opened, "NodeKind_mac").IsChecked != true && !All(opened).OfType<TextBox>().Any(b => AutomationProperties.GetAutomationId(b) == "AddMacName"), label + ": opens on Silo container");
                Find<RadioButton>(opened, "NodeKind_mac").IsChecked = true; await Task.Delay(250);
                return opened;
            }

            // ---- an older server: no kind choice, no folder lines, no path mappings, and the member is never sent ----
            Check(!Has("NodesAddMac") && Has("NodesAdd_transcode"), "[nodes mac] the page has no separate Add a Mac button");
            Check(!Has("NodeMissingFolders_n-mac") && !Has("NodeDeniedFolders_n-mac") && !texts().Any(t => t.StartsWith("Library folder")), "[nodes mac] an older server shows no folder lines");
            await CaptureWidths(outer, "nodes-mac-old-server", 1440, 560);
            await OpenDialog(nodes, () => Find<Button>(nodes, "NodesAdd_transcode"), "[nodes mac] older-server add dialog opened"); var older = (ContentDialog)Field(nodes, "_dialog")!;
            Check(!Offers(older) && (older.Title as string) == "Add Transcode Node" && older.PrimaryButtonText == "Save", "[nodes mac] an older server's Add Transcode Node dialog offers no kind choice");
            await CaptureWidths(older, "nodes-mac-old-server-add", 1440, 560);
            await ClearOfIndicator(older, "older-server add");
            Invoke(DialogButton(older, "Cancel")); await Until(() => !older.IsLoaded, "[nodes mac] older-server add dialog closed");
            await OpenDialog(nodes, () => Find<Button>(nodes, "NodeEdit_n-mac"), "[nodes mac] older-server editor opened"); var dialog = (ContentDialog)Field(nodes, "_dialog")!;
            Check(!All(dialog).OfType<FrameworkElement>().Any(e => AutomationProperties.GetAutomationId(e) == "NodePathMappings"), "[nodes mac] an older server's editor has no path mappings section");
            var puts = server.Count("PUT", "/n-mac"); Invoke(DialogButton(dialog, "Save")); await Until(() => !dialog.IsLoaded && server.Count("PUT", "/n-mac") == puts + 1, "[nodes mac] older-server edit saved");
            Check(!server.BodyOf("PUT", "/n-mac").Contains("path_mappings"), "[nodes mac] an older server is never sent path_mappings");
            Check(server.Count("GET", "/api/v2/libraries") == 0, "[nodes mac] an older server's editor reads no libraries");
            await Until(() => NodeIdle(nodes), "[nodes mac] settled after the older-server save");

            // ---- a current server ----
            server.Current = true; await controller().ReloadAsync(); await Until(() => NodeIdle(nodes) && Has("NodeMissingFolders_n-mac"), "[nodes mac] a current server's nodes render");
            Check(!Has("NodesAddMac"), "[nodes mac] a current server's page has no separate Add a Mac button either");
            await OpenDialog(nodes, () => Find<Button>(nodes, "NodesAdd_proxy"), "[nodes mac] proxy add dialog opened"); var proxyAdd = (ContentDialog)Field(nodes, "_dialog")!;
            Check(!Offers(proxyAdd), "[nodes mac] a proxy node offers no kind choice");
            await ClearOfIndicator(proxyAdd, "proxy add");
            Invoke(DialogButton(proxyAdd, "Cancel")); await Until(() => !proxyAdd.IsLoaded, "[nodes mac] proxy add dialog closed");
            var missingLine = Find<FrameworkElement>(nodes, "NodeMissingFolders_n-mac"); var deniedLine = Find<FrameworkElement>(nodes, "NodeDeniedFolders_n-mac");
            Check(texts().Contains("Library folder missing on this node:") && texts().Contains("Library folder this node may not read:"), "[nodes mac] the card names one missing and one denied folder in the official words");
            Check(All(missingLine).OfType<TextBlock>().Any(t => t.Text.Contains("tv")) && All(deniedLine).OfType<TextBlock>().Any(t => t.Text.Contains("music")), "[nodes mac] each line lists the node folder it is about");
            Check(ToolTipService.GetToolTip(missingLine) as string == AdminPlaybackAdministrationText.T("web.admin.nodes.missingFolders.meaning") && ToolTipService.GetToolTip(deniedLine) as string == AdminPlaybackAdministrationText.T("web.admin.nodes.deniedFolders.meaning"), "[nodes mac] each line carries its meaning as a tooltip");
            Check(All(missingLine).OfType<TextBlock>().Where(t => t.FontFamily.Source == "Consolas").All(t => t.FlowDirection == FlowDirection.LeftToRight), "[nodes mac] folders read left to right in the mono face");
            Check(!Has("NodeMissingFolders_n-gpu") && !Has("NodeDeniedFolders_n-gpu"), "[nodes mac] a node with nothing missing shows no line");
            await CaptureWidths(outer, "nodes-mac-list", 1440, 560);
            await Capture((FrameworkElement)nodes.GetType().GetProperty("ScrollContent")!.GetValue(nodes)!, "nodes-mac-list-full-1440.png");

            // ---- the editor: Library folders on this node ----
            await OpenDialog(nodes, () => Find<Button>(nodes, "NodeEdit_n-mac"), "[nodes mac] editor opened"); dialog = (ContentDialog)Field(nodes, "_dialog")!;
            var section = Find<StackPanel>(dialog, "NodePathMappings");
            Check(!Offers(dialog), "[nodes mac] editing a transcode node offers no kind choice");
            await CaptureWidths(dialog, "nodes-mac-editor-no-choice", 1440, 560);
            await ClearOfIndicator(dialog, "Edit Node");
            Check(Shown(section) && All(section).OfType<TextBlock>().Any(t => t.Text == "Library folders on this node"), "[nodes mac] a local-source node shows its path mappings");
            Check(All(section).OfType<AutoSuggestBox>().Count() == 3 && Find<AutoSuggestBox>(section, "NodePathMappingServer_2").Text == "/mnt/media/tv" && Find<TextBox>(section, "NodePathMappingNode_3").Text == "/Volumes/music", "[nodes mac] each stored row is shown");
            Check(Shown(Find<TextBlock>(section, "NodePathMappingMissing_2")) && !Shown(Find<TextBlock>(section, "NodePathMappingMissing_1")) && Shown(Find<TextBlock>(section, "NodePathMappingDenied_3")) && !Shown(Find<TextBlock>(section, "NodePathMappingDenied_2")), "[nodes mac] the missing and denied notes sit on their own rows");
            Check(!Shown(Find<TextBlock>(section, "NodePathMappingsIncomplete")) && DialogButton(dialog, "Save").IsEnabled, "[nodes mac] complete rows leave Save available");
            await Until(() => server.Count("GET", "/api/v2/libraries") == 1, "[nodes mac] the server's library folders are read for the suggestions");
            Invoke(Find<Button>(section, "NodePathMappingAdd")); await Task.Delay(200);
            Find<AutoSuggestBox>(section, "NodePathMappingServer_4").Text = "/mnt/books"; await Task.Delay(250);
            Check(Shown(Find<TextBlock>(section, "NodePathMappingsIncomplete")) && !DialogButton(dialog, "Save").IsEnabled, "[nodes mac] a half-filled row shows the incomplete message and blocks Save");
            Check(Find<TextBlock>(section, "NodePathMappingsIncomplete").Text == "Fill in both folders as full paths that start with /.", "[nodes mac] the incomplete message is the official one");
            Brush? ServerBorder(int position) => All(Find<AutoSuggestBox>(section, "NodePathMappingServer_" + position)).OfType<TextBox>().First().BorderBrush;
            Check(ServerBorder(4) is SolidColorBrush { Color: var red } && red.R > 180 && red.G < 120 && !(ServerBorder(1) is SolidColorBrush { Color: var plain } && plain == red), "[nodes mac] the incomplete row's server folder is outlined red and a complete one is not");
            await CaptureShowing(dialog, "nodes-mac-editor-mappings", section, 0.1, 1440, 560);
            Find<ComboBox>(dialog, "Node_source_access").SelectedIndex = 1; await Task.Delay(250);
            Check(!Shown(section) && DialogButton(dialog, "Save").IsEnabled, "[nodes mac] through the API servers the section hides and a hidden half row does not block Save");
            Find<ComboBox>(dialog, "Node_source_access").SelectedIndex = 0; await Task.Delay(250);
            Check(Shown(section) && Find<AutoSuggestBox>(section, "NodePathMappingServer_4").Text == "/mnt/books" && !DialogButton(dialog, "Save").IsEnabled, "[nodes mac] back on the library mount the rows are as they were");
            Check(AutomationProperties.GetName(Find<Button>(section, "NodePathMappingRemove_4")) == "Remove folder 4", "[nodes mac] remove names its row");
            Invoke(Find<Button>(section, "NodePathMappingRemove_4")); await Task.Delay(250);
            Check(All(section).OfType<AutoSuggestBox>().Count() == 3 && DialogButton(dialog, "Save").IsEnabled, "[nodes mac] removing the half row frees Save");
            Find<TextBox>(section, "NodePathMappingNode_1").Text = " /Volumes/media/movies/ "; await Task.Delay(150);
            puts = server.Count("PUT", "/n-mac"); Invoke(DialogButton(dialog, "Save")); await Until(() => !dialog.IsLoaded && server.Count("PUT", "/n-mac") == puts + 1, "[nodes mac] edit with mappings saved");
            using (var update = JsonDocument.Parse(server.BodyOf("PUT", "/n-mac")))
            {
                var rows = update.RootElement.GetProperty("path_mappings").EnumerateArray().Select(row => (row.GetProperty("server_path").GetString(), row.GetProperty("node_path").GetString())).ToArray();
                Check(rows.Length == 3 && rows[0] == ("/mnt/media/movies", "/Volumes/media/movies/") && rows[2] == ("/mnt/music", "/Volumes/music"), "[nodes mac] the update sends every row, trimmed, under the official names");
            }
            await Until(() => NodeIdle(nodes), "[nodes mac] settled after the mappings save");
            // A node with no mappings and a create without rows leave the member out; removing every row sends [].
            await OpenDialog(nodes, () => Find<Button>(nodes, "NodesAdd_transcode"), "[nodes mac] create editor opened"); dialog = (ContentDialog)Field(nodes, "_dialog")!;
            Check(Shown(Find<StackPanel>(dialog, "NodePathMappings")) && !All(dialog).OfType<AutoSuggestBox>().Any(), "[nodes mac] a new node starts with no rows");
            var picker = Find<Grid>(dialog, "NodeKindPicker"); var container = Find<RadioButton>(dialog, "NodeKind_container"); var macKind = Find<RadioButton>(dialog, "NodeKind_mac");
            Check(AutomationProperties.GetName(picker) == "How the node runs" && AutomationProperties.GetName(container) == "Silo container" && AutomationProperties.GetName(macKind) == "Mac with Apple silicon" && container.IsChecked == true && macKind.IsChecked != true, "[nodes mac] adding a transcode node asks how it runs, Silo container first and chosen");
            Check(All(picker).OfType<TextBlock>().Any(t => t.Text == "Another machine runs the Silo Docker image as a transcode node. You enter its address.") && All(picker).OfType<TextBlock>().Any(t => t.Text == "The Silo Node app pairs the Mac with this server, and the Mac converts video with its own hardware."), "[nodes mac] each choice carries its official hint");
            await CaptureWidths(dialog, "nodes-mac-add-container", 1440, 560);
            await ClearOfIndicator(dialog, "container add");
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(560, 1000)); await Task.Delay(450);
            Check(Grid.GetRow((FrameworkElement)picker.Children[1]) == 1 && picker.ColumnDefinitions.Count == 1, "[nodes mac] a narrow window stacks the two choices");
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 1000)); await Task.Delay(450);
            Check(picker.ColumnDefinitions.Count == 2 && Grid.GetColumn((FrameworkElement)picker.Children[1]) == 1, "[nodes mac] a wide window puts them side by side");
            var chooserWidth = picker.ActualWidth; macKind.IsChecked = true; await Task.Delay(300);
            Check(Math.Abs(picker.ActualWidth - chooserWidth) < 1, "[nodes mac] the dialog keeps one width for both kinds");
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(560, 1000)); await Task.Delay(450);
            Check(picker.ColumnDefinitions.Count == 1, "[nodes mac] the choices stack in a narrow window on the Mac side too");
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 1000)); await Task.Delay(450); container.IsChecked = true; await Task.Delay(300);
            Find<TextBox>(dialog, "Node_name").Text = "Typed name"; Find<TextBox>(dialog, "Node_url").Text = "http://10.0.0.9:8082"; await Task.Delay(200);
            macKind.IsChecked = true; await Task.Delay(250);
            Check(Shown(Find<TextBox>(dialog, "AddMacName")) && !Shown(Find<TextBox>(dialog, "Node_name")) && (dialog.Title as string) == "Add Transcode Node" && dialog.PrimaryButtonText == "Create pairing", "[nodes mac] the Mac choice shows the Mac form under the same title");
            container.IsChecked = true; await Task.Delay(300);
            Check(Shown(Find<TextBox>(dialog, "Node_name")) && !All(dialog).OfType<TextBox>().Any(b => AutomationProperties.GetAutomationId(b) == "AddMacName") && dialog.PrimaryButtonText == "Save" && dialog.IsPrimaryButtonEnabled, "[nodes mac] back on Silo container the container form and Save return");
            Check(Find<TextBox>(dialog, "Node_name").Text.Length == 0 && Find<TextBox>(dialog, "Node_url").Text.Length == 0, "[nodes mac] the container form starts afresh, as on the web");
            var nodePosts = server.Count("POST", "/nodes"); Invoke(DialogButton(dialog, "Cancel")); await Until(() => !dialog.IsLoaded, "[nodes mac] create editor closed");
            Check(server.Count("POST", "/nodes") == nodePosts, "[nodes mac] switching kinds sends nothing");
            await OpenDialog(nodes, () => Find<Button>(nodes, "NodeEdit_n-gpu"), "[nodes mac] plain editor opened"); dialog = (ContentDialog)Field(nodes, "_dialog")!;
            puts = server.Count("PUT", "/n-gpu"); Invoke(DialogButton(dialog, "Save")); await Until(() => !dialog.IsLoaded && server.Count("PUT", "/n-gpu") == puts + 1, "[nodes mac] plain edit saved");
            using (var update = JsonDocument.Parse(server.BodyOf("PUT", "/n-gpu"))) Check(update.RootElement.GetProperty("path_mappings").GetArrayLength() == 0, "[nodes mac] an edit of a node without mappings sends an empty list");
            await Until(() => NodeIdle(nodes), "[nodes mac] settled after the plain save");

            // A refused pairing reloads nodes. Returning to the container must not silently lose a Save during that read.
            dialog = await OpenMac("[nodes mac] Mac choice opened for a refusal");
            await Until(() => dialog.IsPrimaryButtonEnabled, "[nodes mac] ready for a refusal");
            var list = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var nodeReads = server.Count("GET", "/nodes"); server.HoldList = list; server.RefusePairing = true;
            try
            {
                Invoke(DialogButton(dialog, "Create pairing"));
                await Until(() => controller().State.Loading && server.Count("GET", "/nodes") > nodeReads && Find<RadioButton>(dialog, "NodeKind_container").IsEnabled, "[nodes mac] refused pairing is refreshing nodes");
                await Until(() => !dialog.IsPrimaryButtonEnabled, "[nodes mac] pairing also waits for the node refresh");
                Find<RadioButton>(dialog, "NodeKind_container").IsChecked = true;
                Find<TextBox>(dialog, "Node_name").Text = "New GPU"; Find<TextBox>(dialog, "Node_url").Text = "http://10.0.0.9:8082";
                Check(!dialog.IsPrimaryButtonEnabled && dialog.PrimaryButtonText == AdminPlaybackAdministrationText.T("web.admin.nodes.page.loading") && server.Count("POST", "/nodes") == nodePosts, "[nodes mac] container Save waits visibly for the refresh");
            }
            finally { server.RefusePairing = false; server.HoldList = null; list.TrySetResult(); }
            await Until(() => dialog.IsPrimaryButtonEnabled && dialog.PrimaryButtonText == "Save" && !controller().State.Loading, "[nodes mac] Save returns when the refresh settles");

            // An unconfirmed container create locks both kinds, not just Save, until an explicit reload.
            var pairingPosts = server.Count("POST", "/node-pairings"); nodeReads = server.Count("GET", "/nodes"); server.DropNodeCreate = true;
            Invoke(DialogButton(dialog, "Save"));
            var unconfirmed = AdminPlaybackAdministrationText.T("web.admin.nodes.hooks.nodes.changeUnconfirmed");
            await Until(() => controller().State.ReviewRequired && HoldsText(dialog, unconfirmed), "[nodes mac] lost container acknowledgement requires review");
            server.DropNodeCreate = false; macKind = Find<RadioButton>(dialog, "NodeKind_mac");
            Check(server.Count("POST", "/nodes") == nodePosts + 1 && !dialog.IsPrimaryButtonEnabled && !macKind.IsEnabled && !Find<RadioButton>(dialog, "NodeKind_container").IsEnabled, "[nodes mac] review holds Save and both kind choices");
            macKind.IsChecked = true;
            Check(dialog.PrimaryButtonText == "Save" && HoldsText(dialog, unconfirmed) && !All(dialog).OfType<TextBox>().Any(b => AutomationProperties.GetAutomationId(b) == "AddMacName"), "[nodes mac] even a programmatic selection cannot replace the review message");
            Invoke(DialogButton(dialog, "Cancel")); await Until(() => !dialog.IsLoaded, "[nodes mac] unconfirmed editor closed");
            Check(controller().State.ReviewRequired && server.Count("GET", "/nodes") == nodeReads && server.Count("POST", "/node-pairings") == pairingPosts, "[nodes mac] no pairing or automatic reload bypasses review");
            Invoke(Find<Button>(nodes, "NodesReload"));
            await Until(() => !controller().State.ReviewRequired && NodeIdle(nodes) && Find<Button>(nodes, "NodesAdd_transcode").IsEnabled, "[nodes mac] explicit reload releases review");

            // A toggle can start before the editor finishes reading settings. Wait for EditNode itself, not a timer, to verify it backed out.
            services.GetRequiredService<AdminServerSettingsStore>().Invalidate();
            var effectiveReads = server.Count("GET", "/effective");
            var effective = server.HoldEffective = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var toggle = server.HoldUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var opening = (Task)typeof(AdminNodesPage).GetMethod("EditNode", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(nodes, ["transcode", null])!;
                await Until(() => server.Count("GET", "/effective") > effectiveReads, "[nodes mac] editor is waiting on effective settings");
                Find<ToggleSwitch>(nodes, "NodeEnabled_n-proxy").IsOn = false;
                await Until(() => controller().State.Busy && server.Count("PUT", "/n-proxy") > 0, "[nodes mac] toggle overlaps the settings read");
                effective.TrySetResult();
                await Until(() => opening.IsCompleted || Field(nodes, "_dialog") != null, "[nodes mac] settings read settled");
                Check(opening.IsCompletedSuccessfully && Field(nodes, "_dialog") == null && controller().State.Busy, "[nodes mac] editor cannot open during a node write");
            }
            finally { server.HoldEffective = server.HoldUpdate = null; effective.TrySetResult(); toggle.TrySetResult(); }
            await Until(() => NodeIdle(nodes) && Find<Button>(nodes, "NodesAdd_transcode").IsEnabled, "[nodes mac] overlapping toggle settled");

            // Exercise the live dialog subscription independently of the guard that now prevents the opening race.
            dialog = await OpenMac("[nodes mac] Mac choice opened before a lost toggle acknowledgement");
            await Until(() => dialog.IsPrimaryButtonEnabled, "[nodes mac] pairing ready before the toggle");
            container = Find<RadioButton>(dialog, "NodeKind_container"); macKind = Find<RadioButton>(dialog, "NodeKind_mac");
            toggle = server.HoldUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var gpu = controller().State.Window.Items.Single(row => row.Id == "n-gpu");
                var updating = controller().UpdateAsync(gpu, new Dictionary<string, object?> { ["enabled"] = false });
                await Until(() => controller().State.Busy && !dialog.IsPrimaryButtonEnabled && !container.IsEnabled && !macKind.IsEnabled, "[nodes mac] an in-flight update holds pairing and both choices");
                toggle.TrySetException(new HttpRequestException("synthetic lost acknowledgement"));
                Check(!await updating, "[nodes mac] the update was not acknowledged");
            }
            finally { server.HoldUpdate = null; toggle.TrySetResult(); }
            var review = Find<TextBlock>(dialog, "AddMacError");
            await Until(() => controller().State.ReviewRequired && Shown(review) && review.Text == unconfirmed, "[nodes mac] Mac pane shows the controller's review reason");
            container.IsChecked = true;
            Check(macKind.IsChecked == true && !container.IsEnabled && !macKind.IsEnabled && !dialog.IsPrimaryButtonEnabled && server.Count("POST", "/node-pairings") == pairingPosts, "[nodes mac] review keeps the Mac selected and prevents pairing");
            Invoke(DialogButton(dialog, "Cancel")); await Until(() => !dialog.IsLoaded, "[nodes mac] review dialog closed");
            Invoke(Find<Button>(nodes, "NodesReload"));
            await Until(() => !controller().State.ReviewRequired && NodeIdle(nodes) && Find<Button>(nodes, "NodesAdd_transcode").IsEnabled, "[nodes mac] reload after unconfirmed toggle");

            // ---- Add a Mac: the form ----
            server.FailConnections = true;
            dialog = await OpenMac("[nodes mac] Mac choice opened");
            Check((dialog.Title as string) == "Add Transcode Node" && dialog.PrimaryButtonText == "Create pairing" && dialog.CloseButtonText == "Cancel", "[nodes mac] the dialog keeps its title and offers Create pairing");
            Check(!All(dialog).OfType<TextBlock>().Any(t => t.Text.StartsWith("Use a Mac with Apple silicon")) && All(dialog).OfType<TextBlock>().Any(t => t.Text.StartsWith("The Mac needs Apple silicon")), "[nodes mac] the Mac form starts with the requirements and no description");
            await Until(() => Shown(Find<Grid>(dialog, "AddMacConnectionsFailed")), "[nodes mac] a failed address read shows the alert with Retry");
            Check(!dialog.IsPrimaryButtonEnabled && Find<TextBox>(dialog, "AddMacName").Text == "Mac", "[nodes mac] Create waits for the addresses and the name starts as Mac");
            Check(Find<TextBox>(dialog, "AddMacServerAddress").Text == signedIn, "[nodes mac] the local field falls back to the private sign-in address before the connections document is available");
            await CaptureWidths(dialog, "nodes-mac-form-failed", 1440, 560);
            server.FailConnections = false; Invoke(Find<Button>(dialog, "AddMacConnectionsRetry"));
            await Until(() => !Shown(Find<Grid>(dialog, "AddMacConnectionsFailed")) && Find<TextBox>(dialog, "AddMacServerAddress").Text == "http://192.168.1.20:8090", "[nodes mac] a successful read replaces the untouched private sign-in fallback with the LAN address");
            Check(dialog.IsPrimaryButtonEnabled && !Shown(Find<TextBlock>(dialog, "AddMacPublicWarning")) && !Shown(Find<TextBlock>(dialog, "AddMacUnencryptedWarning")) && !Shown(Find<TextBox>(dialog, "AddMacAddress")), "[nodes mac] the pinned local address needs no warning and no Mac address");
            await CaptureWidths(dialog, "nodes-mac-form-local", 1440, 560);
            await ClearOfIndicator(dialog, "Mac form");
            Find<RadioButton>(dialog, "AddMacConnection_tailscale").IsChecked = true; await Task.Delay(200);
            Check(Find<TextBox>(dialog, "AddMacServerAddress").Text == "https://silo.tail1234.ts.net" && !Shown(Find<TextBlock>(dialog, "AddMacPublicWarning")) && !Shown(Find<TextBlock>(dialog, "AddMacUnencryptedWarning")), "[nodes mac] Tailscale starts from the tailnet address");
            await CaptureWidths(dialog, "nodes-mac-form-tailscale", 1440, 560);
            Find<RadioButton>(dialog, "AddMacConnection_custom").IsChecked = true; await Task.Delay(200);
            Check(Find<TextBox>(dialog, "AddMacServerAddress").Text == signedIn && Shown(Find<TextBox>(dialog, "AddMacAddress")) && !dialog.IsPrimaryButtonEnabled, "[nodes mac] Custom starts from the signed-in server and asks for the Mac's address");
            Find<TextBox>(dialog, "AddMacServerAddress").Text = "http://proxy.example.com"; await Task.Delay(200);
            Check(Shown(Find<TextBlock>(dialog, "AddMacPublicWarning")) && Shown(Find<TextBlock>(dialog, "AddMacUnencryptedWarning")), "[nodes mac] a public plain-http address shows both warnings");
            Find<TextBox>(dialog, "AddMacAddress").Text = "http://mac-mini.example:8100"; await Task.Delay(200);
            Check(dialog.IsPrimaryButtonEnabled, "[nodes mac] Create is available once the Mac's address parses");
            await CaptureShowing(dialog, "nodes-mac-form-custom", Find<TextBox>(dialog, "AddMacAddress"), 1, 1440, 560);
            Find<RadioButton>(dialog, "AddMacConnection_local").IsChecked = true; await Task.Delay(200);
            Check(Find<TextBox>(dialog, "AddMacServerAddress").Text == "http://192.168.1.20:8090", "[nodes mac] choosing again returns to that choice's address");

            // ---- Add a Mac: created, both tabs and every status ----
            var posts = server.Count("POST", "/node-pairings"); var create = DialogButton(dialog, "Create pairing"); Invoke(create); TryInvoke(create);
            await Until(() => Shown(Find<TextBox>(dialog, "AddMacPairingText")), "[nodes mac] the pairing is created");
            Check(server.Count("POST", "/node-pairings") == posts + 1, "[nodes mac] a doubled Create sends one request");
            Check(!Shown(Find<Grid>(dialog, "NodeKindPicker")), "[nodes mac] the kind choice goes once a pairing exists");
            using (var sent = JsonDocument.Parse(server.BodyOf("POST", "/node-pairings")))
                Check(string.Join(",", sent.RootElement.EnumerateObject().Select(p => p.Name)) == "name,core_url,spki_sha256" && sent.RootElement.GetProperty("core_url").GetString() == "http://192.168.1.20:8090" && sent.RootElement.GetProperty("spki_sha256").GetString() == "synthetic-pin=", "[nodes mac] the local pairing sends the name, the address and the pin");
            var commandBox = Find<TextBox>(dialog, "AddMacCommand"); var appBox = Find<TextBox>(dialog, "AddMacPairingText");
            var appTab = Find<Button>(dialog, "AddMacTab_app"); var terminalTab = Find<Button>(dialog, "AddMacTab_terminal"); var tabRow = (StackPanel)appTab.Parent;
            Check(tabRow.Children.IndexOf(appTab) == 0 && tabRow.Children.IndexOf(terminalTab) == 1 && AutomationProperties.GetItemStatus(appTab) == "Selected", "[nodes mac] the Silo Node app tab comes first and is selected");
            Check(Shown(appBox) && !Shown(commandBox) && appBox.Text == MacPairingText + "1" && All(dialog).OfType<TextBlock>().Any(t => t.Text.StartsWith("Open the Silo Node app")), "[nodes mac] the Silo Node app tab shows the pairing text");
            Check(dialog.CloseButtonText == "Done" && dialog.PrimaryButtonText.Length == 0 && dialog.SecondaryButtonText == "Cancel pairing", "[nodes mac] a created pairing offers Cancel pairing and Done");
            var download = Find<Button>(dialog, "AddMacDownload"); Uri? launched = null;
            ((AdminNodesPage)nodes).Launcher = uri => { launched = uri; return Task.FromResult(true); };
            Check(Shown(download) && All(download).OfType<TextBlock>().Any(t => t.Text == "Download Silo Node") && download.Parent is StackPanel app && app.Children.IndexOf(download) == 1 && app.Children.IndexOf(appBox) == 2, "[nodes mac] Download Silo Node sits under the help, above the pairing text");
            Invoke(download); await Until(() => launched != null, "[nodes mac] the download button opens a link");
            Check(launched!.AbsoluteUri == "https://github.com/Silo-Server/silo-node-mac/releases/latest", "[nodes mac] it opens the official releases page");
            await ClearClipboard(); Invoke(Find<Button>(dialog, "AddMacCopy_app"));
            Check(await ReadClipboard() == MacPairingText + "1", "[nodes mac] Copy puts exactly the pairing text on the clipboard"); await ClearClipboard();
            Check(All(dialog).OfType<TextBlock>().Any(t => t.Text == "Waiting for the Mac…") && All(dialog).OfType<ProgressRing>().Any(r => r.IsActive), "[nodes mac] a pending pairing waits with a spinner");
            await CaptureWidths(dialog, "nodes-mac-created-app-waiting", 1440, 560);
            server.State = "redeemed"; await Until(() => All(dialog).OfType<TextBlock>().Any(t => t.Text == "The Mac is installing. The server is checking it can reach it…"), "[nodes mac] a redeemed pairing is being checked");
            Invoke(terminalTab); await Task.Delay(200);
            Check(Shown(commandBox) && !Shown(appBox) && commandBox.Text == MacCommand + "1" && commandBox.FontFamily.Source == "Consolas" && commandBox.IsReadOnly, "[nodes mac] the Terminal tab shows the command");
            await ClearClipboard(); Invoke(Find<Button>(dialog, "AddMacCopy_terminal"));
            Check(await ReadClipboard() == MacCommand + "1", "[nodes mac] Copy puts exactly the command on the clipboard"); await ClearClipboard();
            await Until(() => All(Find<Button>(dialog, "AddMacCopy_terminal")).OfType<TextBlock>().Any(t => t.Text == "Copied"), "[nodes mac] Copy turns to Copied");
            await CaptureWidths(dialog, "nodes-mac-created-terminal-checking", 1440, 560);
            server.State = "failed"; server.Failure = "address_taken";
            await Until(() => All(dialog).OfType<TextBlock>().Any(t => t.Text == "Another node already uses the Mac's address.") && All(dialog).OfType<TextBlock>().Any(t => t.Text == "The Mac keeps trying until this pairing expires."), "[nodes mac] a failed check names the failure and says the Mac keeps trying");
            await CaptureWidths(dialog, "nodes-mac-created-failed", 1440, 560);
            var deletes = server.Count("DELETE", "/pair-1");
            var cancel = DialogButton(dialog, "Cancel pairing"); Invoke(cancel);
            await Until(() => All(dialog).OfType<TextBlock>().Any(t => t.Text == "This pairing was cancelled.") && dialog.SecondaryButtonText.Length == 0, "[nodes mac] Cancel pairing revokes it and the action goes away");
            Check(server.Count("DELETE", "/pair-1") == deletes + 1, "[nodes mac] one revoke was sent");
            await CaptureWidths(dialog, "nodes-mac-created-revoked", 1440, 560);
            Invoke(DialogButton(dialog, "Done")); await Until(() => !dialog.IsLoaded, "[nodes mac] Done closes the dialog"); await Task.Delay(300);
            Check(commandBox.Text.Length == 0 && appBox.Text.Length == 0, "[nodes mac] closing empties the command and the pairing text");
            Check(!HoldsText(nodes, MacCommand) && !HoldsText(nodes, MacPairingText), "[nodes mac] nothing of the pairing stays in the page");
            await Until(() => NodeIdle(nodes), "[nodes mac] settled after the revoked pairing");
            var reads = server.Count("GET", "/pair-1"); await Task.Delay(2500); Check(server.Count("GET", "/pair-1") == reads, "[nodes mac] a closed dialog reads its pairing no more");

            // ---- expired, then confirmed (the node list is read again) ----
            dialog = await OpenMac("[nodes mac] Mac choice reopened");
            Check(Shown(Find<TextBox>(dialog, "AddMacName")) && !All(dialog).OfType<TextBox>().Any(b => b.Text.Contains(MacCommand)), "[nodes mac] a reopened dialog starts from the form");
            await Until(() => dialog.IsPrimaryButtonEnabled, "[nodes mac] ready to create again"); Invoke(DialogButton(dialog, "Create pairing"));
            await Until(() => Shown(Find<TextBox>(dialog, "AddMacPairingText")), "[nodes mac] second pairing created"); server.State = "expired";
            await Until(() => All(dialog).OfType<TextBlock>().Any(t => t.Text == "This pairing expired. Start again.") && dialog.SecondaryButtonText.Length == 0, "[nodes mac] an expired pairing says to start again");
            await CaptureWidths(dialog, "nodes-mac-created-expired", 1440, 560);
            Invoke(DialogButton(dialog, "Done")); await Until(() => !dialog.IsLoaded, "[nodes mac] expired dialog closed"); await Until(() => NodeIdle(nodes), "[nodes mac] settled after the expired pairing");
            dialog = await OpenMac("[nodes mac] Mac choice opened for a confirmation");
            await Until(() => dialog.IsPrimaryButtonEnabled, "[nodes mac] ready to create a third time"); Invoke(DialogButton(dialog, "Create pairing"));
            await Until(() => Shown(Find<TextBox>(dialog, "AddMacPairingText")), "[nodes mac] third pairing created"); server.State = "confirmed";
            await Until(() => All(dialog).OfType<TextBlock>().Any(t => t.Text == "Mac is ready and converts video with VideoToolbox."), "[nodes mac] a confirmed pairing names the node");
            await Until(() => Has("NodeEdit_n-new-mac"), "[nodes mac] the node list is read again when the Mac is confirmed");
            await CaptureWidths(dialog, "nodes-mac-created-confirmed", 1440, 560);
            Invoke(DialogButton(dialog, "Done")); await Until(() => !dialog.IsLoaded, "[nodes mac] confirmed dialog closed"); await Until(() => NodeIdle(nodes), "[nodes mac] settled after the confirmation");

            // ---- an answer that arrives after the dialog closed fills nothing ----
            dialog = await OpenMac("[nodes mac] Mac choice opened for a late answer");
            await Until(() => dialog.IsPrimaryButtonEnabled, "[nodes mac] ready for a late answer"); var hold = new TaskCompletionSource(); server.HoldCreate = hold; posts = server.Count("POST", "/node-pairings");
            Invoke(DialogButton(dialog, "Create pairing")); await Until(() => server.Count("POST", "/node-pairings") == posts + 1, "[nodes mac] the held create is in flight");
            Check(controller().State.Busy, "[nodes mac] pairing holds the controller write gate");
            Check(Shown(Find<Grid>(dialog, "NodeKindPicker")) && !Find<RadioButton>(dialog, "NodeKind_container").IsEnabled && !Find<RadioButton>(dialog, "NodeKind_mac").IsEnabled, "[nodes mac] the kind choice is held while a pairing is being created");
            Invoke(DialogButton(dialog, "Cancel")); await Until(() => !dialog.IsLoaded, "[nodes mac] the dialog closes while the create is in flight");
            hold.TrySetResult(); server.HoldCreate = null; await Task.Delay(400);
            dialog = await OpenMac("[nodes mac] Mac choice opened after the late answer"); await Task.Delay(300);
            Check(Shown(Find<TextBox>(dialog, "AddMacName")) && !Shown(Find<TextBox>(dialog, "AddMacPairingText")) && !HoldsText(nodes, MacCommand) && !HoldsText(dialog, MacCommand), "[nodes mac] the late answer does not fill the reopened dialog");
            Invoke(DialogButton(dialog, "Cancel")); await Until(() => !dialog.IsLoaded, "[nodes mac] reopened dialog closed");

            // ---- sign-out closes an open pairing and stops its reads ----
            await Until(() => NodeIdle(nodes), "[nodes mac] ready before sign-out");
            dialog = await OpenMac("[nodes mac] Mac choice opened before sign-out");
            await Until(() => dialog.IsPrimaryButtonEnabled, "[nodes mac] ready to create before sign-out"); Invoke(DialogButton(dialog, "Create pairing"));
            await Until(() => Shown(Find<TextBox>(dialog, "AddMacPairingText")), "[nodes mac] pairing created before sign-out"); var outCommand = Find<TextBox>(dialog, "AddMacCommand"); var pairingId = "/pair-" + server.Pairings;
            auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "user" });
            await Until(() => !dialog.IsLoaded, "[nodes mac] sign-out closes the dialog"); await Task.Delay(300);
            Check(outCommand.Text.Length == 0, "[nodes mac] sign-out empties the command");
            reads = server.Count("GET", pairingId); await Task.Delay(2500); Check(server.Count("GET", pairingId) == reads, "[nodes mac] sign-out stops the pairing reads");
            ((IAdminPageSuspension)nodes).SuspendAdminPage();
        }
        finally
        {
            if (outer.Content is AdminShellPage currentShell && Field(currentShell, "_frame") is Frame currentInner && currentInner.Content is IAdminPageSuspension suspension) suspension.SuspendAdminPage();
            foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(outer.XamlRoot).ToArray()) foreach (var open in All(popup.Child).OfType<ContentDialog>()) open.Hide();
            var retired = outer.Content as FrameworkElement; outer.Content = null; outer.BackStack.Clear(); outer.ForwardStack.Clear();
            await Until(() => retired?.IsLoaded != true, "[nodes mac] shell unloaded before restoring globals");
            window.Content = previousContent; field.SetValue(null, previousServices); await ClearClipboard();
        }
    }
}
