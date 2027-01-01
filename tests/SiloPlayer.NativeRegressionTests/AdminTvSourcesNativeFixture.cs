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

/// <summary>
/// Live > Sources, the page of a source and the page of a guide source through their production registration, the real Admin shell and its nested
/// Frame, against made-up sources. It shows every state at 1440 and on narrow windows, checks that the regions keep their places from the placeholders
/// to what is loaded and while a refresh runs, that a newer read changes the rows in place, and drives the switches, the dialogs, saving and deleting.
/// Groups report independently. Dispatch SILO_NATIVE_TEST_ONLY=admin-tv-sources.
/// </summary>
internal static partial class AdminTvSourcesNativeFixture
{
    private static readonly List<string> Failures = [];
    /// <summary>Closes what a group that failed left open, so that the next one starts from the page.</summary>
    private static Action? Recover;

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

    private static async Task Step(string name, Func<Task> body)
    {
        Program.Log("GROUP: " + name);
        try { await body(); return; }
        catch (Exception error) { Check(false, name + " threw " + error.GetType().Name + ": " + error.Message + " " + error.StackTrace?.Split('\n').Skip(1).FirstOrDefault()?.Trim()); }
        try { Recover?.Invoke(); await Task.Delay(500); }
        catch (Exception error) { Program.Log("INFO: not recovered: " + error.Message); }
    }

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
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "tv-image-cache"));
        var monitor = new AdminMonitorApi(client);
        using var activity = new ServerActivityStore(monitor, authority, new Realtime());
        var navigation = new NavigationService();
        var toasts = new ToastService();
        var built = new List<ServiceProvider>();

        // The lists are kept for as long as the app runs: a page that is to show its placeholders gets services of its own.
        ServiceProvider Build(bool others)
        {
            var services = new ServiceCollection().AddSingleton(client).AddSingleton(http).AddSingleton(auth).AddSingleton(authority).AddSingleton(monitor).AddSingleton(activity)
                .AddSingleton(navigation).AddSingleton(toasts).AddSingleton(images).AddSingleton(new SettingsService(Program.ResultDirectory))
                .AddSingleton<IDashboardLayoutCache>(new DashboardMemoryLayoutCache()).AddAdminTvSources();
            // The other Live pages belong to other parts of the app: here they are blank.
            if (others)
                foreach (var route in new[] { AdminRoute.TvChannels, AdminRoute.TvChannelEditor, AdminRoute.LiveTvSettings })
                    services.AddSingleton(new AdminPageRegistration(route, typeof(Page)));
            var provider = services.BuildServiceProvider();
            built.Add(provider);
            return provider;
        }

        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousServices = field.GetValue(null);
        var previousContent = window.Content;
        var outer = new Frame();
        var toastHost = new ToastContainer();
        var root = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        root.Children.Add(outer);
        root.Children.Add(new Border { Child = toastHost });
        AdminShellPage shell = null!;
        Page page = null!;
        ServiceProvider services = null!;
        try
        {
            window.Content = root;
            navigation.Frame = outer;
            toasts.Register(toastHost, window.DispatcherQueue);

            Frame Inner() => (Frame)Field(shell, "_frame")!;
            T? Id<T>(string id) where T : FrameworkElement => Find<T>(page, id);
            bool Shown(string id) => IsShown(Id<FrameworkElement>(id));
            bool Drawn() => page is AdminTvSourcesPage { IsDrawn: true } or AdminTvGuideSourcePage { IsDrawn: true };
            object View() => Field(Field(page, "_host")!, "_view")!;
            ScrollViewer Scroll() => (ScrollViewer)Field(Field(page, "_host")!, "_scroll")!;
            AdminTvSourcesStore Store() => services.GetRequiredService<AdminTvSourcesStore>();
            Rect At(string id) => Bounds(Id<FrameworkElement>(id) ?? throw new InvalidOperationException("Not there: " + id), Scroll().Content as UIElement ?? page);
            Task Press(string id) => Click(Id<Control>(id), id);
            ContentDialog? Dialog() => OpenDialog(root);
            Task NoDialog() => Until(() => Dialog() == null, "the dialog closed");

            async Task SizeAsync(int width, int height = 900)
            {
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height));
                await Until(() => root.XamlRoot != null && Math.Abs(root.XamlRoot.Size.Width * root.XamlRoot.RasterizationScale - width) < 2 && Math.Abs(root.ActualWidth - root.XamlRoot.Size.Width) < 1, "window of " + width);
                await Task.Delay(200);
            }

            async Task OpenAsync(string href, bool drawn = true, bool fresh = false, bool others = true)
            {
                if (outer.Content is AdminShellPage) { outer.Navigate(typeof(Page)); await Until(() => outer.Content is not AdminShellPage, "the shell to be left"); }
                foreach (var toast in Tree(toastHost).OfType<Button>().Where(button => button.Content is not string).ToArray()) await Click(toast, "the toast's end");
                if (fresh || services == null) field.SetValue(null, services = Build(others));
                Check(AdminShellPage.TryOpenHref(href) is { OpensRoute: true }, href + " opens in the Admin shell");
                await Until(() => outer.Content is AdminShellPage, "shell");
                shell = (AdminShellPage)outer.Content;
                await Until(() => Inner().Content is Page { IsLoaded: true }, "page");
                page = (Page)Inner().Content;
                if (drawn) await Until(Drawn, "what is at " + href);
                await Task.Delay(120);
            }

            async Task ScrollTo(string id)
            {
                Scroll().ChangeView(null, Math.Max(0, At(id).Y - 16), null, true);
                await Task.Delay(300);
            }

            Recover = () =>
            {
                server.Reset();
                if (Dialog() is { } left) { Program.Log("INFO: left open: " + string.Join(" | ", Texts(left).Take(20))); left.Hide(); }
                (page as AdminTvSourcesPage)?.SuspendAdminPage();
                (page as AdminTvGuideSourcePage)?.SuspendAdminPage();
                outer.Navigate(typeof(Page));
                services = null!;
            };

            // --- A server without the feature, and this build by itself ----------------------------------------------------
            await Step("a server without Live TV administration", async () =>
            {
                field.SetValue(null, services = Build(others: false));
                server.HasTv = false;
                using (var lease = authority.Capture()) await services.GetRequiredService<AdminTvAvailability>().ProbeAsync(lease);
                Check(!AdminShellPage.CanOpenHref("/admin/live/sources") && !AdminShellPage.CanOpenHref("/admin/live/guide-sources/g1"), "a server that answers 404 has no Sources page");
                server.HasTv = true;
            });
            await Step("the page before the other Live pages exist", async () =>
            {
                await SizeAsync(1440);
                server.LiveEnabled = false;
                await OpenAsync("/admin/live/sources", fresh: true, others: false);
                Check(Texts(page).Contains("Live sources are disabled. Enable them in settings so viewers can watch.") && Id<TextBlock>("TvSourcesOffNotice")!.Inlines.All(part => part is not Microsoft.UI.Xaml.Documents.Hyperlink),
                    "without the settings page the notice is words, not a link");
                await CaptureAsync(root, "admin-tv-sources-alone-1440.png");
                server.LiveEnabled = true;
            });

            // --- From the placeholders to the lists --------------------------------------------------------------------------
            foreach (var width in new[] { 1440, 1100, 700, 420 })
                await Step("placeholders to the list at " + width, async () =>
                {
                    await SizeAsync(width);
                    server.Reset();
                    server.Hold("GET /sources");
                    await OpenAsync("/admin/live/sources", drawn: false, fresh: true);
                    await Until(() => Store().Settings.Answered && Store().Guides.Answered, "the other reads");
                    await Task.Delay(250);
                    Check(!Drawn(), width + ": the placeholders stand while the list is read");
                    string[] parts = ["TvSourcesAdd", "TvSourcesTabChannels", "TvSourcesTabGuides", "TvSourcesTabPlayback", "TvSourcesList"];
                    var before = parts.ToDictionary(id => id, At);
                    var row = ((Panel)Field(Field(View(), "_sources")!, "_cover")!).Children.Cast<FrameworkElement>().Select(part => part.ActualHeight).ToArray();
                    await CaptureAsync(root, $"admin-tv-sources-loading-{width}.png");
                    server.Release("GET /sources");
                    await Until(Drawn, "the list");
                    await Task.Delay(200);
                    foreach (var id in parts)
                    {
                        var after = At(id);
                        Check(Near(after, before[id], height: id != "TvSourcesList"), $"{width}: {id} keeps its place ({before[id]} -> {after})");
                    }
                    var rows = new[] { "s1", "s2", "s5" }.Select(id => At("TvSourcesRow_" + id).Height).ToArray();
                    if (width != 700) Check(rows.Zip(row).All(pair => Math.Abs(pair.First - pair.Second) < 1.5), $"{width}: a plain row is as high as its placeholder ({string.Join(' ', row)} -> {string.Join(' ', rows)})");
                    else Program.Log($"INFO: {width}: rows {string.Join(' ', rows)}, placeholders {string.Join(' ', row)}");
                    Check(rows.Length == 3 && new[] { "s1", "s2", "s5" }.All(id => At("TvSourcesRow_" + id).Width <= At("TvSourcesList").Width + .5), width + ": no row is wider than its card");
                    await CaptureAsync(root, $"admin-tv-sources-{width}.png");
                });

            // --- States of the list ---------------------------------------------------------------------------------------------
            foreach (var width in new[] { 1440, 560 })
                await Step("sources that need attention at " + width, async () =>
                {
                    await SizeAsync(width);
                    server.Reset();
                    server.Trouble();
                    await OpenAsync("/admin/live/sources", fresh: true);
                    var texts = Texts(page);
                    Check(texts.Any(text => text.StartsWith("Failing since ")) && texts.Contains("Source refused the request. Check the address and credentials.") && texts.Any(text => text.StartsWith("Last succeeded ")), "a failing source says since when, why, and when it last worked");
                    Check(Shown("TvSourcesHeldNotice") && texts.Any(text => text.StartsWith("Last refresh would mark 390 of 420")), "a held refresh is named above the lists");
                    if (width == 1440) await Until(() => Tree(shell).OfType<FrameworkElement>().Any(part => AutomationProperties.GetName(part) == "3 sources need attention"), "the mark beside Sources");
                    await CaptureAsync(root, $"admin-tv-sources-attention-{width}.png");
                    await ScrollTo("TvSourcesRow_s1");
                    await CaptureAsync(root, $"admin-tv-sources-attention-rows-{width}.png");
                    await OpenAsync("/admin/live/sources?tab=guides");
                    Check(Shown("TvSourcesAddGuide") && !Shown("TvSourcesAdd") && Texts(page).Any(text => text.StartsWith("46 channels")), "the guides have their own button, and one says what it lost");
                    await CaptureAsync(root, $"admin-tv-sources-guides-{width}.png");
                    var tabs = At("TvSourcesTabPlayback");
                    await Press("TvSourcesTabPlayback");
                    await Until(() => Shown("TvPlaybackNone") && !Shown("TvSourcesAddGuide"), "the last tab");
                    Check(Math.Abs(At("TvSourcesTabPlayback").Y - tabs.Y) < 1, width + ": the tabs stay where they are when the button above them goes");
                });

            await Step("a newer read changes the rows in place", async () =>
            {
                await SizeAsync(1440, 520);
                server.Reset();
                server.Trouble();
                await OpenAsync("/admin/live/sources", fresh: true);
                var view = Id<FrameworkElement>("TvSourcesRow_s2");
                Scroll().ChangeView(null, 220, null, true);
                await Until(() => Math.Abs(Scroll().VerticalOffset - 220) < 1, "scrolled");
                Id<Button>("TvSourcesOpen_s2")!.Focus(FocusState.Programmatic);
                await Task.Delay(150);
                var offset = Scroll().VerticalOffset;
                server.Touch("s2", ("name", "Attic antenna renamed"));
                await Store().Sources.ReadAgainAsync();
                await Until(() => Texts(page).Contains("Attic antenna renamed"), "the new name");
                Check(ReferenceEquals(view, Id<FrameworkElement>("TvSourcesRow_s2")) && Math.Abs(Scroll().VerticalOffset - offset) < 1, "the row stays, and so does the scroll position");
                Check(ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), Id<Button>("TvSourcesOpen_s2")), "the keyboard stays where it was");
                server.Failing.Add("GET /sources");
                await Store().Sources.ReadAgainAsync();
                await Until(() => Texts(page).Contains("Could not load sources."), "the failure");
                Check(Texts(page).Contains("Attic antenna renamed"), "a failed read keeps the rows of the one before");
                Scroll().ChangeView(null, 0, null, true);
                await Task.Delay(200);
                server.Failing.Clear();
                await Press("TvSourcesListRetry");
                await Until(() => !Texts(page).Contains("Could not load sources."), "the list again");
                await SizeAsync(1440);
            });

            // --- Switches ----------------------------------------------------------------------------------------------------------
            await Step("turning sources on and off", async () =>
            {
                await SizeAsync(1440);
                server.Reset();
                server.Watch();
                await OpenAsync("/admin/live/sources", fresh: true);
                server.Hold("GET /streams");
                var toggle = Id<ToggleSwitch>("TvSourcesOn_s1")!;
                var knob = Tree(toggle).OfType<FrameworkElement>().First(part => part.Name == "SwitchKnob");
                var track = Bounds(toggle, page);
                Check(Bounds(knob, page).Right <= track.Right + .5 && Bounds(knob, page).Left >= track.Left - .5, $"the knob is whole in its switch ({Bounds(knob, page)} in {track})");
                var rest = Bounds(knob, page).X;
                Flip(toggle);
                var most = 0d;
                for (var i = 0; i < 12; i++) { most = Math.Max(most, Math.Abs(Bounds(knob, page).X - rest)); await Task.Delay(16); }
                Check(toggle.IsOn && most < 1, $"a switch that only asks does not move ({most:0.0} px)");
                var dialog = await DialogAsync(root, "TvSourcesSwitchDialog");
                var size = Ground(dialog).ActualSize;
                await CaptureAsync(Ground(dialog), "admin-tv-sources-off-checking.png");
                server.Release("GET /streams");
                await Until(() => Texts(dialog).Any(text => text.Contains('3')), "who is watching");
                Check(Ground(dialog).ActualSize == size, "the question keeps its size when the answer comes");
                await CaptureAsync(Ground(dialog), "admin-tv-sources-off.png");
                await Click(Find<Button>(dialog, "TvSourcesSwitchDialogCancel"), "Cancel");
                await NoDialog();
                Check(server.Count("PATCH /sources/s1") == 0, "Cancel writes nothing");
                Flip(toggle);
                dialog = await DialogAsync(root, "TvSourcesSwitchDialog");
                await Click(Find<Button>(dialog, "TvSourcesSwitchDialogConfirm"), "Disable");
                await NoDialog();
                await Until(() => !toggle.IsOn, "the source off");
                var written = server.Last("PATCH /sources/s1");
                Check(written.Body!.ToJsonString() == """{"enabled":false}""" && written.IfMatch == "\"s1-1\"", "only the switch is written, under the validator of the row");

                server.Shared = 4;
                Flip(Id<ToggleSwitch>("TvSourcesOn_s2")!);
                dialog = await DialogAsync(root, "TvSourcesSwitchDialog");
                await CaptureAsync(Ground(dialog), "admin-tv-sources-on.png");
                await Click(Find<Button>(dialog, "TvSourcesSwitchDialogConfirm"), "Enable");
                await NoDialog();
                await Until(() => Texts(toastHost).Any(text => text.Contains("Show them")), "the warning about shared numbers");
                await CaptureAsync(root, "admin-tv-sources-shared-numbers-1440.png");

                await Press("TvSourcesTabGuides");
                await Until(() => Shown("TvSourcesOn_g1"), "the guides");
                Flip(Id<ToggleSwitch>("TvSourcesOn_g1")!);
                await Until(() => server.Count("PATCH /guide-sources/g1") == 1 && !Id<ToggleSwitch>("TvSourcesOn_g1")!.IsOn, "the guide off at once");
                Check(Dialog() == null, "a guide is turned off without a question");
                server.Touch("g1");
                Flip(Id<ToggleSwitch>("TvSourcesOn_g1")!);
                await Until(() => Texts(toastHost).Contains("This source was modified elsewhere. The list has been reloaded."), "the conflict is said");
                await Until(() => Id<ToggleSwitch>("TvSourcesOn_g1")!.IsEnabled, "the list read again");
                Check(!Id<ToggleSwitch>("TvSourcesOn_g1")!.IsOn, "it shows what the server has");
            });

            // --- Nothing yet ---------------------------------------------------------------------------------------------------------
            foreach (var width in new[] { 1440, 560 })
                await Step("setting up at " + width, async () =>
                {
                    await SizeAsync(width);
                    server.Reset();
                    (server.Sources, server.Guides, server.LiveEnabled) = ([], [], false);
                    await OpenAsync("/admin/live/sources", fresh: true);
                    Check(Shown("TvSourcesSetup") && Shown("TvSourcesListEmpty") && !Shown("TvSourcesOffNotice"), "without a source the steps say what to do");
                    await CaptureAsync(root, $"admin-tv-sources-empty-{width}.png");
                    server.Sources = [Server.Source("s1", ("enabled", false), ("enabled_count", 0), ("present_enabled_count", 0), ("mapped_count", 0))];
                    await OpenAsync("/admin/live/sources", fresh: true);
                    Check(Shown("TvSourcesSetupAddGuide") && Shown("TvSourcesSetupOpen2") && Shown("TvSourcesSetupOpen4"), "a step that is left leads to where it is done");
                    await CaptureAsync(root, $"admin-tv-sources-setup-{width}.png");
                    if (width == 1440) await OpenAsync("/admin/live/sources?tab=guides");
                    if (width == 1440) await CaptureAsync(root, "admin-tv-sources-guides-empty-1440.png");
                });

            await Step("a build without live channels", async () =>
            {
                await SizeAsync(1440);
                server.Reset();
                server.NotInBuild = true;
                await OpenAsync("/admin/live/sources", fresh: true);
                Check(Shown("TvSourcesNotInBuild") && !Shown("TvSourcesAdd") && !Shown("TvSourcesTabChannels"), "one notice stands in place of the page");
                await CaptureAsync(root, "admin-tv-sources-not-in-build-1440.png");
                server.NotInBuild = false;
                server.Failing.Add("GET /sources");
                await OpenAsync("/admin/live/sources", fresh: true);
                Check(Texts(page).Contains("Could not load sources."), "a list that never came says so");
                await CaptureAsync(root, "admin-tv-sources-failed-1440.png");
            });

            // --- What is being watched, and how it played --------------------------------------------------------------------------------
            foreach (var width in new[] { 1440, 560 })
                await Step("active streams at " + width, async () =>
                {
                    await SizeAsync(width);
                    server.Reset();
                    server.Watch();
                    server.Hold("GET /streams");
                    await OpenAsync("/admin/live/sources?tab=watching", drawn: false, fresh: true);
                    await Until(() => Shown("TvStreams") && Store().Sources.Answered, "the card");
                    await Task.Delay(250);
                    var before = At("TvStreams");
                    server.Release("GET /streams");
                    await Until(Drawn, "the streams");
                    await Task.Delay(150);
                    Check(Near(At("TvStreams"), before, height: false), $"{width}: the card keeps its place ({before} -> {At("TvStreams")})");
                    var texts = Texts(page);
                    Check(texts.Contains("Watched by ana, ben") && texts.Contains("Riverside Shopping") && texts.Contains("No active viewers; closing shortly.") && texts.Any(text => text.StartsWith("Deleted channel")), "viewers and channels are named");
                    await CaptureAsync(root, $"admin-tv-sources-streams-{width}.png");
                    if (width != 1440) return;
                    await Press("TvStreamStop_in-1");
                    var dialog = await DialogAsync(root, "TvSourcesStopDialog");
                    await CaptureAsync(Ground(dialog), "admin-tv-sources-stop.png");
                    await Click(Find<Button>(dialog, "TvSourcesStopDialogConfirm"), "Stop");
                    await NoDialog();
                    await Until(() => Id<FrameworkElement>("TvStream_in-1") == null, "the stream gone");
                    await Press("TvStreamStop_in-3");
                    await Until(() => Id<FrameworkElement>("TvStream_in-3") == null, "the other gone");
                    Check(Dialog() == null, "a stream that nobody watches is stopped without a question");
                    await Press("TvStreamStop_in-2");
                    await Until(() => Shown("TvStreamsNone"), "nothing left");
                    await CaptureAsync(root, "admin-tv-sources-streams-none-1440.png");
                });

            foreach (var width in new[] { 1440, 560 })
                await Step("playback at " + width, async () =>
                {
                    await SizeAsync(width);
                    server.Reset();
                    server.Play();
                    await OpenAsync("/admin/live/sources?tab=playback", fresh: true);
                    await Until(() => Shown("TvPlaybackDelay_ch-1"), "the rows");
                    var made = Tree(page).OfType<ComboBox>().Count(box => AutomationProperties.GetAutomationId(box).StartsWith("TvPlaybackDelay_") && box.IsLoaded);
                    Check(made is > 5 and < 45, $"{width}: only the rows near the window are made ({made} of 60)");
                    await CaptureAsync(root, $"admin-tv-sources-playback-{width}.png");
                    if (width != 1440) return;
                    var box = Id<ComboBox>("TvPlaybackDelay_ch-1")!;
                    Check(box.SelectedItem as string == "12 seconds", "a stored delay that the list lacks stays on offer");
                    var top = Id<ItemsRepeater>("TvPlaybackRows");
                    box.SelectedIndex = 0;
                    await Until(() => server.Count("PUT /channels/ch-1/delay") == 1 && Texts(toastHost).Any(text => text.StartsWith("Delay saved for ")), "the delay saved");
                    Check(server.Last("PUT /channels/ch-1/delay").Body!.ToJsonString() == """{"fixed_delay_seconds":null}""" && ReferenceEquals(top, Id<ItemsRepeater>("TvPlaybackRows")) && ReferenceEquals(box, Id<ComboBox>("TvPlaybackDelay_ch-1")),
                        "Automatic is written as null, and the table stays");
                    Scroll().ChangeView(null, Scroll().ScrollableHeight, null, true);
                    await Until(() => Shown("TvPlaybackDelay_ch-59"), "the last row");
                    await Task.Delay(200);
                    await CaptureAsync(root, "admin-tv-sources-playback-end-1440.png");
                    server.Played = [];
                    await OpenAsync("/admin/live/sources?tab=playback");
                    Check(Shown("TvPlaybackNone"), "nothing was watched");
                });

            // --- Adding a source ------------------------------------------------------------------------------------------------------------
            foreach (var width in new[] { 1440, 420 })
                await Step("adding a source at " + width, async () =>
                {
                    await SizeAsync(width);
                    server.Reset();
                    server.Hold("POST /sources/tuner/discover");
                    await OpenAsync("/admin/live/sources?add=tuner", fresh: true);
                    for (var wait = 0; wait < 120 && Dialog() == null; wait++) await Task.Delay(25);
                    Check(Dialog() != null, "an address opens the dialog on arrival");
                    if (Dialog() == null) await Press("TvSourcesAdd");
                    var dialog = await DialogAsync(root, "TvNewSourceDialog");
                    Check(Field(shell, "_request") is AdminRouteRequest { Route: AdminRoute.TvSources } request && request.Get("add") == null, "the address that opens the dialog opens it once");
                    Check(Ground(dialog).ActualWidth <= root.ActualWidth && Ground(dialog).ActualHeight <= root.ActualHeight, width + ": the dialog fits the window");
                    var manual = Bounds(Find<RadioButton>(dialog, "TvNewSourceDevice_manual")!, Ground(dialog));
                    await CaptureAsync(Ground(dialog), $"admin-tv-sources-new-scanning-{width}.png");
                    server.HasTuners = false;
                    server.Release("POST /sources/tuner/discover");
                    await Until(() => Texts(dialog).Contains("No tuners found. You can add one by its address."), "an empty network");
                    await Task.Delay(100);
                    Check(Near(Bounds(Find<RadioButton>(dialog, "TvNewSourceDevice_manual")!, Ground(dialog)), manual), "what is under the search stays where it is");
                    await CaptureAsync(Ground(dialog), $"admin-tv-sources-new-none-{width}.png");
                    server.HasTuners = true;
                    await Click(Find<Button>(dialog, "TvNewSourceScan"), "Scan again");
                    await Until(() => Texts(dialog).Contains("Example Tuner Quatro"), "two tuners");
                    Check(!Find<RadioButton>(dialog, "TvNewSourceDevice_104FA2C1")!.IsEnabled, "a tuner that was added cannot be picked again");
                    Choose(Find<RadioButton>(dialog, "TvNewSourceDevice_20EF34AB")!);
                    await Until(() => Find<TextBox>(dialog, "TvNewSourceName")!.Text == "Example Tuner Quatro", "its model as the name");
                    await Click(Find<Button>(dialog, "TvNewSourceTestRun"), "Test connection");
                    await Until(() => Texts(dialog).Any(text => text.Contains("1,214")), "what the test found");
                    await Task.Delay(300);
                    await CaptureAsync(Ground(dialog), $"admin-tv-sources-new-tuner-{width}.png");

                    Choose(Find<RadioButton>(dialog, "TvNewSourceKind_playlist")!);
                    await Until(() => IsShown(Find<TextBox>(dialog, "TvNewSourceAddress")) && IsShown(Find<TextBox>(dialog, "TvNewSourceLimit")), "the fields of a playlist");
                    await Click(Find<Button>(dialog, "TvNewSourceSubmit"), "Add");
                    await Until(() => Texts(dialog).Contains("Enter an address."), "what is missing");
                    await Until(() => ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), Find<TextBox>(dialog, "TvNewSourceAddress")), "the keyboard in the address");
                    await CaptureAsync(Ground(dialog), $"admin-tv-sources-new-missing-{width}.png");
                    await Type(Find<TextBox>(dialog, "TvNewSourceAddress"), "https://lists.example.test/known.m3u?account=1");
                    await Until(() => Texts(dialog).Contains("Already added as Harbour playlist."), "the address is known");
                    await Type(Find<TextBox>(dialog, "TvNewSourceName"), "Second playlist");
                    await Task.Delay(300);
                    await CaptureAsync(Ground(dialog), $"admin-tv-sources-new-playlist-{width}.png");
                    Choose(Find<RadioButton>(dialog, "TvNewSourceAddressByFile")!);
                    await Until(() => Texts(dialog).Contains("File path"), "a file");
                    await Task.Delay(300);
                    await CaptureAsync(Ground(dialog), $"admin-tv-sources-new-file-{width}.png");
                    await Type(Find<TextBox>(dialog, "TvNewSourceAddress"), "lists/second.m3u");
                    await Click(Find<Button>(dialog, "TvNewSourceSubmit"), "Add");
                    await Until(() => Texts(dialog).Any(text => text.StartsWith("Second playlist was added")), "the guide is offered");
                    var sent = server.Last("POST /sources").Body!.ToJsonString();
                    Check(sent == """{"kind":"playlist","playlist":{"file":"lists/second.m3u"},"name":"Second playlist","enabled":true,"stream_limit":1}""", "the source is created on, with its file: " + sent);
                    await Task.Delay(300);
                    await CaptureAsync(Ground(dialog), $"admin-tv-sources-new-guide-step-{width}.png");
                    await Click(Find<Button>(dialog, "TvNewSourceCancel"), "Skip for now");
                    await NoDialog();
                    await Until(() => Inner().Content is AdminTvSourcesPage { IsLoaded: true } next && !ReferenceEquals(next, page), "the page of the source");
                    page = (Page)Inner().Content;
                    await Until(() => Drawn() && Shown("TvSourceTitle"), "the source");
                    await Until(() => Texts(page).Contains("Refreshing"), "its refresh is followed");
                    await CaptureAsync(root, $"admin-tv-source-added-{width}.png");
                    server.FinishJob(("channel_count", 40), ("present_count", 40));
                    await Until(() => Texts(page).Any(text => text.StartsWith("Refresh complete: 6 added")), "its channels");
                    await CaptureAsync(root, $"admin-tv-source-loaded-{width}.png");
                });

            // --- The page of a source ------------------------------------------------------------------------------------------------------------
            foreach (var width in new[] { 1440, 1100, 700, 420 })
                await Step("placeholders to a source at " + width, async () =>
                {
                    await SizeAsync(width);
                    server.Reset();
                    server.Restricted = false;
                    server.Hold("GET /sources/s1");
                    await OpenAsync("/admin/live/sources/s1", drawn: false, fresh: true);
                    await Until(() => Store().Settings.Answered && Store().Guides.Answered && Store().Sources.Answered, "the other reads");
                    await Task.Delay(250);
                    var cover = ((Panel)Field(View(), "_cover")!).Children.Cast<FrameworkElement>().Select(part => Bounds(part, (UIElement)Scroll().Content)).ToArray();
                    await CaptureAsync(root, $"admin-tv-source-loading-{width}.png");
                    server.Release("GET /sources/s1");
                    await Until(() => Drawn() && Texts(page).Any(text => text.StartsWith("Open to everyone")), "the source");
                    await Task.Delay(200);
                    var at = 1;
                    foreach (var id in new[] { "TvSourceStatus", "TvSourceSettings", "TvSourceReach", "TvSourceChannels" })
                    {
                        var after = At(id);
                        Check(Near(after, cover[at]), $"{width}: {id} has the place of its placeholder ({cover[at]} -> {after})");
                        at++;
                    }
                    await CaptureAsync(root, $"admin-tv-source-{width}.png");
                });

            await Step("a refresh keeps the card", async () =>
            {
                await SizeAsync(1440);
                server.Reset();
                await OpenAsync("/admin/live/sources/s1", fresh: true);
                await Until(() => Texts(page).Any(text => text.StartsWith("Selected groups, accounts, and profiles")), "who has access");
                var (status, next) = (At("TvSourceStatus"), At("TvSourceSettings"));
                await Press("TvSourceRefresh");
                await Until(() => Texts(page).Contains("Refreshing") && Texts(page).Contains("Loading source"), "a refresh that runs");
                Check(Near(At("TvSourceStatus"), status) && Near(At("TvSourceSettings"), next), "starting a refresh moves nothing");
                await CaptureAsync(root, "admin-tv-source-refreshing-1440.png");
                server.FinishJob();
                await Until(() => Texts(page).Any(text => text.StartsWith("Refresh complete: 6 added, 31 updated")), "what it did");
                Check(Near(At("TvSourceStatus"), status) && Near(At("TvSourceSettings"), next), "nor does its end");
                Check(server.Count("POST /sources/s1/refresh") == 1, "it was asked for once");
                await CaptureAsync(root, "admin-tv-source-refreshed-1440.png");
            });

            foreach (var width in new[] { 1440, 560 })
                await Step("the settings of a source at " + width, async () =>
                {
                    await SizeAsync(width);
                    server.Reset();
                    await OpenAsync("/admin/live/sources/s1", fresh: true);
                    await Until(() => Texts(page).Any(text => text.StartsWith("Selected groups, accounts, and profiles")), "who has access");
                    await Press("TvSourceReachToggle");
                    await Press("TvSourceSettingsToggle");
                    await Press("TvSourceTestRun");
                    await Until(() => Texts(page).Any(text => text.Contains("8,200")), "what the test found");
                    await ScrollTo("TvSourceSettings");
                    await CaptureAsync(root, $"admin-tv-source-settings-{width}.png");
                    await ScrollTo("TvSourceNumbers");
                    await CaptureAsync(root, $"admin-tv-source-settings-more-{width}.png");
                    await ScrollTo("TvSourceReach");
                    Check(Texts(page).Contains("Collection: Kids, Kids in Harbour playlist") && Texts(page).Contains("Mia (ben, child)"), "who has access, and by what");
                    await CaptureAsync(root, $"admin-tv-source-access-{width}.png");

                    // A name that is changed, and dropped again.
                    await ScrollTo("TvSourceSettings");
                    await Type(Id<TextBox>("TvSourceName"), "Harbour playlist renamed");
                    await Until(() => Shown("TvSourceSaveBar"), "the bar of unsaved edits");
                    await Task.Delay(200);
                    var bar = Bounds(Id<FrameworkElement>("TvSourceSaveBar")!, page);
                    var card = Bounds(Id<FrameworkElement>("TvSourceSettings")!, page);
                    Check(bar.Left >= card.Left - .5 && bar.Right <= card.Right + .5 && bar.Bottom <= page.ActualHeight, $"{width}: the bar stands within the column ({bar} over {card})");
                    await CaptureAsync(root, $"admin-tv-source-unsaved-{width}.png");
                    await Press("TvSourceDiscard");
                    await Until(() => !Shown("TvSourceSaveBar") && Id<TextBox>("TvSourceName")!.Text == "Harbour playlist", "the name as it was");

                    // New channels by group.
                    Id<ComboBox>("TvSourceNewChannels")!.SelectedIndex = 2;
                    await Until(() => Shown("TvSourceGroup_News"), "the groups");
                    await ScrollTo("TvSourceNewChannels");
                    var followed = Id<FrameworkElement>("TvSourceGroup_Movies");
                    ((IToggleProvider)FrameworkElementAutomationPeer.CreatePeerForElement(Id<CheckBox>("TvSourceGroup_News")!).GetPattern(PatternInterface.Toggle)).Toggle();
                    await Until(() => Texts(page).Any(text => text.StartsWith("Saving will enable ")), "how many it enables");
                    Check(ReferenceEquals(followed, Id<FrameworkElement>("TvSourceGroup_Movies")), "following one group redraws no other");
                    await Task.Delay(300);
                    await CaptureAsync(root, $"admin-tv-source-groups-{width}.png");
                    await Press("TvSourceGroupsNext");
                    await Until(() => Shown("TvSourceGroup_Region 70"), "the next page of groups");
                    await Press("TvSourceSave");
                    await Until(() => Texts(toastHost).Contains("Source saved. Enabled 42 channels.") && !Shown("TvSourceSaveBar"), "the groups saved");
                    Check(server.Last("PATCH /sources/s1").Body!.ToJsonString() == """{"new_channels":"groups","followed_groups":["News"]}""", "only what was edited is sent: " + server.Last("PATCH /sources/s1").Body!.ToJsonString());

                    // A new address.
                    await ScrollTo("TvSourceDetails");
                    await Press("TvSourceAddressReplace");
                    await Until(() => Shown("TvSourceAddress") && ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), Id<TextBox>("TvSourceAddress")), "the fields of a new address");
                    await Type(Id<TextBox>("TvSourceAddressHeaders"), "User-Agent");
                    await Type(Id<TextBox>("TvSourceAddress"), "https://lists.example.test/new.m3u");
                    await Press("TvSourceSave");
                    await Until(() => Texts(page).Contains("Line 1 must use the format Name: value."), "the header that is wrong");
                    await ScrollTo("TvSourceDetails");
                    await CaptureAsync(root, $"admin-tv-source-address-{width}.png");
                    await Press("TvSourceAddressKeep");
                    await Until(() => !Shown("TvSourceSaveBar"), "the address as it was");
                });

            await Step("questions before a save, and a conflict", async () =>
            {
                await SizeAsync(1440);
                server.Reset();
                await OpenAsync("/admin/live/sources/s1", fresh: true);
                await Press("TvSourceSettingsToggle");
                await Until(() => Id<ComboBox>("TvSourceNumbers") is { IsLoaded: true }, "the settings");
                Id<ComboBox>("TvSourceNumbers")!.SelectedIndex = 2;
                await Until(() => Shown("TvSourceNumberStart"), "the first number");
                await Type(Id<TextBox>("TvSourceNumberStart"), "abc");
                await Press("TvSourceSave");
                await Until(() => Texts(page).Contains("Enter a whole number from 1 to 1,000,000."), "a number that is none");
                await Until(() => ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), Id<TextBox>("TvSourceNumberStart")), "the keyboard in it");
                await Type(Id<TextBox>("TvSourceNumberStart"), "500");
                await Press("TvSourceSave");
                var dialog = await DialogAsync(root, "TvSourceSaveDialog");
                await CaptureAsync(Ground(dialog), "admin-tv-source-renumber.png");
                await Click(Find<Button>(dialog, "TvSourceSaveDialogCancel"), "Cancel");
                await NoDialog();
                await Press("TvSourceDiscard");
                await Until(() => !Shown("TvSourceSaveBar"), "nothing unsaved");

                server.RemovalDue = 12;
                await Type(Id<TextBox>("TvSourceRemoveDays"), "0");
                await Press("TvSourceSave");
                dialog = await DialogAsync(root, "TvSourceSaveDialog");
                await CaptureAsync(Ground(dialog), "admin-tv-source-lower.png");
                await Click(Find<Button>(dialog, "TvSourceSaveDialogConfirm"), "Save and remove sooner");
                await NoDialog();
                await Until(() => server.Count("PATCH /sources/s1") == 1 && !Shown("TvSourceSaveBar"), "saved");

                server.Touch("s1", ("name", "Renamed by somebody else"));
                await Type(Id<TextBox>("TvSourceName"), "Renamed here");
                await Press("TvSourceSave");
                await Until(() => Shown("TvSourceConflict"), "the conflict");
                Check(!Id<Button>("TvSourceSave")!.IsEnabled && Id<TextBox>("TvSourceName")!.Text == "Renamed here", "nothing more is written, and what was typed stays");
                Scroll().ChangeView(null, 0, null, true);
                await Task.Delay(300);
                await CaptureAsync(root, "admin-tv-source-conflict-1440.png");
                await Press("TvSourceReload");
                await Until(() => Shown("TvSourceReloaded"), "the newest one");
                Check(Id<TextBox>("TvSourceName")!.Text == "Renamed here", "what was typed is still there after the reload");
                await CaptureAsync(root, "admin-tv-source-reloaded-1440.png");

                // Leaving asks.
                await Click(Id<Control>("TvSourceBack"), "All sources", wait: false);
                await Until(() => Dialog() != null, "the question about unsaved edits");
                await Task.Delay(400);
                await Click(Tree(Dialog()!).OfType<Button>().First(button => button.Content as string == "Cancel"), "Cancel");
                await NoDialog();
                Check(ReferenceEquals(Inner().Content, page), "Cancel stays on the page");
                await Press("TvSourceDiscard");
                await Until(() => !Shown("TvSourceSaveBar"), "nothing unsaved");
                await Press("TvSourceBack");
                await Until(() => !ReferenceEquals(Inner().Content, page) && Inner().Content is AdminTvSourcesPage { IsDrawn: true }, "all sources");
                page = (Page)Inner().Content;
            });

            foreach (var width in new[] { 1440, 560 })
                await Step("a failing and a held source at " + width, async () =>
                {
                    await SizeAsync(width);
                    server.Reset();
                    server.Trouble();
                    server.Watch();
                    server.Streams["resting"]![0]!["source_id"] = "s3";
                    await OpenAsync("/admin/live/sources/s3", fresh: true);
                    Check(Texts(page).Contains("Next retry") && Texts(page).Contains("Last attempt"), "a failing source says when it is tried again");
                    await Until(() => Shown("TvSourceClipNotice"), "the clip that repeats");
                    await CaptureAsync(root, $"admin-tv-source-failing-{width}.png");
                    server.Enabled = false;
                    await OpenAsync("/admin/live/sources/s4", fresh: true);
                    server.Enabled = true;
                    Check(Shown("TvSourceHeld") && Shown("TvSourceOffNotice"), "a held refresh, and that Live is off");
                    await CaptureAsync(root, $"admin-tv-source-held-{width}.png");
                    await Press("TvSourceHeldApply");
                    var dialog = await DialogAsync(root, "TvSourceHeldDialog");
                    Check(Ground(dialog).ActualWidth <= root.ActualWidth, width + ": the question fits the window");
                    await CaptureAsync(Ground(dialog), $"admin-tv-source-apply-{width}.png");
                    var forced = server.Count("POST /sources/s4/refresh?force=true");
                    await Click(Find<Button>(dialog, "TvSourceHeldDialogConfirm"), "Apply");
                    await NoDialog();
                    await Until(() => Texts(page).Contains("Refreshing"), "it is applied");
                    server.FinishJob(("held", null), ("status_code", null), ("present_count", 33));
                    await Until(() => !Shown("TvSourceHeld"), "nothing held");
                    Check(server.Count("POST /sources/s4/refresh?force=true") == forced + 1, "a forced refresh is sent once");
                });

            await Step("a source that is gone, that fails to load, and that is deleted", async () =>
            {
                await SizeAsync(1440);
                server.Reset();
                await OpenAsync("/admin/live/sources/none", fresh: true);
                Check(Texts(page).Contains("Source not found"), "a source that is not there");
                await CaptureAsync(root, "admin-tv-source-missing-1440.png");
                server.Failing.Add("GET /sources/s1");
                await OpenAsync("/admin/live/sources/s1", fresh: true);
                Check(Texts(page).Contains("Could not load source"), "a source that did not load");
                await CaptureAsync(root, "admin-tv-source-failed-1440.png");
                server.Failing.Clear();
                await Press("TvSourceTryAgain");
                await Until(() => Shown("TvSourceStatus"), "the source after all");
                await Press("TvSourceDelete");
                var dialog = await DialogAsync(root, "TvSourceDeleteDialog");
                await CaptureAsync(Ground(dialog), "admin-tv-source-delete.png");
                await Click(Find<Button>(dialog, "TvSourceDeleteDialogConfirm"), "Delete");
                await Until(() => Inner().Content is AdminTvSourcesPage { IsDrawn: true } next && !ReferenceEquals(next, page), "the list after the deletion");
                page = (Page)Inner().Content;
                await Until(() => Id<FrameworkElement>("TvSourcesRow_s1") == null && Id<FrameworkElement>("TvSourcesRow_s2") != null, "the source gone from the list");
                Check(!Inner().BackStack.Any(entry => entry.Parameter is AdminRouteRequest { Route: AdminRoute.TvSources } left && left.Segment(0) == "s1"), "Back does not lead to it again");
            });

            await Step("a tuner", async () =>
            {
                await SizeAsync(1440);
                server.Reset();
                await OpenAsync("/admin/live/sources/s2", fresh: true);
                await Press("TvSourceSettingsToggle");
                Check(!Shown("TvSourceLimit") && Shown("TvSourceTunerLimit"), "a tuner's limit is told, not asked");
                await CaptureAsync(root, "admin-tv-source-tuner-1440.png");
                server.Watch();
                await OpenAsync("/admin/live/sources/s1", fresh: true);
                var toggle = Id<ToggleSwitch>("TvSourceEnabled")!;
                Flip(toggle);
                var dialog = await DialogAsync(root, "TvSourcesSwitchDialog");
                Check(toggle.IsOn, "the switch of the header asks too");
                await Click(Find<Button>(dialog, "TvSourcesSwitchDialogConfirm"), "Disable");
                await NoDialog();
                await Until(() => !toggle.IsOn && Texts(page).Contains("Disabled"), "off");
            });

            // --- The page of a guide source ------------------------------------------------------------------------------------------------------------
            foreach (var width in new[] { 1440, 700, 420 })
                await Step("a guide source at " + width, async () =>
                {
                    await SizeAsync(width);
                    server.Reset();
                    server.Trouble();
                    server.Hold("GET /guide-sources/g1");
                    await OpenAsync("/admin/live/guide-sources/g1", drawn: false, fresh: true);
                    await Until(() => Store().Settings.Answered && Store().Guides.Answered && Store().Sources.Answered, "the other reads");
                    await Task.Delay(250);
                    var cover = ((Panel)Field(View(), "_cover")!).Children.Cast<FrameworkElement>().Select(part => Bounds(part, (UIElement)Scroll().Content)).ToArray();
                    server.Release("GET /guide-sources/g1");
                    await Until(() => Drawn() && Shown("TvGuideChannelsMore"), "the guide and its channels");
                    await Task.Delay(200);
                    var at = 1;
                    foreach (var id in new[] { "TvSourceStatus", "TvSourceDetails", "TvGuideChannels" })
                    {
                        var after = At(id);
                        Check(Near(after, cover[at], height: id != "TvGuideChannels"), $"{width}: {id} has the place of its placeholder ({cover[at]} -> {after})");
                        at++;
                    }
                    await CaptureAsync(root, $"admin-tv-guide-source-{width}.png");
                    await ScrollTo("TvGuideChannels");
                    await CaptureAsync(root, $"admin-tv-guide-source-channels-{width}.png");
                    var rows = Id<ItemsRepeater>("TvGuideChannelsRows")!;
                    var height = rows.ActualHeight;
                    await Press("TvGuideChannelsMore");
                    await Until(() => rows.ActualHeight > height * 1.8, "the next channels");
                    await Type(Id<TextBox>("TvGuideChannelsSearch"), "Harbour News");
                    await Until(() => rows.ActualHeight < height, "the channels found");
                    await Type(Id<TextBox>("TvGuideChannelsSearch"), "nothing like it");
                    await Until(() => Texts(page).Contains("No matching guide channels."), "none found");
                    if (width != 1440) return;
                    await OpenAsync("/admin/live/guide-sources/g3");
                    Check(Shown("TvGuideChannelsEmpty"), "a guide that was never read has no channels to search");
                    await CaptureAsync(root, "admin-tv-guide-source-new-1440.png");
                });

            // --- The Dashboard names them --------------------------------------------------------------------------------------------------------------------
            foreach (var width in new[] { 1440, 560 })
                await Step("the Dashboard names them at " + width, async () =>
                {
                    await SizeAsync(width);
                    server.Reset();
                    server.Trouble();
                    await OpenAsync("/admin", drawn: false, fresh: true);
                    var dashboard = (AdminDashboardPage)Inner().Content;
                    await Until(() => dashboard.IsAttentionShown && Id<Button>("DashboardAttention_live-tv-/admin/live/sources/s3") != null, "the notice");
                    Check(Id<Button>("DashboardAttention_live-tv-/admin/live/sources/s4") != null && Id<Button>("DashboardAttention_live-tv-/admin/live/guide-sources/g2") != null, "each source that needs attention is an entry");
                    await CaptureAsync(root, $"admin-tv-attention-{width}.png");
                    await Press("DashboardAttention_live-tv-/admin/live/sources/s4");
                    await Until(() => Inner().Content is AdminTvSourcesPage { IsDrawn: true }, "the source it names");
                    page = (Page)Inner().Content;
                    Check(Texts(page).Contains("Island feeds"), "an entry opens its source");
                });

            await Step("leaving", async () =>
            {
                await SizeAsync(1440);
                server.Reset();
                await OpenAsync("/admin/live/sources", fresh: true);
                await Press("TvSourcesOpen_s1");
                await Until(() => Inner().Content is AdminTvSourcesPage { IsDrawn: true } next && !ReferenceEquals(next, page), "the source");
                Check(((AdminTvSourcesPage)page).Model == null, "the page left holds nothing more");
                page = (Page)Inner().Content;
                shell.TryGoBack();
                await Until(() => Inner().Content is AdminTvSourcesPage { IsDrawn: true } next && !ReferenceEquals(next, page), "the list again");
                page = (Page)Inner().Content;
                await Until(() => Shown("TvSourcesRow_s1"), "Back leads to the list");
            });

            await Task.Delay(600);
            var log = Path.Combine(Program.ResultDirectory, "admin_monitor.txt");
            var failed = File.Exists(log) ? File.ReadAllLines(log).Where(line => line.Contains("tv sources ")).Take(3).ToArray() : [];
            Check(failed.Length == 0, "nothing failed to draw or to open " + string.Join(" / ", failed));
        }
        finally
        {
            Recover = null;
            if (root.XamlRoot != null) foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)) (popup.Child as ContentDialog)?.Hide();
            (page as AdminTvSourcesPage)?.SuspendAdminPage();
            (page as AdminTvGuideSourcePage)?.SuspendAdminPage();
            outer.Navigate(typeof(Page));
            for (var i = 0; i < 100 && page is { IsLoaded: true }; i++) await Task.Delay(25);
            toasts.Unregister();
            window.Content = previousContent;
            field.SetValue(null, previousServices);
            foreach (var provider in built) await provider.DisposeAsync();
        }
        if (Failures.Count > 0) throw new InvalidOperationException("Live sources fixture failures: " + string.Join("; ", Failures));
        Program.Log("PASS: Live sources native fixture completed; synthetic data, current DPI only.");
    }

    // --- Reading the page ------------------------------------------------------------------------------------------------------------------------

    private static object? Field(object target, string name)
    {
        for (var type = target.GetType(); type != null; type = type.BaseType)
            if (type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly) is { } found) return found.GetValue(target);
        throw new MissingFieldException(target.GetType().Name, name);
    }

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

    private static bool Near(Rect left, Rect right, bool height = true) => Math.Abs(left.X - right.X) < 1.5 && Math.Abs(left.Y - right.Y) < 1.5 && Math.Abs(left.Width - right.Width) < 1.5
        && (!height || Math.Abs(left.Height - right.Height) < 1.5);

    private static ContentDialog? OpenDialog(FrameworkElement root) => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Select(popup => popup.Child).OfType<UIElement>().SelectMany(Tree)
        .OfType<ContentDialog>().FirstOrDefault();

    /// <summary>The dialog once it is open, laid out and done with its own opening.</summary>
    private static async Task<ContentDialog> DialogAsync(FrameworkElement root, string id)
    {
        await Until(() => OpenDialog(root) is { IsLoaded: true } dialog && AutomationProperties.GetAutomationId(dialog) == id && Tree(dialog).OfType<Border>().Any(border => border is { Name: "BackgroundElement", ActualHeight: > 0 }), id);
        await Task.Delay(450);
        return OpenDialog(root)!;
    }

    private static Border Ground(ContentDialog dialog) => Tree(dialog).OfType<Border>().First(border => border.Name == "BackgroundElement");

    // --- Driving it --------------------------------------------------------------------------------------------------------------------------------

    private static void Flip(ToggleSwitch toggle) => ((IToggleProvider)FrameworkElementAutomationPeer.CreatePeerForElement(toggle).GetPattern(PatternInterface.Toggle)).Toggle();
    private static void Choose(RadioButton choice) => ((ISelectionItemProvider)FrameworkElementAutomationPeer.CreatePeerForElement(choice).GetPattern(PatternInterface.SelectionItem)).Select();

    /// <summary>What is typed reaches the page a moment later.</summary>
    private static async Task Type(TextBox? box, string text)
    {
        (box ?? throw new InvalidOperationException("Missing field for: " + text)).Text = text;
        await Task.Delay(80);
    }

    private static async Task Click(Control? control, string name, bool wait = true)
    {
        if (control == null) throw new InvalidOperationException("Missing command: " + name);
        await Until(() => control is { IsLoaded: true, IsEnabled: true }, name + " can be pressed");
        if (FrameworkElementAutomationPeer.CreatePeerForElement(control).GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke) throw new InvalidOperationException("No press: " + name);
        invoke.Invoke();
        if (wait) await Task.Delay(80);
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
}
