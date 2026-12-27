using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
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
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;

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
                await Task.Delay(200);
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
            Dictionary<string, Rect> Places(params string[] ids) => ids.ToDictionary(id => id, id => Bounds(Get<FrameworkElement>(id), body));
            void Stayed(Dictionary<string, Rect> before, string what)
            {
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
                Stayed(before, "from the placeholder to the row");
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
                Stayed(before, "the list hangs over the page");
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

            foreach (var width in new[] { 900, 430 })
                await Step("narrow at " + width, async () =>
                {
                    await SizeAsync(width);
                    Open(Everything);
                    await Until(() => IsShown(Find<FrameworkElement>(root, "TvPreviewFacts")), "the figures");
                    await Task.Delay(300);
                    await CaptureAsync(body, $"schedule-everything-{width}.png");
                    await Click(Get<Button>("TvPreviewFold"));
                    await SettledAsync();
                    await CaptureAsync(root, $"schedule-unfolded-{width}.png");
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
