using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using Windows.Graphics.Imaging;
using Windows.Storage;

/// <summary>
/// Settings → Sign-in → "Access groups from provider groups" against official Silo Server a55887d31 (#5824): every visible state of the section, its own Save and Discard, the
/// confirmation that turns the rules off, a stale or refused save, the hand-over dialog, and a server that predates the feature (no section, no request to the new routes).
/// Own synthetic server, synthetic names only; every write is counted and its If-Match and body read back. Captures at 1440 and 560.
/// </summary>
internal static class AdminSignInGroupMappingNativeFixture
{
    private const string Prefix = "SignInGroupMapping", Root = "/api/v2/admin/plugins/installations/3/group-mapping";

    private sealed class Server : HttpMessageHandler
    {
        internal readonly List<(string Match, string Body)> Puts = [];
        internal readonly List<string> Adopts = [], GroupRuleReads = [];
        internal readonly Dictionary<string, TaskCompletionSource> Gates = [];
        internal int CapabilityReads, AccountReads;
        internal bool CapabilityOn = true, CapabilityMissing, FailMapping, Supported = true, ProviderActive = true, MoreAccounts, NoAccounts;
        internal string State = "on", Source = "groups", CurrentSource = "groups", Fallback = "2", PutDetail = "", AdoptDetail = "";
        internal int PutStatus = 200, AdoptStatus = 200, Version = 1, Pinned = 3, Managed = 4;
        internal readonly List<(string Id, string Name, string Access)> Rules = [("admins", "Admins", "3")];

        internal string Etag => "\"gm-" + Version + "\"";
        internal void Reset()
        {
            CapabilityOn = true; CapabilityMissing = false; FailMapping = false; Supported = true; ProviderActive = true; MoreAccounts = false; NoAccounts = false;
            State = "on"; Source = CurrentSource = "groups"; Fallback = "2"; PutStatus = AdoptStatus = 200; Pinned = 3; Managed = 4; Puts.Clear(); Adopts.Clear();
            Rules.Clear(); Rules.Add(("admins", "Admins", "3"));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath; var key = request.Method + " " + path; var write = request.Method != HttpMethod.Get;
            if (path.Contains("/group-mapping") || path.Contains("/access-groups")) lock (GroupRuleReads) GroupRuleReads.Add(key);
            var body = write && request.Content != null ? await request.Content.ReadAsStringAsync(ct) : "";
            if (Gates.TryGetValue(key, out var gate)) await gate.Task;
            if (path == "/api/v2/admin/plugins/capabilities")
            {
                CapabilityReads++;
                return CapabilityMissing ? Problem(HttpStatusCode.NotFound, "not_found", "") : Reply(new { group_mapping = CapabilityOn });
            }
            if (path == Root && request.Method == HttpMethod.Put)
            {
                Puts.Add((string.Join(",", request.Headers.IfMatch), body));
                if (PutStatus != 200) return Problem((HttpStatusCode)PutStatus, PutStatus == 412 ? "precondition_failed" : "conflict", PutDetail);
                using var document = JsonDocument.Parse(body); var root = document.RootElement;
                State = root.GetProperty("enabled").GetBoolean() ? "on" : "off"; Fallback = root.GetProperty("fallback_access_group_id").GetString() ?? ""; Source = root.GetProperty("source").GetString() ?? "";
                Rules.Clear(); foreach (var rule in root.GetProperty("rules").EnumerateArray()) Rules.Add((rule.GetProperty("provider_group_id").GetString() ?? "", rule.GetProperty("provider_group_name").GetString() ?? "", rule.GetProperty("access_group_id").GetString() ?? ""));
                Version++;
                return Reply(Mapping(), Etag);
            }
            if (path == Root + "/adopt")
            {
                Adopts.Add(body);
                if (AdoptStatus != 200) return Problem((HttpStatusCode)AdoptStatus, "conflict", AdoptDetail);
                using var document = JsonDocument.Parse(body); var count = document.RootElement.GetProperty("user_ids").GetArrayLength(); Pinned = Math.Max(0, Pinned - count);
                return Reply(new { adopted = count });
            }
            if (write) return new(HttpStatusCode.NoContent);
            if (path == Root) return FailMapping ? Problem(HttpStatusCode.InternalServerError, "internal", "") : Reply(Mapping(), Etag);
            if (path == Root + "/accounts") return Accounts(request.RequestUri.Query);
            object data = path switch
            {
                "/api/v2/admin/access-groups" => new { items = new[] { new { id = "2", name = "Everyone" }, new { id = "3", name = "Staff" } }, page = new { has_more = false } },
                "/api/v2/auth/external-sign-in/capabilities" => new { available = true, break_glass = true, connection_test = true, live_provider_changes = true },
                "/api/v2/admin/plugins/installations" => new { items = Installations() },
                "/api/v2/admin/users" => new { items = new[] { new { id = "1", username = "synthetic-admin", role = "admin", enabled = true, is_owner = true, break_glass = true, password_login = true } }, page = new { has_more = false } },
                "/api/v2/admin/users/1" => new { id = "1", username = "synthetic-admin", role = "admin", enabled = true, is_owner = true, break_glass = true, password_login = true },
                "/api/v2/admin/settings/effective" => new Dictionary<string, string> { ["auth.local_password_login"] = "true", ["signup.enabled"] = "false", ["password_reset.self_service_enabled"] = "false", ["auth.email_auto_match"] = "false", ["auth.user_api_keys"] = "false", ["server.public_url"] = "https://fixture.invalid" },
                "/api/v2/admin/settings/sensitive-status" => new { configured = Array.Empty<string>(), managed_by_env = Array.Empty<string>() },
                "/api/v2/admin/settings/restart-keys" => new { keys = Array.Empty<string>(), prefixes = Array.Empty<string>() },
                "/api/v2/admin/server/status" => new { restart_required = false, restart_mark_count = 0, restart_requested = false },
                "/api/v2/admin/system/build" => new { display = "synthetic", available = true, build_number = 1 },
                _ => new { },
            };
            return Reply(data);
        }

