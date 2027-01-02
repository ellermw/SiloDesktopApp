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
/// a new one and a live one, their places from the placeholders to what was read, and their states at 1440 and on narrow windows; opened from the real
/// list, with a stand-in for the schedule section, and without the other Live pages. Groups report independently. Dispatch SILO_NATIVE_TEST_ONLY=admin-tv-channel-page.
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
    /// <summary>What a failed step leaves on screen is kept.</summary>
    private static FrameworkElement? Current;

    private static async Task Step(string name, Func<Task> body)
    {
        Program.Log("GROUP: " + name);
        try { await body(); return; }
        catch (Exception error)
        {
            Check(false, name + " threw " + error.GetType().Name + ": " + error.Message + " " + string.Join(" | ", (error.StackTrace ?? "").Split('\n').Take(3).Select(line => line.Trim())));
            try { if (Current != null) await CaptureAsync(Current, "channel-page-failed-step-" + string.Concat(name.Where(char.IsLetterOrDigit)) + ".png"); } catch { }
        }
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

        ServiceProvider Build(bool others = true, bool list = false, bool schedules = false)
        {
            var services = new ServiceCollection().AddSingleton(client).AddSingleton(http).AddSingleton(auth).AddSingleton(authority).AddSingleton(monitor).AddSingleton(store)
                .AddSingleton(navigation).AddSingleton(toasts).AddSingleton(images).AddSingleton(new SettingsService(Program.ResultDirectory)).AddAdminTvChannelPage();
            if (list) services.AddSingleton(new AdminTvChannelsRealtime(realtime)).AddAdminTvChannels();
            // The other Live pages belong to other parts of the app: here they are blank.
            if (others)
                foreach (var route in new[] { AdminRoute.TvChannels, AdminRoute.TvSources, AdminRoute.TvCollections, AdminRoute.LiveTvSettings })
                    if (!list || route != AdminRoute.TvChannels) services.AddSingleton(new AdminPageRegistration(route, typeof(Page)));
            if (schedules)
            {
                var seam = typeof(AdminTvChannelPage).Assembly.GetType("SiloPlayer.Views.Admin.Tv.IAdminTvScheduleSectionFactory", throwOnError: true)!;
                services.AddSingleton(seam, DispatchProxy.Create(seam, typeof(SectionFactoryProxy)));
            }
            return services.BuildServiceProvider();
        }
        await using var standard = Build();
        await using var alone = Build(others: false);
        await using var listed = Build(list: true);
        await using var scheduled = Build(schedules: true);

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
            field.SetValue(null, standard);
            window.Content = root;
            Current = root;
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

            async Task LeaveAsync()
            {
                if (outer.Content is not AdminShellPage) return;
                outer.Navigate(typeof(Page));
                await Until(() => outer.Content is not AdminShellPage, "the shell to be left");
            }

            // The app with other parts registered, for one step.
            async Task WithAsync(ServiceProvider services, Func<Task> body)
            {
                await LeaveAsync();
                field.SetValue(null, services);
                try { await body(); }
                finally
                {
                    server.Reset();
                    OpenDialog(root)?.Hide();
                    await LeaveAsync();
                    field.SetValue(null, standard);
                }
            }

            async Task ShellAsync(string href)
            {
                await LeaveAsync();
                Check(AdminShellPage.TryOpenHref(href) is { OpensRoute: true }, href + " opens in the Admin shell");
                await Until(() => outer.Content is AdminShellPage, "shell");
                shell = (AdminShellPage)outer.Content;
            }

            async Task PageAsync(string id, bool drawn = true)
            {
                await Until(() => Inner().Content is AdminTvChannelPage { IsLoaded: true }, "page");
                page = (AdminTvChannelPage)Inner().Content;
                if (drawn) await Until(() => page.IsDrawn && Controller().State != AdminTvChannelPageState.Ready || Controller().IsSettled && page.IsDrawn, "the page of " + id);
                await Task.Delay(150);
            }

            async Task OpenAsync(string id, bool drawn = true)
            {
                await ShellAsync("/admin/live/channels/" + id);
                await PageAsync(id, drawn);
            }

            async Task LandsAsync(TaskCompletionSource held, string what, Dictionary<string, Rect> before)
            {
                held.SetResult();
                server.Held.Clear();
                await Until(() => page.IsDrawn, "the channel");
                await Task.Delay(300);
                Stayed(before, what);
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

            // A part of a row that came later has a place of its own in it: a control has a width before it is placed.
            void Beside(string part, string before)
            {
                var (at, left) = (Bounds(Get<FrameworkElement>(part), Body()), Bounds(Get<FrameworkElement>(before), Body()));
                Check(at.Width > 0 && (at.X >= left.Right || at.Y >= left.Bottom), $"{part} stands beside {before} ({left.X:0.#},{left.Y:0.#} {left.Width:0.#}x{left.Height:0.#} and {at.X:0.#},{at.Y:0.#} {at.Width:0.#}x{at.Height:0.#})");
            }

            string[] panels = ["TvChannelPageBack", "TvChannelPageHead", "TvChannelPageDetails", "TvChannelPageNameInput", "TvChannelPageNumberInput", "TvChannelPageCollectionsPanel", "TvChannelPageAppearancePanel"];

            void CheckCovered()
            {
                Check(Get<Button>("TvChannelPageBack").IsEnabled, "Back remains available during loading");
                foreach (var id in new[] { "TvChannelPageNameInput", "TvChannelPageNumberInput", "TvChannelPageEnabled", "TvChannelPageCollectionsHead", "TvChannelPageAppearanceHead" })
                {
                    var control = Get<Control>(id);
                    Check(!control.IsEnabled && !control.Focus(FocusState.Keyboard), id + " cannot take the keyboard under the placeholders");
                }
            }

            // First, while no page was open yet: only the row says what the placeholders need room for.
            await Step("opened from the list, and back to it", () => WithAsync(listed, async () =>
            {
                Task ListAsync(string what) => Until(() => Inner().Content is AdminTvChannelsPage { IsLoaded: true, IsDrawn: true } list && Find<Button>(list, "TvChannelOpen_live-1") != null, what);
                await ShellAsync("/admin/live/channels");
                await ListAsync("the list");
                var held = server.Held["GET channels/live-1"] = new();
                await Click(Find<Button>(Inner(), "TvChannelOpen_live-1"));
                await PageAsync("live-1", drawn: false);
                await Task.Delay(200);
                Check(!page.IsDrawn && Find<Button>(page, "TvChannelPageDelete") == null, "the row says that the channel is live");
                var match = Get<Button>("TvChannelPageGuideMatchOpen");
                Check(!match.IsEnabled && !match.Focus(FocusState.Keyboard), "the known source's guide action cannot take focus under the cover");
                server.GuideMatch = null;
                await LandsAsync(held, "from the row", Places(panels));
                await Until(() => Controller().IsSettled, "the missing guide response");
                match = Get<Button>("TvChannelPageGuideMatchOpen");
                Check(!match.IsEnabled && !match.Focus(FocusState.Keyboard), "the hidden guide action stays out of keyboard navigation without a match");
                await Click(Get<Button>("TvChannelPageBack"));
                await ListAsync("the list again");
                await Click(Find<Button>(Inner(), "TvChannelsAdd"));
                await Click(Find<Button>(await DialogAsync(root, "TvChannelsSetupDialog"), "TvChannelsSetupBuild"), reveal: false);
                var create = await DialogAsync(root, "TvChannelsCreateDialog");
                Check(Find<TextBox>(create, "TvChannelsCreateGenre") != null, "without the schedule section a channel that plays something is still made by its genre");
                await CaptureAsync(Ground(create), "channel-page-list-create-1440.png");
                await Click(Find<Button>(create, "TvChannelsCreateBlank"), reveal: false);
                await PageAsync("new");
                Check(OpenDialog(root) == null && Controller().IsNew, "Start blank opens the page of a new channel");
            }));

            await Step("the guide match follows the channel rather than its cached row", () => WithAsync(listed, async () =>
            {
                await ShellAsync("/admin/live/channels");
                await Until(() => Inner().Content is AdminTvChannelsPage { IsDrawn: true } list && Find<Button>(list, "TvChannelOpen_live-1") != null, "the list");
                var held = server.Held["GET channels/live-1"] = new();
                await Click(Find<Button>(Inner(), "TvChannelOpen_live-1"));
                await PageAsync("live-1", drawn: false);
                Check(!Get<Button>("TvChannelPageGuideMatchOpen").IsEnabled, "the cached source has a disabled guide action");
                server.Channels["live-1"]["live"]!["source"]!["id"] = "src-2";
                held.SetResult();
                await Until(() => Get<Button>("TvChannelPageGuideMatchOpen").IsEnabled, "the new source's guide match");
                await Click(Get<Button>("TvChannelPageGuideMatchOpen"));
                await Until(() => Field(shell, "_request") is AdminRouteRequest { Route: AdminRoute.TvSources }, "the source page");
                Check(((AdminRouteRequest)Field(shell, "_request")!).Segment(0) == "src-2", "the match opens the source returned by the channel read");
            }));

            await Step("from the placeholders to a virtual channel", async () =>
            {
                var held = server.Held["GET channels/7"] = new();
                await OpenAsync("7", drawn: false);
                await Task.Delay(200);
                Check(!page.IsDrawn, "the placeholders are up until the channel is read");
                CheckCovered();
                var before = Places([.. panels, "TvChannelPageScreenLogoPanel"]);
                before.Remove("TvChannelPageScreenLogoPanel", out var screen);
                await CaptureAsync(root, "channel-page-placeholders-1440.png");
                await LandsAsync(held, "virtual", before);
                Check(Math.Abs(screen.Y - Bounds(Get<FrameworkElement>("TvChannelPageScreenLogoPanel"), Body()).Y) < 1.5, "the last panel starts where its placeholder did");
                Check(Get<TextBox>("TvChannelPageNameInput").Text == "Midnight Movies" && !IsShown(Find<Border>(page, "TvChannelPageSaveBar")), "the form holds the channel, and nothing is unsaved");
            });

            await Step("the keyboard waits for the auxiliary reads too", async () =>
            {
                var held = server.Held["GET collections"] = new();
                await OpenAsync("7", drawn: false);
                await Until(() => Controller().State == AdminTvChannelPageState.Ready, "the channel before the collections");
                CheckCovered();
                held.SetResult();
                server.Held.Clear();
                await Until(() => page.IsDrawn, "the form to be revealed");
                Check(Get<TextBox>("TvChannelPageNameInput").Focus(FocusState.Keyboard), "the name takes focus after reveal");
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

            await Step("everything that is said over the panels, together", async () =>
            {
                await OpenAsync("8");
                server.Warnings = ["selector_matches_nothing", "schedule_not_built"];
                await TypeAsync("TvChannelPageNameInput", "Empty Shelf Two");
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => !Controller().IsBusy && !Controller().IsDirty && IsShown(Find<Border>(page, "TvChannelPageWarnings")), "what the save found");
                server.Refused["PATCH channels/8"] = (422, "Choose fewer tags.", "body.tags");
                await TypeAsync("TvChannelPageNameInput", "Empty Shelf Three");
                Get<ToggleSwitch>("TvChannelPageScreenLogo").IsOn = true;
                await Until(() => IsShown(Find<Border>(page, "TvChannelPageNeedsLogo")), "that there is no logo to show");
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => IsShown(Find<TextBlock>(page, "TvChannelPageError")), "the refusal");
                Check(Controller().Warnings.Count == 2 && IsShown(Find<Border>(page, "TvChannelPageWarnings")) && Texts(page).Any(text => text.Contains("tags Choose fewer tags.")), "a refusal without a field names its member, beside what the save before it found");
                Get<TextBlock>("TvChannelPageError").StartBringIntoView(new() { AnimationDesired = false });
                await Task.Delay(150);
                await CaptureAsync(root, "channel-page-notices-1440.png");
                await CaptureAsync(Body(), "channel-page-notices-body-1440.png");
                server.Reset();
            });

            await Step("a guide duration of one's own", async () =>
            {
                await OpenAsync("7");
                await Click(Get<Button>("TvChannelPageAppearanceHead"));
                Check(!IsShown(Find<TextBox>(page, "TvChannelPageGuideMinSeconds")), "a named duration has no box");
                Choose(Get<ComboBox>("TvChannelPageGuideMin"), "custom");
                await Until(() => IsShown(Find<TextBox>(page, "TvChannelPageGuideMinSeconds")), "the box");
                await Task.Delay(100);
                Beside("TvChannelPageGuideMinSeconds", "TvChannelPageGuideMin");
                await TypeAsync("TvChannelPageGuideMinSeconds", "9999");
                await Click(Get<Button>("TvChannelPageAppearanceHead"));
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => IsShown(Find<TextBox>(page, "TvChannelPageGuideMinSeconds")) && ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), Get<TextBox>("TvChannelPageGuideMinSeconds")), "the closed section opens, with the keyboard in the box");
                Check(server.Writes.All(write => write.Body?["guide_min_duration_seconds"]?.ToJsonString() != "9999") && Controller().GuideMinError != null, "a duration the server would refuse is not sent, and is said at its box");
                await CaptureAsync(root, "channel-page-guide-minimum-1440.png");
                await TypeAsync("TvChannelPageGuideMinSeconds", "450");
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => !Controller().IsBusy && !Controller().IsDirty, "the save");
                Check(server.Writes.Last().Body?.ToJsonString() == """{"guide_min_duration_seconds":450}""" && IsShown(Find<TextBox>(page, "TvChannelPageGuideMinSeconds")), "it is saved, and a duration without a name keeps its box");
                server.Reset();
            });

            await Step("a channel known to be off keeps the room of what is said of it", async () =>
            {
                await OpenAsync("8");
                var held = server.Held["GET channels/8"] = new();
                await OpenAsync("8", drawn: false);
                await Task.Delay(150);
                var before = Places([.. panels, "TvChannelPageScreenLogoPanel"]);
                await LandsAsync(held, "off", before);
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
                    Beside("TvChannelPageLogoUndo", "TvChannelPageLogoChoose");
                    Get<Button>("TvChannelPageLogoChoose").StartBringIntoView(new() { AnimationDesired = false, VerticalAlignmentRatio = .5 });
                    await Task.Delay(200);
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

            await Step("an image that finishes opening after discard or departure is disposed", async () =>
            {
                var pick = typeof(AdminTvChannelPage).GetProperty("PickImage", BindingFlags.Static | BindingFlags.NonPublic)!;
                var usual = pick.GetValue(null);
                try
                {
                    foreach (var leave in new[] { false, true })
                    {
                        await OpenAsync("8");
                        var opened = new TaskCompletionSource<Stream>();
                        var started = new TaskCompletionSource();
                        SetPick(pick, "slow.png", [], 3, _ => { started.SetResult(); return opened.Task; });
                        await TypeAsync("TvChannelPageNameInput", "Unsaved");
                        await Click(Get<Button>("TvChannelPageAppearanceHead"));
                        await Click(Get<Button>("TvChannelPageLogoChoose"));
                        await Until(() => started.Task.IsCompleted && !Get<Button>("TvChannelPageSave").IsEnabled, "the pending open to block Save");
                        var controller = Controller();
                        var count = server.Writes.Count;
                        await controller.SaveAsync();
                        Check(page.RequiresLeaveConfirmation && server.Writes.Count == count, "the pending selection is guarded and not skipped");
                        if (leave) page.SuspendAdminPage();
                        else await Click(Get<Button>("TvChannelPageDiscard"), reveal: false);
                        using var stream = new MemoryStream(new byte[3]);
                        opened.SetResult(stream);
                        await Until(() => !stream.CanRead, "late stream disposal");
                        Check(!controller.IsDirty && !controller.Logo.IsStaged, "the old pick cannot edit a discarded draft");
                    }
                }
                finally { pick.SetValue(null, usual); }
            });

            await Step("an image of its own for the screen", async () =>
            {
                await OpenAsync("7");
                var pick = typeof(AdminTvChannelPage).GetProperty("PickImage", BindingFlags.Static | BindingFlags.NonPublic)!;
                var usually = pick.GetValue(null);
                try
                {
                    Check(!IsShown(Find<Button>(page, "TvChannelPageScreenImageUseLogo")), "the channel's logo is used until there is another image");
                    SetPick(pick, "screen.png", server.Pictures["light"], null);
                    await Click(Get<Button>("TvChannelPageScreenImageChoose"));
                    await Until(() => Controller().ScreenImage.IsStaged, "the image to be staged");
                    var back = Get<Button>("TvChannelPageScreenImageUseLogo");
                    try { await Until(() => IsShown(back), "the way back to the logo"); }
                    catch (InvalidOperationException) { throw new InvalidOperationException($"no way back to the logo: {back.Visibility} loaded={back.IsLoaded} {back.ActualWidth}x{back.ActualHeight} needed={Controller().HasScreenImage} \"{Get<TextBlock>("TvChannelPageScreenImageStatus").Text}\""); }
                    await Task.Delay(300);
                    Beside("TvChannelPageScreenImageUseLogo", "TvChannelPageScreenImageChoose");
                    await CaptureAsync(root, "channel-page-screen-image-1440.png");
                    await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                    await Until(() => !Controller().IsBusy && !Controller().IsDirty, "the save");
                    Check(server.Writes.Last().Op == "PUT channels/7/on-screen-logo" && Controller().Channel?.OnScreenLogoUrl != null, "it is sent as the image for the screen, and nothing else is");
                    await Click(Get<Button>("TvChannelPageScreenImageUseLogo"));
                    await Until(() => Controller().IsDirty, "the choice");
                    await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                    await Until(() => !Controller().IsBusy && !Controller().IsDirty, "the save");
                    Check(server.Writes.Last().Op == "DELETE channels/7/on-screen-logo" && Controller().Channel is { OnScreenLogoUrl: null, LogoUrl: not null }, "Use channel's logo removes that image and leaves the logo");
                }
                finally { pick.SetValue(null, usually); }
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
                // As the window presents it: a white logo that is not solid is lighter than the picture, inside a darker edge.
                preview.StartBringIntoView(new() { AnimationDesired = false, VerticalAlignmentRatio = .5 });
                await Task.Delay(500);
                var presented = OfficialSmallChanges2NativeFixture.PrintWindow(WinRT.Interop.WindowNative.GetWindowHandle(window), out var across, out var down);
                await SaveAsync(presented, across, down, "channel-page-screen-logo-presented-1440.png");
                var edge = Bounds(logo, root);
                var row = (int)((edge.Y + edge.Height / 2) * root.XamlRoot.RasterizationScale) * across;
                Program.Log("INFO: red from outside the logo's left edge to inside it: " + string.Join(" ", Enumerable.Range((int)(edge.X * root.XamlRoot.RasterizationScale) - 8, 16).Select(at => presented[(row + at) * 4 + 2])));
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
                Beside("TvChannelPageNumberBadge", "TvChannelPageName");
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

            await Step("an unroutable creation acknowledgement stays in recovery", async () =>
            {
                await OpenAsync("new");
                await TypeAsync("TvChannelPageNameInput", "New station");
                var bytes = server.Pictures["light"];
                Controller().SetLogo(AdminTvLogoDraft.Upload(new("station.png", "image/png", bytes.Length, bytes)));
                server.CreationReplyId = "a/1";
                var before = server.Writes.Count;
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => Controller().CreationUncertain && !Controller().IsBusy, "creation recovery");
                Check(shell.CurrentRequest.Segment(0) == "new" && Controller().IsNew && Controller().Logo.IsStaged, "no invalid address or channel is adopted");
                Check(!Controller().CanSave && server.Writes.Skip(before).Select(write => write.Op).SequenceEqual(["POST channels"]), "no follow-on upload or duplicate creation");
                server.Reset();
            });

            await Step("Back after a partial creation returns to the saved channel", async () =>
            {
                await OpenAsync("new");
                await TypeAsync("TvChannelPageNameInput", "New station");
                var bytes = server.Pictures["light"];
                Controller().SetLogo(AdminTvLogoDraft.Upload(new("station.png", "image/png", bytes.Length, bytes)));
                server.Refused["PUT channels/21/logo"] = (422, "Bad image.", "body.image");
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => Controller().Channel?.Id == "21" && !Controller().IsBusy, "creation followed by upload refusal");
                Check(shell.CurrentRequest.Segment(0) == "21" && Controller().IsDirty && page.RequiresLeaveConfirmation, "the address changes without losing the pending logo");
                await Click(Get<Button>("TvChannelPageBack"));
                await Until(() => OpenDialog(root) is { IsLoaded: true }, "discard question");
                await Task.Delay(300);
                await Click(Tree(OpenDialog(root)!).OfType<Button>().Single(button => AutomationProperties.GetName(button) == AdminText.T("web.shell.unsavedChanges.discard")), reveal: false);
                await Until(() => Inner().Content is not AdminTvChannelPage, "leaving the newly created channel");
                Inner().GoBack();
                await PageAsync("21");
                Check(Controller().Channel?.Id == "21" && !Controller().IsDirty, "Back opens the channel rather than another creation form");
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
                await LandsAsync(held, "live", before);
                await OpenSectionsAsync();
                await Until(() => IsShown(Find<TextBlock>(page, "TvChannelPageGuideMatch")), "the guide match");
                Check(Get<Button>("TvChannelPageGuideMatchOpen").IsEnabled, "a visible guide match opens the source");
                await Task.Delay(400);
                await CaptureAsync(Body(), "channel-page-live-open-1440.png");
                Check(Get<CheckBox>("TvChannelPageCollection_c2") is { IsEnabled: false, IsChecked: true }, "a collection that keeps the source's group in sync cannot be left here");
                foreach (var width in new[] { 1440, 420 })
                {
                    await SizeAsync(width);
                    var memberships = Get<Border>("TvChannelPageCollectionsPanel");
                    memberships.StartBringIntoView(new() { AnimationDesired = false, VerticalAlignmentRatio = 0 });
                    await Task.Delay(400);
                    var badges = Blocks(memberships).Where(text => text.Text.StartsWith("Guide filter") || text.Text.StartsWith("Synced from")).ToArray();
                    Check(badges.Any(text => text.Text == "Guide filter shown by default") && badges.Any(text => text.Text == "Guide filter for granted profiles only") && badges.All(text => !text.IsTextTrimmed),
                        width + ": the badges say what the guide filter does, in full");
                    var cut = Blocks(memberships).Where(text => text.IsTextTrimmed).Select(text => text.Text).ToArray();
                    Check(cut.Length == 0, width + ": nothing beside a badge is cut short " + string.Join(", ", cut));
                    await CaptureAsync(memberships, $"channel-page-memberships-{width}.png");
                }
                await SizeAsync(1440);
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
                await Until(() => !((AdminLeaveGuard)Field(page, "_leave")!).IsConfirming, "the answer to be taken");
                await Click(Get<Button>("TvChannelPageBack"));
                await Until(() => OpenDialog(root) is { IsLoaded: true }, "the question again");
                await Task.Delay(300);
                var writes = server.Writes.Count;
                await Click(Tree(OpenDialog(root)!).OfType<Button>().Single(button => AutomationProperties.GetName(button) == AdminText.T("web.shell.unsavedChanges.discard")), reveal: false);
                await Until(() => Inner().Content is not AdminTvChannelPage, "yes leaves");
                Check(server.Writes.Count == writes, "and nothing is written");
            });

            await Step("a save on its way keeps the page without a question", async () =>
            {
                await OpenAsync("7");
                await TypeAsync("TvChannelPageNameInput", "On its way");
                var held = server.Held["PATCH channels/7"] = new();
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => Controller().IsBusy && !Get<TextBox>("TvChannelPageNameInput").IsEnabled, "the save to run");
                await CaptureAsync(root, "channel-page-saving-1440.png");
                await Click(Get<Button>("TvChannelPageBack"));
                await Task.Delay(300);
                Check(ReferenceEquals(Inner().Content, page) && OpenDialog(root) == null, "the page stays, and asks nothing");
                held.SetResult();
                server.Held.Clear();
                await Until(() => !Controller().IsBusy && !Controller().IsDirty, "the save");
                Check(Get<TextBox>("TvChannelPageNameInput") is { IsEnabled: true, Text: "On its way" }, "the save was not cut off");
                await Click(Get<Button>("TvChannelPageBack"));
                await Until(() => Inner().Content is not AdminTvChannelPage, "the page can be left after it");
                server.Reset();
            });

            // --- With the section for what a channel plays --------------------------------------------------------------------------------------
            const string rule = """{"ordering":"release_date","sources":{"match":"any","series_ids":["s2"]}}""";
            await Step("the schedule section of an existing channel", () => WithAsync(scheduled, async () =>
            {
                var held = server.Held["GET channels/7"] = new();
                await OpenAsync("7", drawn: false);
                await Task.Delay(200);
                Check(!IsShown(Find<Border>(page, "TvChannelPageCollectionsPanel")), "what the section will move is not drawn before it");
                await LandsAsync(held, "with a schedule", Places("TvChannelPageBack", "TvChannelPageHead", "TvChannelPageDetails", "TvChannelPageNameInput", "TvChannelPageNumberInput"));
                Check(Section is { ChannelId: "7", Preset: null, Airing: true, Disposed: false } && ReferenceEquals(Get<StackPanel>("FixtureSection"), Section.Root), "the section is made for the channel, and is on the page");
                double Top(FrameworkElement part) => Bounds(part, Body()).Y;
                var (details, section, collections) = (Get<FrameworkElement>("TvChannelPageDetails"), (FrameworkElement)Section.Root, Get<FrameworkElement>("TvChannelPageCollectionsPanel"));
                Check(Math.Abs(Top(section) - Top(details) - details.ActualHeight - 20) < 1.5 && Math.Abs(Top(collections) - Top(section) - section.ActualHeight - 20) < 1.5 && Math.Abs(section.ActualWidth - details.ActualWidth) < 1.5,
                    "it stands between the details and the collections, as wide as they are");
                Check(Section.Told is [var told] && told.Contains("Name = Midnight Movies,") && told.Contains("Number = 12,") && told.Contains("Color = purple") && told.Contains("ProgramKind = movie") && told.Contains("GuideMinSeconds = 300"),
                    "it is told of the channel once: " + string.Join(" | ", Section.Told));
                await CaptureAsync(Body(), "channel-page-scheduled-1440.png");
                await TypeAsync("TvChannelPageNameInput", "Midnight Shows");
                await Until(() => Section.Told.Count > 1, "what is typed");
                Check(Section.Told.Count == 2 && Section.Told[1].Contains("Name = Midnight Shows,"), "it follows what is typed, once");

                Section.Choose(rule);
                await Until(() => IsShown(Find<Border>(page, "TvChannelPageSaveBar")) && Texts(Get<Border>("TvChannelPageSaveBar")).Any(text => text.Contains("schedule, channel details") || text.Contains("schedule and channel details")), "the bar to name the schedule");
                held = server.Held["PUT channels/7/schedule-rule"] = new();
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => server.Writes.Any(write => write.Op == "PUT channels/7/schedule-rule") && Section.Busy, "the section to be off while its rule is sent");
                held.SetResult();
                server.Held.Clear();
                await Until(() => !Controller().IsBusy && !Controller().IsDirty && !Section.Busy, "the save");
                Check(server.Writes.TakeLast(2).Select(write => write.Op).SequenceEqual(["PATCH channels/7", "PUT channels/7/schedule-rule"]) && server.Writes.Last().Body?.ToJsonString() == rule && Section.Adopted > 0,
                    "the details, then the rule as the section gives it, which is what is stored from then on");

                server.Refused["PUT channels/7/schedule-rule"] = (422, "This show is not in the library.", "body.sources.series_ids");
                Section.Choose(rule.Replace("s2", "s3"));
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => Section.Refusals.Count == 1, "the refusal in the section");
                Check(!IsShown(Find<TextBlock>(page, "TvChannelPageError")), "and not over the panels too");
                await CaptureAsync(root, "channel-page-scheduled-refused-1440.png");
                server.Refused.Clear();
                Section.Choose(null);
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => Section.HasFocus, "the keyboard in the section");
                Check(Section.Refusals.ContainsKey("sources") && server.Writes.Last().Body?["sources"] != null, "a rule with nothing in it is not sent, and the section is told why");
                await Click(Get<Button>("TvChannelPageDiscard"), reveal: false);
                await Until(() => !Controller().IsDirty && Section.Refusals.Count == 0, "everything as it is saved");

                server.ChangeElsewhere("7", """{"schedule_rule":{"ordering":"shuffle","sources":{"match":"any","series_ids":["s9"]}}}""");
                Section.Choose(rule.Replace("s2", "s4"));
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => IsShown(Find<Button>(page, "TvChannelPageReload")), "the conflict");
                await Click(Get<Button>("TvChannelPageReload"));
                await Until(() => Controller().Reloaded is { Overwrites: not null } && !Controller().IsBusy, "the reload");
                Check(Controller().Reloaded!.Overwrites!.Contains("Rules") && Controller().IsDirty, "the section says what of it saving overwrites");
                var left = Section;
                Section.Choose(server.Channels["7"]["schedule_rule"]!.ToJsonString());
                await LeaveAsync();
                await Until(() => left.Disposed, "the section to end with the page");
            }));

            await Step("an explicit choice for the program on air", () => WithAsync(scheduled, async () =>
            {
                await OpenAsync("7");
                server.OnAir = JsonNode.Parse("""
                    {"program":{"id":"air-42","title":"The Lighthouse Keeper's Daughter and Other Stories","subtitle":"Pilot",
                    "start_at":"2026-12-24T18:00:00Z","end_at":"2026-12-24T20:15:00Z"},"viewer_count":2}
                    """)!.AsObject();
                var count = server.Writes.Count;
                var lookup = server.Held["GET channels/7/on-air"] = new();
                Section.Choose(rule);
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => Section.Busy && Get<Button>("TvChannelPageDiscard").IsEnabled, "Discard during the lookup");
                await Click(Get<Button>("TvChannelPageDiscard"), reveal: false);
                server.Held.Remove("GET channels/7/on-air");
                lookup.SetResult();
                Check(!Controller().IsBusy && !Controller().IsDirty && server.Writes.Count == count, "Discard cancels the pending lookup and its save");

                Section.Choose(rule);
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                var dialog = await DialogAsync(root, "TvChannelPageOnAirDialog");
                Button Answer(string action) => Find<Button>(dialog, "TvChannelPageOnAir" + action)!;
                Check(Section.Busy && server.Writes.Count == count && Answer("Cancel").FocusState != FocusState.Unfocused,
                    "the on-air dialog waits for a choice with focus on Cancel");
                Check(Texts(dialog).Any(text => text.Contains("The Lighthouse Keeper's Daughter") && text.Contains("20:15")) &&
                    Texts(dialog).Any(text => text.Contains("all 2 current viewers")), "the dialog names the program and the viewers");
                Check(Find<TextBlock>(dialog, "TvChannelPageOnAirTitle")?.Foreground is SolidColorBrush titleBrush &&
                    Application.Current.Resources["PrimaryTextBrush"] is SolidColorBrush primaryBrush && titleBrush.Color.Equals(primaryBrush.Color),
                    "the on-air title uses the theme's primary text color");
                await CaptureAsync(Ground(dialog), "channel-page-on-air-1440.png");
                await Click(Answer("Cancel"), reveal: false);
                await Until(() => OpenDialog(root) == null && !Controller().IsBusy, "the on-air question closes");
                Check(Controller().IsDirty && server.Writes.Count == count, "cancel keeps the edit and sends no write");

                await SizeAsync(420);
                server.OnAir["viewer_count"] = 0;
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                dialog = await DialogAsync(root, "TvChannelPageOnAirDialog");
                Check(Texts(dialog).Contains("Nobody is watching this channel right now."), "the choice is offered when nobody is watching");
                await CaptureAsync(Ground(dialog), "channel-page-on-air-420.png");
                await Click(Answer("Keep"), reveal: false);
                await Until(() => OpenDialog(root) == null && !Controller().IsBusy && !Controller().IsDirty, "the normal save settles");
                Check(server.Writes.Count == count + 1 && server.Writes.Last().Body is { } keep && !keep.ContainsKey("replace_program_id"),
                    "Let it finish sends the ordinary schedule body");

                Section.Choose(rule.Replace("s2", "s3"));
                server.Warnings = ["on_air_kept"];
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                dialog = await DialogAsync(root, "TvChannelPageOnAirDialog");
                await Click(Answer("Replace"), reveal: false);
                await Until(() => IsShown(Find<Border>(page, "TvChannelPageWarnings")) && !Controller().IsBusy, "the on-air warning");
                Check(server.Writes.Count == count + 2 && (string?)server.Writes.Last().Body?["replace_program_id"] == "air-42",
                    "only Replace sends the confirmed program id");
                Check(Texts(page).Any(text => text.Contains("It plays to its end.")), "the server's on-air warning reaches the page");
                await CaptureAsync(Get<Border>("TvChannelPageWarnings"), "channel-page-on-air-kept-420.png");
                await SizeAsync(1440);
                await CaptureAsync(Get<Border>("TvChannelPageWarnings"), "channel-page-on-air-kept-1440.png");
            }));

            await Step("a new channel from a template, with its schedule", () => WithAsync(scheduled, async () =>
            {
                await OpenAsync("new");
                Check(Section is { ChannelId: null, Preset: null } && ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), Get<TextBox>("TvChannelPageNameInput")), "without a template the page starts at the name");
                await OpenAsync("new?preset=genre");
                await Until(() => Section is { Preset: "genre", HasFocus: true }, "the one value the template leaves to choose");
                var made = Section;
                await CaptureAsync(root, "channel-page-scheduled-new-1440.png");
                Section.Choose(rule);
                await TypeAsync("TvChannelPageNameInput", "By release");
                await Until(() => Controller().SaveHint.StartsWith("Ready"), "that it is ready");
                await Click(Get<Button>("TvChannelPageSave"), reveal: false);
                await Until(() => Controller().Channel?.Id == "21" && !Controller().IsBusy, "the channel to be created");
                await Until(() => ((AdminRouteRequest)Field(shell, "_request")!).Segment(0) == "21", "its own address");
                var create = server.Writes.Last(write => write.Op == "POST channels").Body;
                Check(create?["schedule_rule"]?.ToJsonString() == rule && create["name"]?.GetValue<string>() == "By release", "the rule is created with the channel, in one request");
                Check(ReferenceEquals(Section, made) && made is { ChannelId: "21", Disposed: false } && ReferenceEquals(Inner().Content, page) && !Controller().IsDirty, "page and section go on in place, with nothing unsaved");
            }));

            await Step("without the other Live pages, and on a server without Live administration", () => WithAsync(alone, async () =>
            {
                await OpenAsync("live-1");
                await OpenSectionsAsync();
                await Until(() => IsShown(Find<TextBlock>(page, "TvChannelPageGuideMatch")), "the guide match");
                Check(new[] { "TvChannelPageSource", "TvChannelPageGuides", "TvChannelPageGuideMatchOpen" }.All(id => Find<Button>(page, id) == null) && Texts(page).Contains("Harbour playlist"), "what would lead to a page that is not there is plain text");
                await CaptureAsync(Body(), "channel-page-alone-live-1440.png");
                await LeaveAsync();
                var availability = alone.GetRequiredService<AdminTvAvailability>();
                server.HasTv = false;
                try
                {
                    using (var lease = authority.Capture()) await availability.ProbeAsync(lease);
                    // A server is asked once while its session lasts.
                    if (availability.Current != false)
                    {
                        typeof(AdminTvAvailability).GetField("_epoch", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(availability, -1L);
                        using var again = authority.Capture();
                        await availability.ProbeAsync(again);
                    }
                    Check(availability.Current == false && !AdminShellPage.CanOpenHref("/admin/live/channels/7") && !AdminShellPage.CanOpenHref("/admin/live/channels/new"), "an older server has no page of a channel");
                }
                finally { server.HasTv = true; }
            }));

            await Step("opened from the list on a narrow window", () => WithAsync(listed, async () =>
            {
                await SizeAsync(420);
                foreach (var id in new[] { "live-1", "7", "8" })
                {
                    await ShellAsync("/admin/live/channels");
                    await Until(() => Inner().Content is AdminTvChannelsPage { IsLoaded: true, IsDrawn: true } list && Find<Button>(list, "TvChannelOpen_" + id) != null, "the list");
                    var held = server.Held["GET channels/" + id] = new();
                    await Click(Find<Button>(Inner(), "TvChannelOpen_" + id));
                    await PageAsync(id, drawn: false);
                    await Task.Delay(200);
                    await LandsAsync(held, id + " from its row at 420", Places(panels));
                }
            }));

            foreach (var width in new[] { 700, 420 })
                await Step("narrow page at " + width, async () =>
                {
                    await SizeAsync(width);
                    foreach (var id in new[] { "7", "live-1" })
                    {
                        // Once before, for what a visit leaves known.
                        await OpenAsync(id);
                        var held = server.Held["GET channels/" + id] = new();
                        await OpenAsync(id, drawn: false);
                        await Task.Delay(200);
                        var before = Places(panels);
                        if (id == "live-1") await CaptureAsync(root, $"channel-page-live-placeholders-{width}.png");
                        await LandsAsync(held, id + " at " + width, before);
                    }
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
            (Recover, Current) = (null, null);
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)) (popup.Child as ContentDialog)?.Hide();
            page?.SuspendAdminPage();
            outer.Navigate(typeof(Page));
            field.SetValue(null, standard);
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

    private static IEnumerable<TextBlock> Blocks(DependencyObject at)
    {
        if (at is UIElement { Visibility: Visibility.Collapsed }) yield break;
        if (at is TextBlock text) yield return text;
        for (var child = 0; child < VisualTreeHelper.GetChildrenCount(at); child++)
            foreach (var below in Blocks(VisualTreeHelper.GetChild(at, child))) yield return below;
    }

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
    private static void SetPick(PropertyInfo pick, string name, byte[] bytes, long? size, Func<CancellationToken, Task<Stream>>? open = null)
    {
        var app = typeof(AdminTvChannelPage).Assembly;
        var picked = Activator.CreateInstance(app.GetType("SiloPlayer.Views.Admin.Tv.AdminTvPickedImage", throwOnError: true)!,
            name, "image/png", size ?? bytes.Length, open ?? (_ => Task.FromResult<Stream>(new MemoryStream(bytes))))!;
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

    private static async Task SaveAsync(byte[] pixels, int width, int height, string name)
    {
        Check(width > 0 && pixels.Length == width * height * 4, name + " is taken");
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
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
