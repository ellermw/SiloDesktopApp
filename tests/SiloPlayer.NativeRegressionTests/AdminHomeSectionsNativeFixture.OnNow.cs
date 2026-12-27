using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using Windows.Foundation;

/// <summary>Home's On Now rows (official #7062) in the same page, shell and synthetic server.</summary>
internal static partial class AdminHomeSectionsNativeFixture
{
    private sealed partial class Server
    {
        /// <summary>404 is a server without the On Now rows, which every other case of this fixture runs on.</summary>
        internal int OnNowStatus = 404;
        internal bool TvEnabled = true;
        internal bool FailTvSettings, RefuseOrder, RefuseOnNow, LoseOnNow, NewCollection;
        internal void ChangeOnNow(string id, Action<JsonObject> change)
        {
            change(OnNow.First(item => item!["id"]!.ToString() == id)!.AsObject());
            _onNowVersion++;
        }
        internal JsonArray OnNow = [];
        internal TaskCompletionSource? GateOnNow;
        private int _onNowVersion = 1, _onNowCreated;
        internal string OnNowTag => "\"on-now-" + _onNowVersion + "\"";

        internal void AddOnNow(string id, string title, string source, string? after, bool enabled = true, string? collection = null, string? group = null, int limit = 20)
        {
            var row = new JsonObject { ["id"] = id, ["title"] = title, ["source"] = source, ["item_limit"] = limit, ["after"] = after, ["enabled"] = enabled };
            if (collection != null) row["collection_id"] = collection;
            if (group != null) row["group"] = group;
            OnNow.Add((JsonNode)row);
        }

