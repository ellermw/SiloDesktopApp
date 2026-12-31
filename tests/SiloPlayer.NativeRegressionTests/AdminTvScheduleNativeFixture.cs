using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.System;
using Windows.UI;

/// <summary>
/// What a virtual channel plays and how, through its production registration, on a plain page that scrolls: the section is met through its seam, as the
/// channel's own page meets it. Groups report independently. Dispatch SILO_NATIVE_TEST_ONLY=admin-tv-schedule.
/// </summary>
internal static partial class AdminTvScheduleNativeFixture
{
    private static readonly List<string> Failures = [];

    private static void Check(bool value, string text)
    {
        Program.Log((value ? "PASS: " : "FAIL: ") + text);
        if (!value) Failures.Add(text);
    }

    private static async Task Until(Func<bool> condition, string label, int milliseconds = 8000)
    {
        for (var i = 0; i < milliseconds / 25 && !condition(); i++) await Task.Delay(25);
        if (!condition()) throw new InvalidOperationException("Timed out: " + label);
    }

    /// <summary>What a failed step leaves on screen is kept.</summary>
    private static FrameworkElement? Current;

    private static async Task Step(string name, Func<Task> body)
    {
        Program.Log("GROUP: " + name);
        try { await body(); }
        catch (Exception error)
        {
            Check(false, name + " threw " + error.GetType().Name + ": " + error.Message + " " + string.Join(" | ", (error.StackTrace ?? "").Split('\n').Take(3).Select(line => line.Trim())));
            try { if (Current != null) await CaptureAsync(Current, "schedule-failed-step-" + string.Concat(name.Where(char.IsLetterOrDigit)) + ".png"); } catch { }
        }
    }

    /// <summary>The section over its seam. The seam is internal to the app, so its members are found by name.</summary>
    private sealed class Section(object section, Type seam)
    {
        public int Changes;
        public FrameworkElement Root => (FrameworkElement)seam.GetProperty("Root")!.GetValue(section)!;
        public bool Is(string property) => (bool)seam.GetProperty(property)!.GetValue(section)!;
        public object? Call(string method, params object?[] arguments) => seam.GetMethod(method)!.Invoke(section, arguments);
        public string? Body => (Call("WriteBody") as JsonObject)?.ToJsonString();
        public void Listen() => seam.GetEvent("Changed")!.AddEventHandler(section, (Action)(() => Changes++));
        public void Dispose() => ((IDisposable)section).Dispose();
    }

    private const string Everything = """
        {"sources":{"library_collection_ids":["lc_1"],"series_ids":["series:a","series:z"],"match":"any"},
         "filter":{"media_scope":"video","library_ids":["1","2"],"match":"any","groups":[{"match":"all","rules":[{"field":"genre","op":"is","value":"Drama"},{"field":"year","op":"gte","value":1990}]},{"match":"any","rules":[{"field":"studio","op":"is","value":""}]}]},
         "episodes":{"skip_specials":true,"mentions":["Christmas"],"seasons":[{"series_id":"series:a","seasons":[1,2,3]}]},
         "ordering":"shuffle_shows","rotation":{"balance":"equal","episodes_per_turn":2,"start":"random"},"seed":5,"anchor_at":"2026-01-01T00:00:00Z"}
        """;

    internal static async Task RunAsync(Window window)
    {
        var server = new Server();
        using var http = new HttpClient(server);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://tv.fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("synthetic", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Role = "admin", Username = "synthetic" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth);
        using var images = new ImageService(System.IO.Path.Combine(Program.ResultDirectory, "tv-schedule-image-cache"));
        // A new one for each visit would read its lists again: the app has one.
        ServiceProvider Build() => new ServiceCollection().AddSingleton(client).AddSingleton(http).AddSingleton(auth).AddSingleton(authority).AddSingleton(images)
            .AddSingleton(new NavigationService()).AddSingleton(new SettingsService(Program.ResultDirectory)).AddAdminTvSchedule().BuildServiceProvider();
        var services = Build();
        var app = typeof(AdminTvScheduleRegistration).Assembly;
        Type Internal(string name) => app.GetType("SiloPlayer.Views.Admin.Tv." + name, throwOnError: true)!;
        var (seam, factory) = (Internal("IAdminTvScheduleSection"), Internal("IAdminTvScheduleSectionFactory"));

        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousServices = field.GetValue(null);
        var previousContent = window.Content;
        var body = new StackPanel { Spacing = 20, Padding = new(32, 24, 32, 160) };
        var scroller = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var root = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"], Children = { scroller } };
        Section? section = null;
        using var owner = authority.Capture();
        try
        {
            field.SetValue(null, services);
            window.Content = root;
            Current = root;

            async Task SizeAsync(int width, int height = 900)
            {
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height));
                await Until(() => root.XamlRoot != null && Math.Abs(root.XamlRoot.Size.Width * root.XamlRoot.RasterizationScale - width) < 2 && Math.Abs(root.ActualWidth - root.XamlRoot.Size.Width) < 1, "window of " + width);
                await Until(() => Math.Abs(root.XamlRoot!.Size.Height * root.XamlRoot.RasterizationScale - height) < 2 && Math.Abs(root.ActualHeight - root.XamlRoot.Size.Height) < 1, "window " + height + " high");
                await Task.Delay(200);
            }

            // The app has one set of lists for all visits: another one reads them again.
            async Task ReadAgainAsync()
            {
                Leave();
                await services.DisposeAsync();
                field.SetValue(null, services = Build());
            }

            object Channel(string kind = "", string? color = "teal", int guideMin = 300, string number = "12") =>
                Activator.CreateInstance(Internal("AdminTvScheduleChannel"), "Harbor Nights and Late Movies", number, color, null, kind, guideMin)!;

            void Leave()
            {
                section?.Dispose();
                section = null;
                body.Children.Clear();
            }

            Section Open(string? rule = null, string? preset = null, bool airing = false, bool shown = true)
            {
                Leave();
                var context = Activator.CreateInstance(Internal("AdminTvScheduleContext"), owner, rule == null ? null : "7", rule == null ? null : JsonNode.Parse(rule)!.AsObject(), airing, preset)!;
                section = new(factory.GetMethod("Create")!.Invoke(services.GetRequiredService(factory), [context])!, seam);
                section.Listen();
                body.Children.Add(new Border { Height = 180, Child = new TextBlock { Text = "Channel details", FontSize = 24 } });
                body.Children.Add(section.Root);
                if (shown) section.Call("ShowChannel", Channel());
                scroller.ChangeView(null, 0, null, true);
                return section;
            }

