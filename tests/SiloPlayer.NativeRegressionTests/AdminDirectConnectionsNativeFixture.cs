using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;

/// <summary>
/// Production Configure › Network access, Direct connections section, with synthetic data only (host names such as
/// stun.fixture.invalid): its existence rule, every readiness state, Run check (refused, unknown, stale), the advanced
/// settings with the STUN list, save and discard, a failed read with its reload, and the layout at six page widths.
/// </summary>
internal static class AdminDirectConnectionsNativeFixture
{
    private static readonly List<string> Failures = [];
    private static void Check(bool condition, string label)
    {
        Program.Log((condition ? "PASS: " : "FAIL: ") + "direct connections: " + label);
        if (!condition) Failures.Add(label);
    }
    private static async Task Until(Func<bool> condition, string label, int milliseconds = 6000)
    {
        bool Met() { try { return condition(); } catch (Exception error) when (error is InvalidOperationException or NullReferenceException) { return false; } }
        for (var i = 0; i < milliseconds / 25 && !Met(); i++) await Task.Delay(25);
        if (!Met()) throw new InvalidOperationException("Timed out: " + label);
    }

    private sealed class Server : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<string> Requests = new();
        internal readonly ConcurrentQueue<string> Bodies = new();
        internal string Enabled = "false", Port = "true", Stun = "stun.fixture.invalid:3478", Announced = "203.0.113.7:8094,home.fixture.invalid:8094";
        internal int Etag = 1;
        internal bool SettingsFail, StatusFails;
        internal string[] Managed = [];
        internal string Put = "ok", Refresh = "ok", Marker = "first";
        /// <summary>"populated" (two devices, paged shape), "old" (two devices, the older server's items-only shape), "empty", "paged" (120 devices), "error".</summary>
        internal string Peers = "populated";
        /// <summary>"all" (the three groups), "announced" (one group), "none" (an empty list) or "absent" (the member is not sent).</summary>
        internal string Candidates = "all";
        internal const int PagedDevices = 120;
        internal const int PageSize = 50;
        /// <summary>The query string of every peers request, in order ("" for none).</summary>
        internal readonly ConcurrentQueue<string> PeerQueries = new();
        internal TaskCompletionSource? StatusGate, RefreshGate;
        internal int Count(string request) => Requests.Count(r => r == request);
        internal static string DeviceName(int number) => $"Device {number}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue($"{request.Method} {request.RequestUri.PathAndQuery}");
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            if (request.Content != null) Bodies.Enqueue(body);
            switch (path)
            {
                case "/api/v2/network-access/capabilities": return Json(new { revision = "fixture", state = "not_configured", allowed = false, providers = Array.Empty<object>() });
                case "/api/v2/admin/settings/effective":
                {
                    if (SettingsFail) return Json(new { title = "Unavailable", status = 503 }, HttpStatusCode.ServiceUnavailable);
                    var response = Json(new Dictionary<string, string> { ["direct_connections.enabled"] = Enabled, ["direct_connections.port_mapping"] = Port, ["direct_connections.stun_servers"] = Stun, ["direct_connections.announced_endpoints"] = Announced });
                    response.Headers.ETag = new($"\"fixture-{Etag}\"");
                    return response;
                }
                case "/api/v2/admin/settings/sensitive-status":
                    return Json(new { configured = Array.Empty<string>(), managed_by_env = Managed, managed_by_env_vars = Managed.ToDictionary(key => key, key => "SILO_FIXTURE_" + key.Split('.').Last().ToUpperInvariant()) });
                case "/api/v2/admin/settings/restart-keys": return Json(new { keys = Array.Empty<string>(), prefixes = Array.Empty<string>() });
                case "/api/v2/admin/settings" when request.Method == HttpMethod.Put:
                {
                    switch (Put)
                    {
                        case "refuse": return Problem(HttpStatusCode.BadRequest, "validation_failed", "direct_connections.stun_servers requires host:port entries: address fixture: missing port in address");
                        case "unknown": return Json(new { title = "Gateway timeout", status = 504 }, HttpStatusCode.GatewayTimeout);
                        case "conflict": return new(HttpStatusCode.PreconditionFailed) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                    }
                    using var document = JsonDocument.Parse(body);
                    var values = document.RootElement.GetProperty("values");
                    foreach (var value in values.EnumerateObject())
                    {
                        if (value.Name.EndsWith("enabled")) Enabled = value.Value.GetString()!;
                        else if (value.Name.EndsWith("port_mapping")) Port = value.Value.GetString()!;
                        else if (value.Name.EndsWith("announced_endpoints")) Announced = value.Value.GetString()!.Trim().ToLowerInvariant();
                        else Stun = value.Value.GetString()!.Trim().ToLowerInvariant();
                    }
                    Etag++;
                    var canonical = new Dictionary<string, string>();
                    foreach (var value in values.EnumerateObject()) canonical[value.Name] = value.Name.EndsWith("enabled") ? Enabled : value.Name.EndsWith("port_mapping") ? Port : value.Name.EndsWith("announced_endpoints") ? Announced : Stun;
                    var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { values = canonical, restart_required = false }), Encoding.UTF8, "application/json") };
                    response.Headers.ETag = new($"\"fixture-{Etag}\"");
                    return response;
                }
                case "/api/v2/admin/direct-connections/status":
                    if (request.RequestUri.Query.Contains("refresh=true"))
                    {
                        if (RefreshGate is { } gate) await gate.Task.WaitAsync(cancellationToken);
                        if (Refresh == "refuse") return Problem(HttpStatusCode.Forbidden, "permission_denied", "Only the acting administrator can run a direct connection check.");
                        if (Refresh == "unknown") return Json(new { title = "Gateway timeout", status = 504 }, HttpStatusCode.GatewayTimeout);
                        return Json(Status("checked"));
                    }
                    if (StatusGate is { } statusGate) await statusGate.Task.WaitAsync(cancellationToken);
                    return StatusFails ? Json(new { title = "Unavailable", status = 503 }, HttpStatusCode.ServiceUnavailable) : Json(Status(Marker));
                case "/api/v2/admin/direct-connections/peers":
                {
                    PeerQueries.Enqueue(request.RequestUri.Query);
                    if (Peers == "error") return Problem(HttpStatusCode.ServiceUnavailable, "dependency_unavailable", "The direct connections service is temporarily unavailable.");
                    var host = new { id = "api", role = "api", name = "API" };
                    var now = DateTimeOffset.UtcNow;
                    if (Peers == "empty") return Json(new { items = Array.Empty<object>(), page = new { next_cursor = (string?)null }, total = 0, engine_running = true });
                    if (Peers == "paged")
                    {
                        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                        var search = query["q"] ?? "";
                        var matching = Enumerable.Range(1, PagedDevices).Where(number => DeviceName(number).Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
                        var cursor = query["cursor"];
                        var pageNumber = cursor is { Length: > 1 } && cursor[0] == 'p' ? int.Parse(cursor[1..]) : 1;
                        var rows = matching.Skip((pageNumber - 1) * PageSize).Take(PageSize).Select(number => (object)new
                        {
                            host, device_id = "device-" + number, device_name = DeviceName(number), user_id = "u" + number, username = "Account " + number,
                            peer_endpoint = $"192.0.2.{number % 250}:41641", local_port = 8094, connected_at = now.AddMinutes(-number), address_family = "ipv4", @class = "direct",
                        }).ToArray();
                        return Json(new { items = rows, page = new { next_cursor = pageNumber * PageSize < matching.Length ? "p" + (pageNumber + 1) : null }, total = matching.Length, engine_running = true });
                    }
                    var two = new object[]
                    {
                        new { host, device_id = "living-room", device_name = "Living room television", user_id = "7", username = "Viewer",
                            peer_endpoint = "192.0.2.10:41641", local_port = 8094, connected_at = now.AddMinutes(-5), address_family = "ipv4", @class = "direct" },
                        new { host, device_id = "travel-tablet", user_id = "8", username = "", peer_endpoint = "[2001:db8:ffff:ffff:ffff:ffff:ffff:ffff]:41642",
                            local_port = 8094, connected_at = now.AddHours(-2), address_family = "ipv6", @class = "direct" },
                    };
                    // An older server answers the items alone and refuses a query it does not know.
                    if (Peers == "old") return request.RequestUri.Query.Length > 0 ? Problem(HttpStatusCode.UnprocessableEntity, "validation_failed", "unknown query parameter") : Json(new { items = two });
                    return Json(new { items = two, page = new { next_cursor = (string?)null }, total = 2, engine_running = true });
                }
                case "/api/v2/admin/server/status": return Json(new { restart_required = false, restart_mark_count = 0, restart_requested = false });
                case "/api/v2/admin/system/build": return Json(new { display = "synthetic", available = true, build_number = 1 });
                default: return Json(new { });
            }
        }

        /// <summary>Every state the section words: features, listeners and tuning, with text that must wrap at the narrowest width.</summary>
        private object Status(string marker)
        {
            string[] network = ["nat_mapping", "nat_hairpin", "ipv4", "ipv6", "port_mapping", "reachability"];
            object F(string feature, string state, string? reason = null, string? requested = null, string? granted = null, string? detail = null, string? observedAt = null) => new Dictionary<string, object?>
            {
                ["feature"] = feature, ["kind"] = network.Contains(feature) ? "network" : "local", ["state"] = state, ["reason"] = reason, ["requested"] = requested, ["granted"] = granted, ["detail"] = detail, ["observed_at"] = observedAt,
            };
            object C(string endpoint, string source) => new { endpoint, source };
            object? candidates = Candidates switch
            {
                "absent" => null,
                "none" => new { items = Array.Empty<object>() },
                "announced" => new { items = new[] { C("203.0.113.7:8094", "announced") } },
                _ => new
                {
                    items = new[]
                    {
                        C("203.0.113.7:8094", "announced"), C("home.fixture.invalid:8094", "announced"), C("198.51.100.20:8094", "stun"), C("198.51.100.20:51000", "stun_local_port"),
                        C("203.0.113.9:8094", "port_mapping"), C("192.168.1.5:8094", "local"), C("[2001:db8::5]:8094", "local"),
                    },
                },
            };
            object L(string name, string requested, string granted, string state, string reason, string? errno, object buffer) =>
                new { listener = name, requested, granted, state, reason, errno, send_buffer = buffer };
            return new
            {
                enabled = true,
                hosts = new[]
                {
                    new
                    {
                        host = new { id = "api", name = "API", role = "api" },
                        checked_at = marker == "checked" ? "2026-11-22T10:05:00.000Z" : "2026-11-22T10:00:00.000Z",
                        endpoint_candidates = candidates,
                        features = new[]
                        {
                            F("direct", marker == "checked" ? "degraded" : "on"),
                            F("engine", "off", "replica_lease_held"),
                            F("nat_mapping", "on", detail: "192.0.2.10:40000"),
                            F("nat_hairpin", "unknown", "not_measured"),
                            F("ipv4", "on", detail: "192.0.2.10:40000"),
                            F("ipv6", "off", "not_available"),
                            F("port_mapping", "on", detail: "upnp,pmp"),
                            F("reachability", "unknown", "no_outside_peer", detail: "192.0.2.10:40000,[2001:db8::1]:40000", observedAt: "2026-11-15T09:55:00Z"),
                            F("socket_receive_buffer", "capped", "limit", "33554432", "212992"),
                            F("socket_send_buffer", "capped", "no_cap_net_admin", "33554432", "212992"),
                            F("gso", "on"),
                            F("gro", "off", "kernel_unsupported"),
                            F("pmtu_fallback", "fallback", "granted_below_request", detail: "a long detail from the server " + new string('x', 160)),
                            F("cap_net_admin", "off", "no_cap_net_admin"),
                        },
                        listeners = new[]
                        {
                            L("api", "bbr", "bbr", "on", "", null, new { state = "on", reason = "", requested = 33554432L, granted = 33554432L }),
                            L("jellyfin", "bbr", "off", "fallback", "module_missing", "ENOENT", new { state = "capped", reason = "no_net_admin", requested = 33554432L, granted = 212992L, errno = "EPERM" }),
                            L("abs", "off", "off", "off", "disabled", null, new { state = "off", reason = "not_needed", requested = 0L, granted = 0L }),
                            L("proxy", "bbr", "bbr", "on", "", null, new { state = "on", reason = "", requested = 0L, granted = 0L }),
                        },
                        knobs = new object[]
                        {
                            new { env = "SILO_NET_TCP_CONGESTION", @default = "bbr", effective = "bbr", allowed = new[] { "bbr", "off" } },
                            new { env = "SILO_NET_TCP_SEND_BUFFER", @default = "33554432", effective = "off", requested = "lots", reason = "invalid" },
                            new { env = "SILO_NET_DIRECT_UDP_PORT", @default = "8094", effective = "8094", min = "1", max = "65535" },
                            new { env = "SILO_NET_DIRECT_GSO", @default = "on", effective = "off", allowed = new[] { "on", "off" } },
                            new { env = "SILO_NET_DIRECT_BBR_LOSS", @default = "both", effective = "off", allowed = new[] { "both", "no_lower", "loss_thresh", "off" } },
                            new { env = "SILO_NET_DIRECT_RECEIVE_WINDOW", @default = "128", effective = "4", requested = "2", min = "4", max = "128", reason = "clamped" },
                            new { env = "SILO_NET_DIRECT_ACK_DECIMATION", @default = "on", effective = "on" },
                            new { env = "SILO_NET_FUTURE_KNOB_WITH_A_VERY_LONG_NAME_THAT_MUST_WRAP_INSIDE_THE_ROW", @default = "a", effective = "a" },
                        },
                    },
                },
            };
        }

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        private static HttpResponseMessage Problem(HttpStatusCode status, string type, string detail) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(new { type = "https://siloserver.org/docs/api/v2/problems/" + type, title = "Problem", status = (int)status, detail }), Encoding.UTF8, "application/problem+json") };
    }

    internal static async Task RunAsync(Window window)
    {
        var server = new Server();
        using var http = new HttpClient(server);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth);
        var navigation = new NavigationService();
        var collection = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(authority)
            .AddSingleton(new AdminMonitorApi(client)).AddSingleton(navigation)
            .AddSingleton(new ToastService()).AddSingleton(new SettingsService(Program.ResultDirectory))
            .AddSingleton(new LoggingDisclosurePreferences(Path.Combine(Program.ResultDirectory, "disclosure")));
        var registration = typeof(SiloPlayer.App).Assembly.GetType("SiloPlayer.Services.AdminConfigureServices");
        registration?.GetMethod("Add", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(null, [collection]);
        await using var services = collection.BuildServiceProvider();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = field.GetValue(null);
        var previousContent = window.Content;
        new ThemeService(new SettingsService(Program.ResultDirectory), new SettingsApi(client)).ApplyTheme("midnight-cinema");
        Frame? outer = null;
        try
        {
            field.SetValue(null, services);
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 900));
            outer = new Frame();
            window.Content = outer;
            navigation.Frame = outer;
            if (AdminShellPage.TryOpenHref("/admin/settings/network-access") is not { Kind: AdminRouteResolutionKind.Route })
                throw new InvalidOperationException("Network access is not available through the production Configure registration.");
            for (var i = 0; i < 160 && outer.Content is not AdminShellPage; i++) await Task.Delay(25);
            if (outer.Content is not AdminShellPage shell) throw new InvalidOperationException("Network access did not enter the production Admin shell.");
            var inner = (Frame)typeof(AdminShellPage).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell)!;
            for (var i = 0; i < 160 && inner.Content is not AdminNetworkAccessSettingsPage; i++) await Task.Delay(25);
            if (inner.Content is not AdminNetworkAccessSettingsPage page) throw new InvalidOperationException("Network access did not activate its production WinUI Page.");

            async Task<AdminNetworkAccessSettingsPage> Reopen()
            {
                shell.Navigate(new(AdminRoute.Insights));
                await Until(() => inner.Content is AdminInsightsPage, "navigate away");
                inner.GoBack();
                await Until(() => inner.Content is AdminNetworkAccessSettingsPage { DirectController.State.Loading: false }, "Back to Network access");
                var reopened = (AdminNetworkAccessSettingsPage)inner.Content;
                await Task.Delay(150);
                return reopened;
            }
            AdminDirectConnectionsController Controller() => page.DirectController!;
            void Poll() => typeof(AdminDirectConnectionsController).GetMethod("OnPoll", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Controller(), null);
            async Task CaptureStateAsync(string name, string targetId)
            {
                foreach (var width in new[] { 1440, 560 })
                {
                    window.AppWindow.ResizeClient(new(width, 900));
                    await Task.Delay(300);
                    outer.UpdateLayout();
                    var scroller = Field<ScrollViewer>(page, "_scroller");
                    var target = Descendants(page).OfType<FrameworkElement>().Single(control => AutomationProperties.GetAutomationId(control) == targetId);
                    var top = target.TransformToVisual(scroller).TransformPoint(new(0, 0)).Y;
                    scroller.ChangeView(null, Math.Clamp(scroller.VerticalOffset + top - 20, 0, scroller.ScrollableHeight), null, true);
                    await Task.Delay(150);
                    if (name == "peers")
                    {
                        var mode = width == 1440 ? "NetworkAccessDirectPeersTable" : "NetworkAccessDirectPeersCards";
                        Check(Present(target, mode), $"connected devices uses the expected layout at {width}");
                        var rows = Descendants(target).OfType<StackPanel>().Single(control => AutomationProperties.GetAutomationId(control) == mode);
                        foreach (var row in rows.Children.OfType<Border>())
                        {
                            var rowEdge = row.TransformToVisual(scroller).TransformPoint(new(0, 0)).X + row.ActualWidth;
                            Check(rowEdge <= scroller.ActualWidth - 8, $"connected devices row clears the scrollbar at {width}");
                            Check(Descendants(row).OfType<TextBlock>().All(text =>
                            {
                                var x = text.TransformToVisual(row).TransformPoint(new(0, 0)).X;
                                return x >= 0 && x + text.ActualWidth <= row.ActualWidth + 1 && !text.IsTextTrimmed;
                            }), $"all connected-device cells fit their row at {width}");
                        }
                    }
                    await CaptureAsync(outer, $"direct-{name}-{width}.png");
                    if (name.StartsWith("peers-paged", StringComparison.Ordinal) && Present(page, "NetworkAccessDirectPeersShowing"))
                    {
                        var footer = Descendants(page).OfType<FrameworkElement>().First(control => AutomationProperties.GetAutomationId(control) == "NetworkAccessDirectPeersShowing");
                        var at = footer.TransformToVisual(scroller).TransformPoint(new(0, 0)).Y;
                        scroller.ChangeView(null, Math.Clamp(scroller.VerticalOffset + at - 600, 0, scroller.ScrollableHeight), null, true);
                        await Task.Delay(150);
                        await CaptureAsync(outer, $"direct-{name}-footer-{width}.png");
                    }
                    scroller.ChangeView(null, 0, null, true);
                }
                window.AppWindow.ResizeClient(new(1440, 900));
                await Task.Delay(250);
            }

            // ── Existence: saved off and nothing staged ──────────────────
            await Until(() => Controller().State.Loaded, "settings loaded");
            await Task.Delay(200);
            Check(Present(page, "NetworkAccessDirectGroup") && Toggle(page, "NetworkAccessDirectEnabled").IsEnabled, "the group and Enable are visible when saved off");
            await Until(() => Controller().State.Status != null, "status read while saved off");
            await Task.Delay(200);
            Check(!Present(page, "NetworkAccessDirectRunCheck") && !Present(page, "NetworkAccessDirectPeers") && !Present(page, "NetworkAccessDirectCount"),
                "Run check, the connected devices and the devices count are hidden when saved off");
            Check(Present(page, "NetworkAccessDirectAdvanced") && Present(page, "NetworkAccessDirectTiles") && Present(page, "NetworkAccessDirectAddresses"),
                "the tiles, the addresses and Advanced show when saved off");
            Check(server.Count("GET /api/v2/admin/direct-connections/status") >= 1 && server.Count("GET /api/v2/admin/direct-connections/status?refresh=true") == 0 &&
                server.Count("GET /api/v2/admin/direct-connections/peers") == 0 && Controller().State.Polling, "the status is read and polled while saved off, the devices never");
            Check(Tile(page, "Port").SequenceEqual(["Direct connection UDP port", "8094"]), "the UDP port tile shows the effective port while saved off");
            await CaptureStateAsync("off", "NetworkAccessDirectGroup");

            // ── Loading, then the full status ────────────────────────────
            var statusReadsBefore = server.Count("GET /api/v2/admin/direct-connections/status");
            server.Enabled = "true"; server.StatusGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            page = await Reopen();
            await Until(() => Present(page, "NetworkAccessDirectGroup") && Descendants(page).OfType<FrameworkElement>().Any(p => AutomationProperties.GetName(p) == "Loading direct connection status" && Visible(p)), "status skeleton");
            Check(Texts(page).Contains("Direct connections") && Texts(page).Contains("Let devices connect directly to this server over UDP. The UDP port is set by SILO_NET_DIRECT_UDP_PORT and can’t be changed here."), "group title and description are the official text");
            Check(Texts(page).Contains("Run check asks the STUN servers for this server’s public address and, when Port mapping is on, looks for a router that can map ports, without changing anything.") && Button(page, "NetworkAccessDirectRunCheck").IsEnabled, "the readiness note and an enabled Run check show while loading");
            await CaptureAsync(outer, "direct-loading-1440.png");
            server.StatusGate.SetResult(); server.StatusGate = null;
            await Until(() => Controller().State.Status != null, "status shown");
            await Task.Delay(200);
            var rendered = Texts(page);
            Check(Tile(page, "Direct").SequenceEqual(["Direct connections", "On"]) && Tile(page, "Port").SequenceEqual(["Direct connection UDP port", "8094"]), "the direct state and the UDP port are tiles");
            var reachability = Tile(page, "Reachability");
            Check(reachability.Count == 5 && reachability[0] == "Reachability" && reachability[1] == "Unknown" && reachability[2] == "No outside device in the last 7 days" &&
                  reachability[3].StartsWith("Last direct connection from outside: ", StringComparison.Ordinal) && reachability[3].Length > "Last direct connection from outside: ".Length &&
                  reachability[4] == "Observed public address: 192.0.2.10:40000, [2001:db8::1]:40000",
                "the reachability tile shows its reason, the time of the latest outside reply and the joined observed endpoints");
            Check(!Present(page, "NetworkAccessDirectFeature_direct") && !Present(page, "NetworkAccessDirectFeature_reachability"), "Direct connections and Reachability are not repeated as rows");
            Check(Text(page, "NetworkAccessDirectCount").Text == "2 devices connected directly", "the count line says how many devices are connected directly");
            Check(rendered.Contains("Network") && rendered.Contains("This server") && Present(page, "NetworkAccessDirectFeature_ipv4") && Present(page, "NetworkAccessDirectFeature_engine"), "the feature rows are under Network and This server");
            Check(Controller().State.StatusVisible && server.Count("GET /api/v2/admin/direct-connections/status") == statusReadsBefore + 1, "opening reads the status once");
            Check(Value(page, "Feature_ipv4") == "On" && Value(page, "Feature_ipv6") == "Off" && Value(page, "Feature_nat_hairpin") == "Unknown" &&
                  Value(page, "Feature_socket_receive_buffer") == "Capped" && Value(page, "Feature_pmtu_fallback") == "Fallback", "each feature reads its state in plain words");
            Check(Lines(page, "Feature_ipv6").SequenceEqual(["Not available"]) && Lines(page, "Feature_nat_hairpin").SequenceEqual(["Not measured"]) && Lines(page, "Feature_gro").SequenceEqual(["Not supported by this kernel"]), "reasons read in plain words");
            Check(Lines(page, "Feature_nat_mapping").SequenceEqual(["Public IP: 192.0.2.10"]) && Lines(page, "Feature_ipv4").SequenceEqual(["Public IP: 192.0.2.10"]) && Lines(page, "Feature_port_mapping").SequenceEqual(["UPnP, NAT-PMP"]),
                "the IP rows show the public IP alone and the port mapping its protocols");

            // The addresses this server offers: three groups, each address with the badge of the source that found it.
            var addresses = Texts(Descendants(page).OfType<FrameworkElement>().Single(e => AutomationProperties.GetAutomationId(e) == "NetworkAccessDirectAddresses"));
            Check(Texts(page).Contains("Addresses this server offers devices") && addresses.Contains("Your announced endpoints") && addresses.Contains("Derived from UDP port 8094") && addresses.Contains("Detected on this server"),
                "the addresses show in the announced, derived and detected groups");
            Check(new[] { "203.0.113.7:8094", "home.fixture.invalid:8094", "198.51.100.20:8094", "198.51.100.20:51000", "203.0.113.9:8094", "192.168.1.5:8094", "[2001:db8::5]:8094",
                "Your entry", "Public address via STUN", "Guessed from STUN and the port", "Router port mapping", "Host address" }.All(addresses.Contains), "each address and the badge of its source show");
            Check(Present(page, "NetworkAccessDirectAddressGroup_announced") && Present(page, "NetworkAccessDirectAddressGroup_derived") && Present(page, "NetworkAccessDirectAddressGroup_detected"), "each group is its own list");
            await CaptureStateAsync("addresses", "NetworkAccessDirectAddresses");
            server.Candidates = "absent"; Poll();
            await Until(() => Present(page, "NetworkAccessDirectAddressesNone"), "no candidates");
            Check(Text(page, "NetworkAccessDirectAddressesNone").Text == "Not available" && !Present(page, "NetworkAccessDirectAddressGroup_announced"), "an older server that sends no address list shows Not available");
            await CaptureStateAsync("addresses-none", "NetworkAccessDirectAddresses");
            server.Candidates = "announced"; Poll();
            await Until(() => Present(page, "NetworkAccessDirectAddressGroup_announced") && !Present(page, "NetworkAccessDirectAddressGroup_derived"), "one group only");
            Check(!Present(page, "NetworkAccessDirectAddressGroup_detected"), "a group with no address is left out");
            server.Candidates = "all"; Poll();
            await Until(() => Present(page, "NetworkAccessDirectAddressGroup_derived"), "all groups again");

            // The fold: host tuning and listeners start closed and open as a person would.
            Check(AutomationProperties.GetItemStatus(Button(page, "NetworkAccessDirectTuning")) == "collapsed" && !Visible(DiagnosticRow(page, "Knob_SILO_NET_TCP_CONGESTION")),
                "host tuning and listeners start closed");
            Invoke(Button(page, "NetworkAccessDirectTuning")); await Task.Delay(150);
            Check(AutomationProperties.GetItemStatus(Button(page, "NetworkAccessDirectTuning")) == "expanded" && Visible(DiagnosticRow(page, "Knob_SILO_NET_TCP_CONGESTION")) &&
                  AutomationProperties.GetName(Button(page, "NetworkAccessDirectTuning")).StartsWith("Host tuning and listeners", StringComparison.Ordinal), "the fold opens on its button and names itself");
            rendered = Texts(page);
            Check(Lines(page, "Feature_socket_receive_buffer").SequenceEqual(["Host buffer limit reached", "Requested: 32.0 MB; granted: 208.0 KB"]), "requested and granted bytes show as sizes");
            Check(Value(page, "Feature_cap_net_admin") == "Off" && Lines(page, "Feature_cap_net_admin").Count == 0 && Lines(page, "Feature_socket_send_buffer").Contains("NET_ADMIN capability missing"),
                "the NET_ADMIN row stays Off when a buffer needed it and the reason sits on the buffer");
            Check(Texts(page).Contains("Listeners") && Texts(page).Contains("API") && Texts(page).Contains("Jellyfin") && Texts(page).Contains("Audiobookshelf") && Texts(page).Contains("Proxy"), "listeners appear by name");
            Check(Value(page, "Listener_api") == "Congestion control: On" && Value(page, "Listener_jellyfin") == "Congestion control: Fallback" && Value(page, "Listener_abs") == "Congestion control: Off", "listener congestion control states");
            Check(Lines(page, "Listener_jellyfin").SequenceEqual(["Algorithm: requested BBR; active Off", "BBR is not available (ENOENT)", "Send buffer: Capped", "Requested: 32.0 MB; granted: 208.0 KB", "NET_ADMIN capability missing (EPERM)"]), "a listener shows algorithm, reason with errno and its send buffer");
            Check(Lines(page, "Listener_abs").SequenceEqual(["Disabled", "Send buffer: Not needed"]), "a send buffer that needs no increase reads Not needed");
            Check(Texts(page).Contains("Host tuning") && Texts(page).Contains("TCP congestion control") && Texts(page).Contains("TCP send buffer") && Texts(page).Contains("SILO_NET_TCP_CONGESTION"), "host tuning labels carry the variable name underneath");
            Check(Value(page, "Knob_SILO_NET_TCP_CONGESTION") == "Active: BBR" && Lines(page, "Knob_SILO_NET_TCP_CONGESTION").SequenceEqual(["Default: BBR", "Allowed: BBR, Off"]), "an algorithm reads in capitals");
            Check(Value(page, "Knob_SILO_NET_TCP_SEND_BUFFER") == "Active: Off" && Lines(page, "Knob_SILO_NET_TCP_SEND_BUFFER").SequenceEqual(["Default: 32.0 MB", "Requested: lots", "Invalid value; turned off"]), "off reads Off, a size reads as a size, an unparsed request stays as sent");
            Check(Texts(page).Contains("SILO_NET_FUTURE_KNOB_WITH_A_VERY_LONG_NAME_THAT_MUST_WRAP_INSIDE_THE_ROW"), "a variable with no plain name shows by its name alone");
            await Until(() => Present(page, "NetworkAccessDirectPeersTable"), "connected-device table");
            Check(new[] { "Connected devices", "Device", "Account", "Remote address", "Direct since", "Living room television", "Viewer",
                "travel-tablet", "8", "192.0.2.10:41641 to port 8094", "5m ago", "2h ago" }.All(text => Texts(page).Contains(text)),
                "connected devices uses official column wording, names, fallbacks, address and time");
            await CaptureStateAsync("peers", "NetworkAccessDirectPeers");
            server.Peers = "empty";
            Poll();
            await Until(() => Present(page, "NetworkAccessDirectPeersEmpty"), "empty connected devices");
            Check(Text(page, "NetworkAccessDirectPeersEmpty").Text == "No device is connected directly to this server.", "empty peer list uses the official replica-local wording");
            await CaptureStateAsync("peers-empty", "NetworkAccessDirectPeers");
            server.Peers = "error";
            Poll();
            await Until(() => Present(page, "NetworkAccessDirectPeersError"), "connected devices error");
            Check(Text(page, "NetworkAccessDirectPeersError").Text == "The direct connections service is temporarily unavailable.", "peer error shows the server's detail");
            await CaptureStateAsync("peers-error", "NetworkAccessDirectPeers");
            server.Peers = "populated";
            Poll();
            await Until(() => Present(page, "NetworkAccessDirectPeersTable"), "connected devices recovers");
            Check(!Present(page, "NetworkAccessDirectPeersSearch") && !Present(page, "NetworkAccessDirectPeersMore") && !Present(page, "NetworkAccessDirectPeersShowing"),
                "a list of one page has no search field and no Load more");
            Check(Texts(page).Any(t => t.StartsWith("API server · Last checked ", StringComparison.Ordinal)), "the line under Run check names the host and when it was checked");

            // ── More than one page: the count line, the search field, Load more and the requests the server received ──
            server.Peers = "paged"; server.PeerQueries.Clear();
            Poll();
            await Until(() => Present(page, "NetworkAccessDirectPeersMore") && Present(page, "NetworkAccessDirectPeersSearch"), "second page offered");
            await Task.Delay(200);
            Check(Text(page, "NetworkAccessDirectCount").Text == "120 devices connected directly", "the count line follows the live total");
            Check(Text(page, "NetworkAccessDirectPeersShowing").Text == "Showing 50 of 120 devices" && Button(page, "NetworkAccessDirectPeersMore").IsEnabled, "the list says 50 of 120 are shown and offers Load more");
            Check(Visible(TextBox(page, "NetworkAccessDirectPeersSearch")) && Texts(page).Contains("Device 50") && !Texts(page).Contains("Device 51"), "the first page shows 50 devices and the search field is there");
            await CaptureStateAsync("peers-paged", "NetworkAccessDirectPeers");
            var firstPageReads = server.PeerQueries.Count(query => query.Length == 0);
            Invoke(Button(page, "NetworkAccessDirectPeersMore"));
            await Until(() => Texts(page).Contains("Device 100"), "load more appends the next page");
            await Task.Delay(150);
            Check(Texts(page).Contains("Device 1") && Texts(page).Contains("Device 51") && Text(page, "NetworkAccessDirectPeersShowing").Text == "Showing 100 of 120 devices", "Load more keeps the first page and adds the second");
            Check(server.PeerQueries.Count(query => query.Length == 0) == firstPageReads && server.PeerQueries.Count(query => query == "?limit=50&cursor=p2") == 1, "Load more asks for the next cursor and not for the first page again");
            Invoke(Button(page, "NetworkAccessDirectPeersMore"));
            await Until(() => Texts(page).Contains("Device 120"), "the last page");
            await Task.Delay(150);
            Check(!Present(page, "NetworkAccessDirectPeersMore") && !Present(page, "NetworkAccessDirectPeersShowing"), "Load more goes away at the end of the list");
            // A poll reads every loaded page again, in order, from the cursor before it.
            server.PeerQueries.Clear();
            Poll();
            await Until(() => server.PeerQueries.Count >= 3, "poll of the loaded pages");
            Check(server.PeerQueries.ToArray()[..3].SequenceEqual(["", "?limit=50&cursor=p2", "?limit=50&cursor=p3"]), "the poll reads the three loaded pages in order");
            // Search: a query of its own, its matches, no poll of it, and nothing found.
            server.PeerQueries.Clear();
            TextBox(page, "NetworkAccessDirectPeersSearch").Text = "Device 7";
            await Until(() => Controller().State.PeersSearch == "Device 7" && Controller().State.Peers is { Count: > 0 } && Controller().State.PeersTotal == 11, "search results");
            await Task.Delay(150);
            Check(server.PeerQueries.Count(query => query.Contains("q=Device%207")) == 1 && Texts(page).Contains("Device 7") && Texts(page).Contains("Device 79") && !Texts(page).Contains("Device 8") &&
                  Text(page, "NetworkAccessDirectCount").Text == "120 devices connected directly", "a search asks the server for its matches and the count line stays the live one");
            await CaptureStateAsync("peers-search", "NetworkAccessDirectPeers");
            TextBox(page, "NetworkAccessDirectPeersSearch").Text = "zzzz";
            await Until(() => Present(page, "NetworkAccessDirectPeersEmpty"), "no match");
            Check(Text(page, "NetworkAccessDirectPeersEmpty").Text == "No device matches “zzzz”.", "a search with no match says so");
            await CaptureStateAsync("peers-nomatch", "NetworkAccessDirectPeers");
            TextBox(page, "NetworkAccessDirectPeersSearch").Text = "";
            await Until(() => Controller().State.PeersSearch == "" && Present(page, "NetworkAccessDirectPeersTable"), "back to the live list");
            // The older server: its answer is the whole list, it is sent no query, and there is no search and no Load more.
            server.Peers = "old"; server.PeerQueries.Clear();
            page = await Reopen();
            await Until(() => Present(page, "NetworkAccessDirectPeersTable"), "older server's list");
            await Task.Delay(200);
            Check(server.PeerQueries.Count > 0 && server.PeerQueries.All(query => query.Length == 0), "an older server is sent no query");
            Check(!Present(page, "NetworkAccessDirectPeersSearch") && !Present(page, "NetworkAccessDirectPeersMore") && !Present(page, "NetworkAccessDirectCount") && Texts(page).Contains("Living room television"),
                "an older server's list is shown whole with no search, no Load more and no count line");
            await CaptureStateAsync("peers-old", "NetworkAccessDirectPeers");
            server.Peers = "populated";
            page = await Reopen();
            await Until(() => Present(page, "NetworkAccessDirectPeersTable") && Controller().State.Status != null, "section back to its two devices");
            Check(!Texts(page).Any(t => t.StartsWith("web.", StringComparison.Ordinal) || t.StartsWith("configure.", StringComparison.Ordinal)), "no catalog key shows as text");
            Check(!Descendants(page).OfType<TextBlock>().Where(Visible).Any(t => t.FlowDirection != FlowDirection.LeftToRight && Descendants(page).OfType<Grid>().Any(g => AutomationProperties.GetAutomationId(g).StartsWith("NetworkAccessDirect", StringComparison.Ordinal) && IsInside(t, g))),
                "server text is shown left to right");
            Check(CornerShapeChecks.OvalCorners(page).Count == 0, "no element of the loaded section has oval corners: " + string.Join("; ", CornerShapeChecks.OvalCorners(page)));
            await CaptureAsync(outer, "direct-loaded-1440.png");
            Check(Value(page, "Feature_engine") == "Off" && Lines(page, "Feature_engine").SequenceEqual(["Another API server hosts direct connections"]), "the supplied engine stays visible when another API holds the lease");
            Check(Lines(page, "Knob_SILO_NET_DIRECT_UDP_PORT").Contains("Range: 1 to 65535") &&
                Lines(page, "Knob_SILO_NET_DIRECT_RECEIVE_WINDOW").Contains("Range: 4.0 MB to 128.0 MB"), "UDP and receive-window bounds are formatted from the wire response");
            foreach (var width in new[] { 1440, 720 })
            {
                window.AppWindow.ResizeClient(new(width, 900));
                await Task.Delay(200);
                DiagnosticRow(page, "Feature_engine").StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .2 });
                await Task.Delay(250);
                await CaptureAsync(outer, $"direct-engine-{width}.png");
                DiagnosticRow(page, "Knob_SILO_NET_DIRECT_BBR_LOSS").StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .45 });
                await Task.Delay(250);
                await CaptureAsync(outer, $"direct-knobs-{width}.png");
            }
            window.AppWindow.ResizeClient(new(1440, 900));
            Field<ScrollViewer>(page, "_scroller").ChangeView(null, 0, null, true);

            // ── Polling: a failed poll keeps the data, a later one recovers ───
            server.StatusFails = true;
            Poll();
            await Until(() => Present(page, "NetworkAccessDirectStatusError"), "failed poll shows");
            Check(Tile(page, "Direct")[1] == "On" && Present(page, "NetworkAccessDirectAddresses") && Button(page, "NetworkAccessDirectRetry").IsEnabled, "a failed poll keeps the data on screen and offers Retry");
            Check(Text(page, "NetworkAccessDirectStatusError").Text == "Could not read direct connection status.", "the failed poll says the status could not be read");
            await CaptureAsync(outer, "direct-poll-failed-1440.png");
            server.StatusFails = false; server.Marker = "second";
            Invoke(Button(page, "NetworkAccessDirectRetry"));
            await Until(() => !Present(page, "NetworkAccessDirectStatusError"), "retry recovers");
            Check(Controller().State.Polling, "polling continues after a failure");

            // ── Run check: running, refused, unknown, stale ──────────────
            server.RefreshGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = Button(page, "NetworkAccessDirectRunCheck");
            Invoke(run);
            await Until(() => !run.IsEnabled, "Run check busy");
            Check(Descendants(run).OfType<Viewbox>().Any(), "a running check shows the spinner");
            Check(server.Count("GET /api/v2/admin/direct-connections/status?refresh=true") == 1, "Run check requests the refresh once");
            await CaptureAsync(outer, "direct-checking-1440.png");
            server.RefreshGate.SetResult(); server.RefreshGate = null;
            await Until(() => run.IsEnabled && Tile(page, "Direct")[1] == "Degraded", "check result replaces the status");
            Check(!Descendants(run).OfType<Viewbox>().Any() && Texts(page).Any(t => t.Contains("Last checked ", StringComparison.Ordinal)), "the spinner leaves and the new result shows");
            server.Refresh = "refuse";
            Invoke(run);
            await Until(() => Text(page, "NetworkAccessDirectCheckMessage").Visibility == Visibility.Visible, "refused check message");
            Check(Text(page, "NetworkAccessDirectCheckMessage").Text == "Only the acting administrator can run a direct connection check." && Tile(page, "Direct")[1] == "Degraded", "a refused check shows the server's detail and keeps the status");
            await CaptureAsync(outer, "direct-check-refused-1440.png");
            server.Refresh = "unknown";
            var refreshes = server.Count("GET /api/v2/admin/direct-connections/status?refresh=true");
            var reads = server.Count("GET /api/v2/admin/direct-connections/status");
            Invoke(run);
            await Until(() => Text(page, "NetworkAccessDirectCheckMessage").Text.StartsWith("The check request did not finish", StringComparison.Ordinal), "unknown check message");
            await Until(() => server.Count("GET /api/v2/admin/direct-connections/status") > reads, "the state is read again");
            Check(server.Count("GET /api/v2/admin/direct-connections/status?refresh=true") == refreshes + 1, "an unknown outcome is not sent again");
            await CaptureAsync(outer, "direct-check-unknown-1440.png");
            server.Refresh = "ok";
            // A stale answer: the check's answer arrives after the page left.
            server.RefreshGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Invoke(run);
            await Until(() => !run.IsEnabled, "stale check running");
            var staleController = Controller();
            shell.Navigate(new(AdminRoute.Insights));
            await Until(() => inner.Content is AdminInsightsPage, "navigate away during a check");
            server.RefreshGate.SetResult(); server.RefreshGate = null;
            await Task.Delay(200);
            Check(staleController.State.Status == null && !staleController.State.Checking, "a check answered after the page left publishes nothing");
            inner.GoBack();
            await Until(() => inner.Content is AdminNetworkAccessSettingsPage { DirectController.State.Status: not null }, "Back restored the section");
            page = (AdminNetworkAccessSettingsPage)inner.Content;
            await Task.Delay(150);

            // ── Settings: advanced disclosure, toggles, STUN editor ──────
            var advanced = Button(page, "NetworkAccessDirectAdvanced");
            Check(AutomationProperties.GetName(advanced) == "Advanced · 3 settings" && AutomationProperties.GetItemStatus(advanced) == "collapsed", "the advanced row is collapsed and names its three settings");
            Check(!Present(page, "NetworkAccessDirectStun") || !Visible(Stun(page)), "collapsed advanced hides its settings");
            Check(Toggle(page, "NetworkAccessDirectEnabled").IsOn, "the enable switch reflects the saved value");
            Invoke(advanced);
            await Task.Delay(150);
            Check(Visible(Stun(page)) && AutomationProperties.GetItemStatus(advanced) == "expanded", "opening advanced shows Port mapping, STUN servers and Announced endpoints");
            Check(Texts(page).Contains("Port mapping") && Texts(page).Contains("Ask your router to forward the port automatically using UPnP, NAT-PMP, or PCP.") && Texts(page).Contains("STUN servers") &&
                  Texts(page).Contains("Up to 8 servers that tell Silo its public address; with none, Silo uses its defaults.") &&
                  Texts(page).Contains("Announced endpoints") && Texts(page).Contains("Up to 8 extra addresses devices can try, each an IP address or DNS name with the outside port your router or firewall forwards, which can differ from the server’s UDP port."),
                "advanced settings use the official labels and descriptions");
            Check(Stun(page).Text == "stun.fixture.invalid:3478" && Toggle(page, "NetworkAccessDirectPortMapping").IsOn &&
                  string.Join(",", RowTexts(page, "NetworkAccessDirectAnnouncedEndpoints")) == "203.0.113.7:8094,home.fixture.invalid:8094", "the fields start from the saved values");
            await CaptureAsync(outer, "direct-advanced-1440.png");
            Invoke(advanced); await Task.Delay(100);
            Check(!Visible(Stun(page)), "advanced collapses again");

            Toggle(page, "NetworkAccessDirectPortMapping").IsOn = false;
            await Until(() => Controller().State.DirtyKeys.Count == 1, "port mapping staged");
            await Task.Delay(250);
            Check(Visible(Stun(page)) && AutomationProperties.GetItemStatus(advanced) == "expanded", "a staged advanced setting forces the section open");
            Check(Button(page, "NetworkAccessSave").IsEnabled && Texts(page).Any(t => t.StartsWith("1 unsaved change", StringComparison.Ordinal)), "the save bar counts the staged change and offers Save");
            Stun(page).Text = "stun.fixture.invalid";
            await Until(() => !Controller().State.Stun.IsValid, "invalid STUN draft");
            await Task.Delay(100);
            Check(Text(page, "NetworkAccessDirectStunError").Visibility == Visibility.Visible && Text(page, "NetworkAccessDirectStunError").Text.StartsWith("direct_connections.stun_servers requires host:port entries", StringComparison.Ordinal),
                "an invalid STUN list shows the server's message under the list");
            Check(!Button(page, "NetworkAccessSave").IsEnabled && Stun(page).Text == "stun.fixture.invalid" && AutomationProperties.GetItemStatus(Stun(page)) == "invalid", "an invalid STUN entry blocks Save, keeps the typed text and marks its row");
            { var s = Field<ScrollViewer>(page, "_scroller"); s.ChangeView(null, s.ScrollableHeight, null, true); await Task.Delay(200); await CaptureAsync(outer, "direct-stun-invalid-1440.png"); s.ChangeView(null, 0, null, true); await Task.Delay(100); }
            // Two valid entries and an invalid one between them: a comma starts a row, the row of the faulty entry is marked and the others are not.
            Stun(page).Text = "a.fixture.invalid:3478,b.fixture.invalid,c.fixture.invalid:3478";
            await Until(() => RowTexts(page, "NetworkAccessDirectStun").Count == 3 && !Controller().State.Stun.IsValid, "three STUN rows");
            await Task.Delay(150);
            Check(RowTexts(page, "NetworkAccessDirectStun").SequenceEqual(["a.fixture.invalid:3478", "b.fixture.invalid", "c.fixture.invalid:3478"]), "a typed comma moves the next entries to their own rows");
            Check(AutomationProperties.GetItemStatus(Stun(page, 2)) == "invalid" && AutomationProperties.GetItemStatus(Stun(page, 1)) != "invalid" && AutomationProperties.GetItemStatus(Stun(page, 3)) != "invalid" &&
                  Text(page, "NetworkAccessDirectStunError").Visibility == Visibility.Visible, "only the row of the entry the rules refuse is marked, and the message shows");
            Check(AutomationProperties.GetName(Stun(page, 2)) == "STUN servers, entry 2" && AutomationProperties.GetName(Button(page, "NetworkAccessDirectStunRemove_2")).Length > 0, "each row and its Remove button have a name");
            Check(RowTexts(page, "NetworkAccessDirectAnnouncedEndpoints").SequenceEqual(["203.0.113.7:8094", "home.fixture.invalid:8094"]), "the announced endpoints show one entry per row");
            await CaptureStateAsync("stun-rows", "NetworkAccessDirectStun");
            Invoke(Button(page, "NetworkAccessDirectStunRemove_2"));
            await Until(() => Controller().State.Stun.IsValid && RowTexts(page, "NetworkAccessDirectStun").Count == 2, "invalid row removed");
            await Task.Delay(150);
            Check(Button(page, "NetworkAccessSave").IsEnabled && Text(page, "NetworkAccessDirectStunError").Visibility == Visibility.Collapsed, "removing the faulty row clears the message and allows Save");
            Stun(page).Text = string.Join(",", Enumerable.Range(1, 7).Select(i => $"s{i}.fixture.invalid:3478"));
            await Until(() => RowTexts(page, "NetworkAccessDirectStun").Count == 8 && Controller().State.Stun.IsValid, "eight entries valid");
            Check(Text(page, "NetworkAccessDirectStunError").Visibility == Visibility.Collapsed && Button(page, "NetworkAccessSave").IsEnabled && !Button(page, "NetworkAccessDirectStunAdd").IsEnabled,
                "eight entries are accepted and Add stops at eight");
            Stun(page).Text = "s1.fixture.invalid:3478,s8.fixture.invalid:3478";
            // The controller publishes before the queued UI refresh has applied the message.
            await Until(() => Controller().State.Stun.Problem == AdminStunProblem.TooMany &&
                Text(page, "NetworkAccessDirectStunError") is { Visibility: Visibility.Visible, Text.Length: > 0 },
                "too many entries are reported on screen");
            Check(Text(page, "NetworkAccessDirectStunError").Text == "direct_connections.stun_servers accepts at most 8 entries", "nine entries exceed the limit of eight");
            Invoke(Button(page, "NetworkAccessDirectStunRemove_9"));
            await Until(() => Controller().State.Stun.IsValid && RowTexts(page, "NetworkAccessDirectStun").Count == 8, "back to eight");
            await Task.Delay(150);
            Check(Text(page, "NetworkAccessDirectStunError").Visibility == Visibility.Collapsed && Button(page, "NetworkAccessSave").IsEnabled, "removing the ninth entry makes the list valid again");
            Announced(page).Text = "198.51.100.9:8094";
            await Until(() => Controller().State.DirtyKeys.Contains("direct_connections.announced_endpoints"), "announced endpoints staged");
            Check(Controller().State.DirtyKeys.Count == 3, "the announced endpoints join the staged changes like their neighbours");

            Invoke(Button(page, "NetworkAccessDiscard"));
            await Until(() => Controller().State.DirtyKeys.Count == 0, "discard");
            await Task.Delay(250);
            Check(Stun(page).Text == "stun.fixture.invalid:3478" && Toggle(page, "NetworkAccessDirectPortMapping").IsOn &&
                  string.Join(",", RowTexts(page, "NetworkAccessDirectAnnouncedEndpoints")) == "203.0.113.7:8094,home.fixture.invalid:8094", "Discard restores the saved values");

            // After Discard the forced-open reason is gone; open the disclosure as a person would before editing inside it.
            if (AutomationProperties.GetItemStatus(Button(page, "NetworkAccessDirectAdvanced")) != "expanded") { Invoke(Button(page, "NetworkAccessDirectAdvanced")); await Task.Delay(150); }
            // Save sends only the staged keys.
            Toggle(page, "NetworkAccessDirectPortMapping").IsOn = false;
            await Until(() => Controller().State.DirtyKeys.Count == 1, "port mapping staged again"); await Task.Delay(200);
            Stun(page).Text = " STUN2.fixture.invalid:3478 ";
            await Until(() => Controller().State.DirtyKeys.Count == 2, "two staged");
            Invoke(Button(page, "NetworkAccessSave"));
            await Until(() => Controller().State.DirtyKeys.Count == 0 && !Controller().State.Saving, "saved");
            await Task.Delay(250);
            var sent = JsonDocument.Parse(server.Bodies.Last()).RootElement.GetProperty("values");
            Check(sent.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["direct_connections.port_mapping", "direct_connections.stun_servers"]) &&
                  sent.GetProperty("direct_connections.port_mapping").GetString() == "false" && sent.GetProperty("direct_connections.stun_servers").GetString() == "STUN2.fixture.invalid:3478",
                "Save sends exactly the two staged keys, each entry trimmed");
            Check(Stun(page).Text == "stun2.fixture.invalid:3478", "the field shows the server's canonical list after Save");

            // Refused, unknown and stale saves.
            server.Put = "refuse";
            Stun(page).Text = "x";
            await Until(() => Controller().State.Stun.IsValid == false, "invalid before refusal");
            Stun(page).Text = "stun3.fixture.invalid:3478";
            await Until(() => Controller().State.CanSave, "can save");
            Invoke(Button(page, "NetworkAccessSave"));
            await Until(() => Present(page, "NetworkAccessDirectSaveError"), "refusal shown"); await Task.Delay(250);
            Check(Text(page, "NetworkAccessDirectSaveError").Text.StartsWith("direct_connections.stun_servers requires host:port entries", StringComparison.Ordinal) &&
                  Stun(page).Text == "stun3.fixture.invalid:3478" && Button(page, "NetworkAccessSave").IsEnabled,
                "a refused save shows the server's message and keeps the draft ready to correct and retry");
            { var s = Field<ScrollViewer>(page, "_scroller"); s.ChangeView(null, s.ScrollableHeight, null, true); await Task.Delay(200); await CaptureAsync(outer, "direct-save-refused-1440.png"); s.ChangeView(null, 0, null, true); await Task.Delay(100); }
            server.Put = "unknown";
            Invoke(Button(page, "NetworkAccessSave"));
            await Until(() => Controller().State.OutcomeUnknown, "unknown save"); await Task.Delay(250);
            Check(Text(page, "NetworkAccessDirectSaveError").Text == "The save outcome is unknown. Reload and review before saving again." && !Button(page, "NetworkAccessSave").IsEnabled && Button(page, "NetworkAccessDirectSaveReload").IsEnabled,
                "an unknown save outcome blocks further writes and offers Reload");
            var writes = server.Count("PUT /api/v2/admin/settings");
            { var s = Field<ScrollViewer>(page, "_scroller"); s.ChangeView(null, s.ScrollableHeight, null, true); await Task.Delay(200); await CaptureAsync(outer, "direct-save-unknown-1440.png"); s.ChangeView(null, 0, null, true); await Task.Delay(100); }
            server.Put = "ok";
            Invoke(Button(page, "NetworkAccessDirectSaveReload"));
            await Until(() => !Controller().State.OutcomeUnknown && !Controller().State.Loading, "reloaded"); await Task.Delay(250);
            Check(server.Count("PUT /api/v2/admin/settings") == writes && Controller().State.DirtyKeys.Count == 1, "Reload does not write and keeps the draft");
            server.Put = "conflict";
            Invoke(Button(page, "NetworkAccessSave"));
            await Until(() => Controller().State.Conflict, "conflict"); await Task.Delay(250);
            Check(Text(page, "NetworkAccessDirectSaveError").Text == SiloPlayer.Core.Services.Admin.AdminSettingsForm.ConflictMessage, "a stale validator reports a conflict");
            server.Put = "ok";
            Invoke(Button(page, "NetworkAccessDiscard"));
            await Until(() => Controller().State.DirtyKeys.Count == 0, "discard after conflict"); await Task.Delay(250);
            Invoke(Button(page, "NetworkAccessDirectSaveReload"));
            await Until(() => !Controller().State.Conflict, "conflict cleared by reload");

            // Environment-managed settings are read-only with their note and are never sent.
            server.Managed = ["direct_connections.enabled"];
            page = await Reopen();
            await Until(() => Controller().State.Status != null, "section after environment change");
            Check(!Toggle(page, "NetworkAccessDirectEnabled").IsEnabled && Texts(page).Contains("Set by SILO_FIXTURE_ENABLED in the server’s environment."), "a setting the environment sets is read-only and says which variable sets it");
            server.Managed = [];

            // Saving off keeps the section and stops both reads.
            page = await Reopen();
            await Until(() => Controller().State.Status != null, "section before switching off");
            Toggle(page, "NetworkAccessDirectEnabled").IsOn = false;
            await Until(() => Controller().State.DirtyKeys.Count == 1, "enabled staged off"); await Task.Delay(250);
            Check(Present(page, "NetworkAccessDirectGroup") && Visible(Button(page, "NetworkAccessDirectRunCheck")), "the section stays while the unsaved draft exists");
            Invoke(Button(page, "NetworkAccessSave"));
            await Until(() => !Controller().State.DiagnosticsVisible, "diagnostics removed");
            var after = server.Count("GET /api/v2/admin/direct-connections/status");
            var peersAfter = server.Count("GET /api/v2/admin/direct-connections/peers");
            Poll();
            await Task.Delay(300);
            Check(Present(page, "NetworkAccessDirectGroup") && !Present(page, "NetworkAccessDirectPeers") && !Present(page, "NetworkAccessDirectRunCheck") && !Present(page, "NetworkAccessDirectCount") &&
                Present(page, "NetworkAccessDirectTiles") && server.Count("GET /api/v2/admin/direct-connections/status") > after && server.Count("GET /api/v2/admin/direct-connections/peers") == peersAfter,
                "saving off keeps the section and the status polling, and stops the devices and Run check");

            // A failed first settings read leaves the group and Retry visible.
            server.SettingsFail = true;
            page = await Reopen();
            await Until(() => Controller().State.LoadFailure != null, "settings failure");
            await Task.Delay(200);
            Check(Present(page, "NetworkAccessDirectGroup") && !Toggle(page, "NetworkAccessDirectEnabled").IsEnabled &&
                Text(page, "NetworkAccessDirectLoadError").Text == "Could not load the direct connection settings. Retry before editing." &&
                Button(page, "NetworkAccessDirectLoadReload").IsEnabled,
                "initial settings failure leaves Enable disabled and shows the official message and Retry");
            await CaptureStateAsync("load-failed", "NetworkAccessDirectGroup");
            server.SettingsFail = false;
            Invoke(Button(page, "NetworkAccessDirectLoadReload"));
            await Until(() => Controller().State.Loaded && Toggle(page, "NetworkAccessDirectEnabled").IsEnabled, "initial settings Retry recovers");

            // ── A failed re-read, with the section on screen, is visible and has a reload ───────
            server.SettingsFail = false; server.Enabled = "true";
            page = await Reopen();
            await Until(() => Controller().State.Status != null && Controller().State.LoadFailure == null && Present(page, "NetworkAccessDirectGroup"), "section shown");
            server.SettingsFail = true;
            await Controller().ReloadAsync(preserveDraft: true);
            await Until(() => Controller().State.LoadFailure != null && Present(page, "NetworkAccessDirectLoadError"), "re-read failure shown");
            Check(Text(page, "NetworkAccessDirectLoadError").Text == "Could not read the direct connection settings.", "a failed re-read of the settings shows its error");
            server.SettingsFail = false;
            Invoke(Button(page, "NetworkAccessDirectLoadReload"));
            await Until(() => Controller().State.Status != null && Controller().State.LoadFailure == null, "reload recovers");
            Check(!Present(page, "NetworkAccessDirectLoadError") && Present(page, "NetworkAccessDirectGroup"), "Reload brings the section back");

            // ── Layout at the six widths ─────────────────────────────────
            Invoke(Button(page, "NetworkAccessDirectAdvanced"));
            if (AutomationProperties.GetItemStatus(Button(page, "NetworkAccessDirectAdvanced")) != "expanded") Invoke(Button(page, "NetworkAccessDirectAdvanced"));
            foreach (var (width, height) in new[] { (1440, 900), (1280, 800), (1024, 768), (800, 600), (640, 800), (560, 800) })
            {
                window.AppWindow.ResizeClient(new(width, height)); await Task.Delay(350); outer.UpdateLayout();
                var scroller = Field<ScrollViewer>(page, "_scroller");
                scroller.ChangeView(null, 0, null, true); await Task.Delay(100);
                Check(scroller.ExtentWidth <= scroller.ViewportWidth + 1, $"no horizontal scroll overflow at {width}");
                var group = Descendants(page).OfType<FrameworkElement>().Single(e => AutomationProperties.GetAutomationId(e) == "NetworkAccessDirectGroup");
                var left = group.TransformToVisual(page).TransformPoint(new(0, 0)).X;
                var pageWidth = page.ActualWidth;
                foreach (var text in Descendants(group).OfType<TextBlock>().Where(Visible).Where(t => t.ActualWidth > 0))
                {
                    var at = text.TransformToVisual(page).TransformPoint(new(0, 0));
                    var clipped = at.X < -1 || at.X + text.ActualWidth > pageWidth + 1;
                    if (clipped) Check(false, $"text '{Trim(text.Text)}' stays inside the page at {width} ({at.X:0}..{at.X + text.ActualWidth:0} of {pageWidth:0})");
                }
                foreach (var control in Descendants(group).OfType<Control>().Where(c => c.Visibility == Visibility.Visible && c.ActualWidth > 0))
                {
                    var at = control.TransformToVisual(page).TransformPoint(new(0, 0));
                    if (at.X < -1 || at.X + control.ActualWidth > pageWidth + 1) Check(false, $"{control.GetType().Name} '{AutomationProperties.GetAutomationId(control)}' stays inside the page at {width}");
                }
                Check(true, $"every text and control of the section is inside the page at {width}");
                var tileGrid = Descendants(page).OfType<FrameworkElement>().Single(grid => AutomationProperties.GetAutomationId(grid) == "NetworkAccessDirectTiles");
                var tiles = Descendants(tileGrid).OfType<FrameworkElement>().Where(tile => (AutomationProperties.GetAutomationId(tile) ?? "").StartsWith("NetworkAccessDirectTile_", StringComparison.Ordinal)).ToList();
                var columns = tiles.Select(tile => Math.Round(tile.TransformToVisual(tileGrid).TransformPoint(new(0, 0)).X)).Distinct().Count();
                var wanted = tileGrid.ActualWidth >= 640 ? 3 : tileGrid.ActualWidth >= 352 ? 2 : 1;
                Check(tiles.Count == 3 && columns == wanted && tiles.All(tile => tile.ActualWidth >= 144), $"the summary tiles use {wanted} columns of at least 144 DIP at {width} ({tileGrid.ActualWidth:0} wide)");
                Check(Descendants(page).OfType<TextBox>().Where(box => AutomationProperties.GetAutomationId(box).StartsWith("NetworkAccessDirectStun_", StringComparison.Ordinal) && Visible(box)).All(box => box.ActualWidth > 100),
                    $"the address list rows keep their full width at {width}");
                var runButton = Button(page, "NetworkAccessDirectRunCheck");
                Check(runButton.ActualWidth > 60 && runButton.ActualHeight == 32, $"Run check keeps its 32 DIP height and its label at {width}");
                foreach (var row in Descendants(group).OfType<Grid>().Where(g => AutomationProperties.GetAutomationId(g).StartsWith("NetworkAccessDirectFeature_", StringComparison.Ordinal) || AutomationProperties.GetAutomationId(g).StartsWith("NetworkAccessDirectKnob_", StringComparison.Ordinal) || AutomationProperties.GetAutomationId(g).StartsWith("NetworkAccessDirectListener_", StringComparison.Ordinal)))
                {
                    var value = Descendants(row).OfType<TextBlock>().First(t => Visible(t) && t.TextAlignment == TextAlignment.Right && t.Text.Length > 0);
                    Check(value.ActualHeight < 60 || value.Text.Length > 30, $"{AutomationProperties.GetAutomationId(row)} keeps its state on the label line at {width}");
                    var labelBox = row.Children.OfType<StackPanel>().First();
                    Check(labelBox.ActualWidth >= 40 || labelBox.Children.Count == 0, $"{AutomationProperties.GetAutomationId(row)} label is not squeezed at {width}");
                    if (row.Children.OfType<StackPanel>().First().Children.OfType<TextBlock>().FirstOrDefault(t => t.FontFamily?.Source == "Consolas") is { } variable)
                    {
                        var probe = new TextBlock { Text = variable.Text, FontFamily = variable.FontFamily, FontSize = variable.FontSize }; probe.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
                        var lines = Math.Max(1, Math.Ceiling(probe.DesiredSize.Width / Math.Max(1, variable.ActualWidth) - .1));
                        Check(variable.ActualHeight >= lines * 15 - 1, $"{AutomationProperties.GetAutomationId(row)} variable name wraps instead of being cut off at {width} ({lines} lines needed, {variable.ActualHeight:0} high)");
                    }
                }
                var advancedTop = Button(page, "NetworkAccessDirectAdvanced").TransformToVisual(page).TransformPoint(new(0, 0)).Y;
                var enabledTop = Toggle(page, "NetworkAccessDirectEnabled").TransformToVisual(page).TransformPoint(new(0, 0)).Y;
                var runTop = runButton.TransformToVisual(page).TransformPoint(new(0, 0)).Y;
                Check(enabledTop < runTop && runTop < advancedTop, $"the enable row, the diagnostics and the advanced row are in official order at {width}");
                var oval = CornerShapeChecks.OvalCorners(page);
                Check(oval.Count == 0, $"no oval corners at {width}" + (oval.Count > 0 ? ": " + string.Join("; ", oval) : ""));
                if (width is 1440 or 1024 or 800 or 560)
                {
                    await CaptureAsync(outer, $"direct-section-{width}.png");
                    scroller.ChangeView(null, scroller.ScrollableHeight, null, true); await Task.Delay(150);
                    await CaptureAsync(outer, $"direct-section-{width}-bottom.png");
                    scroller.ChangeView(null, scroller.ScrollableHeight / 2, null, true); await Task.Delay(150);
                    await CaptureAsync(outer, $"direct-section-{width}-middle.png");
                    scroller.ChangeView(null, 0, null, true); await Task.Delay(50);
                }
            }
            // The error and check states at the narrowest width.
            server.Refresh = "refuse"; server.StatusFails = true;
            Invoke(Button(page, "NetworkAccessDirectRunCheck"));
            await Until(() => Text(page, "NetworkAccessDirectCheckMessage").Visibility == Visibility.Visible, "refusal at 560");
            Poll();
            await Until(() => Present(page, "NetworkAccessDirectStatusError"), "failed poll at 560");
            await Task.Delay(150);
            await CaptureAsync(outer, "direct-errors-560.png");
            Check(CornerShapeChecks.OvalCorners(page).Count == 0, "no oval corners with the error states shown");
            window.AppWindow.ResizeClient(new(1440, 900)); await Task.Delay(250);
        }
        finally
        {
            if (outer != null) { outer.BackStack.Clear(); outer.ForwardStack.Clear(); outer.Content = null; }
            window.Content = previousContent;
            await Task.Delay(100);
            field.SetValue(null, previous);
        }
        if (Failures.Count > 0) throw new InvalidOperationException("Direct connections fixture failures: " + string.Join("; ", Failures));
    }

    private static string Trim(string text) => text.Length > 40 ? text[..40] + "…" : text;
    private static T Field<T>(object value, string name) => (T)value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(value)!;
    private static bool Visible(UIElement element) { for (DependencyObject? e = element; e != null; e = VisualTreeHelper.GetParent(e)) if (e is UIElement { Visibility: Visibility.Collapsed }) return false; return true; }
    private static string[] Texts(DependencyObject root) => Descendants(root).OfType<TextBlock>().Where(Visible).Select(t => t.Text).ToArray();
    private static bool Present(DependencyObject page, string id) => Descendants(page).OfType<FrameworkElement>().Any(e => AutomationProperties.GetAutomationId(e) == id && Visible(e));
    private static Grid DiagnosticRow(DependencyObject page, string id) => Descendants(page).OfType<Grid>().Single(g => AutomationProperties.GetAutomationId(g) == "NetworkAccessDirect" + id);
    /// <summary>The state or value shown on a row's label line (the first right-aligned text).</summary>
    private static string Value(DependencyObject page, string id) => Descendants(DiagnosticRow(page, id)).OfType<TextBlock>().First(t => t.TextAlignment == TextAlignment.Right).Text;
    /// <summary>The detail lines under a row's value, in order.</summary>
    private static List<string> Lines(DependencyObject page, string id) => Descendants(DiagnosticRow(page, id)).OfType<StackPanel>().Where(p => p.Children.Count > 0 && p.Children.All(c => c is TextBlock { TextAlignment: TextAlignment.Right }))
        .SelectMany(p => p.Children.OfType<TextBlock>()).Select(t => t.Text).ToList();
    /// <summary>The texts of a summary tile in order: its label, its value, then its detail lines.</summary>
    private static List<string> Tile(DependencyObject page, string id) =>
        Texts(Descendants(page).OfType<FrameworkElement>().Single(e => AutomationProperties.GetAutomationId(e) == "NetworkAccessDirectTile_" + id)).ToList();
    private static TextBox Stun(DependencyObject page, int row = 1) => TextBox(page, "NetworkAccessDirectStun_" + row);
    private static TextBox Announced(DependencyObject page, int row = 1) => TextBox(page, "NetworkAccessDirectAnnouncedEndpoints_" + row);
    /// <summary>The texts of an address list's rows, in order.</summary>
    private static List<string> RowTexts(DependencyObject page, string id) =>
        Descendants(page).OfType<TextBox>().Where(box => AutomationProperties.GetAutomationId(box).StartsWith(id + "_", StringComparison.Ordinal)).Select(box => box.Text).ToList();
    private static TextBlock Text(DependencyObject page, string id) => Descendants(page).OfType<TextBlock>().Single(t => AutomationProperties.GetAutomationId(t) == id);
    private static Button Button(DependencyObject page, string id) => Descendants(page).OfType<Button>().Single(c => AutomationProperties.GetAutomationId(c) == id);
    private static ToggleSwitch Toggle(DependencyObject page, string id) => Descendants(page).OfType<ToggleSwitch>().Single(c => AutomationProperties.GetAutomationId(c) == id);
    private static TextBox TextBox(DependencyObject page, string id) => Descendants(page).OfType<TextBox>().Single(c => AutomationProperties.GetAutomationId(c) == id);
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static bool IsInside(DependencyObject element, DependencyObject ancestor)
    {
        for (var current = element; current != null; current = VisualTreeHelper.GetParent(current)) if (ReferenceEquals(current, ancestor)) return true;
        return false;
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, index))) yield return child;
    }
    private static async Task CaptureAsync(FrameworkElement element, string name)
    {
        element.UpdateLayout(); await Task.Delay(60);
        var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(element);
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, name + " rendered");
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, (await bitmap.GetPixelsAsync()).ToArray());
        await encoder.FlushAsync();
    }
}