        private async Task<HttpResponseMessage?> OnNowAsync(HttpRequestMessage request, string path, string? tag, string body)
        {
            if (RefuseOrder && path == "/api/v2/admin/sections/order" && request.Method == HttpMethod.Put)
                return Problem(422, "Section order refused.");
            if (path == "/api/v2/admin/tv/home-rows")
            {
                if (GateOnNow is { } gate) { GateOnNow = null; await gate.Task; }
                if (OnNowStatus != 200) return Problem(OnNowStatus, OnNowStatus == 404 ? "Not found." : "Synthetic On Now failure.");
                if (request.Method == HttpMethod.Put)
                {
                    if (RefuseOnNow) return Problem(422, "On Now title refused.");
                    if (tag != OnNowTag) return Problem(412, "The On Now rows changed.");
                    var items = JsonNode.Parse(body)!["items"]!.AsArray();
                    OnNow = [];
                    foreach (var item in items)
                    {
                        var row = item!.DeepClone().AsObject();
                        row["id"] ??= "made" + ++_onNowCreated;
                        OnNow.Add((JsonNode)row);
                    }
                    _onNowVersion++;
                    if (LoseOnNow) throw new HttpRequestException("Lost after commit");
                }
                return Json(new JsonObject { ["items"] = OnNow.DeepClone() }.ToJsonString(), OnNowTag);
            }
            if (OnNowStatus == 404) return null;
            if (FailTvSettings && path == "/api/v2/admin/tv/settings") return Problem(503, "TV settings unavailable.");
            if (NewCollection && path == "/api/v2/admin/tv/collections") return Json("""{"items":[{"id":"tvc3","name":"New channels","etag":"\"e\""}]}""");
            if (path == "/api/v2/admin/tv/settings") return Json($$"""{"enabled":{{(TvEnabled ? "true" : "false")}},"live_enabled":true}""", "\"tv-settings\"");
            if (path == "/api/v2/tv/capabilities") return Json("""{"state":"available","allowed":true,"home_rows":true}""");
            if (path == "/api/v2/admin/tv/collections") return Json("""{"items":[{"id":"tvc1","name":"News channels","etag":"\"c\""},{"id":"tvc2","name":"Sports channels","etag":"\"d\""}]}""");
            if (path == "/api/v2/admin/tv/sources") return Json("""{"items":[{"id":"s1","name":"Synthetic tuner","enabled":true,"status":"ok"},{"id":"s2","name":"Synthetic playlist","enabled":true,"status":"ok"}]}""");
            if (path.StartsWith("/api/v2/admin/tv/sources/", StringComparison.Ordinal) && path.EndsWith("/groups", StringComparison.Ordinal))
            {
                var query = request.RequestUri!.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Select(part => part.Split('=', 2)).ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1]));
                IEnumerable<string> names = path.Contains("/s1/") ? Enumerable.Range(1, 60).Select(number => "Group " + number.ToString("00")) : ["Kids", "Sport"];
                if (query.TryGetValue("q", out var search)) names = names.Where(name => name.Contains(search, StringComparison.OrdinalIgnoreCase));
                var all = names.ToList(); var from = query.TryGetValue("cursor", out var cursor) ? int.Parse(cursor) : 0; var limit = int.Parse(query["limit"]);
                var more = from + limit < all.Count;
                var items = new JsonArray(all.Skip(from).Take(limit).Select(name => (JsonNode)new JsonObject { ["name"] = name }).ToArray());
                return Json(new JsonObject { ["items"] = items, ["page"] = new JsonObject { ["has_more"] = more, ["next_cursor"] = more ? (from + limit).ToString() : null } }.ToJsonString());
            }
            return null;
        }
    }

    private static async Task RunOnNowAsync(Window window)
    {
        using var server = new Server { OnNowStatus = 200 };
        server.Rows.Clear(); server.Orders["home"].Clear();
        foreach (var (id, title, type) in new[] { ("cw", "Continue watching", "continue_watching"), ("ra", "Recently added", "recently_added"), ("hg", "Hidden gems", "hidden_gems") })
        { server.Add(id, title, type, true, "home", null, "{}"); server.Orders["home"].Add(id); }
        server.AddOnNow("news", "News right now", "collection", null, collection: "tvc1");
        server.AddOnNow("sport", "Sport on now", "group", "cw", group: "Sport", limit: 12);
        server.AddOnNow("mine", "Favorite channels now", "favorites", "hg", enabled: false);
        _recent = () => string.Join(" ; ", server.Requests.TakeLast(14).Select(item => item.Method + " " + item.Path + (item.Tag == null ? "" : " " + item.Tag)));
        using var http = new HttpClient(server); var client = new SiloApiClient(http); client.SetBaseUrl("https://fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client)); auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Synthetic primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth); var monitor = new AdminMonitorApi(client);
        using var store = new ServerActivityStore(monitor, authority, new Channel()); var navigation = new NavigationService(); var homeApi = new HomeApi(client);
        var services = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(authority).AddSingleton(monitor).AddSingleton(store).AddSingleton(homeApi)
            .AddSingleton(navigation).AddSingleton(new ToastService()).AddSingleton(new SettingsService(Program.ResultDirectory)).AddAdminHomeSections();
        await using var provider = services.BuildServiceProvider();
        var global = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var oldServices = global.GetValue(null); var oldContent = window.Content; Frame? outer = null; AdminHomeSectionsPage? page = null;
        try
        {
            global.SetValue(null, provider);
            await Resize(window, 1440);

            // Opens the page anew, so every case starts from what the server holds now.
            async Task OpenAsync()
            {
                if (page != null) { page.SuspendAdminPage(); outer!.Navigate(typeof(Page)); await Until(() => !page.IsLoaded, "the page left"); }
                outer = new Frame(); window.Content = outer; navigation.Frame = outer;
                Check(AdminShellPage.Open(new(AdminRoute.HomeSections)), "the shell opens Home sections");
                await Until(() => outer.Content is AdminShellPage);
                var shell = (AdminShellPage)outer.Content; var inner = (Frame)typeof(AdminShellPage).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell)!;
                await Until(() => inner.Content is AdminHomeSectionsPage); page = (AdminHomeSectionsPage)inner.Content;
            }
            List<string> Shown() => Find<ListView>(page!, "HomeSectionsRows")!.Items.OfType<AdminHomeSectionsPage.RowView>().Select(row => row.Title).ToList();
            SiloPlayer.Controls.ToastContainer ObserveToasts()
            {
                var host = new SiloPlayer.Controls.ToastContainer { IsHitTestVisible = false };
                ((Grid)page!.Content).Children.Add(host);
                provider.GetRequiredService<ToastService>().Register(host, page.DispatcherQueue);
                return host;
            }
            var rowsPath = "/api/v2/admin/tv/home-rows";
            List<(string Method, string Path, string? Tag, string Body)> Writes() => server.Requests.Where(item => item.Method != "GET").ToList();
            JsonArray LastRows() => JsonNode.Parse(server.Requests.Last(item => item.Method == "PUT" && item.Path == rowsPath).Body)!["items"]!.AsArray();
            string Field(JsonNode? item, string name) => item![name]?.ToString() ?? "null";
            string Placed(JsonArray items) => string.Join(",", items.Select(item => Field(item, "id") + ">" + Field(item, "after")));
            Rect BoundsOf(string id) { var element = Find<FrameworkElement>(page!, id)!; return element.TransformToVisual(page).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight)); }

            // ── The list waits for both reads, so nothing arrives among rows already shown ──
            var gate = server.GateOnNow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await OpenAsync();
            await Until(() => server.Requests.Any(item => item.Path == "/api/v2/admin/sections?scope=home") && Texts(page!).Contains("Loading rows…"), "loading with the sections read");
            await Settled(window);
            var pillsBefore = BoundsOf("HomeSectionsPageSelector");
            Check(!Texts(page!).Contains("Continue watching"), "no section is listed before the On Now rows are read");
            gate.SetResult();
            await Until(() => page!.Controller?.CanWrite == true && Texts(page).Contains("News right now"), "merged rows");
            await Settled(window);
            Check(Shown().SequenceEqual(new[] { "News right now", "Continue watching", "Sport on now", "Recently added", "Hidden gems", "Favorite channels now" }), "each On Now row stands after its section, and at the top without one: " + string.Join(" | ", Shown()));
            var pillsAfter = BoundsOf("HomeSectionsPageSelector");
            Check(pillsAfter.X == pillsBefore.X && pillsAfter.Y == pillsBefore.Y && pillsAfter.Height == pillsBefore.Height, "the page switcher keeps its place when the rows arrive");
            Check(Texts(page!).Contains("6 rows · 5 on"), "the summary counts the On Now rows");
            Check(Texts(page!).Contains("On Now · 20 channels") && Texts(page!).Contains("On Now · 12 channels"), "an On Now row reads as its kind and its channels");
            Check(Writes().Count == 0, "opening the page writes nothing");
            await Capture(window, "admin-home-on-now.png");
            await Resize(window, 560); await Settled(window); await Capture(window, "admin-home-on-now-560.png");
            await Resize(window, 1440); await Settled(window);

            // ── Switch and move ──
            await Switch(page!, "News right now", server);
            await Until(() => Writes().Count == 1 && page!.Controller?.CanWrite == true && Texts(page).Contains("6 rows · 4 on"), "an On Now row turned off");
            Check(Writes()[0].Method == "PUT" && Writes()[0].Path == rowsPath && Writes()[0].Tag == "\"on-now-1\"" && LastRows().Count == 3 && Field(LastRows()[0], "enabled") == "false" && Field(LastRows()[0], "collection_id") == "tvc1", "a switch saves the whole list over the validator it was read with");
            await Menu(page!, "Sport on now", "Move to bottom");
            await Until(() => Writes().Count == 2 && Shown()[^1] == "Sport on now", "moved to the bottom");
            Check(Placed(LastRows()) == "news>null,mine>hg,sport>hg" && Writes()[1].Tag == "\"on-now-2\"", "a move of an On Now row saves only the rows: " + Placed(LastRows()));
            await Menu(page!, "Hidden gems", "Move to top");
            await Until(() => Writes().Count == 4 && page!.Controller?.CanWrite == true && Shown()[0] == "Hidden gems", "a section moved over On Now rows");
            await Settled(window);
            Check(Writes()[2].Path == rowsPath && Writes()[3].Path.StartsWith("/api/v2/admin/sections/order", StringComparison.Ordinal), "a move that shifts both saves the On Now rows first, then the sections");
            Check(Shown().SequenceEqual(new[] { "Hidden gems", "News right now", "Continue watching", "Recently added", "Favorite channels now", "Sport on now" }), "the list keeps the order the move showed: " + string.Join(" | ", Shown()));

            // ── Add row: the On Now kind and its form ──
            await Click(page!, "HomeSectionsAdd"); await Until(() => Find<Button>(page!, "HomeSectionKind_tv_on_now") != null, "the On Now card");
            await Click(page!, "HomeSectionKind_tv_on_now");
            await Until(() => Find<RadioButton>(page!, "HomeSectionOnNow_favorites") is { IsLoaded: true, IsChecked: true }, "the On Now form");
            await Until(() => server.Requests.Any(item => item.Path.StartsWith("/api/v2/admin/tv/sources/s1/groups", StringComparison.Ordinal)), "the lists are read as the form opens");
            await Settled(window);
            Check(Find<TextBox>(page!, "HomeSectionTitle")!.Text == "On Now" && Find<Button>(page!, "HomeSectionSave")!.IsEnabled && Find<ToggleSwitch>(page!, "HomeSectionHero") == null && Find<Button>(page!, "HomeSectionPreview") == null, "an On Now row starts from favorites, named On Now, with no hero and no section preview");
            await Capture(window, "admin-home-on-now-form.png");
            Find<RadioButton>(page!, "HomeSectionOnNow_group")!.IsChecked = true;
            await Until(() => Find<ComboBox>(page!, "HomeSectionOnNowChoice") is { IsLoaded: true, IsEnabled: true, Items.Count: > 0 } && Find<TextBox>(page!, "HomeSectionOnNowSearch") is { IsLoaded: true }, "the group list");
            await Settled(window);
            var nameAfter = BoundsOf("HomeSectionTitle");
            Check(!Find<Button>(page!, "HomeSectionSave")!.IsEnabled, "a group row needs its group before it can be added");
            var choices = Find<ComboBox>(page!, "HomeSectionOnNowChoice")!;
            Check(choices.Items.Count == 50 && Find<Button>(page!, "HomeSectionOnNowNext")!.IsEnabled && !Find<Button>(page!, "HomeSectionOnNowPrevious")!.IsEnabled && Texts(page!).Contains("Page 1"), "the groups of all sources come fifty to a page");
            await Click(page!, "HomeSectionOnNowNext");
            await Until(() => Texts(page!).Contains("Page 2") && choices.Items.OfType<ComboBoxItem>().Any(item => (string)item.Tag == "Sport"), "the second page reaches the next source");
            await Settled(window);
            Check(choices.Items.Count == 12 && BoundsOf("HomeSectionTitle") == nameAfter, "the next page fills the same box: ten left of the first source and two of the second, and nothing below moves");
            Find<TextBox>(page!, "HomeSectionOnNowSearch")!.Text = "spo";
            await Until(() => choices.Items.Count == 1, "the search answers");
            choices.SelectedIndex = 0;
            await Until(() => Find<Button>(page!, "HomeSectionSave") is { IsEnabled: true }, "a picked group can be added");
            await SetTitle(page!, "Live sport");
            await Settled(window);
            await Capture(window, "admin-home-on-now-group.png");
            await Resize(window, 560); await Settled(window); await Capture(window, "admin-home-on-now-form-560.png");
            await Resize(window, 1440); await Settled(window);
            Find<Expander>(page!, "HomeSectionMoreOptions")!.IsExpanded = true;
            await Until(() => Find<NumberBox>(page!, "HomeSectionItemLimit") is { IsLoaded: true });
            var limit = Find<NumberBox>(page!, "HomeSectionItemLimit")!;
            foreach (var value in new[] { 12.5, double.NaN, 1, 50, 20 })
            {
                limit.Value = value;
                await Until(() => Find<Button>(page!, "HomeSectionSave")!.IsEnabled == (value is 1 or 50 or 20), "channel limit " + value);
            }
            var writes = Writes().Count;
            gate = server.GateOnNow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await Click(page!, "HomeSectionSave");
            await Until(() => server.GateOnNow == null && !Find<Button>(page!, "HomeSectionSave")!.IsEnabled);
            Check(!Find<TextBox>(page!, "HomeSectionTitle")!.IsEnabled && !Find<RadioButton>(page!, "HomeSectionOnNow_favorites")!.IsEnabled && !limit.IsEnabled, "a pending PUT locks all editable controls");
            gate.SetResult();
            await Until(() => Find<FrameworkElement>(page!, "HomeSectionEditor") == null && Shown().Contains("Live sport") && page!.Controller?.CanWrite == true, "the new row is listed");
            var added = LastRows()[^1]!.AsObject();
            Check(Writes().Count == writes + 1 && !added.ContainsKey("id") && !added.ContainsKey("collection_id") && Field(added, "source") == "group" && Field(added, "group") == "Sport" && Field(added, "after") == "ra" && Field(added, "enabled") == "true" && Field(added, "item_limit") == "20", "a new row is written at the bottom with its group alone: " + added.ToJsonString());

            // ── Edit: no change of kind, the saved collection, one that is gone ──
            await Menu(page!, "News right now", "Edit row…");
            await Until(() => Find<ComboBox>(page!, "HomeSectionOnNowChoice") is { IsLoaded: true, SelectedItem: ComboBoxItem { Content: "News channels" } }, "the saved collection");
            Check(Find<Button>(page!, "HomeSectionChange") == null && Find<Button>(page!, "HomeSectionDelete") != null, "an On Now row cannot become another kind and can be deleted from its form");
            await Click(page!, "HomeSectionCancel"); await Until(() => Find<FrameworkElement>(page!, "HomeSectionEditor") == null, "an untouched form closes");
            server.OnNow.First(row => row!["id"]!.ToString() == "news")!["collection_id"] = "gone";
            await OpenAsync(); await Until(() => page!.Controller?.CanWrite == true && Texts(page).Contains("News right now"), "rows again");
            await Menu(page!, "News right now", "Edit row…");
            await Until(() => Find<ComboBox>(page!, "HomeSectionOnNowChoice") is { IsLoaded: true, SelectedItem: ComboBoxItem { Content: "No longer available" } }, "a collection that is gone says so");
            await Click(page!, "HomeSectionCancel"); await Until(() => Find<FrameworkElement>(page!, "HomeSectionEditor") == null);

            // ── Select mode and delete ──
            var notices = ObserveToasts();
            var deletedTwo = AdminHomeSectionsText.T("web.admin.common.sections.deleted", AdminHomeSectionsText.Count(2));
            await PageMenu(page!, "Select rows"); await Until(() => Find<CheckBox>(page!, "HomeSectionsSelectAll") != null);
            CheckBox RowBox(string title) => Tree(page!).OfType<CheckBox>().First(box => AutomationProperties.GetName(box) == "Select " + title);
            Toggle(RowBox("Live sport")); Toggle(RowBox("Recently added"));
            await Until(() => Texts(page!).Contains("2 selected"));
            writes = Writes().Count;
            await Click(page!, "HomeSectionsSelectTurnOff");
            await Until(() => Writes().Count == writes + 2 && page!.Controller?.CanWrite == true, "a section and an On Now row turned off together");
            Check(Writes().Skip(writes).Any(item => item.Method == "PATCH" && item.Body == "{\"enabled\":false}") && Writes().Skip(writes).Any(item => item.Method == "PUT" && item.Path == rowsPath), "turning off writes the section and the On Now rows each through its own route");
            writes = Writes().Count;
            await Click(page!, "HomeSectionsSelectDelete"); await DialogTexts(window, "Delete 2 rows?"); await Press(window, "Delete 2 rows");
            await Until(() => Writes().Count == writes + 2 && page!.Controller?.CanWrite == true && !Shown().Contains("Live sport") && !Shown().Contains("Recently added"), "both deleted");
            Check(Writes()[writes].Path == rowsPath && Writes()[writes + 1].Method == "DELETE", "a bulk delete deletes the On Now rows first");
            await Until(() => Texts(notices).Contains(deletedTwo), "both kinds counted in the deletion notice");
            provider.GetRequiredService<ToastService>().Unregister();
            await Click(page!, "HomeSectionsSelectDone"); await Until(() => Find<CheckBox>(page!, "HomeSectionsSelectAll") == null);
            writes = Writes().Count;
            await Menu(page!, "Sport on now", "Delete row…"); await DialogTexts(window, "Delete Sport on now?"); await Press(window, "Delete row");
            await Until(() => Writes().Count == writes + 1 && !Shown().Contains("Sport on now"), "one On Now row deleted");
            Check(LastRows().All(item => Field(item, "id") != "sport"), "a deleted row is left out of the list that is written");

            // ── Rows that cannot be read ──
            server.OnNowStatus = 500;
            await OpenAsync(); await Until(() => page!.Controller?.CanWrite == true && Find<Button>(page, "HomeSectionsOnNowRetry") != null, "the warning");
            await Until(() => Texts(page!).Contains("Continue watching"), "the sections stay usable");
            Check(Texts(page!).Contains("Could not load the current rows") && !Texts(page!).Contains("News right now"), "a failed read says so above the sections");
            await Settled(window); await Capture(window, "admin-home-on-now-failed.png");
            server.OnNowStatus = 200;
            await Click(page!, "HomeSectionsOnNowRetry"); await Until(() => Find<Button>(page!, "HomeSectionsOnNowRetry") == null && Texts(page!).Contains("News right now"), "Retry reads the rows");

            // The section order can be refused after the placement has already been saved.
            notices = ObserveToasts();
            server.RefuseOrder = true;
            writes = Writes().Count;
            await Menu(page!, "Hidden gems", "Move to bottom");
            await Until(() => Texts(notices).Contains(AdminHomeSectionsText.T("native.homeSections.partialMove")) && page!.Controller?.CanWrite == true &&
                Shown().SequenceEqual(new[] { "Favorite channels now", "News right now", "Hidden gems", "Continue watching" }), "mixed move reports the saved placement and reloads both lists");
            Check(Writes().Count == writes + 2, "the refused section order was not replayed");
            server.RefuseOrder = false;

            // An earlier section error must not replace the On Now error during a queued render.
            server.RefusePatchDetail = "Section switch refused.";
            await Switch(page!, "Continue watching", server);
            await Until(() => page!.Controller?.State.Failure == AdminHomeSectionsFailure.Refused);
            await Menu(page!, "Favorite channels now", "Edit row…");
            await Until(() => Find<TextBox>(page!, "HomeSectionTitle") is { IsLoaded: true });
            await SetTitle(page!, "My channels");
            server.RefuseOnNow = true;
            await Click(page!, "HomeSectionSave");
            await Until(() => Texts(Find<Border>(page!, "HomeSectionEditor")!).Any(text => text.Contains("On Now title refused.")));
            await Settled(window);
            Check(Texts(Find<Border>(page!, "HomeSectionEditor")!).Any(text => text.Contains("On Now title refused.")), "the On Now refusal survives render");
            server.RefuseOnNow = false;
            server.NewCollection = true;
            server.ChangeOnNow("mine", row => { row["source"] = "collection"; row["collection_id"] = "tvc3"; row["item_limit"] = 17; });
            await Click(page!, "HomeSectionSave");
            await Until(() => Find<Button>(page!, "HomeSectionReloadRow") != null, "edit conflict");
            Check(!Find<Button>(page!, "HomeSectionSave")!.IsEnabled && !Find<Button>(page!, "HomeSectionDelete")!.IsEnabled, "automatic readback does not authorize a stale edit or delete");
            await Click(page!, "HomeSectionReloadRow");
            await Until(() => Find<ComboBox>(page!, "HomeSectionOnNowChoice")?.SelectedItem is ComboBoxItem { Content: "New channels" }, "reloaded choices include the new upstream collection");
            Check(Find<TextBox>(page!, "HomeSectionTitle")!.Text == "My channels", "review preserves the edited title");
            server.OnNowStatus = 500;
            await Click(page!, "HomeSectionSave");
            await Until(() => Find<Button>(page!, "HomeSectionReloadRow") != null, "failed PUT and failed readback offer in-form recovery");
            Check(!Find<Button>(page!, "HomeSectionSave")!.IsEnabled && !Find<Button>(page!, "HomeSectionDelete")!.IsEnabled, "no save or delete against unread rows");
            var listRows = Find<ListView>(page!, "HomeSectionsRows")!.Items.OfType<AdminHomeSectionsPage.RowView>().ToArray();
            Check(!listRows.Single(row => row.Row.Id == "on-now:mine").CanWrite && listRows.Single(row => row.Row.Id == "cw").CanWrite, "only the unread rows are locked");
            server.OnNowStatus = 200;
            await Click(page!, "HomeSectionReloadRow");
            await Until(() => Find<Button>(page!, "HomeSectionSave")!.IsEnabled && Find<TextBox>(page!, "HomeSectionTitle")?.Text == "My channels");
            await Click(page!, "HomeSectionSave");
            await Until(() => Shown().Contains("My channels") && Find<Border>(page!, "HomeSectionEditor") == null);
            var merged = LastRows().Single(row => Field(row, "id") == "mine");
            Check(Field(merged, "collection_id") == "tvc3" && Field(merged, "item_limit") == "17", "an edited title preserves upstream source and limit");

            await Menu(page!, "My channels", "Delete row…"); await DialogTexts(window, "Delete My channels?");
            server.ChangeOnNow("mine", row => row["title"] = "Renamed channels");
            writes = Writes().Count;
            await Press(window, "Delete row");
            await Until(() => Find<Button>(page!, "HomeSectionsOnNowRetry") != null);
            Check(Writes().Count == writes + 1 && Shown().Contains("Renamed channels"), "a conflict retires the stale delete confirmation");
            await Click(page!, "HomeSectionsOnNowRetry");
            await Menu(page!, "Renamed channels", "Delete row…"); await DialogTexts(window, "Delete Renamed channels?"); await Press(window, "Cancel");

            await Click(page!, "HomeSectionsAdd"); await Click(page!, "HomeSectionKind_tv_on_now");
            await Until(() => Find<TextBox>(page!, "HomeSectionTitle") is { IsLoaded: true });
            await SetTitle(page!, "Unconfirmed");
            server.LoseOnNow = true; writes = Writes().Count;
            await Click(page!, "HomeSectionSave");
            await Until(() => Find<Button>(page!, "HomeSectionReviewUnknown") != null);
            Check(!Find<Button>(page!, "HomeSectionSave")!.IsEnabled && Texts(Find<Border>(page!, "HomeSectionEditor")!).Contains(new AdminHomeSectionsUnknownException().Message), "a lost create is unknown and cannot be repeated");
            server.LoseOnNow = false;
            await Click(page!, "HomeSectionReviewUnknown");
            await Until(() => Find<Border>(page!, "HomeSectionEditor") == null && Shown().Contains("Unconfirmed"));
            Check(Writes().Count == writes + 1 && Shown().Count(title => title == "Unconfirmed") == 1, "review shows the single applied row");

            await PageMenu(page!, "Select rows"); await Until(() => Find<CheckBox>(page!, "HomeSectionsSelectAll") != null);
            Toggle(RowBox("Unconfirmed")); Toggle(RowBox("Continue watching"));
            server.FailNextDelete412 = true;
            await Click(page!, "HomeSectionsSelectDelete"); await DialogTexts(window, "Delete 2 rows?"); await Press(window, "Delete 2 rows");
            var partial = AdminHomeSectionsText.T("web.admin.common.sections.partiallyDeleted", AdminHomeSectionsText.Count(2, ("deleted", 1)));
            await Until(() => Texts(notices).Any(text => text.StartsWith(partial, StringComparison.Ordinal)) && RowBox("Continue watching").IsChecked == true, "mixed refusal reports one of two and retains the failed selection");
            Toggle(RowBox("Continue watching")); Toggle(RowBox("News right now")); Toggle(RowBox("Renamed channels"));
            await Click(page!, "HomeSectionsSelectDelete"); await DialogTexts(window, "Delete 2 rows?"); await Press(window, "Delete 2 rows");
            await Until(() => Texts(notices).Contains(deletedTwo) && server.OnNow.Count == 0, "On Now-only bulk delete reports both rows");
            provider.GetRequiredService<ToastService>().Unregister();
            server.AddOnNow("news", "News right now", "favorites", null);
            server.FailTvSettings = true;
            await OpenAsync(); await Until(() => Find<Button>(page!, "HomeSectionsOnNowRetry") != null && Shown().Contains("News right now"));
            Check(Find<Button>(page!, "HomeSectionsAdd")!.IsEnabled, "TV settings failure leaves ordinary sections available");
            server.FailTvSettings = false;
            await Click(page!, "HomeSectionsOnNowRetry"); await Until(() => Find<Button>(page!, "HomeSectionsOnNowRetry") == null);
            await Click(page!, "HomeSectionsAdd"); await Until(() => Find<Button>(page!, "HomeSectionKind_tv_on_now") != null, "retry restores the On Now card");
            await Click(page!, "HomeSectionClose"); await Until(() => Find<FrameworkElement>(page!, "HomeSectionEditor") == null);

            // ── TV turned off, then a server without the rows ──
            server.TvEnabled = false;
            await OpenAsync(); await Until(() => page!.Controller?.CanWrite == true && Texts(page).Contains("News right now"), "rows while TV is off");
            await Click(page!, "HomeSectionsAdd"); await Until(() => Find<Button>(page!, "HomeSectionKind_recently_added") != null);
            Check(Find<Button>(page!, "HomeSectionKind_tv_on_now") == null, "the new kind is not offered while TV is off, and the rows stay listed");
            await Click(page!, "HomeSectionClose"); await Until(() => Find<FrameworkElement>(page!, "HomeSectionEditor") == null);
            server.OnNowStatus = 404; server.TvEnabled = true;
            var tvReads = server.Requests.Count(item => item.Path.Contains("/tv/settings"));
            await OpenAsync(); await Until(() => page!.Controller?.CanWrite == true && Texts(page).Contains("Continue watching"), "an older server");
            await Settled(window);
            Check(!Texts(page!).Contains("News right now") && Find<Button>(page!, "HomeSectionsOnNowRetry") == null && server.Requests.Count(item => item.Path.Contains("/tv/settings")) == tvReads, "a server without the rows leaves the page as before, without a warning or further TV reads");
        }
        finally
        {
            page?.SuspendAdminPage();
            if (outer != null) { outer.Navigate(typeof(Page)); await Until(() => page?.IsLoaded != true); }
            if (window.Content is FrameworkElement root && root.XamlRoot != null) await Until(() => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Count == 0);
            window.Content = oldContent; global.SetValue(null, oldServices);
        }
        Program.Log("PASS: Home On Now rows native workflow completed against synthetic data only.");
    }
}