        private object Mapping() => new
        {
            supported = Supported, provider_active = ProviderActive, state = State, fallback_access_group_id = Fallback == "" ? null : Fallback, source = Source, current_source = CurrentSource,
            rules = Rules.Select(r => new { provider_group_id = r.Id, provider_group_name = r.Name, access_group_id = r.Access }).ToArray(),
            seen_groups = new[] { new { id = "admins", name = "Admins", accounts = 4, last_seen_at = "2026-01-01T00:00:00Z" }, new { id = "ops-team", name = "Operations", accounts = 1, last_seen_at = (string?)null } },
            managed_accounts = Managed, pinned_accounts = Pinned,
        };

        private HttpResponseMessage Accounts(string query)
        {
            AccountReads++;
            var next = query.Contains("cursor=c1", StringComparison.Ordinal);
            var ids = NoAccounts ? [] : MoreAccounts ? next ? new[] { 3 } : [1, 2] : new[] { 1, 2, 3 };
            var items = ids.Select(i => new
            {
                id = i.ToString(), username = i == 2 ? "a-synthetic-account-with-a-rather-long-name-to-check-that-wrapping-stays-inside-the-dialog" : "synthetic-user-" + i, access_group_id = i == 3 ? (string?)null : "3", pinned = true,
                groups = i == 3 ? null : new[] { new { id = "admins", name = "Admins" }, new { id = "ops-team", name = "Operations" } }, groups_seen_at = (string?)null, expected_access_group_id = i == 1 ? "2" : (string?)null, reason = "pinned",
            }).ToArray();
            var more = MoreAccounts && !next;
            return Reply(new { items, page = more ? new { has_more = true, next_cursor = (string?)"c1" } : new { has_more = false, next_cursor = (string?)null } });
        }

        private static JsonObject Install(string id, string pluginId, string mode, string name, bool bindingEnabled, bool withSchema)
        {
            var capability = new JsonObject { ["id"] = "cap" + id, ["type"] = "auth_provider.v1", ["sign_in_mode"] = mode, ["display_name"] = name, ["metadata"] = new JsonObject(), ["callback_url"] = mode == "oauth" ? "https://fixture.invalid/api/v2/auth/oauth/" + id + "/callback" : null, ["post_logout_redirect_url"] = mode == "oauth" ? "https://fixture.invalid/login" : null };
            var binding = new JsonObject { ["capability_id"] = "cap" + id, ["enabled"] = bindingEnabled, ["display_order"] = 1, ["auto_provision"] = true, ["default_login"] = false, ["callback_url"] = "", ["post_logout_redirect_url"] = "", ["callback_mode"] = "installation", ["callback_pending"] = false };
            var schemas = new JsonArray(); var configs = new JsonArray();
            if (withSchema)
            {
                schemas.Add(new JsonObject
                {
                    ["key"] = "oidc", ["title"] = "Provider", ["description"] = "Provider entry", ["required"] = true, ["json_schema"] = "{\"type\":\"object\",\"properties\":{\"issuer\":{\"type\":\"string\"}}}",
                    ["admin_form"] = new JsonObject { ["fields"] = new JsonArray(new JsonObject { ["key"] = "issuer", ["label"] = "Issuer URL", ["control"] = "TEXT", ["required"] = true, ["secret"] = false, ["multiline"] = false, ["placeholder"] = "", ["description"] = "Issuer help", ["options"] = new JsonArray(), ["rows"] = 0, ["show_when"] = new JsonArray() }), ["sections"] = new JsonArray() },
                });
                configs.Add(new JsonObject { ["key"] = "oidc", ["value"] = new JsonObject { ["issuer"] = "https://issuer.invalid" }, ["configured_secrets"] = new JsonArray() });
            }
            return new JsonObject { ["id"] = id, ["plugin_id"] = pluginId, ["enabled"] = true, ["capabilities"] = new JsonArray(capability), ["auth_bindings"] = new JsonArray(binding), ["global_config_schema"] = schemas, ["global_configs"] = configs };
        }
        private static object Installations() => new[] { Install("3", "fixture-oidc", "oauth", "Fixture OIDC", true, true), Install("7", "tailnet", "network", "Tailnet", true, false) };