            T Get<T>(string id) where T : FrameworkElement => Find<T>(root, id) ?? throw new InvalidOperationException("Not in the section: " + id);
            FrameworkElement Lane() => Tree(root).OfType<FrameworkElement>().First(element => element.GetType().Name == "AdminTvPreviewLaneView");
            bool LaneShown() => Tree(root).OfType<FrameworkElement>().Any(element => element.GetType().Name == "AdminTvPreviewLaneView" && IsShown(element));
            async Task SettledAsync()
            {
                await Until(LaneShown, "the row");
                await Until(() => Lane().Opacity == 1, "the row is of now");
                await Task.Delay(250);
            }
            // Collections are asked for at the start: they are there, or refused, before the page is judged.
            async Task SettledListsAsync()
            {
                await Until(() => server.Calls.Any(call => call.Op.EndsWith("/api/v2/admin/collections")), "the collections were asked for");
                await Task.Delay(300);
            }
            Dictionary<string, Rect> Places(params string[] ids) => ids.ToDictionary(id => id, id => Bounds(Get<FrameworkElement>(id), body));
            string Body() => section!.Body ?? "";
            JsonObject? LastAsked() => server.Calls.LastOrDefault(call => call.Op.EndsWith("schedule-rule-preview") && call.Body?["count_only"] == null).Body;
            JsonNode SavedFilter() => JsonNode.Parse(Body())!["filter"]!;
            async Task CheckPreviewFilterAsync()
            {
                var filter = SavedFilter();
                await Until(() => JsonNode.DeepEquals(LastAsked()?["filter"], filter), "the full preview uses the save filter: " + filter);
                await SettledAsync();
            }
            ScrollViewer Scroller() => (ScrollViewer)Property(Lane(), "Scroller")!;
            void ClosePopups() { foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)) popup.IsOpen = false; }
            bool OffersCard(string choice) => IsShown(Find<FrameworkElement>(root, "TvScheduleOrder_" + choice));
            async Task StayedAsync(Dictionary<string, Rect> before, string what)
            {
                // At the top of the page the held preview stands in its own place.
                scroller.ChangeView(null, 0, null, true);
                await Until(() => scroller.VerticalOffset == 0, "the top of the page");
                await Task.Delay(60);
                foreach (var (id, was) in before)
                {
                    var now = Bounds(Get<FrameworkElement>(id), body);
                    Check(Near(was, now), $"{what}: {id} keeps its place ({was.X:0.#},{was.Y:0.#} {was.Width:0.#}x{was.Height:0.#} to {now.X:0.#},{now.Y:0.#} {now.Width:0.#}x{now.Height:0.#})");
                }
            }

            await SizeAsync(1440);

            await Step("the first preview comes into its own room", async () =>
            {
                server.HoldPreview = new();
                Open(Everything);
                await Until(() => Texts(root).Contains("Quiet Harbor") && Texts(root).Any(text => text.StartsWith("Films")), "what the channel is made from");
                await Task.Delay(300);
                var before = Places("TvSchedulePreview", "TvScheduleWhat", "TvScheduleHow");
                await CaptureAsync(root, "schedule-loading-1440.png");
                server.HoldPreview.SetResult();
                server.HoldPreview = null;
                await SettledAsync();
                await StayedAsync(before, "from the placeholder to the row");
                await CaptureAsync(root, "schedule-everything-1440.png");
                await CaptureAsync(body, "schedule-everything-whole-1440.png");
                Check(!section!.Is("Dirty") && section.Changes > 0, "looking at a channel changes nothing of it");
                Check(server.Calls.Count(call => call.Op.EndsWith("schedule-rule-preview") && call.Body?["count_only"] == null) == 1, "the preview was asked for once");
            });

            await Step("a cell is picked by the keys and by a press", async () =>
            {
                var row = Get<UserControl>("TvPreviewLane");
                var cells = Tree(row).OfType<FrameworkElement>().Where(cell => cell.GetType().Name == "AdminTvPreviewCellView" && cell.Visibility == Visibility.Visible).ToArray();
                Check(cells.Length is > 5 and < 60, cells.Length + " cells are made");
                ((ISelectionItemProvider)FrameworkElementAutomationPeer.CreatePeerForElement(cells[1]).GetPattern(PatternInterface.SelectionItem)).Select();
                await Task.Delay(150);
                Check(Texts(Get<FrameworkElement>("TvPreviewDetail")).Any(text => text.StartsWith("Cold Meridian")), "the line under the row says what is picked");
                await CaptureAsync(Get<FrameworkElement>("TvSchedulePreview"), "schedule-picked-1440.png");
            });

            await Step("the arrow keys go along the row", async () =>
            {
                Open(Everything);
                await SettledAsync();
                bool Says(string text) => Texts(Get<FrameworkElement>("TvPreviewDetail")).Any(line => line.StartsWith(text));
                bool PickedIsDrawn() => Tree(Lane()).OfType<FrameworkElement>().Any(cell => cell.GetType().Name == "AdminTvPreviewCellView" && cell.Visibility == Visibility.Visible
                    && ((ISelectionItemProvider)FrameworkElementAutomationPeer.CreatePeerForElement(cell).GetPattern(PatternInterface.SelectionItem)).IsSelected);
                Activate(window);
                Get<UserControl>("TvPreviewLane").Focus(FocusState.Keyboard);
                await Until(() => Says("Night Harbor"), "the keys start at what is on");
                await KeyAsync(window, VirtualKey.Right, () => Says("Cold Meridian"), "the next program");
                await KeyAsync(window, VirtualKey.End, () => Scroller().HorizontalOffset > 3000, "the last program is in view");
                await Task.Delay(150);
                Check(PickedIsDrawn(), "the last program is drawn, and picked");
                await CaptureAsync(Get<FrameworkElement>("TvSchedulePreview"), "schedule-last-program-1440.png");
                await KeyAsync(window, VirtualKey.Home, () => Scroller().HorizontalOffset == 0 && Says("Night Harbor"), "back at what is on");
                await KeyAsync(window, VirtualKey.Right, () => Says("Cold Meridian"), "the next program again");
                await KeyAsync(window, VirtualKey.Left, () => Says("Night Harbor"), "the program before");
                Check(true, "Right, End, Home and Left each reach their program");
            });

            await Step("the channel is typed into while it is looked at", async () =>
            {
                Color[] Stripes() => [.. Tree(Lane()).OfType<FrameworkElement>().Where(cell => cell.GetType().Name == "AdminTvPreviewCellView" && cell.Visibility == Visibility.Visible)
                    .SelectMany(cell => Tree(cell).OfType<Border>()).Where(part => part.Visibility == Visibility.Visible && part.CornerRadius is { TopLeft: 8, TopRight: 0 })
                    .Select(part => ((SolidColorBrush)part.BorderBrush).Color).Distinct()];
                Check(Stripes().Length == 2, "movies and episodes have a color each");
                Scroller().ChangeView(400, null, null, true);
                await Task.Delay(200);
                var asked = server.Calls.Count;
                section!.Call("ShowChannel", Channel(kind: "news", color: "pink", number: "7.1"));
                await Task.Delay(1200);
                Check(Stripes().Length == 1 && Texts(root).Contains("7.1"), "one type for the channel colors every program, and the number is the new one");
                Check(Math.Abs(Scroller().HorizontalOffset - 400) < 1 && server.Calls.Count == asked, "neither moves the row nor asks for it again");
                await CaptureAsync(Get<FrameworkElement>("TvSchedulePreview"), "schedule-news-1440.png");
                section.Call("ShowChannel", Channel(kind: "none", color: null));
                await Task.Delay(150);
                Check(Stripes().Length == 0, "no type colors none");
                await CaptureAsync(Get<FrameworkElement>("TvSchedulePreview"), "schedule-no-type-1440.png");
            });

            await Step("the preview stays in view, and takes what is pressed on it there", async () =>
            {
                scroller.ChangeView(null, 420, null, true);
                await Until(() => Math.Abs(scroller.VerticalOffset - 420) < 1, "the scroll");
                await Task.Delay(300);
                var pane = Get<FrameworkElement>("TvSchedulePreview");
                // Under the pinned preview the page has other controls: the press must reach the preview.
                var inside = root.TransformToVisual(null).TransformPoint(new Point(body.Padding.Left + 60, 8 + 20));
                var hit = VisualTreeHelper.FindElementsInHostCoordinates(inside, root).ToArray();
                Check(hit.Contains(pane), "a press on the pinned preview reaches it (found " + string.Join(", ", hit.Take(4).Select(element => element.GetType().Name)) + ")");
                await CaptureAsync(root, "schedule-pinned-1440.png");
                var last = Get<Control>("TvScheduleReshuffleShows");
                last.StartBringIntoView(new() { AnimationDesired = false });
                await Task.Delay(200);
                scroller.ChangeView(null, scroller.ScrollableHeight, null, true);
                await Task.Delay(200);
                Get<Control>("TvScheduleSearch").Focus(FocusState.Keyboard);
                await Task.Delay(400);
                var box = Bounds(Get<FrameworkElement>("TvScheduleSearch"), root);
                Check(box.Y > 8 + pane.ActualHeight, $"a control reached by keyboard stands clear of the preview (at {box.Y:0}, preview {pane.ActualHeight:0})");
                await CaptureAsync(root, "schedule-search-focused-1440.png");
            });

            await Step("the search, a pick, and the seasons", async () =>
            {
                Open(preset: "series");
                Check((bool)section!.Call("FocusStart")!, "the series start puts focus in the search");
                await Until(() => Texts(root).Contains("Nothing to play yet"), "nothing to play");
                await CaptureAsync(root, "schedule-empty-1440.png");
                var before = Places("TvSchedulePreview", "TvScheduleWhat", "TvScheduleHow");
                Get<TextBox>("TvScheduleSearch").Text = "harbor";
                // Text a test puts in the box is typed as far as the box can tell.
                await Until(() => Texts(Get<FrameworkElement>("TvScheduleHits")).Contains("Quiet Harbor"), "the shows");
                await Task.Delay(150);
                await StayedAsync(before, "the list hangs over the page");
                await CaptureAsync(root, "schedule-hits-1440.png");
                await Click(Get<Button>("TvScheduleHit0"));
                await Until(() => IsShown(Find<FrameworkElement>(root, "TvScheduleSeasons_series:a")), "the pick");
                Check(section.Is("Touched") && !section.Is("SelectsNothing") && section.Body!.Contains("series:a"), "the pick is in the body: " + section.Body);
                await SettledAsync();
                await Click(Get<Button>("TvScheduleSeasons_series:a"));
                await Until(() => PopupTexts(root).Contains("Season 3"), "the seasons");
                await CapturePopupAsync(root, "schedule-seasons-1440.png");
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)) popup.IsOpen = false;
                await Task.Delay(150);
                await CaptureAsync(root, "schedule-one-show-1440.png");
                await Click(Get<Button>("TvScheduleLibraries"));
                await Until(() => PopupTexts(root).Contains("Films"), "the libraries");
                Check(!PopupTexts(root).Contains("Audiobooks"), "a library without video is not offered");
                await CapturePopupAsync(root, "schedule-libraries-1440.png");
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)) popup.IsOpen = false;
            });

            await Step("the search is reached and left by the keys", async () =>
            {
                Open();
                Check(!(bool)section!.Call("FocusStart")!, "a blank channel starts at its name");
                await SettledListsAsync();
                Activate(window);
                Get<Control>("TvScheduleSearch").Focus(FocusState.Keyboard);
                await KeyAsync(window, VirtualKey.Down, () => IsShown(Find<FrameworkElement>(root, "TvScheduleHits")), "the list opens");
                await Until(() => Texts(Get<FrameworkElement>("TvScheduleHits")).Contains("Staff picks"), "the collections");
                await KeyAsync(window, VirtualKey.Down, () => FocusedId(root) == "TvScheduleHit0", "into the list");
                await KeyAsync(window, VirtualKey.Escape, () => FocusedId(root) == "TvScheduleSearch" && !IsShown(Find<FrameworkElement>(root, "TvScheduleHits")), "out of it");
                await KeyAsync(window, VirtualKey.Down, () => IsShown(Find<FrameworkElement>(root, "TvScheduleHits")), "the list again");
                await KeyAsync(window, VirtualKey.Tab, () => FocusedId(root) == "TvScheduleHit0", "Tab goes into the list");
                Get<Control>("TvScheduleScope").Focus(FocusState.Keyboard);
                await Until(() => !IsShown(Find<FrameworkElement>(root, "TvScheduleHits")), "the list closes when it is left");
                Check(!section.Is("Touched"), "the list opens, takes the keys and closes, and nothing is chosen by it");
            });

            await Step("a rule, a library and the episodes", async () =>
            {
                Open();
                await SettledListsAsync();
                var before = Places("TvSchedulePreview");
                await Click(Get<Button>("ChannelRuleAdd"));
                await Until(() => IsShown(Find<FrameworkElement>(root, "TvScheduleUnfinished")), "a rule that is not filled in is counted");
                await Until(() => Under(FocusManager.GetFocusedElement(root.XamlRoot) as DependencyObject, Get<FrameworkElement>("TvScheduleRules")), "its value takes focus");
                Check(section!.Is("Touched") && section.Is("SelectsNothing") && section.Body == null, "a rule that is not filled in plays nothing");
                Check(Texts(root).Contains("that match") && Texts(root).Contains("Nothing to play yet"), "the sentence goes on to the rules");
                await StayedAsync(before, "a new rule");
                await Click(Get<Button>("TvScheduleLibraries"));
                await Until(() => PopupTexts(root).Contains("Shows"), "the libraries");
                await ToggleAsync(root, "TvScheduleLibraries_2");
                await Until(() => Body().Contains("\"library_ids\":[\"2\"]"), "the library is in the body");
                ClosePopups();
                await SettledAsync();
                await Click(Get<Button>("TvScheduleEpisodes"));
                Get<TextBox>("TvScheduleMentions").Text = "Christmas, holiday";
                await Until(() => Body().Contains("\"mentions\":[\"Christmas\",\"holiday\"]"), "the words are in the body");
                Get<ToggleSwitch>("TvScheduleSpecials").IsOn = false;
                await Until(() => Body().Contains("\"skip_specials\":true"), "no specials");
                await Task.Delay(300);
                await CaptureAsync(body, "schedule-rule-library-episodes-1440.png");
                await Click(Get<Button>("TvScheduleEpisodes"));
                Check(Texts(Get<FrameworkElement>("TvScheduleEpisodes")).Any(text => text.StartsWith("No specials")), "closed, the episodes say what is chosen");
                await StayedAsync(before, "all of it");
            });

            await Step("unfinished numbers and ranges are neither previewed nor saved", async () =>
            {
                var page = Open("""
                    {"filter":{"media_scope":"video","library_ids":["2"],"match":"all","groups":[{"match":"all","rules":[
                      {"field":"year","op":"gte","value":1990},{"field":"year","op":"between","value":[2000,2009]}]}]},"ordering":"added"}
                    """);
                await SettledAsync();
                var original = SavedFilter();
                TextBox Box(string value) => Tree(Get<FrameworkElement>("TvScheduleRules")).OfType<TextBox>().Single(box => box.Text == value);
                bool Unfinished(int count) => IsShown(Find<FrameworkElement>(root, "TvScheduleUnfinished"))
                    && Get<TextBlock>("TvScheduleUnfinished").Text.StartsWith(count + " incomplete rule");
                Box("1990").Text = "";
                await Until(() => Unfinished(1), "the cleared year is unfinished");
                Check(!Body().Contains("1990") && Body().Contains("[2000,2009]"), "only the complete range remains");
                await CheckPreviewFilterAsync();

                var upper = Box("2009");
                upper.Text = "";
                await Until(() => Unfinished(2), "the cleared endpoint is unfinished");
                Check(SavedFilter()["groups"] == null, "neither old number is saved");
                await CheckPreviewFilterAsync();
                upper.Text = "2010";
                await Until(() => Unfinished(1) && Body().Contains("[2000,2010]"), "the range is complete again");
                upper.Text = ",2011";
                await Until(() => Unfinished(2) && SavedFilter()["groups"] == null, "a comma in one endpoint is not a separator");
                await CheckPreviewFilterAsync();
                await Click(Get<Button>("ChannelRuleAdd"));
                await Until(() => Unfinished(3), "the unfinished lines survive a rebuild");
                Check(Box(",2011").IsLoaded && Box("2000").IsLoaded, "the two endpoints keep their own text");
                page.Call("Discard");
                await Until(() => !page.Is("Dirty") && !IsShown(Find<FrameworkElement>(root, "TvScheduleUnfinished")), "discard restores both numbers");
                await Until(() => Tree(Get<FrameworkElement>("TvScheduleRules")).OfType<TextBox>()
                    .Count(box => box.IsLoaded && box.Text is "1990" or "2009") == 2, "both restored year fields are loaded");
                Check(JsonNode.DeepEquals(original, SavedFilter()) && Box("1990").IsLoaded && Box("2009").IsLoaded, "the stored values are back on screen and in the body");
            });

            await Step("every group join displays the single previewed and saved match", async () =>
            {
                var page = Open("""
                    {"filter":{"media_scope":"video","match":"any","groups":[
                      {"match":"all","rules":[{"field":"year","op":"gte","value":1990}]},
                      {"match":"all","rules":[{"field":"year","op":"lte","value":1999}]},
                      {"match":"all","rules":[{"field":"genre","op":"is","value":"Drama"}]}]},"ordering":"added"}
                    """);
                await SettledAsync();
                var first = Get<ComboBox>("ChannelRuleJoin1");
                var second = Get<ComboBox>("ChannelRuleJoin2");
                async Task Choose(ComboBox join, int index, string match)
                {
                    join.SelectedIndex = index;
                    await Until(() => first.SelectedIndex == index && second.SelectedIndex == index, "both joins show " + match);
                    Check(SavedFilter()["match"]!.GetValue<string>() == match, "the saved match is " + match);
                    await CheckPreviewFilterAsync();
                }
                await Choose(first, 0, "all");
                // Do not reuse the cached preview of the initial OR rule.
                page.Call("ShowChannel", Channel(guideMin: 60));
                await Choose(second, 1, "any");
            });

            await Step("abandoning a group preserves a fixed shuffle", async () =>
            {
                var page = Open("""{"filter":{"media_scope":"video","match":"all","groups":[{"match":"all","rules":[{"field":"year","op":"gte","value":1990}]}]},"ordering":"shuffle","seed":41}""");
                await SettledAsync();
                var original = SavedFilter();
                await Click(Get<Button>("ChannelRuleAddGroup"));
                await Until(() => IsShown(Find<FrameworkElement>(root, "TvScheduleUnfinished")), "the new group is unfinished");
                await CheckPreviewFilterAsync();
                Check(!page.Is("Dirty") && LastAsked()!["rotation"] == null, "an unfinished group does not change the shuffle");
                await Click(Get<Button>("ChannelRuleRemoveGroup1"));
                await Until(() => !IsShown(Find<FrameworkElement>(root, "TvScheduleUnfinished")), "the group is gone");
                Check(!page.Is("Dirty") && JsonNode.DeepEquals(original, SavedFilter()), "the single group has its original join again");
            });

            await Step("clearing or replacing a suggestion drops the old selection", async () =>
            {
                foreach (var replacement in new[] { "", "New" })
                {
                    Open("""
                        {"filter":{"media_scope":"video","library_ids":["2"],"match":"all","groups":[{"match":"all","rules":[
                          {"field":"genre","op":"is","value":"Drama"},{"field":"actor","op":"is","value":"Ada Berg"}]}]},"ordering":"added"}
                        """);
                    await SettledAsync();
                    foreach (var value in new[] { "Drama", "Ada Berg" })
                    {
                        var search = Tree(Get<FrameworkElement>("TvScheduleRules")).OfType<AutoSuggestBox>().Single(box => box.Text == value);
                        // Edit the inner box as the user does, not the suggestion control's programmatic Text property.
                        var input = Tree(search).OfType<TextBox>().First();
                        input.Focus(FocusState.Keyboard);
                        input.SelectAll();
                        input.SelectedText = replacement;
                        await Until(() => search.Text == replacement && !Body().Contains(value), "the old selection is removed: " + value);
                        Check(!Body().Contains("New"), "typing alone does not select a suggestion");
                    }
                    await Until(() => SavedFilter()["groups"] == null && IsShown(Find<FrameworkElement>(root, "TvScheduleUnfinished")), "both selections are unfinished");
                    await CheckPreviewFilterAsync();
                }
            });

            // Official #7156.
            await Step("choosing which versions play", async () =>
            {
                Open(Everything);
                await SettledAsync();
                var before = Places("TvSchedulePreview", "TvScheduleWhat", "TvScheduleOrder_ShuffleShows");
                bool Chosen(string versions) => Get<RadioButton>("TvScheduleVersions_" + versions).IsChecked == true;
                Check(Chosen("any") && !Body().Contains("versions") && Texts(root).Contains("Schedules every movie and episode that matches, including those only in 4K."), "any version is what a rule without the choice plays");
                Activate(window);
                Get<Control>("TvScheduleVersions_any").Focus(FocusState.Keyboard);
                await KeyAsync(window, VirtualKey.Right, () => Body().Contains("\"versions\":\"skip_4k_only\"") && FocusedId(root) == "TvScheduleVersions_skip_4k_only", "the next choice, with focus on it");
                await Until(() => LastAsked()?["versions"]?.GetValue<string>() == "skip_4k_only", "the choice is previewed");
                await SettledAsync();
                await StayedAsync(before, "another choice of versions");
                await KeyAsync(window, VirtualKey.Right, () => Body().Contains("\"versions\":\"has_4k\""), "only what has 4K");
                section!.Call("ShowRefusals", new Dictionary<string, string> { ["versions"] = "Not on this server." });
                await Until(() => IsShown(Find<FrameworkElement>(root, "TvScheduleVersionsError")), "a refusal stands at the choice");
                section.Call("ShowRefusals", new Dictionary<string, string>());
                section.Call("Discard");
                await Until(() => !section.Is("Dirty") && Chosen("any"), "the stored choice is back");

                var search = Get<TextBox>("TvScheduleSearch");
                var skip = Get<RadioButton>("TvScheduleVersions_skip_4k_only");
                // Space raises a real Click. Move focus away during Checked, before Click, so the
                // radio cannot pass by keeping the keyboard focus it needed to receive Space.
                var focusedSearch = false;
                void FocusSearch(object sender, RoutedEventArgs args)
                {
                    search.Focus(FocusState.Keyboard);
                    focusedSearch = FocusedId(root) == "TvScheduleSearch";
                }
                skip.IsTabStop = true;
                skip.Focus(FocusState.Keyboard);
                await Until(() => FocusedId(root) == "TvScheduleVersions_skip_4k_only", "the radio can receive Space");
                skip.Checked += FocusSearch;
                try
                {
                    await KeyAsync(window, VirtualKey.Space, () => focusedSearch && Chosen("skip_4k_only") && skip.FocusState == FocusState.Pointer, "the clicked choice takes pointer focus from the search");
                }
                finally { skip.Checked -= FocusSearch; }
                await KeyAsync(window, VirtualKey.Right, () => Chosen("has_4k") && FocusedId(root) == "TvScheduleVersions_has_4k", "the arrow continues from the clicked choice");
            });

            await Step("choosing how it plays", async () =>
            {
                Open(Everything);
                await SettledAsync();
                var before = Places("TvSchedulePreview", "TvScheduleWhat", "TvScheduleOrder_ShuffleShows");
                Activate(window);
                Get<Control>("TvScheduleOrder_ShuffleShows").Focus(FocusState.Keyboard);
                await KeyAsync(window, VirtualKey.Down, () => Body().Contains("\"ordering\":\"shuffle\"") && FocusedId(root) == "TvScheduleOrder_Shuffle", "the next way, with focus on it");
                await Until(() => IsShown(Find<FrameworkElement>(root, "TvScheduleReshuffle")), "its settings");
                await Click(Get<Button>("TvScheduleReshuffle"));
                await Until(() => Texts(root).Contains("The preview shows the new order; save to use it."), "the new order waits to be saved");
                var seed = JsonNode.Parse(Body())!["seed"]!.GetValue<long>();
                await Until(() => LastAsked()?["seed"]?.GetValue<long>() == seed, "the new order is previewed");
                await SettledAsync();
                await CaptureAsync(Get<FrameworkElement>("TvScheduleHow").Parent is FrameworkElement how ? how : root, "schedule-reshuffled-1440.png");
                Get<Control>("TvScheduleReshuffle").Focus(FocusState.Keyboard);
                await KeyAsync(window, VirtualKey.Down, () => true, "a key on the button changes no way");
                Check(Body().Contains("\"ordering\":\"shuffle\""), "the arrow keys are the cards' alone");
                Get<Control>("TvScheduleOrder_Shuffle").Focus(FocusState.Keyboard);
                await KeyAsync(window, VirtualKey.Down, () => Body().Contains("\"oldest_first\"") && FocusedId(root) == "TvScheduleOrder_Date", "by release date");
                await Until(() => IsShown(Find<FrameworkElement>(root, "TvScheduleDirection")), "which way the dates run");
                Get<ComboBox>("TvScheduleDirection").SelectedIndex = 1;
                await Until(() => Body().Contains("\"newest_first\""), "newest first");
                await Task.Delay(200);
                await CaptureAsync(body, "schedule-by-date-1440.png");
                await KeyAsync(window, VirtualKey.Up, () => Body().Contains("\"ordering\":\"shuffle\""), "back up");
                await KeyAsync(window, VirtualKey.Down, () => Body().Contains("\"newest_first\""), "the dates run the way they ran before");
                await StayedAsync(before, "another way to play");
                Get<ComboBox>("TvScheduleDirection").SelectedIndex = 0;
                await Until(() => Lane().Opacity < 1, "the row of before is faded");
                await Task.Delay(250);
                await CaptureAsync(Get<FrameworkElement>("TvSchedulePreview"), "schedule-updating-1440.png");
                section!.Call("Discard");
                await Until(() => !section.Is("Dirty") && IsShown(Find<FrameworkElement>(root, "TvScheduleReshuffleShows")), "the stored way is back");
                await StayedAsync(before, "and back");
            });

            await Step("movies only", async () =>
            {
                Open(Everything);
                await SettledAsync();
                Get<ComboBox>("TvScheduleScope").SelectedIndex = 1;
                await Until(() => !OffersCard("ShuffleShows") && !IsShown(Find<FrameworkElement>(root, "TvScheduleEpisodes")), "neither shows nor episodes are asked about");
                Check(Texts(root).Contains("Any movie can come next.") && !IsShown(Find<FrameworkElement>(root, "TvScheduleSeasons_series:a")), "the words are of movies, and a show has no seasons");
                Check(!Body().Contains("episodes\":{"), "the episodes are not in the body: " + Body());
                await SettledAsync();
                await CaptureAsync(body, "schedule-movies-only-1440.png");
                Get<ComboBox>("TvScheduleScope").SelectedIndex = 0;
                await Until(() => OffersCard("ShuffleShows") && Texts(root).Contains("Seasons 1\u20133"), "what was chosen of the shows is back");
                Check(!section!.Is("Dirty"), "and nothing is unsaved");
            });

            await Step("an old rule, and one that plays nothing until it is saved", async () =>
            {
                Open("""{"sources":{"series_ids":["series:a","series:z"],"match":"any"},"filter":{"media_scope":"video"},"selector":{},"ordering":"shuffle_shows","seed":41,"anchor_at":"2026-01-01T00:00:00Z"}""");
                await SettledAsync();
                Check(Texts(root).Contains("This channel repeats one order until your next schedule change.") && Texts(root).Contains("Two-part episodes play together after your next schedule change."),
                    "an old rule says that it repeats one order");
                Check(!section!.Is("Dirty") && LastAsked() is { } old && old["rotation"] == null && old["seed"]!.GetValue<long>() == 41, "it is previewed as it airs, and nothing is unsaved");
                await CaptureAsync(body, "schedule-old-rule-1440.png");
                Open("""{"sources":{"library_collection_ids":["lc_4"],"series_ids":[],"match":"any"},"selector":{"library_collection_id":"lc_4"},"ordering":"shuffle"}""");
                await Until(() => IsShown(Find<FrameworkElement>(root, "TvScheduleNeedsResave")), "it plays nothing until it is saved again");
                Check(section!.Is("Dirty") && section.Body != null, "it is offered to be saved as it stands");
                await SettledAsync();
                await CaptureAsync(root, "schedule-needs-resave-1440.png");
                section.Call("Adopt", "7", JsonNode.Parse(Body())!.AsObject(), false);
                await Until(() => !IsShown(Find<FrameworkElement>(root, "TvScheduleNeedsResave")) && !section.Is("Dirty"), "saved, it plays");
            });

            await Step("a save, a conflict, and back to what is stored", async () =>
            {
                // A line that is not filled in is not stored: without one the panels are as high after the save.
                var stored = JsonNode.Parse(Everything)!.AsObject();
                stored["filter"]!["groups"]!.AsArray().RemoveAt(1);
                Open(stored.ToJsonString());
                await SettledAsync();
                var before = Places("TvSchedulePreview", "TvScheduleWhat", "TvScheduleHow");
                var changes = section!.Changes;
                Get<ComboBox>("TvSchedulePerTurn").SelectedIndex = 4;
                await Until(() => section.Is("Dirty") && section.Changes > changes, "an edit is unsaved, and the page is told");
                await Until(() => LastAsked()?["rotation"]?["episodes_per_turn"]?.GetValue<int>() == 5, "the edit is previewed");
                await SettledAsync();
                var asked = server.Calls.Count(call => call.Op.EndsWith("schedule-rule-preview"));
                // A write without a seed keeps the stored seed in the server's response.
                var saved = JsonNode.Parse(Body())!.AsObject();
                saved["seed"] = stored["seed"]!.DeepClone();
                section.Call("Adopt", "7", saved, true);
                Check(!section.Is("Dirty"), "a save leaves nothing unsaved");
                await Until(() => server.Calls.Count(call => call.Op.EndsWith("schedule-rule-preview")) > asked, "a save changes what the channel goes on from: the preview is read again");
                await SettledAsync();
                Check(Get<ComboBox>("TvSchedulePerTurn").SelectedIndex == 4, "what was saved stays chosen");
                await StayedAsync(before, "a save");

                await Click(Get<Button>("TvScheduleRemove_series:z"));
                await Until(() => section.Is("Dirty") && Find<FrameworkElement>(root, "TvScheduleRemove_series:z") == null, "a show less");
                section.Call("Discard");
                await Until(() => !section.Is("Dirty") && Find<FrameworkElement>(root, "TvScheduleRemove_series:z") != null, "it is back");
                await StayedAsync(before, "nothing is changed any more");

                Get<ComboBox>("TvScheduleStart").SelectedIndex = 0;
                await Until(() => section.Is("Dirty"), "another edit");
                var latest = stored.DeepClone().AsObject();
                latest["filter"] = JsonNode.Parse("""{"media_scope":"series","match":"all","groups":[{"match":"all","rules":[{"field":"genre","op":"is","value":"Comedy"}]}]}""");
                var said = section.Call("Rebase", latest, true)!;
                string Names(string part) => string.Join(", ", (IEnumerable<string>)Property(said, part)!);
                // Episodes per turn went from the saved five to the two of the newer rule.
                Check(Names("Updated") == "Rules, Episodes per turn" && Names("Kept") == "Shows start at" && Names("Overwrites") == "",
                    $"a conflict says what is new ({Names("Updated")}), what stays ({Names("Kept")}) and what both changed ({Names("Overwrites")})");
                await Until(() => Get<ComboBox>("TvScheduleScope").SelectedIndex == 2 && Tree(Get<FrameworkElement>("TvScheduleRules")).OfType<TextBox>().Any(box => box.Text == "Comedy"), "the rules are those of the newer rule");
                Check(section.Is("Dirty") && Get<ComboBox>("TvScheduleStart").SelectedIndex == 0, "the edit of this page stays, unsaved");
                await SettledAsync();
                await CaptureAsync(body, "schedule-after-conflict-1440.png");
            });

            await Step("unavailable libraries can be removed and the library preset can retry", async () =>
            {
                await ReadAgainAsync();
                server.FailLibraries = true;
                try
                {
                    Open(Everything);
                    await SettledAsync();
                    await Click(Get<Button>("TvScheduleLibraries"));
                    await Until(() => PopupTexts(root).Contains("Could not load libraries."), "the library read failed");
                    Check(!PopupTexts(root).Contains("#1") && !PopupTexts(root).Contains("Deleted or hidden")
                        && Body().Contains("\"library_ids\":[\"1\",\"2\"]"), "a failed read keeps the selected ids without claiming they are gone");
                    ClosePopups();
                    Open(preset: "library");
                    await SettledListsAsync();
                    await Click(Get<Button>("TvScheduleLibraries"));
                    await Until(() => PopupTexts(root).Contains("Retry"), "the preset offers a retry");
                    server.FailLibraries = false;
                    await Click(InPopup<Button>(root, "TvScheduleLibraries_retry"));
                    await Until(() => PopupTexts(root).Contains("Shows"), "the open menu refreshes");
                    await ToggleAsync(root, "TvScheduleLibraries_2");
                    Check(Body().Contains("\"library_ids\":[\"2\"]"), "a library can be picked after retrying");
                }
                finally { server.FailLibraries = false; ClosePopups(); }
            });

            await Step("confirmed deleted libraries keep the picker and preview usable", async () =>
            {
                const string someGone = """{"filter":{"media_scope":"video","library_ids":["1","99"]},"ordering":"shuffle","seed":8}""";
                const string allGone = """{"filter":{"media_scope":"video","library_ids":["99"]},"ordering":"shuffle","seed":8}""";
                async Task CaptureWarningAsync(string name)
                {
                    var warning = Get<TextBlock>("TvScheduleUnavailableLibraries");
                    warning.StartBringIntoView(new() { AnimationDesired = false, VerticalAlignmentRatio = .6 });
                    await Until(() => Bounds(warning, root) is var bounds && bounds.Top >= 240 && bounds.Bottom <= root.ActualHeight - 80,
                        "the warning and library controls are in the viewport");
                    await CaptureAsync(root, name);
                }
                foreach (var width in new[] { 1440, 420 })
                {
                    await SizeAsync(width);
                    var held = server.HoldLibraries = new();
                    try
                    {
                        Open(someGone);
                        await Until(() => Find<TextBlock>(root, "TvScheduleUnavailableLibraries") is { IsLoaded: true }, "the library warning is mounted");
                        var notice = Get<TextBlock>("TvScheduleUnavailableLibraries");
                        await Until(() => notice.IsLoaded && VisualTreeHelper.GetParent(notice) is FrameworkElement { ActualHeight: > 0 }, "room for the library warning");
                        if (width < 1440) await Click(Get<Button>("TvPreviewFold"));
                        var places = Places("TvSchedulePreview", "TvScheduleWhat", "TvScheduleSentence");
                        Check(notice.Text.Length == 0, "a pending library read does not report a deletion");
                        held.SetResult();
                        await Until(() => notice.Text.StartsWith("A library this channel"), "the confirmed warning");
                        await SettledAsync();
                        await StayedAsync(places, "the confirmed library warning");
                        Check(Body().Contains("\"library_ids\":[\"1\"]") && LastAsked()?["filter"]?["library_ids"]?.ToJsonString() == """["1"]""",
                            "save and preview omit the missing library");
                        await CaptureWarningAsync($"schedule-some-libraries-gone-{width}.png");
                        await Click(Get<Button>("TvScheduleLibraries"));
                        await Until(() => PopupTexts(root).Contains("Deleted or hidden"), "the unavailable library group");
                        Check(PopupTexts(root).Contains("1 unavailable library") && !PopupTexts(root).Contains("#99"), "the picker groups the unavailable ids without fake names");
                        await CapturePopupAsync(root, $"schedule-library-picker-{width}.png");
                        await ToggleAsync(root, "TvScheduleLibraries_unavailable");
                        await Until(() => !IsShown(notice), "the unavailable group is cleared");
                        Check(Body().Contains("\"library_ids\":[\"1\"]"), "clearing the unavailable group keeps the chosen library");
                        ClosePopups();
                        var help = Get<TextBlock>("TvScheduleRulesHelp");
                        await Until(() => IsShown(help) && help.Text.Length > 0 && help.ActualHeight > 0, "the rules hint is restored");
                        var gap = Bounds(Get<FrameworkElement>("TvScheduleSentence"), body).Top - Bounds(help, body).Bottom;
                        Check(gap >= 0 && gap <= 36, "a healthy selection leaves no empty warning row");
                        await CaptureAsync(root, $"schedule-library-restored-{width}.png");
                    }
                    finally
                    {
                        held.TrySetResult();
                        server.HoldLibraries = null;
                        ClosePopups();
                    }

                    Open(allGone);
                    await Until(() => section!.Is("AllLibrariesGone") && IsShown(Find<TextBlock>(root, "TvScheduleUnavailableLibraries")), "all libraries are gone");
                    Check(section!.Body == null && !LaneShown(), "all gone suppresses preview and the schedule body");
                    await CaptureWarningAsync($"schedule-all-libraries-gone-{width}.png");
                    await Click(Get<Button>("TvScheduleLibraries"));
                    await ToggleAsync(root, "TvScheduleLibraries_2");
                    if (width < 1440)
                    {
                        var fold = Get<Button>("TvPreviewFold");
                        await Until(() => IsShown(fold), "the preview can expand");
                        await Click(fold);
                    }
                    await CheckPreviewFilterAsync();
                    Check(!section.Is("AllLibrariesGone") && Body().Contains("\"library_ids\":[\"2\"]"), "picking another library restores a saveable schedule");
                    ClosePopups();
                }
                await SizeAsync(1440);
            });

            await Step("what cannot be read, and trying again", async () =>
            {
                (server.FailCollections, server.FailSeasons) = (true, true);
                await ReadAgainAsync();
                Open(Everything);
                await SettledAsync();
                await Until(() => Texts(root).Contains("Could not load collections."), "the collections failed");
                Check(IsShown(Find<FrameworkElement>(root, "TvScheduleRemove_lc_1")) && !section!.Is("Dirty"), "what is picked stays, by its id");
                await CaptureAsync(body, "schedule-collections-failed-1440.png");
                await Click(Get<Button>("TvScheduleSeasons_series:a"));
                await Until(() => PopupTexts(root).Contains("Retry"), "the seasons failed");
                Check(PopupTexts(root).Contains("Season 2"), "a season that is chosen is there all the same");
                await CapturePopupAsync(root, "schedule-seasons-failed-1440.png");
                server.Reset();
                await Click(InPopup<Button>(root, "TvScheduleSeasons_series:a_retry"));
                await Until(() => PopupTexts(root).Contains("Specials"), "the seasons");
                await ToggleAsync(root, "TvScheduleSeasons_series:a_2");
                await Until(() => Texts(root).Contains("Seasons 1, 3"), "a season less");
                Check(Body().Contains("\"seasons\":[1,3]") && Popups(root).Any(), "it is in the body, and the menu stays open: " + Body());
                ClosePopups();
                await Click(Get<Button>("TvScheduleCollectionsRetry"));
                await Until(() => Texts(root).Contains("Staff picks") && !Texts(root).Contains("Could not load collections."), "the collections");

                server.Preview = () => Server.Problem(503, "No room.", 1);
                Open(Everything);
                await Until(() => Texts(root).Contains("Server is still busy; preview unavailable."), "the server stays busy", 14000);
                var asked = server.Calls.Count;
                await Task.Delay(2500);
                Check(server.Calls.Count == asked, "it is not asked again by itself");
                var before = Places("TvSchedulePreview", "TvScheduleWhat");
                await CaptureAsync(Get<FrameworkElement>("TvSchedulePreview"), "schedule-preview-still-busy-1440.png");
                server.Preview = null;
                await Click(Get<Button>("TvPreviewTryAgain"));
                await SettledAsync();
                await StayedAsync(before, "asked again");
            });

            await Step("each start", async () =>
            {
                foreach (var preset in new[] { "genre", "library", "list" })
                {
                    Open(preset: preset);
                    await Task.Delay(400);
                    Check((bool)section!.Call("FocusStart")!, preset + " says where to start");
                    await Task.Delay(300);
                    Check(!section.Is("Touched"), preset + " is where the page starts, not an edit");
                    await CaptureAsync(root, $"schedule-start-{preset}-1440.png");
                }
            });

            await Step("what the preview has to say", async () =>
            {
                foreach (var (name, answer, text) in new (string, Func<HttpResponseMessage?>?, string)[]
                {
                    ("busy", () => Server.Problem(503, "No room.", 30), "Server is busy. Retrying in 30 seconds."),
                    ("nothing", () => Server.Reply(Server.Schedule(0, null, """{"title_count":0,"candidate_count":0,"airtime":[]}""")), "Nothing matches"),
                    ("over-limit", () => Server.Reply(Server.Schedule(48, null, """{"truncated":true,"total_title_count":64211,"capped":true}""")), "More than 50,000 files match"),
                    ("failed", () => Server.Problem(500, "The library could not be read."), "Try again"),
                })
                {
                    server.Preview = answer;
                    Open(Everything);
                    await Until(() => Texts(root).Contains(text), name);
                    await Task.Delay(200);
                    await CaptureAsync(Get<FrameworkElement>("TvSchedulePreview"), $"schedule-preview-{name}-1440.png");
                }
                server.Preview = null;
            });

            await Step("a day of a thousand clips", async () =>
            {
                server.Day = Server.Schedule(2000, 60);
                Open(Everything);
                await SettledAsync();
                var made = (int)Property(Lane(), "CellsMade")!;
                Check(made is > 100 and < 700, made + " of 1440 cells are made");
                var lane = (ScrollViewer)Property(Lane(), "Scroller")!;
                lane.ChangeView(2400, null, null, true);
                await Task.Delay(300);
                // Another answer to the same rule leaves the row where it was scrolled to.
                server.Day = Server.Schedule(2000, 60, """{"title_count":77}""");
                section!.Call("ShowChannel", Channel(guideMin: 60));
                await Until(() => Texts(root).Any(text => text.StartsWith("77 titles")), "the newer answer");
                await SettledAsync();
                Check(Math.Abs(lane.HorizontalOffset - 2400) < 1, $"a newer answer leaves the row at {lane.HorizontalOffset:0}");
                await CaptureAsync(Get<FrameworkElement>("TvSchedulePreview"), "schedule-clips-1440.png");
                server.Reset();
            });

            await Step("a save, a refusal and a way that is gone", async () =>
            {
                Open("""{"sources":{"library_collection_ids":["lc_1"]},"filter":{"media_scope":"video"},"ordering":"collection_order"}""");
                await SettledAsync();
                await Click(Get<Button>("TvScheduleRemove_lc_1"));
                await Until(() => section!.Is("OrderUnavailable") && section.Is("SelectsNothing"), "the order is gone");
                await Task.Delay(200);
                await CaptureAsync(body, "schedule-order-gone-1440.png");
                Open(Everything);
                await SettledAsync();
                section!.Call("ShowRefusals", new Dictionary<string, string> { ["episodes.mentions"] = "Use fewer words.", ["filter.groups"] = "Use at most 20 rules." });
                section.Call("SetBusy", true);
                await Task.Delay(200);
                Check(!Get<TextBox>("TvScheduleSearch").IsEnabled, "a save turns the inputs off");
                await CaptureAsync(body, "schedule-refused-busy-1440.png");
                section.Call("SetBusy", false);
            });

            await Step("a low window keeps its room", async () =>
            {
                await SizeAsync(1440, 640);
                Open(Everything);
                await SettledAsync();
                scroller.ChangeView(null, 420, null, true);
                await Until(() => Math.Abs(scroller.VerticalOffset - 420) < 1, "the scroll");
                await Task.Delay(300);
                bool PreviewIsOver() => VisualTreeHelper.FindElementsInHostCoordinates(root.TransformToVisual(null).TransformPoint(new Point(body.Padding.Left + 60, 28)), root)
                    .Contains(Get<FrameworkElement>("TvSchedulePreview"));
                Check(!PreviewIsOver(), "in a window 640 high the preview scrolls away");
                await CaptureAsync(root, "schedule-low-1440.png");
                await SizeAsync(1440);
                await Task.Delay(300);
                Check(PreviewIsOver(), "in a higher one it is held again");
            });

            foreach (var width in new[] { 900, 430 })
                await Step("narrow at " + width, async () =>
                {
                    await SizeAsync(width);
                    foreach (var unfolded in new[] { false, true })
                    {
                        server.HoldPreview = new();
                        Open(Everything);
                        await Until(() => Texts(root).Contains("Quiet Harbor") && Texts(root).Any(text => text.StartsWith("Films")), "what the channel is made from");
                        if (unfolded) await Click(Get<Button>("TvPreviewFold"));
                        await Task.Delay(300);
                        var before = Places("TvSchedulePreview", "TvScheduleWhat", "TvScheduleHow");
                        if (unfolded) await CaptureAsync(root, $"schedule-loading-{width}.png");
                        server.HoldPreview.SetResult();
                        server.HoldPreview = null;
                        if (unfolded) await SettledAsync();
                        await Until(() => IsShown(Find<FrameworkElement>(root, "TvPreviewFacts")), "the figures");
                        await Task.Delay(300);
                        await StayedAsync(before, unfolded ? "from the placeholder to the row" : "from the placeholder to the figures");
                        await CaptureAsync(unfolded ? root : body, $"schedule-{(unfolded ? "unfolded" : "everything")}-{width}.png");
                    }
                    var held = Places("TvSchedulePreview", "TvScheduleWhat");
                    await Click(Get<Button>("TvPreviewNext"));
                    await Until(() => Texts(Get<FrameworkElement>("TvPreviewDetail")).Any(text => text.StartsWith("Night Harbor")), "Next picks what is on");
                    await Click(Get<Button>("TvPreviewNext"));
                    await Until(() => Texts(Get<FrameworkElement>("TvPreviewDetail")).Any(text => text.StartsWith("Cold Meridian")), "and then what follows");
                    await StayedAsync(held, "a picked program");
                    await CaptureAsync(Get<FrameworkElement>("TvSchedulePreview"), $"schedule-picked-{width}.png");
                    Get<TextBox>("TvScheduleSearch").Text = "harbor";
                    await Until(() => Texts(Get<FrameworkElement>("TvScheduleHits")).Contains("Harbor Lights"), "the shows");
                    await Task.Delay(200);
                    await StayedAsync(held, "the list hangs over the page");
                    await CaptureAsync(root, $"schedule-hits-{width}.png");
                    var (row, outside) = (Scroller(), 0);
                    foreach (var part in Tree(body).OfType<FrameworkElement>().Where(part => part is Button or ComboBox or TextBox or ToggleSwitch or RadioButton && IsShown(part)))
                    {
                        // The row scrolls inside its own frame.
                        if (Under(part, row)) continue;
                        var place = Bounds(part, body);
                        if (place.X >= body.Padding.Left - 1 && place.Right <= body.ActualWidth - body.Padding.Right + 1) continue;
                        outside++;
                        Check(false, $"{AutomationProperties.GetAutomationId(part)} ({AutomationProperties.GetName(part)}) reaches out of the section: {place.X:0}..{place.Right:0}");
                    }
                    Check(outside == 0, "every control stands inside the section");
                });
            Leave();
        }
        finally
        {
            Current = null;
            section?.Dispose();
            window.Content = previousContent;
            field.SetValue(null, previousServices);
            await services.DisposeAsync();
        }
        if (Failures.Count > 0) throw new InvalidOperationException("Channel schedule fixture failures: " + string.Join("; ", Failures));
        Program.Log("PASS: channel schedule native fixture completed; synthetic data, current DPI only.");
    }

    // --- Reading the section ---------------------------------------------------------------------------------------------------------------------

    private static object? Property(object target, string name) => target.GetType().GetProperty(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!.GetValue(target);

    private static IEnumerable<DependencyObject> Tree(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) foreach (var child in Tree(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static bool IsShown(FrameworkElement? element)
    {
        if (element is not { IsLoaded: true, ActualWidth: > 0 }) return false;
        for (DependencyObject? at = element; at != null; at = VisualTreeHelper.GetParent(at)) if (at is UIElement { Visibility: Visibility.Collapsed } or UIElement { Opacity: 0 }) return false;
        return true;
    }

    private static T? Find<T>(DependencyObject root, string id) where T : FrameworkElement => Tree(root).OfType<T>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id);

    private static List<string> Texts(DependencyObject root)
    {
        var texts = new List<string>();
        void Add(DependencyObject at)
        {
            if (at is UIElement { Visibility: Visibility.Collapsed }) return;
            if (at is TextBlock text) texts.Add(text.Text);
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(at); i++) Add(VisualTreeHelper.GetChild(at, i));
        }
        Add(root);
        return texts;
    }

    private static IEnumerable<UIElement> Popups(FrameworkElement root) => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Select(popup => popup.Child).OfType<UIElement>();
    private static List<string> PopupTexts(FrameworkElement root) => Popups(root).SelectMany(Texts).ToList();

    private static Rect Bounds(FrameworkElement element, UIElement of) => element.TransformToVisual(of).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static bool Near(Rect left, Rect right) =>
        Math.Abs(left.X - right.X) < 1.5 && Math.Abs(left.Y - right.Y) < 1.5 && Math.Abs(left.Width - right.Width) < 1.5 && Math.Abs(left.Height - right.Height) < 1.5;

    // --- Driving it --------------------------------------------------------------------------------------------------------------------------------

    private static async Task Click(Control control)
    {
        var id = AutomationProperties.GetAutomationId(control);
        await Until(() => control is { IsLoaded: true, IsEnabled: true }, id + " can be pressed");
        if (FrameworkElementAutomationPeer.CreatePeerForElement(control).GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke) throw new InvalidOperationException("No press: " + id);
        invoke.Invoke();
        await Task.Delay(80);
    }

    private static async Task CaptureAsync(FrameworkElement element, string name)
    {
        element.UpdateLayout();
        await Task.Delay(120);
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, name + " renders");
        var folder = await StorageFolder.GetFolderFromPathAsync(System.IO.Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, (await bitmap.GetPixelsAsync()).ToArray());
        await encoder.FlushAsync();
    }

    private static async Task CapturePopupAsync(FrameworkElement root, string name)
    {
        await Task.Delay(250);
        var popup = Popups(root).OfType<FrameworkElement>().Where(shown => shown is not ToolTip).MaxBy(shown => shown.ActualWidth * shown.ActualHeight)!;
        // A flyout's presenter draws nothing by itself here: its content does.
        await CaptureAsync(popup is FlyoutPresenter { Content: FrameworkElement content } ? content : popup, name);
    }
}
