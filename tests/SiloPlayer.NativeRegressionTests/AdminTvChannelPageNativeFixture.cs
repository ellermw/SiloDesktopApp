using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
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
using Windows.Storage.Streams;

/// <summary>
/// The page of one channel through its production registration, the real Admin shell and its nested Frame, against a made-up server: a virtual channel,
/// a new one and a live one, their places from the placeholders to what was read, and their states at 1440 and on narrow windows. Groups report
/// independently. Dispatch SILO_NATIVE_TEST_ONLY=admin-tv-channel-page.
/// </summary>
internal static partial class AdminTvChannelPageNativeFixture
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

    private static Func<Task>? Recover;

    private static async Task Step(string name, Func<Task> body)
    {
        Program.Log("GROUP: " + name);
        try { await body(); return; }
        catch (Exception error) { Check(false, name + " threw " + error.GetType().Name + ": " + error.Message + " " + string.Join(" | ", (error.StackTrace ?? "").Split('\n').Take(3).Select(line => line.Trim()))); }
        try { if (Recover != null) await Recover(); }
        catch (Exception error) { Program.Log("INFO: not recovered: " + error.Message); }
    }

    internal static async Task RunAsync(Window window)
    {
        var server = new Server();
        server.Pictures["light"] = await PictureAsync(Windows.UI.Color.FromArgb(255, 245, 200, 90));
        server.Pictures["dark"] = await PictureAsync(Windows.UI.Color.FromArgb(255, 20, 30, 60));
        using var http = new HttpClient(server);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://tv.fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("synthetic", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Role = "admin", Username = "synthetic" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth);
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "tv-channel-image-cache"));
        var monitor = new AdminMonitorApi(client);
        var realtime = new Realtime();
        using var store = new ServerActivityStore(monitor, authority, realtime);
        var navigation = new NavigationService();
        var toasts = new ToastService();
        var services = new ServiceCollection().AddSingleton(client).AddSingleton(http).AddSingleton(auth).AddSingleton(authority).AddSingleton(monitor).AddSingleton(store)
            .AddSingleton(navigation).AddSingleton(toasts).AddSingleton(images).AddSingleton(new SettingsService(Program.ResultDirectory)).AddAdminTvChannelPage();
        // The other Live pages belong to other parts of the app: here they are blank.
        foreach (var route in new[] { AdminRoute.TvChannels, AdminRoute.TvSources, AdminRoute.TvCollections, AdminRoute.LiveTvSettings })
            services.AddSingleton(new AdminPageRegistration(route, typeof(Page)));
        await using var provider = services.BuildServiceProvider();

        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousServices = field.GetValue(null);
        var previousContent = window.Content;
        var outer = new Frame();
        var toastHost = new ToastContainer();
        var root = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        root.Children.Add(outer);
        root.Children.Add(new Border { Child = toastHost });
        AdminShellPage shell = null!;
        AdminTvChannelPage page = null!;
        try
        {
            field.SetValue(null, provider);
            window.Content = root;
            navigation.Frame = outer;
            toasts.Register(toastHost, window.DispatcherQueue);
            await SizeAsync(1440);

            Frame Inner() => (Frame)Field(shell, "_frame")!;
            AdminTvChannelPageController Controller() => page.Controller!;
            FrameworkElement Body() => (FrameworkElement)Field(page, "_body")!;
            T Get<T>(string id) where T : FrameworkElement => Find<T>(page, id) ?? throw new InvalidOperationException("Not on the page: " + id);

            async Task SizeAsync(int width, int height = 900)
            {
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height));
                await Until(() => root.XamlRoot != null && Math.Abs(root.XamlRoot.Size.Width * root.XamlRoot.RasterizationScale - width) < 2 && Math.Abs(root.ActualWidth - root.XamlRoot.Size.Width) < 1, "window of " + width);
                await Task.Delay(200);
            }

            async Task OpenAsync(string id, bool drawn = true)
            {
                if (outer.Content is AdminShellPage) { outer.Navigate(typeof(Page)); await Until(() => outer.Content is not AdminShellPage, "the shell to be left"); }
                Check(AdminShellPage.TryOpenHref("/admin/tv/channels/" + id) is { OpensRoute: true }, id + " opens in the Admin shell");
                await Until(() => outer.Content is AdminShellPage, "shell");
                shell = (AdminShellPage)outer.Content;
                await Until(() => Inner().Content is AdminTvChannelPage { IsLoaded: true }, "page");
                page = (AdminTvChannelPage)Inner().Content;
                if (drawn) await Until(() => page.IsDrawn && Controller().State != AdminTvChannelPageState.Ready || Controller().IsSettled && page.IsDrawn, "the page of " + id);
                await Task.Delay(150);
            }

            async Task OpenSectionsAsync()
            {
                foreach (var id in new[] { "TvChannelPageCollectionsHead", "TvChannelPageAppearanceHead" }) await Click(Get<Button>(id));
                await Task.Delay(300);
            }

            async Task TypeAsync(string id, string text)
            {
                Get<TextBox>(id).Text = text;
                await Task.Delay(60);
            }

            Dictionary<string, Rect> Places(params string[] ids) => ids.ToDictionary(id => id, id => Bounds(Get<FrameworkElement>(id), Body()));
            void Stayed(Dictionary<string, Rect> before, string what)
            {
                foreach (var (id, was) in before)
                {
                    var now = Bounds(Get<FrameworkElement>(id), Body());
                    Check(Near(was, now), $"{what}: {id} keeps its place ({was.X:0.#},{was.Y:0.#} {was.Width:0.#}x{was.Height:0.#} to {now.X:0.#},{now.Y:0.#} {now.Width:0.#}x{now.Height:0.#})");
                }
            }

            Recover = async () =>
            {
                server.Reset();
                OpenDialog(root)?.Hide();
                await Task.Delay(400);
            };

            string[] panels = ["TvChannelPageBack", "TvChannelPageHead", "TvChannelPageDetails", "TvChannelPageNameInput", "TvChannelPageNumberInput", "TvChannelPageCollectionsPanel", "TvChannelPageAppearancePanel"];

            await Step("from the placeholders to a virtual channel", async () =>
            {
                var held = server.Held["GET channels/7"] = new();
                await OpenAsync("7", drawn: false);
                await Task.Delay(200);
                Check(!page.IsDrawn, "the placeholders are up until the channel is read");
                var before = Places([.. panels, "TvChannelPageScreenLogoPanel"]);
                before.Remove("TvChannelPageScreenLogoPanel", out var screen);
                await CaptureAsync(root, "channel-page-placeholders-1440.png");
                held.SetResult();
                server.Held.Clear();
                await Until(() => page.IsDrawn, "the channel");
                await Task.Delay(300);
                Stayed(before, "virtual");
                Check(Math.Abs(screen.Y - Bounds(Get<FrameworkElement>("TvChannelPageScreenLogoPanel"), Body()).Y) < 1.5, "the last panel starts where its placeholder did");
                Check(Get<TextBox>("TvChannelPageNameInput").Text == "Midnight Movies" && !IsShown(Find<Border>(page, "TvChannelPageSaveBar")), "the form holds the channel, and nothing is unsaved");
            });

            await Step("a virtual channel with everything open", async () =>
            {
                await OpenAsync("7");
                await CaptureAsync(root, "channel-page-virtual-1440.png");
                await OpenSectionsAsync();
                await Until(() => (bool)Property(Find<Panel>(page, "TvChannelPagePreview")!, "IsDrawn")!, "the preview's logo");
                await Task.Delay(400);
                await CaptureAsync(Body(), "channel-page-virtual-open-1440.png");
                Check(!Controller().IsDirty, "looking at the page changes nothing");
            });

            await Step("typing, a number that is taken, and the bar", async () =>
            {
                await OpenAsync("7");
                var before = Places("TvChannelPageHead", "TvChannelPageDetails");
                await TypeAsync("TvChannelPageNameInput", "Midnight Movies and More");
                await Until(() => IsShown(Find<Border>(page, "TvChannelPageSaveBar")), "the bar");
                Stayed(before, "an edit");
                await TypeAsync("TvChannelPageNumberInput", "40");
                await Until(() => Controller().NumberClash != null && IsShown(Find<TextBlock>(page, "TvChannelPageNumberNote")), "who has the number");
                await CaptureAsync(root, "channel-page-clash-1440.png");
                await Click(Get<Button>("TvChannelPageNumberNoteUse"));
                await Until(() => Get<TextBox>("TvChannelPageNumberInput").Text == "41", "the next free number");
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => !Controller().IsBusy && !Controller().IsDirty, "the save");
                Check(server.Writes.Last() is { Op: "PATCH channels/7", IfMatch: "\"c1\"" } write && write.Body?.ToJsonString() == """{"name":"Midnight Movies and More","number":"41"}""", "only what changed is sent, under its validator");
                await Until(() => !IsShown(Find<Border>(page, "TvChannelPageSaveBar")), "the bar to go");
                server.Reset();
            });

            await Step("a conflict, and the reload that keeps the edits", async () =>
            {
                await OpenAsync("7");
                server.ChangeElsewhere("7", """{"name":"Late Movies","content_rating":"PG"}""");
                await TypeAsync("TvChannelPageNameInput", "My Movies");
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => Controller().HasConflict && IsShown(Find<TextBlock>(page, "TvChannelPageConflict")), "the conflict");
                await CaptureAsync(root, "channel-page-conflict-1440.png");
                await Click(Get<Button>("TvChannelPageReload"));
                await Until(() => Controller().Reloaded != null && !Controller().IsBusy, "the reload");
                await Task.Delay(150);
                Check(Get<TextBox>("TvChannelPageNameInput").Text == "My Movies" && Texts(page).Any(text => text.Contains("Another admin also edited Name")), "the edit stays, and what saving overwrites is said");
                await CaptureAsync(root, "channel-page-reloaded-1440.png");
                server.Reset();
            });

            await Step("a refusal opens its section", async () =>
            {
                await OpenAsync("7");
                server.Refused["PATCH channels/7"] = (422, "Use at most 8 letters.", "body.callsign");
                await TypeAsync("TvChannelPageNameInput", "Movies");
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => IsShown(Find<TextBlock>(page, "TvChannelPageCallsignError")), "the refusal at its field");
                await CaptureAsync(root, "channel-page-refused-1440.png");
                server.Reset();
            });

            await Step("a channel known to be off keeps the room of what is said of it", async () =>
            {
                await OpenAsync("8");
                var held = server.Held["GET channels/8"] = new();
                await OpenAsync("8", drawn: false);
                await Task.Delay(150);
                var before = Places([.. panels, "TvChannelPageScreenLogoPanel"]);
                held.SetResult();
                server.Held.Clear();
                await Until(() => page.IsDrawn, "the channel");
                await Task.Delay(300);
                Stayed(before, "off");
            });

            await Step("an image is chosen, undone, and refused for its size", async () =>
            {
                await OpenAsync("8");
                var pick = typeof(AdminTvChannelPage).GetProperty("PickImage", BindingFlags.Static | BindingFlags.NonPublic)!;
                var usual = pick.GetValue(null);
                try
                {
                    SetPick(pick, "station.png", server.Pictures["light"], null);
                    await Click(Get<Button>("TvChannelPageAppearanceHead"));
                    await Click(Get<Button>("TvChannelPageLogoChoose"));
                    await Until(() => Controller().Logo.IsStaged, "the image to be staged");
                    await Until(() => Tree(Get<FrameworkElement>("TvChannelPageLogoTile")).OfType<Image>().Any(image => image is { Source: not null, Opacity: 1 }), "the image on the tile");
                    Check(Get<TextBlock>("TvChannelPageLogoStatus").Text == "Selected station.png. Save to apply." && server.Writes.Count(write => write.Op == "PUT channels/8/logo") == 0, "the image is shown and not sent yet");
                    await CaptureAsync(root, "channel-page-logo-chosen-1440.png");
                    await Click(Get<Button>("TvChannelPageLogoUndo"));
                    await Until(() => !Controller().IsDirty, "the choice undone");
                    SetPick(pick, "poster.png", [], 11L * 1024 * 1024);
                    await Click(Get<Button>("TvChannelPageLogoChoose"));
                    await Until(() => IsShown(Find<TextBlock>(page, "TvChannelPageLogoError")), "that it is too large");
                    SetPick(pick, "station.png", server.Pictures["light"], null);
                    await Click(Get<Button>("TvChannelPageLogoChoose"));
                    await Until(() => Controller().LogoProblem == null, "the smaller image");
                    await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                    await Until(() => server.Writes.Any(write => write.Op == "PUT channels/8/logo") && !Controller().IsBusy && !Controller().IsDirty, "the image to be sent");
                }
                finally { pick.SetValue(null, usual); }
                server.Reset();
            });

            await Step("the on-screen logo", async () =>
            {
                await OpenAsync("7");
                var preview = Get<Panel>("TvChannelPagePreview");
                var picture = (FrameworkElement)Property(preview, "Picture")!;
                var logo = (FrameworkElement)Property(preview, "Logo")!;
                await Until(() => (bool)Property(preview, "IsDrawn")! && logo.ActualWidth > 0, "the logo over the picture");
                Check(Math.Abs(preview.ActualHeight * 16 / 9 - preview.ActualWidth) < 1, "the preview is 16:9");
                Check(Math.Abs(logo.ActualWidth - preview.ActualWidth * .12) < 1.5 && Math.Abs(Bounds(logo, preview).Right - preview.ActualWidth * .96) < 1.5, "the logo has its share of the picture's width, and its distance from the side");
                await Click(Get<Button>("TvChannelPageShape_4-3"));
                await Task.Delay(100);
                Check(Math.Abs(picture.ActualWidth * 3 / 4 - preview.ActualHeight) < 1.5 && Bounds(logo, preview).Right < Bounds(picture, preview).Right, "a 4:3 picture has bars, and the logo stays inside it");
                Get<ToggleSwitch>("TvChannelPageBright").IsOn = true;
                Get<Slider>("TvChannelPageSize").Value = 20;
                Choose(Get<ComboBox>("TvChannelPageStyle"), "white");
                Choose(Get<ComboBox>("TvChannelPageCorner"), "top_left");
                await Task.Delay(400);
                Check(Controller().ScreenLogo is { WidthPercent: 20, Style: "white", Corner: "top_left" } && Texts(page).Contains("Distance from the left"), "every change is in the draft, and the labels follow the corner");
                await CaptureAsync(Get<FrameworkElement>("TvChannelPageScreenLogoPanel"), "channel-page-screen-logo-bright-1440.png");
                Choose(Get<ComboBox>("TvChannelPageEvery"), "0");
                Get<Slider>("TvChannelPageOpacity").Value = 100;
                await Task.Delay(150);
                Check(!IsShown(Find<ComboBox>(page, "TvChannelPageShowFor")) && IsShown(Find<TextBlock>(page, "TvChannelPageBurnIn")), "a solid logo that never leaves is warned about");
                await CaptureAsync(Get<FrameworkElement>("TvChannelPageScreenLogoPanel"), "channel-page-screen-logo-always-1440.png");
            });

            await Step("a new channel", async () =>
            {
                await OpenAsync("new");
                await Until(() => Get<TextBox>("TvChannelPageNumberInput").Text == "41", "the next free number");
                Check(ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), Get<TextBox>("TvChannelPageNameInput")), "the page starts at the name");
                await CaptureAsync(root, "channel-page-new-1440.png");
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => IsShown(Find<TextBlock>(page, "TvChannelPageNameInputError")), "what is missing");
                await TypeAsync("TvChannelPageNameInput", "Quiet Mornings");
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => Controller().Channel?.Id == "21" && !Controller().IsBusy, "the channel to be created");
                await Until(() => ((AdminRouteRequest)Field(shell, "_request")!).Segment(0) == "21", "its own address");
                Check(ReferenceEquals(Inner().Content, page) && IsShown(Find<Button>(page, "TvChannelPageDelete")), "the page goes on in place, with what an existing channel has");
                await CaptureAsync(root, "channel-page-created-1440.png");
                server.Reset();
            });

            await Step("deleting", async () =>
            {
                await OpenAsync("8");
                await CaptureAsync(root, "channel-page-off-1440.png");
                await Click(Get<Button>("TvChannelPageDelete"));
                var dialog = await DialogAsync(root, "TvChannelPageDeleteDialog");
                await CaptureAsync(Ground(dialog), "channel-page-delete-1440.png");
                await Click(Find<Button>(dialog, "TvChannelPageDeleteConfirm"), reveal: false);
                await Until(() => Inner().Content is not AdminTvChannelPage, "the list in its place");
                Check(!server.Channels.ContainsKey("8") && Inner().BackStack.All(entry => entry.Parameter is not AdminRouteRequest { Route: AdminRoute.TvChannelEditor }), "the channel is gone, and Back does not lead to it");
                server.Reset();
            });

            await Step("a live channel", async () =>
            {
                await OpenAsync("live-1");
                var held = server.Held["GET channels/live-1"] = new();
                await OpenAsync("live-1", drawn: false);
                await Task.Delay(200);
                Check(!page.IsDrawn && Find<Button>(page, "TvChannelPageDelete") == null, "a channel known to be live has its own placeholders");
                var before = Places(panels);
                await CaptureAsync(root, "channel-page-live-placeholders-1440.png");
                held.SetResult();
                server.Held.Clear();
                await Until(() => page.IsDrawn, "the channel");
                await Task.Delay(300);
                Stayed(before, "live");
                await OpenSectionsAsync();
                await Until(() => IsShown(Find<TextBlock>(page, "TvChannelPageGuideMatch")), "the guide match");
                await Task.Delay(400);
                await CaptureAsync(Body(), "channel-page-live-open-1440.png");
                Check(Get<CheckBox>("TvChannelPageCollection_c2") is { IsEnabled: false, IsChecked: true }, "a collection that keeps the source's group in sync cannot be left here");
                await Click(Get<Button>("TvChannelPageNameNoteUse"));
                await Until(() => Get<TextBox>("TvChannelPageNameInput").Text == "Harbour News" && !IsShown(Find<Button>(page, "TvChannelPageNameNoteUse")), "the source's own name");
                server.Viewers = 2;
                Get<ToggleSwitch>("TvChannelPageEnabled").IsOn = false;
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                var dialog = await DialogAsync(root, "TvChannelPageOff");
                await Until(() => Texts(dialog).Any(text => text.Contains("2 active viewers")), "who is watching");
                await CaptureAsync(Ground(dialog), "channel-page-turn-off-1440.png");
                await Click(Find<Button>(dialog, "TvChannelPageOffCancel"), reveal: false);
                await Until(() => OpenDialog(root) == null, "the question closed");
                Check(Controller().IsDirty && server.Channels["live-1"]["enabled"]!.GetValue<bool>(), "no answer writes nothing and keeps the edit");
                server.Reset();
            });

            await Step("a channel that is not there, and one that cannot be read", async () =>
            {
                await OpenAsync("99");
                await Until(() => IsShown(Find<TextBlock>(page, "TvChannelPageUnavailable")), "that it is gone");
                await CaptureAsync(root, "channel-page-gone-1440.png");
                server.Refused["GET channels/7"] = (503, "The server is starting.", null);
                await OpenAsync("7");
                await Until(() => IsShown(Find<Button>(page, "TvChannelPageRetry")), "another try");
                await CaptureAsync(root, "channel-page-failed-1440.png");
                server.Refused.Clear();
                await Click(Get<Button>("TvChannelPageRetry"));
                await Until(() => page.IsDrawn && Controller().State == AdminTvChannelPageState.Ready && Get<TextBox>("TvChannelPageNameInput").Text == "Midnight Movies", "the channel after all");
            });

            await Step("leaving with edits asks", async () =>
            {
                await OpenAsync("7");
                await TypeAsync("TvChannelPageNameInput", "Unsaved");
                await Click(Get<Button>("TvChannelPageBack"));
                await Until(() => OpenDialog(root) is { IsLoaded: true }, "the question");
                Check(ReferenceEquals(Inner().Content, page), "the page stays while it is asked");
                OpenDialog(root)!.Hide();
                await Until(() => OpenDialog(root) == null, "the question closed");
                Check(Get<TextBox>("TvChannelPageNameInput").Text == "Unsaved", "no keeps the edit");
            });

            foreach (var width in new[] { 700, 420 })
                await Step("narrow page at " + width, async () =>
                {
                    await SizeAsync(width);
                    await OpenAsync("7");
                    await CaptureAsync(root, $"channel-page-virtual-{width}.png");
                    await OpenSectionsAsync();
                    await Task.Delay(500);
                    await CaptureAsync(Body(), $"channel-page-virtual-open-{width}.png");
                    await TypeAsync("TvChannelPageNameInput", "Midnight Movies and More");
                    await Until(() => IsShown(Find<Border>(page, "TvChannelPageSaveBar")), "the bar");
                    await CaptureAsync(root, $"channel-page-bar-{width}.png");
                    await OpenAsync("live-1");
                    await OpenSectionsAsync();
                    await Task.Delay(400);
                    await CaptureAsync(Body(), $"channel-page-live-open-{width}.png");
                    await OpenAsync("new");
                    await CaptureAsync(root, $"channel-page-new-{width}.png");
                });
        }
        finally
        {
            Recover = null;
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)) (popup.Child as ContentDialog)?.Hide();
            page?.SuspendAdminPage();
            outer.Navigate(typeof(Page));
            for (var i = 0; i < 100 && page is { IsLoaded: true }; i++) await Task.Delay(25);
            toasts.Unregister();
            window.Content = previousContent;
            field.SetValue(null, previousServices);
        }
        if (Failures.Count > 0) throw new InvalidOperationException("Live channel page fixture failures: " + string.Join("; ", Failures));
        Program.Log("PASS: Live channel page native fixture completed; synthetic data, current DPI only.");
    }

    // --- Reading the page ------------------------------------------------------------------------------------------------------------------------

    private static object? Field(object target, string name) => target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target);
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

    private static Rect Bounds(FrameworkElement element, UIElement of) => element.TransformToVisual(of).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static bool Near(Rect left, Rect right) =>
        Math.Abs(left.X - right.X) < 1.5 && Math.Abs(left.Y - right.Y) < 1.5 && Math.Abs(left.Width - right.Width) < 1.5 && Math.Abs(left.Height - right.Height) < 1.5;

    private static ContentDialog? OpenDialog(FrameworkElement root) =>
        VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Select(popup => popup.Child).OfType<UIElement>().SelectMany(Tree).OfType<ContentDialog>().FirstOrDefault();

    /// <summary>The dialog once it is open, laid out and done with its own opening.</summary>
    private static async Task<ContentDialog> DialogAsync(FrameworkElement root, string id)
    {
        await Until(() => OpenDialog(root) is { IsLoaded: true } dialog && AutomationProperties.GetAutomationId(dialog) == id && Tree(dialog).OfType<Border>().Any(border => border is { Name: "BackgroundElement", ActualHeight: > 0 }), id);
        await Task.Delay(450);
        return OpenDialog(root)!;
    }

    private static Border Ground(ContentDialog dialog) => Tree(dialog).OfType<Border>().First(border => border.Name == "BackgroundElement");

    // --- Driving it --------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Puts an image in place of the computer's picker; its types are the app's own.</summary>
    private static void SetPick(PropertyInfo pick, string name, byte[] bytes, long? size)
    {
        var app = typeof(AdminTvChannelPage).Assembly;
        var picked = Activator.CreateInstance(app.GetType("SiloPlayer.Views.Admin.Tv.AdminTvPickedImage", throwOnError: true)!,
            name, "image/png", size ?? bytes.Length, (Func<CancellationToken, Task<Stream>>)(_ => Task.FromResult<Stream>(new MemoryStream(bytes))))!;
        var made = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(picked.GetType()).Invoke(null, [picked])!;
        var arguments = pick.PropertyType.GetGenericArguments();
        var parameters = new[] { System.Linq.Expressions.Expression.Parameter(arguments[0]), System.Linq.Expressions.Expression.Parameter(arguments[1]) };
        pick.SetValue(null, System.Linq.Expressions.Expression.Lambda(pick.PropertyType, System.Linq.Expressions.Expression.Constant(made, arguments[2]), parameters).Compile());
    }

    private static void Choose(ComboBox select, string value) => select.SelectedItem = select.Items.Cast<ComboBoxItem>().Single(item => item.Tag as string == value);

    private static async Task Click(Control? control, bool reveal = true)
    {
        if (control == null) throw new InvalidOperationException("Missing command.");
        var id = AutomationProperties.GetAutomationId(control);
        await Until(() => control is { IsLoaded: true, IsEnabled: true }, id + " can be pressed");
        if (reveal) { control.StartBringIntoView(new() { AnimationDesired = false }); await Task.Delay(60); }
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(control);
        if (peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke) throw new InvalidOperationException("No press: " + id);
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
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, (await bitmap.GetPixelsAsync()).ToArray());
        await encoder.FlushAsync();
    }

    /// <summary>A disc on a clear ground, as a channel's logo.</summary>
    private static async Task<byte[]> PictureAsync(Windows.UI.Color ink)
    {
        const int size = 128;
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                if ((x - 64) * (x - 64) + (y - 64) * (y - 64) > 56 * 56 || (x - 64) * (x - 64) + (y - 64) * (y - 64) < 24 * 24) continue;
                var at = (y * size + x) * 4;
                (pixels[at], pixels[at + 1], pixels[at + 2], pixels[at + 3]) = (ink.B, ink.G, ink.R, 255);
            }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, size, size, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var copy = new MemoryStream();
        await stream.AsStreamForRead().CopyToAsync(copy);
        return copy.ToArray();
    }

    /// <summary>No event of the server reaches this page.</summary>
    private sealed class Realtime : IAdminRealtimeChannel
    {
        public System.Net.WebSockets.WebSocketState CurrentState => System.Net.WebSockets.WebSocketState.Open;
        public event Action<string, System.Text.Json.JsonElement>? SnapshotReceived { add { } remove { } }
        public event Action<string, string, System.Text.Json.JsonElement>? EventReceived { add { } remove { } }
        public event Action<System.Net.WebSockets.WebSocketState>? StateChanged { add { } remove { } }
        public IDisposable Subscribe(params string[] channels) => new MemoryStream();
        public bool TryGetLatestSnapshot(string channel, out System.Text.Json.JsonElement snapshot) { snapshot = default; return false; }
    }
}