        private static HttpResponseMessage Problem(HttpStatusCode status, string type, string detail) => new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { type = "https://siloserver.org/docs/api/v2/problems/" + type, status = (int)status, detail }), Encoding.UTF8, "application/problem+json"),
        };
        private static HttpResponseMessage Reply(object data, string? etag = null)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json") };
            response.Headers.ETag = new(etag ?? "\"synthetic-1\""); return response;
        }
    }

    internal static async Task RunAsync(Window window)
    {
        var server = new Server(); using var http = new HttpClient(server);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client)); auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" }); auth.SelectProfile("p1", null, new Profile { Id = "p1", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth);
        var navigation = new NavigationService();
        var collection = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(authority).AddSingleton(new AdminMonitorApi(client)).AddSingleton(navigation).AddSingleton(new ToastService()).AddSingleton(new SettingsService(Program.ResultDirectory));
        typeof(SiloPlayer.App).Assembly.GetType("SiloPlayer.Services.AdminConfigureServices")!.GetMethod("Add", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(null, [collection]);
        (typeof(SiloPlayer.App).Assembly.GetType("SiloPlayer.Views.Admin.AdminSignInSecurityRegistration") ?? throw new InvalidOperationException("Missing registration")).GetMethod("AddAdminSignInSecurity")!.Invoke(null, [collection]);
        await using var services = collection.BuildServiceProvider();
        var globals = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var priorServices = globals.GetValue(null); var priorContent = window.Content; var outer = new Frame(); var visited = new List<FrameworkElement>();
        try
        {
            globals.SetValue(null, services); window.Content = outer; navigation.Frame = outer; window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 900));
            outer.NavigationFailed += (_, e) => Program.Log("NAVFAIL " + e.SourcePageType.Name + ": " + e.Exception);
            new ThemeService(new SettingsService(Program.ResultDirectory), new SettingsApi(client)).ApplyTheme("midnight-cinema");
            Program.Log("BLOCK access groups from provider groups");

            // ── A server that predates the feature: no section, no error, and nothing asked of the new routes ──
            foreach (var missing in new[] { true, false })
            {
                server.Reset(); server.CapabilityMissing = missing; server.CapabilityOn = false; server.CapabilityReads = 0; server.GroupRuleReads.Clear();
                var older = await OpenPage(outer, visited);
                await Until(() => Controller(older).Loaded && Descendants(older).OfType<RadioButtons>().Any());
                await Task.Delay(300);
                Check(!Descendants(older).Any(d => Id(d).StartsWith(Prefix)), "an older server (" + (missing ? "404" : "flag off") + ") draws no group-rule section");
                Check(server.GroupRuleReads.Count == 0 && server.CapabilityReads == 1, "an older server (" + (missing ? "404" : "flag off") + ") is asked once for its capabilities and never for the new routes");
                Check(Controller(older).ProviderError == null && !Controller(older).GroupMapping.Available, "an older server shows no error");
            }

            // ── Loading ──
            server.Reset();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); server.Gates["GET " + Root] = gate;
            var page = await OpenPage(outer, visited);
            await Until(() => Descendants(page).Any(d => Id(d) == Prefix + "Loading"));
            Check(Controller(page).Loaded && Descendants(page).OfType<RadioButtons>().Any(), "the rest of the page is drawn while the rules are read");
            await CaptureBoth(window, outer, page, "loading", () => Section(page));
            server.Gates.Remove("GET " + Root); gate.SetResult();
            await Ready(page);

            // ── Rules on: order, enabled rules, nothing dirty ──
            // Ready observes new controls before WinUI necessarily arranges
            // them. Measure the actual positions only after all rows have size.
            string[] orderIds = ["Enabled", "Fallback", "RuleGroup_0", "Add", "Choose", "Save"];
            await Until(() => orderIds.All(id => Descendants(page).OfType<FrameworkElement>()
                .Any(row => Id(row) == Prefix + id && row.IsLoaded && row.ActualHeight > 0)));
            var section = Section(page);
            var order = orderIds.Select(id => Y(section, Find<FrameworkElement>(page, Prefix + id))).ToArray();
            Check(order.SequenceEqual(order.OrderBy(y => y)) && order.Distinct().Count() == order.Length, "the section's rows are in the official order: " + string.Join(", ", order.Select(y => y.ToString("F0"))));
            var network = Descendants(page).OfType<TextBlock>().FirstOrDefault(t => t.Text.Contains("Tailnet", StringComparison.Ordinal));
            Check(network == null || Y(page, network) > Y(page, section), "the section comes before the network sign-in");
            Check(HasText(section, "Access groups from provider groups") && HasTextContaining(section, "Put people in an access group based on the groups Fixture OIDC reports for them."), "the section's title and description are the official words");
            Check(HasText(section, "Set access groups from groups") && HasText(section, "Fallback group") && HasText(section, "Rules") && HasText(section, "Accounts"), "each row has the official label");
            Check(HasTextContaining(section, "The first rule whose group a person is in picks their access group. Group IDs must match exactly."), "the rules' help is the official sentence");
            Check(HasText(section, "4 accounts follow these rules.") && Find<TextBlock>(page, Prefix + "Pinned").Text == "3 linked accounts keep the group an administrator set.", "the managed and pinned counts are drawn with their plurals");
            var enabled = Find<ToggleSwitch>(page, Prefix + "Enabled"); var fallback = Find<ComboBox>(page, Prefix + "Fallback");
            Check(enabled.IsOn && enabled.IsEnabled && SelectedTag(fallback) == "2", "the rules are on with the fallback group chosen");
            Check(!Find<Button>(page, Prefix + "Save").IsEnabled && !Find<Button>(page, Prefix + "Discard").IsEnabled && Find<TextBlock>(page, Prefix + "Pinned").Visibility == Visibility.Visible, "Save and Discard start off");
            Check(Box(page, 0).Text == "admins" && SelectedTag(Access(page, 0)) == "3", "the saved rule is drawn with its group and access group");
            Check(!Find<Button>(page, Prefix + "Up_0").IsEnabled && !Find<Button>(page, Prefix + "Down_0").IsEnabled && Find<Button>(page, Prefix + "Remove_0").IsEnabled, "a single rule has nowhere to move");
            Check(Find<Button>(page, Prefix + "Choose").IsEnabled && !Descendants(page).Any(d => Id(d) == Prefix + "ProviderOff" && d is UIElement { Visibility: Visibility.Visible }), "choosing accounts is offered and the provider-off line is hidden");
            Check(await Quiet(page, 500), "an idle page does not draw the section again");
            NoOverflow(section, "rules on");
            await CaptureBoth(window, outer, page, "rules", () => Section(page));

            // ── Typing is not a redraw; the section saves on its own buttons ──
            var builds = Builds(page); var box = Box(page, 0);
            await TypeInto(page, box, "admins2");
            Check(ReferenceEquals(box, Box(page, 0)) && Builds(page) == builds && Controller(page).GroupMapping.Draft!.Rules[0].ProviderGroupId == "admins2", "typing in a rule's box keeps the box and draws nothing again");
            await Until(() => Find<Button>(page, Prefix + "Save").IsEnabled && Find<Button>(page, Prefix + "Discard").IsEnabled);
            Check(Controller(page).DirtyCount == 0, "an edit to the rules leaves the page's dirty count at zero");
            Check(!Buttons(page).Any(b => Id(b) == "SignInSave" && b.ActualHeight > 0), "an edit to the rules does not show the page's own save bar");
            Click(page, Prefix + "Discard");
            await Until(() => Controller(page).GroupMapping.Draft!.Rules[0].ProviderGroupId == "admins" && !Find<Button>(page, Prefix + "Save").IsEnabled && Box(page, 0).Text == "admins");
            Check(server.Puts.Count == 0, "Discard sends nothing");

            // ── Add a rule: incomplete until it has a group and an access group; then one save with the read's tag ──
            await ClickWhenReady(page, Prefix + "Add");
            await Until(() => Descendants(page).Any(d => Id(d) == Prefix + "RuleGroup_1"));
            Check(!Find<Button>(page, Prefix + "Save").IsEnabled, "a rule without a group or an access group cannot be saved");
            await TypeInto(page, Box(page, 1), "ops-team");
            Check(!Find<Button>(page, Prefix + "Save").IsEnabled, "a rule without an access group still cannot be saved");
            Pick(Access(page, 1), "2");
            await Until(() => Find<Button>(page, Prefix + "Save").IsEnabled);
            Check(Find<Button>(page, Prefix + "Up_1").IsEnabled && !Find<Button>(page, Prefix + "Down_1").IsEnabled && !Find<Button>(page, Prefix + "Up_0").IsEnabled && Find<Button>(page, Prefix + "Down_0").IsEnabled, "the first rule cannot move up and the last cannot move down");
            await CaptureBoth(window, outer, page, "edited", () => Section(page));
            Click(page, Prefix + "Up_1");
            await Until(() => Controller(page).GroupMapping.Draft!.Rules[0].ProviderGroupId == "ops-team" && Box(page, 0).Text == "ops-team");
            Click(page, Prefix + "Down_0");
            await Until(() => Controller(page).GroupMapping.Draft!.Rules[0].ProviderGroupId == "admins" && Box(page, 0).Text == "admins");
            var tag = Controller(page).GroupMapping.SaveTag;
            Click(page, Prefix + "Save");
            await Until(() => server.Puts.Count == 1 && Find<ContentControl>(page, Prefix + "Feedback").Visibility == Visibility.Visible && Controller(page).GroupMapping.Saving == false);
            Check(server.Puts[0].Match == tag && tag == "\"gm-1\"", "a save sends If-Match with the tag of the read the draft started from: " + server.Puts[0].Match);
            using (var sent = JsonDocument.Parse(server.Puts[0].Body))
            {
                var rules = sent.RootElement.GetProperty("rules").EnumerateArray().ToArray();
                Check(sent.RootElement.GetProperty("enabled").GetBoolean() && sent.RootElement.GetProperty("fallback_access_group_id").GetString() == "2" && sent.RootElement.GetProperty("source").GetString() == "groups", "the body carries the switch, the fallback and the source");
                Check(rules.Length == 2 && rules[0].GetProperty("provider_group_id").GetString() == "admins" && rules[0].GetProperty("provider_group_name").GetString() == "Admins" && rules[0].GetProperty("access_group_id").GetString() == "3" &&
                    rules[1].GetProperty("provider_group_id").GetString() == "ops-team" && rules[1].GetProperty("provider_group_name").GetString() == "Operations" && rules[1].GetProperty("access_group_id").GetString() == "2", "the rules go in order, each with its group, its seen name and its access group");
            }
            Check(Feedback(page) == "Saved." && !Find<Button>(page, Prefix + "Save").IsEnabled, "a saved answer says Saved. and Save is off again");
            await Task.Delay(300);
            Check(server.Puts.Count == 1, "a save is sent once");
            await CaptureBoth(window, outer, page, "saved", () => Section(page));

            // ── Turning the rules off asks first ──
            enabled = Find<ToggleSwitch>(page, Prefix + "Enabled"); enabled.IsOn = false;
            await Until(() => Find<Button>(page, Prefix + "Save").IsEnabled);
            var ask = await ClickForDialog(page, Prefix + "Save");
            Check((ask.Title?.ToString() ?? "") == "Turn off group rules?", "turning the rules off asks with the official title: " + ask.Title);
            await Until(() => HasTextContaining(ask, "4 accounts move to Everyone now."));
            Check(server.Puts.Count == 1, "nothing is sent before the answer");
            await CaptureDialogBoth(window, ask, "turnoff");
            Decline(ask); await Until(() => !ask.IsLoaded);
            Check(server.Puts.Count == 1 && Find<Button>(page, Prefix + "Save").IsEnabled && !Find<ToggleSwitch>(page, Prefix + "Enabled").IsOn, "declining sends nothing and keeps the draft");
            var confirm = await ClickForDialog(page, Prefix + "Save"); Primary(confirm);
            await Until(() => !confirm.IsLoaded && server.Puts.Count == 2 && !Controller(page).GroupMapping.Saving);
            using (var off = JsonDocument.Parse(server.Puts[1].Body)) Check(!off.RootElement.GetProperty("enabled").GetBoolean(), "confirming sends enabled false once");
            Check(server.Puts[1].Match == "\"gm-2\"", "the second save carries the tag of the second read: " + server.Puts[1].Match);
            await Until(() => Feedback(page) == "Saved." && !Find<ToggleSwitch>(page, Prefix + "Enabled").IsOn && Find<ToggleSwitch>(page, Prefix + "Enabled").IsEnabled);

            // ── A refused save shows the server's own message, is not retried, and keeps the draft ──
            server.PutStatus = 412; server.PutDetail = "Someone else changed these rules after you opened them. Reload and try again.";
            Find<ToggleSwitch>(page, Prefix + "Enabled").IsOn = true;
            await Until(() => Find<Button>(page, Prefix + "Save").IsEnabled);
            Click(page, Prefix + "Save");
            await Until(() => server.Puts.Count == 3 && Feedback(page) == server.PutDetail);
            await Task.Delay(300);
            Check(server.Puts.Count == 3 && Find<ToggleSwitch>(page, Prefix + "Enabled").IsOn && Find<Button>(page, Prefix + "Save").IsEnabled, "a refused save is sent once and keeps the draft");
            await Until(() => Find<ContentControl>(page, Prefix + "Feedback").FocusState != FocusState.Unfocused); Check(true, "focus moves to the failure sentence");
            await CaptureBoth(window, outer, page, "error", () => Section(page));
            server.PutStatus = 200; Click(page, Prefix + "Discard");
            await Until(() => !Find<ToggleSwitch>(page, Prefix + "Enabled").IsOn && Feedback(page) == "");

            // ── The hand-over dialog ──
            server.Reset(); server.MoreAccounts = true;
            page = await OpenPage(outer, visited); await Ready(page);
            await ClickWhenReady(page, Prefix + "Choose");
            var adopt = await Dialog(page);
            await Until(() => Descendants(adopt).OfType<CheckBox>().Count() == 2 && Descendants(adopt).OfType<Button>().Any(b => Id(b) == Prefix + "AdoptMore" && b.Visibility == Visibility.Visible));
            Check((adopt.Title?.ToString() ?? "") == "Hand accounts to the group rules" && HasTextContaining(adopt, "These linked accounts keep the access group an administrator set. The ones you choose follow the rules from now on."), "the hand-over dialog has the official title and description");
            Check(Descendants(adopt).OfType<CheckBox>().All(c => c.IsChecked != true), "nothing starts ticked");
            var action = Find<Button>(adopt, Prefix + "AdoptAction");
            Check(!action.IsEnabled && (action.Content?.ToString() ?? "") == "Hand over 0 accounts", "the hand-over button is off until an account is ticked: " + action.Content);
            Check(HasTextContaining(adopt, "Now Staff · rules give Everyone") && HasTextContaining(adopt, "Now no group · rules give not known yet") == false, "a listed account says what it has and what the rules give");
            Click(adopt, Prefix + "AdoptMore");
            await Until(() => Descendants(adopt).OfType<CheckBox>().Count() == 3 && !Descendants(adopt).OfType<Button>().Any(b => Id(b) == Prefix + "AdoptMore" && b.Visibility == Visibility.Visible));
            Check(HasTextContaining(adopt, "Now no group · rules give not known yet") && HasTextContaining(adopt, "No groups reported yet") && HasTextContaining(adopt, "Admins, Operations"), "an account the provider never reported on says so");
            Check(server.AccountReads == 2, "the list is read a page at a time");
            Find<CheckBox>(adopt, Prefix + "Adopt_1").IsChecked = true; Find<CheckBox>(adopt, Prefix + "Adopt_3").IsChecked = true;
            await Until(() => Find<Button>(adopt, Prefix + "AdoptAction").IsEnabled && (Find<Button>(adopt, Prefix + "AdoptAction").Content?.ToString() ?? "") == "Hand over 2 accounts");
            await CaptureDialogBoth(window, adopt, "adopt");
            server.AdoptStatus = 409; server.AdoptDetail = "The rules are being turned off right now.";
            Click(adopt, Prefix + "AdoptAction");
            await Until(() => Find<TextBlock>(adopt, Prefix + "AdoptError").Visibility == Visibility.Visible && Find<TextBlock>(adopt, Prefix + "AdoptError").Text == server.AdoptDetail);
            Check(adopt.IsLoaded && server.Adopts.Count == 1 && Find<Button>(adopt, Prefix + "AdoptAction").IsEnabled, "a refused hand-over says why, stays open and can be tried again");
            await CaptureDialogBoth(window, adopt, "adopt-error");
            server.AdoptStatus = 200; Click(adopt, Prefix + "AdoptAction");
            await Until(() => !adopt.IsLoaded && server.Adopts.Count == 2);
            using (var handed = JsonDocument.Parse(server.Adopts[1])) Check(handed.RootElement.GetProperty("user_ids").EnumerateArray().Select(e => e.GetString()).SequenceEqual(["1", "3"]), "the chosen accounts are sent in order");
            await Until(() => Find<TextBlock>(page, Prefix + "Pinned").Text == "1 linked account keeps the group an administrator set.");
            server.NoAccounts = true; server.MoreAccounts = false;
            await ClickWhenReady(page, Prefix + "Choose");
            var none = await Dialog(page);
            await Until(() => Descendants(none).OfType<TextBlock>().Any(t => Id(t) == Prefix + "AdoptNone" && t.Visibility == Visibility.Visible));
            Check(HasText(none, "Every linked account already follows the rules.") && !Find<Button>(none, Prefix + "AdoptAction").IsEnabled, "a list with nobody in it says every account already follows the rules");
            await CaptureDialogBoth(window, none, "adopt-none");
            Click(none, Prefix + "AdoptCancel"); await Until(() => !none.IsLoaded);

            // ── Each other state ──
            server.Reset(); server.Rules.Clear();
            page = await OpenPage(outer, visited); await Ready(page);
            Check(HasText(Section(page), "No rules yet, so every account the rules manage gets the fallback group.") && Descendants(page).Any(d => Id(d) == Prefix + "NoRules"), "no rules says what that means");
            await CaptureBoth(window, outer, page, "empty", () => Section(page));

            server.Reset(); server.State = "off"; server.ProviderActive = false;
            page = await OpenPage(outer, visited); await Ready(page);
            Check(!Find<ToggleSwitch>(page, Prefix + "Enabled").IsEnabled && !Find<ToggleSwitch>(page, Prefix + "Enabled").IsOn && Find<TextBlock>(page, Prefix + "ProviderOff").Visibility == Visibility.Visible && Find<TextBlock>(page, Prefix + "ProviderOff").Text == "Turn on Fixture OIDC above first.", "with the provider off the switch is locked and says to turn the provider on");
            await CaptureBoth(window, outer, page, "provider-off", () => Section(page));

            server.Reset(); server.State = "releasing";
            page = await OpenPage(outer, visited); await Ready(page);
            Check(!Find<ToggleSwitch>(page, Prefix + "Enabled").IsEnabled && Find<UIElement>(page, Prefix + "Releasing").Visibility == Visibility.Visible && HasText(Section(page), "Moving accounts to the fallback group…"), "while accounts move to the fallback group the switch is locked and says so");
            await CaptureBoth(window, outer, page, "releasing", () => Section(page));

            server.Reset(); server.Source = "groups"; server.CurrentSource = "roles";
            page = await OpenPage(outer, visited); await Ready(page);
            Check(Descendants(page).OfType<TextBlock>().Any(t => Id(t) == Prefix + "SourceChanged" && t.Text.StartsWith("Fixture OIDC now reports groups from a different source")) && !Find<Button>(page, Prefix + "Save").IsEnabled, "a changed source is noticed and nothing is dirty");
            await CaptureBoth(window, outer, page, "source-changed", () => Section(page));
            Click(page, Prefix + "UseSource");
            await Until(() => Find<Button>(page, Prefix + "Save").IsEnabled && !Descendants(page).Any(d => Id(d) == Prefix + "SourceChanged"));
            Click(page, Prefix + "Save");
            await Until(() => server.Puts.Count == 1 && Feedback(page) == "Saved.");
            using (var source = JsonDocument.Parse(server.Puts[0].Body)) Check(source.RootElement.GetProperty("source").GetString() == "roles", "using the new source sends it");

            server.Reset(); server.Supported = false;
            page = await OpenPage(outer, visited); await Until(() => Descendants(page).Any(d => Id(d) == Prefix + "Unsupported"));
            Check(Find<TextBlock>(page, Prefix + "Unsupported").Text == "Fixture OIDC doesn’t report the groups people are in. Update its plugin to a release that does to set access groups from them." && !Descendants(page).Any(d => Id(d) == Prefix + "Save"), "a provider that reports no groups says so and offers nothing to edit");
            await CaptureBoth(window, outer, page, "unsupported", () => Section(page));

            server.Reset(); server.FailMapping = true;
            page = await OpenPage(outer, visited); await Until(() => Descendants(page).Any(d => Id(d) == Prefix + "LoadFailed"));
            Check(Find<TextBlock>(page, Prefix + "LoadFailed").Text == "Couldn’t load the group rules. Reload the page to try again." && Controller(page).Loaded && Controller(page).ProviderError == null, "a failed read says so and leaves the rest of the page alone");
            await CaptureBoth(window, outer, page, "load-failed", () => Section(page));

            // ── Right to left: a machine id still reads left to right ──
            server.Reset(); outer.FlowDirection = FlowDirection.RightToLeft;
            page = await OpenPage(outer, visited); await Ready(page);
            Check(Box(page, 0).FlowDirection == FlowDirection.LeftToRight, "a provider group id reads left to right on a right-to-left page");
            outer.FlowDirection = FlowDirection.LeftToRight;
            Program.Log("BLOCK end access groups from provider groups");
        }
        finally
        {
            if (outer.XamlRoot != null) foreach (var dialog in VisualTreeHelper.GetOpenPopupsForXamlRoot(outer.XamlRoot).SelectMany(p => Descendants(p.Child)).OfType<ContentDialog>()) dialog.Hide();
            outer.FlowDirection = FlowDirection.LeftToRight; outer.BackStack.Clear(); outer.ForwardStack.Clear(); outer.Content = null;
            await Until(() => visited.All(page => !page.IsLoaded));
            if (outer.XamlRoot != null) await Until(() => !VisualTreeHelper.GetOpenPopupsForXamlRoot(outer.XamlRoot).SelectMany(p => Descendants(p.Child)).OfType<ContentDialog>().Any());
            window.Content = priorContent; globals.SetValue(null, priorServices);
        }
    }

    private static Task<FrameworkElement> OpenPage(Frame outer, List<FrameworkElement> visited) => Open(outer, "/admin/settings/sign-in", "AdminSignInSettingsPage", visited);
    private static async Task Ready(FrameworkElement page) => await Until(() => Controller(page).Loaded && Descendants(page).Any(d => Id(d) == Prefix + "Save") && Descendants(page).OfType<RadioButtons>().Any());
    private static int Builds(FrameworkElement page) => ((AdminSignInSettingsPage)page).GroupMappingBuildCount;
    private static async Task<bool> Quiet(FrameworkElement page, int milliseconds)
    {
        var before = Builds(page);
        for (var waited = 0; waited < milliseconds; waited += 25) { if (Builds(page) != before) return false; await Task.Delay(25); }
        return Builds(page) == before;
    }
    private static Task FlushUi(FrameworkElement page)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!page.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => done.TrySetResult())) done.TrySetResult();
        return done.Task;
    }

    /// <summary>The group that holds the section: the settings group that has a control with this section's prefix.</summary>
    private static FrameworkElement Section(FrameworkElement page) =>
        Descendants(page).OfType<FrameworkElement>().Where(d => d.GetType().Name == "AdminSettingsGroup").First(g => Descendants(g).Any(e => Id(e).StartsWith(Prefix, StringComparison.Ordinal)));
    private static double Y(UIElement relativeTo, UIElement element) => element.TransformToVisual(relativeTo).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
    private static T Find<T>(DependencyObject root, string id) where T : DependencyObject => Descendants(root).OfType<T>().First(d => Id(d) == id);
    private static AutoSuggestBox Box(FrameworkElement page, int index) => Find<AutoSuggestBox>(page, Prefix + "RuleGroup_" + index);
    private static ComboBox Access(FrameworkElement page, int index) => Find<ComboBox>(page, Prefix + "RuleAccess_" + index);
    private static string? SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;
    private static void Pick(ComboBox box, string tag) => box.SelectedIndex = box.Items.OfType<ComboBoxItem>().ToList().FindIndex(i => (i.Tag as string) == tag);
    private static string Feedback(FrameworkElement page) => ((TextBlock)Find<ContentControl>(page, Prefix + "Feedback").Content).Text;

    /// <summary>Types into the box's own text box one character at a time at the caret (what a person's key presses do) and waits for the page to take each in.</summary>
    private static async Task TypeInto(FrameworkElement page, AutoSuggestBox box, string text)
    {
        var inner = Descendants(box).OfType<TextBox>().First();
        Check(inner.Focus(FocusState.Programmatic), Id(box) + " takes keyboard focus");
        inner.SelectAll(); inner.SelectedText = ""; await FlushUi(page);
        var expected = "";
        foreach (var ch in text)
        {
            inner.Select(inner.Text.Length, 0); inner.SelectedText = ch.ToString(); expected += ch;
            var index = int.Parse(Id(box)[(Id(box).LastIndexOf('_') + 1)..]);
            await Until(() => Controller(page).GroupMapping.Draft!.Rules[index].ProviderGroupId == expected); await FlushUi(page);
        }
    }

    /// <summary>Text and controls stay inside the section's horizontal bounds: nothing is clipped or runs out of the card.</summary>
    private static void NoOverflow(FrameworkElement section, string state)
    {
        foreach (var element in Descendants(section).OfType<FrameworkElement>().Where(e => e.IsLoaded && e.Visibility == Visibility.Visible && e.ActualWidth > 0 && (e is TextBlock || e is Button || e is ComboBox || e is AutoSuggestBox || e is ToggleSwitch)))
        {
            var bounds = element.TransformToVisual(section).TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
            Check(bounds.Left >= -1 && bounds.Right <= section.ActualWidth + 1, state + ": " + element.GetType().Name + " " + Id(element) + " stays inside the section (" + bounds.Left.ToString("F0") + ".." + bounds.Right.ToString("F0") + " of " + section.ActualWidth.ToString("F0") + ")");
        }
    }

    /// <summary>The section at the wide width and at the page's narrowest (560), each drawn after the layout settled.</summary>
    private static async Task CaptureBoth(Window window, Frame outer, FrameworkElement page, string state, Func<FrameworkElement> element)
    {
        foreach (var width in new[] { 1440, 560 })
        {
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, 900)); await Task.Delay(450); await FlushUi(page);
            var target = element(); NoOverflow(target, state + " at " + width);
            await CaptureOnPage(target, "groupmapping-" + state + "-" + width + ".png");
        }
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 900)); await Task.Delay(300);
    }
    /// <summary>A snapshot of one element drawn on the page's own background (a bitmap of an element has none, and the theme's light text would not show).</summary>
    private static async Task CaptureOnPage(FrameworkElement target, string name)
    {
        var background = Application.Current.Resources.TryGetValue("AppBackgroundBrush", out var themed) ? themed as Brush : null;
        var holder = target as Panel; var prior = holder?.Background;
        if (holder != null) holder.Background = background;
        try { await Capture(target, name); } finally { if (holder != null) holder.Background = prior; }
    }
    private static async Task CaptureDialogBoth(Window window, ContentDialog dialog, string state)
    {
        foreach (var width in new[] { 1440, 560 })
        {
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, 900)); await Task.Delay(450);
            var surface = Descendants(dialog).OfType<Border>().Single(b => b.Name == "BackgroundElement");
            await Capture(surface, "groupmapping-" + state + "-" + width + ".png");
        }
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 900)); await Task.Delay(300);
    }

    private static SiloPlayer.Core.Services.Admin.AdminSignInController Controller(FrameworkElement page) => ((AdminSignInSettingsPage)page).Controller;
    private static FrameworkElement? Scope;
    private static string Id(DependencyObject element) => AutomationProperties.GetAutomationId(element);
    private static IEnumerable<Button> Buttons(DependencyObject root) => Descendants(root).OfType<Button>();
    private static bool HasText(DependencyObject root, string text) => Descendants(root).OfType<TextBlock>().Any(t => t.Text == text);
    private static bool HasTextContaining(DependencyObject root, string text) => Descendants(root).OfType<TextBlock>().Any(t => t.Text.Contains(text, StringComparison.Ordinal));
    private static async Task<FrameworkElement> Open(Frame outer, string href, string pageName, List<FrameworkElement> visited)
    {
        var resolved = AdminShellPage.TryOpenHref(href);
        Check(resolved?.Kind == AdminRouteResolutionKind.Route, "production route " + href);
        await Until(() => outer.Content is AdminShellPage);
        var shell = (AdminShellPage)outer.Content; var frame = (Frame)typeof(AdminShellPage).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell)!;
        await Until(() => frame.Content?.GetType().Name == pageName && ((FrameworkElement)frame.Content).IsLoaded);
        Check(frame.ContentTransitions == null || frame.ContentTransitions.Count == 0, "no navigation slide");
        Scope = (FrameworkElement)frame.Content; visited.Add(Scope); return Scope;
    }
    private static async Task<ContentDialog> Dialog(FrameworkElement page)
    {
        ContentDialog? dialog = null; await Until(() => NativeDialogs.IsRealized(dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot).SelectMany(p => Descendants(p.Child)).OfType<ContentDialog>().FirstOrDefault())); return dialog!;
    }
    private static async Task<ContentDialog> ClickForDialog(FrameworkElement page, string id)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            await ClickWhenReady(page, id);
            for (var i = 0; i < 20; i++)
            {
                var dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot).SelectMany(p => Descendants(p.Child)).OfType<ContentDialog>().FirstOrDefault();
                if (dialog != null) return dialog;
                await Task.Delay(25);
            }
        }
        throw new TimeoutException("Group mapping fixture: no dialog opened for " + id);
    }
    private static void Click(DependencyObject root, string id)
    {
        var button = Buttons(root).First(t => Id(t) == id);
        Check(button.IsEnabled, id + " enabled"); ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    }
    private static async Task ClickWhenReady(DependencyObject root, string id) { await Until(() => Buttons(root).Any(t => Id(t) == id && t.IsEnabled)); Click(root, id); }
    private static void Primary(ContentDialog dialog)
    {
        var button = Buttons(dialog).First(b => b.Name == "PrimaryButton");
        Check(button.IsEnabled, "dialog primary action enabled"); ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    }
    private static void Decline(ContentDialog dialog)
    {
        var button = Buttons(dialog).First(b => b.Name == "CloseButton");
        Check(button.IsEnabled, "dialog close action enabled"); ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) foreach (var child in Descendants(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    private static async Task Until(Func<bool> predicate, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        for (var i = 0; i < 240; i++) { if (predicate()) return; await Task.Delay(25); }
        var texts = Scope == null ? "" : string.Join(" | ", Descendants(Scope).OfType<TextBlock>().Select(t => t.Text).Where(t => t.Length > 0).Take(120));
        throw new TimeoutException($"Group mapping fixture readiness at line {line}: {texts}");
    }
    private static void Check(bool value, string name) { Program.Log((value ? "PASS " : "FAIL ") + name); if (!value) throw new InvalidOperationException(name); }
    private static async Task Capture(FrameworkElement root, string name)
    {
        root.UpdateLayout(); var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(root);
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, name);
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory)); var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite); var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, (await bitmap.GetPixelsAsync()).ToArray()); await encoder.FlushAsync();
    }
}
