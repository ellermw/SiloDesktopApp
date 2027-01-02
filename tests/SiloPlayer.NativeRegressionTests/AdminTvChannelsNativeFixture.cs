using System.Reflection;
using System.Runtime.InteropServices;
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
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using SiloPlayer.Views.Admin.Tv;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

/// <summary>
/// Live > Channels through its production registration, the real Admin shell and its nested Frame, against a made-up lineup of 130 channels.
/// It shows every state of the page and its dialogs at 1440 and on narrow windows, checks that the regions keep their places from the placeholders
/// to the loaded list, that paging and news change the rows in place, and drives the bulk actions, moving and dragging with real input.
/// Groups report independently. Dispatch SILO_NATIVE_TEST_ONLY=admin-tv-channels.
/// </summary>
internal static partial class AdminTvChannelsNativeFixture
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

    /// <summary>Closes what a group that failed left open, so that the next one starts from the page.</summary>
    private static Func<Task>? Recover;

    private static async Task Step(string name, Func<Task> body)
    {
        Program.Log("GROUP: " + name);
        try { await body(); return; }
        catch (Exception error) { Check(false, name + " threw " + error.GetType().Name + ": " + error.Message + " " + error.StackTrace?.Split('\n').Skip(1).FirstOrDefault()?.Trim()); }
        try { if (Recover != null) await Recover(); }
        catch (Exception error) { Program.Log("INFO: not recovered: " + error.Message); }
    }

    /// <summary>Stands in for the viewer's Live page, which another part of the app registers.</summary>
    private sealed class LivePage : ILivePage
    {
        public int Opened;
        public void Open(string? browse, string? profileId) => Opened++;
        public ILiveDock CreateDock(string channelId, string? browse) => throw new NotSupportedException();
    }

    /// <summary>Stands in for "One channel per genre". The page's contract is internal to the app, so it is met by a proxy.</summary>
    public class GenreProxy : DispatchProxy
    {
        internal static int Shown;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Shown++;
            return Task.FromResult<IReadOnlyList<string>?>(["schedule_not_built", "selector_truncated"]);
        }
    }

    internal static async Task RunAsync(Window window)
    {
        var server = new Server();
        server.Pictures["light"] = await PictureAsync(Windows.UI.Color.FromArgb(255, 235, 235, 245));
        server.Pictures["dark"] = await PictureAsync(Windows.UI.Color.FromArgb(255, 20, 30, 60));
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
        var realtime = new Realtime();
        using var store = new ServerActivityStore(monitor, authority, realtime);
        var navigation = new NavigationService();
        var toasts = new ToastService();
        var live = new LivePage();
        var genres = typeof(AdminTvChannelsPage).Assembly.GetType("SiloPlayer.Views.Admin.Tv.IAdminTvGenreChannels", throwOnError: true)!;

        ServiceProvider Build(bool others)
        {
            var services = new ServiceCollection().AddSingleton(client).AddSingleton(http).AddSingleton(auth).AddSingleton(authority).AddSingleton(monitor).AddSingleton(store)
                .AddSingleton(navigation).AddSingleton(toasts).AddSingleton(images).AddSingleton(new SettingsService(Program.ResultDirectory))
                .AddSingleton(new AdminTvChannelsRealtime(realtime)).AddAdminTvChannels();
            if (!others) return services.BuildServiceProvider();
            // The other Live pages belong to other parts of the app: here they are blank.
            foreach (var route in new[] { AdminRoute.TvChannelEditor, AdminRoute.TvSources, AdminRoute.TvCollections, AdminRoute.LiveTvSettings })
                services.AddSingleton(new AdminPageRegistration(route, typeof(Page)));
            services.AddSingleton<ILivePage>(live);
            services.AddSingleton(genres, DispatchProxy.Create(genres, typeof(GenreProxy)));
            // The templates are offered where a new channel's page can take them. Nothing here opens that page.
            var schedules = typeof(AdminTvChannelsPage).Assembly.GetType("SiloPlayer.Views.Admin.Tv.IAdminTvScheduleSectionFactory", throwOnError: true)!;
            services.AddSingleton(schedules, DispatchProxy.Create(schedules, typeof(GenreProxy)));
            return services.BuildServiceProvider();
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
        AdminTvChannelsPage page = null!;
        await using var alone = Build(others: false);
        await using var whole = Build(others: true);
        var presenter = window.AppWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        try
        {
            window.Content = root;
            navigation.Frame = outer;
            toasts.Register(toastHost, window.DispatcherQueue);
            await SizeAsync(1440);

            Frame Inner() => (Frame)Field(shell, "_frame")!;
            AdminTvChannelsController Controller() => page.Controller!;
            bool Drawn() => page.IsDrawn && Controller() is { Settled: true, Working: false } controller && controller.Rows.Select(row => row.Name).SequenceEqual(Names(page));

            async Task SizeAsync(int width, int height = 900)
            {
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height));
                await Until(() => root.XamlRoot != null && Math.Abs(root.XamlRoot.Size.Width * root.XamlRoot.RasterizationScale - width) < 2 && Math.Abs(root.ActualWidth - root.XamlRoot.Size.Width) < 1,
                    "window of " + width);
                await Task.Delay(200);
            }

            async Task OpenAsync(string href, bool drawn = true)
            {
                if (outer.Content is AdminShellPage) { outer.Navigate(typeof(Page)); await Until(() => outer.Content is not AdminShellPage, "the shell to be left"); }
                Check(AdminShellPage.TryOpenHref(href) is { OpensRoute: true }, href + " opens in the Admin shell");
                await Until(() => outer.Content is AdminShellPage, "shell");
                shell = (AdminShellPage)outer.Content;
                await Until(() => Inner().Content is AdminTvChannelsPage { IsLoaded: true }, "page");
                page = (AdminTvChannelsPage)Inner().Content;
                if (drawn) await Until(Drawn, "the list of " + href);
                // What is on arrives after the list.
                if (drawn && server is { Enabled: true, LiveEnabled: true }) await Until(() => Controller().Rows.Count == 0 || Controller().Rows.All(row => row.Id != "ch-1") || Texts(page).Contains("Program 1"), "what is on now");
                await Task.Delay(120);
            }

            Recover = async () =>
            {
                (server.Failing, server.FailChannels, server.Enabled, server.LiveEnabled, server.HasLivePart) = (false, false, true, true, true);
                if (server.Lineup.Count == 0) server.Lineup = Server.Fresh();
                if (OpenDialog(root) is { } left) { Program.Log("INFO: left open: " + string.Join(" | ", Texts(left).Take(20))); left.Hide(); }
                if (page?.Controller is { } controller) { controller.CloseNumbering(); controller.StopPlacing(); controller.ClearChosen(); await ClosePopupsAsync(page, root); }
                await Task.Delay(500);
            };

            // --- A server without the feature, and this build by itself -------------------------------------------------
            await Step("a server without Live TV administration", async () =>
            {
                field.SetValue(null, alone);
                server.HasTv = false;
                using (var lease = authority.Capture()) await alone.GetRequiredService<AdminTvAvailability>().ProbeAsync(lease);
                Check(alone.GetRequiredService<AdminTvAvailability>().Current == false, "a server that answers 404 has no Live topic");
                Check(!AdminShellPage.CanOpenHref("/admin/live/channels"), "its Channels page does not open");
                server.HasTv = true;
                typeof(AdminTvAvailability).GetField("_epoch", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(alone.GetRequiredService<AdminTvAvailability>(), -1L);
            });
            await Step("the page before the other Live pages exist", async () =>
            {
                field.SetValue(null, alone);
                await OpenAsync("/admin/live/channels");
                await Until(() => Texts(shell).Contains("Live"), "the topic in the sidebar");
                Check(IsShown(Find<Button>(page, "TvChannelsAdd")) && !IsShown(Find<Button>(page, "TvChannelsGuidePreview")), "Add channels works locally; Guide preview still needs its page");
                Check(Find<Button>(page, "TvChannelOpen_ch-1") == null && Find<Button>(page, "TvChannelCollection_c2") == null, "a channel and a collection without a page have no link");
                await CaptureAsync(root, "admin-tv-channels-alone-1440.png");
                var lineup = server.Lineup;
                try
                {
                    server.Lineup = [];
                    await OpenAsync("/admin/live/channels");
                    Check(IsShown(Find<Button>(page, "TvChannelsEmptyBuild")), "an empty lineup offers the built-in channel builder");
                    await Click(Find<Button>(page, "TvChannelsAdd"));
                    var setup = await DialogAsync(root, "TvChannelsSetupDialog");
                    Check(Find<Button>(setup, "TvChannelsSetupImport") == null && Find<Button>(setup, "TvChannelsSetupGenres") == null, "unregistered destinations are not offered");
                    await Click(Find<Button>(setup, "TvChannelsSetupBuild"), reveal: false);
                    var create = await DialogAsync(root, "TvChannelsCreateDialog");
                    Check(!Find<Button>(create, "TvChannelsCreateSubmit")!.IsEnabled, "a schedule and name are required");
                    Find<TextBox>(create, "TvChannelsCreateName")!.Text = "Movie night";
                    Find<TextBox>(create, "TvChannelsCreateGenre")!.Text = "Comedy";
                    await Click(Find<Button>(create, "TvChannelsCreateSubmit"), reveal: false);
                    await Until(() => OpenDialog(root) == null && Drawn() && Names(page).SequenceEqual(["Movie night"]), "the first channel");
                    Check(Controller().Warnings.Count == 1 && server.Lineup.Single().HasRule, "creation shows schedule warnings and refreshes the lineup");
                }
                finally { server.Lineup = lineup; }
            });

            field.SetValue(null, whole);

            // --- From the placeholders to the list -----------------------------------------------------------------------
            foreach (var width in new[] { 1440, 1100, 700, 420 })
                await Step("placeholders to list at " + width, async () =>
                {
                    await SizeAsync(width);
                    server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    await OpenAsync("/admin/live/channels", drawn: false);
                    // The other reads are in: only the list is waited for.
                    await Until(() => Controller().Sources != null && Controller().Settings != null, "the other reads");
                    await Task.Delay(250);
                    var parts = new[] { "_filters", "_barPlace", "_tablePanel" };
                    var before = parts.ToDictionary(name => name, name => Bounds((FrameworkElement)Field(page, name)!, page));
                    var addBefore = Bounds(Find<Button>(page, "TvChannelsAdd")!, page);
                    var rowBefore = ((System.Collections.IList)Field(page, "_placeholders")!).Cast<FrameworkElement>().First().ActualHeight;
                    double Column() => Bounds(Tree((DependencyObject)Field(page, "_table")!).OfType<TextBlock>().First(text => text.Text == "Now playing"), page).X;
                    var columnBefore = width >= 1100 ? Column() : 0;
                    Check(!page.IsDrawn && Names(page).Count == 0, width + ": the placeholders stand while the list is read");
                    await CaptureAsync(root, $"admin-tv-channels-loading-{width}.png");
                    server.Hold.TrySetResult();
                    server.Hold = null;
                    await Until(Drawn, "the list");
                    await Until(() => Texts(page).Contains("Program 1"), "what is on now");
                    foreach (var name in parts)
                    {
                        var after = Bounds((FrameworkElement)Field(page, name)!, page);
                        var moved = Math.Abs(after.X - before[name].X) + Math.Abs(after.Y - before[name].Y) + Math.Abs(after.Width - before[name].Width);
                        // The list is as long as its rows; the others keep their height too.
                        if (name != "_tablePanel") moved += Math.Abs(after.Height - before[name].Height);
                        Check(moved < 1.5, $"{width}: {name} keeps its place ({before[name]} -> {after})");
                    }
                    var add = Bounds(Find<Button>(page, "TvChannelsAdd")!, page);
                    Check(Math.Abs(add.X - addBefore.X) + Math.Abs(add.Y - addBefore.Y) < 1.5, $"{width}: Add channels keeps its place ({addBefore} -> {add})");
                    // One whose name, type and collections each fit a line; what wraps is the channel's own.
                    var row = Rows(page).Where(view => view.ActualHeight > 0).Min(view => view.ActualHeight);
                    if (width >= 1100) Check(Math.Abs(row - rowBefore) < 1.5, $"{width}: a plain row is as high as its placeholder ({rowBefore} -> {row})");
                    else Program.Log($"INFO: {width}: the lowest row is {row} high, its placeholder {rowBefore}.");
                    if (width >= 1100)
                    {
                        var columnAfter = Column();
                        Check(Math.Abs(columnAfter - columnBefore) < 1.5, $"{width}: the columns keep their place ({columnBefore} -> {columnAfter})");
                    }
                    Check(IsShown(Find<Button>(page, "TvChannelsArrange")) && !IsShown(Find<Button>(page, "TvChannelsEnable")), width + ": the bar offers actions only for what is chosen");
                    var overflow = Rows(page).Where(view => view.ActualWidth > ((FrameworkElement)Field(page, "_tablePanel")!).ActualWidth + .5).Count();
                    Check(overflow == 0, width + ": no row is wider than the list");
                    await CaptureAsync(root, $"admin-tv-channels-list-{width}.png");
                    var tabs = Find<Border>(shell, "AdminTvTabs");
                    Check(width >= 1024 ? !IsShown(tabs) : IsShown(tabs), width + ": the strip of Live pages shows only without the sidebar");
                });

            await Step("every channel at 1440", async () =>
            {
                await SizeAsync(1440);
                await OpenAsync("/admin/live/channels?show=all");
                var texts = Texts(page);
                Check(texts.Contains("Channels") && texts.Any(text => text.StartsWith("130 channels")), "the title and the size of the lineup");
                Check(texts.Any(text => text.StartsWith("Last bulk enable (")) && texts.Contains("Showing 1-50 of 130") && texts.Contains("1 / 3"), "the last switch, what is shown, and the page of how many");
                Check(texts.Contains("Shares its number") && texts.Contains("Unlisted by source") && texts.Contains("Source disabled") && texts.Contains("No schedule") && texts.Contains("Disabled"), "every status is said");
                Check(Find<Button>(page, "TvChannelRest_ch-2") != null && Find<Button>(page, "TvChannelCollection_c2") != null, "collections are named, and the rest are behind a count");
                await Until(() => Rows(page).SelectMany(Tree).OfType<Image>().Count(image => image.Source != null && image.Opacity == 1) >= 2, "two logos");
                await CaptureAsync(root, "admin-tv-channels-all-1440.png");
                ((ScrollViewer)Field(page, "_scroll")!).ChangeView(null, 640, null, true);
                await Task.Delay(300);
                await CaptureAsync(root, "admin-tv-channels-rows-1440.png");
                ((ScrollViewer)Field(page, "_scroll")!).ChangeView(null, 0, null, true);
                await Until(() => ((ScrollViewer)Field(page, "_scroll")!).VerticalOffset < 1, "back at the top");
            });

            // --- The list changes in place ---------------------------------------------------------------------------------
            await Step("paging and news in place", async () =>
            {
                var views = Rows(page).ToArray();
                var scroll = (ScrollViewer)Field(page, "_scroll")!;
                scroll.ChangeView(null, 640, null, true);
                await Until(() => Math.Abs(scroll.VerticalOffset - 640) < 1, "scrolled");
                await Click(Find<Button>(page, "TvChannelsNext"), reveal: false);
                await Until(() => Drawn() && Texts(page).Contains("2 / 3"), "page 2");
                Check(views.SequenceEqual(Rows(page)), "the second page is drawn in the same 50 rows");
                Check(Math.Abs(scroll.VerticalOffset - 640) < 1, "the page keeps its scroll position while the list is paged");
                await Click(Find<Button>(page, "TvChannelsNext"), reveal: false);
                await Until(() => Drawn() && Texts(page).Contains("3 / 3"), "page 3");
                Check(!Find<Button>(page, "TvChannelsNext")!.IsEnabled, "there is no page after the last");
                await Click(Find<Button>(page, "TvChannelsPrevious"), reveal: false);
                await Until(() => Drawn() && Texts(page).Contains("2 / 3"), "page 2 again");
                await Click(Find<Button>(page, "TvChannelsPrevious"), reveal: false);
                await Until(() => Drawn() && Texts(page).Contains("1 / 3"), "page 1 again");

                scroll.ChangeView(null, 300, null, true);
                await Until(() => Math.Abs(scroll.VerticalOffset - 300) < 1, "scrolled");
                Find<CheckBox>(page, "TvChannelSelect_ch-8")!.Focus(FocusState.Programmatic);
                await Task.Delay(100);
                var offset = scroll.VerticalOffset;
                server.Lineup[7].Name = "Decade Hits renamed";
                Check(realtime.Leases == 1, "the page follows the server's news");
                realtime.RaiseLineup(server.Enabled);
                await Until(() => Names(page).Contains("Decade Hits renamed"), "the renamed channel");
                Check(views.SequenceEqual(Rows(page)) && Math.Abs(scroll.VerticalOffset - offset) < 1, "news changes the row in place and keeps the scroll position");
                Check(ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), Find<CheckBox>(page, "TvChannelSelect_ch-8")), "news keeps the keyboard focus");
                server.Lineup[7].Name = "Decade Hits";
                realtime.RaiseLineup(server.Enabled, collections: true);
                await Until(() => Names(page).Contains("Decade Hits"), "a collection event refreshes the lineup");
                scroll.ChangeView(null, 0, null, true);
                await Until(() => scroll.VerticalOffset < 1, "back at the top");
            });

            // --- Menus -------------------------------------------------------------------------------------------------------
            await Step("menus and flyouts", async () =>
            {
                await Click(Find<Button>(page, "TvChannelMore_ch-3"));
                await Until(() => PopupTexts(root).Contains("Duplicate"), "the menu of a virtual channel");
                Check(PopupTexts(root).Contains("Channel settings") && PopupTexts(root).Any(text => text.StartsWith("Move")), "the menu opens the channel and moves it");
                await CapturePopupAsync(root, "admin-tv-channels-row-menu.png");
                await ClosePopupsAsync(page, root);
                await Click(Find<Button>(page, "TvChannelMore_ch-5"));
                await Until(() => PopupTexts(root).Any(text => text.StartsWith("Back to the source")), "the menu of a live channel with a number of its own");
                Check(!PopupTexts(root).Contains("Duplicate"), "a live channel has no schedule to copy");
                await ClosePopupsAsync(page, root);
                await Click(Find<Button>(page, "TvChannelRest_ch-2"));
                await Until(() => PopupTexts(root).Contains("Local"), "the other collections");
                await CapturePopupAsync(root, "admin-tv-channels-more-collections.png");
                await ClosePopupsAsync(page, root);
                await Click(Find<Button>(page, "TvChannelsGroup"));
                await Until(() => PopupTexts(root).Contains("Classics") && IsShown(PopupFind<Button>(root, "TvChannelsGroupNext")), "the source groups");
                await CapturePopupAsync(root, "admin-tv-channels-groups.png");
                var search = PopupFind<TextBox>(root, "TvChannelsGroupSearch")!;
                search.Text = "Region 6";
                await Until(() => PopupTexts(root).Contains("Region 65") && !PopupTexts(root).Contains("Classics"), "groups found on the server");
                await Click(PopupFind<Button>(root, "TvChannelsGroupAll"), reveal: false);
                await ClosePopupsAsync(page, root);
            });

            // --- Filters ------------------------------------------------------------------------------------------------------
            await Step("filters", async () =>
            {
                var filters = Bounds((FrameworkElement)Field(page, "_filters")!, page);
                await Click(Find<Button>(page, "TvChannelsKindLive"));
                await Until(() => Drawn() && !Names(page).Contains("Midnight Movies"), "live channels");
                Check(Bounds((FrameworkElement)Field(page, "_filters")!, page) == filters, "a filter that is on takes no more room");
                Check(Find<ComboBox>(page, "TvChannelsSource")!.SelectedItem as string == "Live channels", "the source select says the same");
                Find<TextBox>(page, "TvChannelsSearch")!.Text = "weather";
                await Until(() => Drawn() && Names(page).SequenceEqual(["Lakeside Weather"]), "one channel found");
                await CaptureAsync(root, "admin-tv-channels-filtered-1440.png");
                Find<TextBox>(page, "TvChannelsSearch")!.Text = "nothing like it";
                await Until(() => IsShown(Find<TextBlock>(page, "TvChannelsNone")), "no rows");
                Check(Texts(page).Contains("No channels match your search."), "an empty result says so");
                Find<TextBox>(page, "TvChannelsSearch")!.Text = "";
                await Click(Find<Button>(page, "TvChannelsKindAll"));
                await Until(() => Drawn() && Names(page).Count == 50, "every channel again");
                Check(shell.GetType().GetField("_request", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell) is AdminRouteRequest { Route: AdminRoute.TvChannels } request && request.Get("show") == "all",
                    "the address keeps the filters");
            });

            // --- Choosing and switching -----------------------------------------------------------------------------------------
            await Step("choosing", async () =>
            {
                await Task.Delay(200);
                var table = Bounds((FrameworkElement)Field(page, "_tablePanel")!, page);
                await Click(Find<CheckBox>(page, "TvChannelSelect_ch-1"));
                await Click(Find<CheckBox>(page, "TvChannelSelect_ch-3"));
                await Until(() => Controller().ChosenCount == 2 && Texts(page).Contains("2 selected"), "what is chosen");
                var after = Bounds((FrameworkElement)Field(page, "_tablePanel")!, page);
                Check(Near(after, table), $"the commands do not move the list ({table} -> {after})");
                await CaptureAsync(root, "admin-tv-channels-chosen-1440.png");
                await Click(Find<Button>(page, "TvChannelsClear"));
                await Until(() => Controller().ChosenCount == 0, "nothing chosen");
            });

            await Step("disabling everything that matches", async () =>
            {
                server.Watching = 3;
                server.HoldStreams = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await Click(Find<Button>(page, "TvChannelsSelectWhole"));
                await Until(() => Controller().ChosenCount == 130 && Texts(page).Contains("130 selected"), "all of them");
                await CaptureAsync(root, "admin-tv-channels-whole-1440.png");
                await Click(Find<Button>(page, "TvChannelsDisable"));
                var dialog = await DialogAsync(root, "TvChannelsOffDialog");
                var size = Ground(dialog).ActualSize;
                await CaptureAsync(Ground(dialog), "admin-tv-channels-off-checking.png");
                server.HoldStreams.TrySetResult();
                server.HoldStreams = null;
                await Until(() => Texts(dialog).Any(text => text.Contains("3 active viewers")), "who is watching");
                Check(Ground(dialog).ActualSize == size, "the question keeps its size when the answer comes");
                await CaptureAsync(Ground(dialog), "admin-tv-channels-off.png");
                await Click(Find<Button>(dialog, "TvChannelsOffCancel"), reveal: false);
                await Until(() => OpenDialog(root) == null, "the question closed");
                Check(server.Writes.All(write => !write.Op.EndsWith("/switch")), "Cancel switches nothing");
                await Click(Find<Button>(page, "TvChannelsClear"));
                server.Watching = 0;
            });

            await Step("disabling two and enabling them", async () =>
            {
                await Click(Find<CheckBox>(page, "TvChannelSelect_ch-1"));
                await Click(Find<CheckBox>(page, "TvChannelSelect_ch-3"));
                await Until(() => Controller().ChosenCount == 2, "two chosen");
                await Click(Find<Button>(page, "TvChannelsDisable"));
                await Until(() => Drawn() && !server.Lineup[0].Enabled && !server.Lineup[2].Enabled, "both off");
                Check(OpenDialog(root) == null, "two that nobody watches are turned off without a question");
                await Until(() => Controller().ChosenCount == 0 || Find<Button>(page, "TvChannelsEnable")!.IsEnabled, "the write to end");
                if (Controller().ChosenCount == 0)
                {
                    await Click(Find<CheckBox>(page, "TvChannelSelect_ch-1"));
                    await Click(Find<CheckBox>(page, "TvChannelSelect_ch-3"));
                    await Until(() => Controller().ChosenCount == 2, "two chosen again");
                }
                await Click(Find<Button>(page, "TvChannelsEnable"));
                await Until(() => Drawn() && server.Lineup[0].Enabled && server.Lineup[2].Enabled, "both on");
                if (Controller().ChosenCount > 0) await Click(Find<Button>(page, "TvChannelsClear"));
            });

            await Step("deleting and collecting", async () =>
            {
                await Click(Find<CheckBox>(page, "TvChannelSelect_ch-8"));
                await Click(Find<CheckBox>(page, "TvChannelSelect_ch-9"));
                await Until(() => Controller().ChosenCount == 2 && IsShown(Find<Button>(page, "TvChannelsDelete")), "two virtual channels");
                await Click(Find<Button>(page, "TvChannelsDelete"));
                var dialog = await DialogAsync(root, "TvChannelsDeleteDialog");
                Check(Texts(dialog).Contains("Delete 2 channels?"), "the question names how many");
                await CaptureAsync(Ground(dialog), "admin-tv-channels-delete.png");
                await Click(Find<Button>(dialog, "TvChannelsDeleteCancel"), reveal: false);
                await Until(() => OpenDialog(root) == null, "the question closed");

                await Click(Find<Button>(page, "TvChannelsCollect"));
                dialog = await DialogAsync(root, "TvChannelsCollectDialog");
                await CaptureAsync(Ground(dialog), "admin-tv-channels-collect.png");
                await Click(Find<Button>(dialog, "TvChannelsNewCollection"), reveal: false);
                await Until(() => IsShown(Find<TextBox>(dialog, "TvChannelsNewCollectionName")), "the fields of a new collection");
                await Task.Delay(400);
                Check(new[] { "Guide filter", "Show by default", "Granted profiles only" }.All(Texts(dialog).Contains) && !Texts(dialog).Contains("Visibility")
                    && Find<RadioButton>(dialog, "TvChannelsVisibility_everyone") is { IsChecked: true }, "a new one is asked for its guide filter");
                await CaptureAsync(Ground(dialog), "admin-tv-channels-collect-new.png");
                Find<TextBox>(dialog, "TvChannelsNewCollectionName")!.Text = "Late night";
                await Until(() => Controller().Collecting is { Name: "Late night" } && Find<Button>(dialog, "TvChannelsCollectSubmit")!.IsEnabled, "a name");
                await Click(Find<Button>(dialog, "TvChannelsCollectSubmit"), reveal: false);
                await Until(() => OpenDialog(root) == null && server.Lineup[7].Collections.Contains("c9") && server.Lineup[8].Collections.Contains("c9"), "both in the new collection");
                await Until(() => Drawn() && Texts(page).Contains("Late night"), "its name on the rows");
                if (Controller().ChosenCount > 0) await Click(Find<Button>(page, "TvChannelsClear"));
            });

            // --- Moving -----------------------------------------------------------------------------------------------------------
            await Step("moving a channel", async () =>
            {
                await Until(() => !Tree(toastHost).OfType<Button>().Any(), "the toasts of before to go");
                await Click(Find<Button>(page, "TvChannelMore_ch-3"));
                await Until(() => PopupFind<MenuFlyoutItem>(root, "TvChannelMenuMove") != null, "the menu");
                Invoke(PopupFind<MenuFlyoutItem>(root, "TvChannelMenuMove")!);
                await Until(() => Drawn() && IsShown(Find<Border>(page, "TvChannelsPlacingBar")) && Find<Button>(page, "TvChannelPlace_ch-1") != null, "places to pick");
                var bar = Find<Border>(page, "TvChannelsPlacingBar")!;
                await Until(() => ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), Find<TextBox>(page, "TvChannelsAtNumber")), "the keyboard in the number");
                ((ScrollViewer)Field(page, "_scroll")!).ChangeView(null, 0, null, true);
                await Until(() => ((ScrollViewer)Field(page, "_scroll")!).VerticalOffset < 1, "the top");
                await Task.Delay(100);
                var space = Bounds((FrameworkElement)Field(page, "_placingSpace")!, page);
                Check(Near(Bounds(bar, page), space), $"the bar stands at its place ({Bounds(bar, page)} / {space})");
                Check(bar.ActualHeight < 66, $"the bar is as high as its one line ({bar.ActualHeight})");
                Check(Texts(page).Contains("Moving Midnight Movies") && Texts(page).Contains("Moving"), "the bar and the row say what is moved");
                await CaptureAsync(root, "admin-tv-channels-placing-1440.png");
                var scroll = (ScrollViewer)Field(page, "_scroll")!;
                scroll.ChangeView(null, 900, null, true);
                await Until(() => Math.Abs(scroll.VerticalOffset - 900) < 1 && Math.Abs(Bounds(bar, page).Y) < 1, "the bar at the top of the scrolled page");
                Check(Near(Bounds(bar, page), new Rect(space.X, 0, space.Width, space.Height)), "a scrolled bar keeps its column");
                await CaptureAsync(root, "admin-tv-channels-placing-scrolled-1440.png");
                await Click(Find<Button>(page, "TvChannelPlace_ch-19"), reveal: false);
                var dialog = await DialogAsync(root, "TvChannelsNumbersDialog");
                await Until(() => Texts(dialog).Contains("Midnight Movies") && Texts(dialog).Any(text => text.StartsWith("Show ")), "the changes");
                Check(Texts(dialog).Contains("Move Midnight Movies") && Texts(dialog).Any(text => text.StartsWith("30 ")), "the dialog says what moves and how many make room");
                await CaptureAsync(Ground(dialog), "admin-tv-channels-numbers.png");
                await Click(Find<Button>(dialog, "TvChannelsPlaceBefore"), reveal: false);
                await Until(() => Controller().Numbering is { Working: false, Place: AdminTvNumberPlace.Beside { After: false } }
                    && Texts(dialog) is var lines && lines.IndexOf("Midnight Movies") is >= 0 and var moved && moved < lines.IndexOf("Lakeside Drama") && Find<Button>(dialog, "TvChannelsNumbersSave")!.IsEnabled, "the other side");
                // Each run of alike changes has the button; only the long one shows it.
                await Click(Tree(dialog).OfType<Button>().FirstOrDefault(button => AutomationProperties.GetAutomationId(button) == "TvChannelsNumbersMore" && IsShown(button)), reveal: false);
                await Until(() => !Texts(dialog).Any(text => text.StartsWith("Show ")), "all changes");
                await Click(Find<Button>(dialog, "TvChannelsNumbersSave"), reveal: false);
                await Until(() => OpenDialog(root) == null && Drawn() && !IsShown(bar), "saved, and the list as it was");
                Check(Controller().Choice.State == AdminTvChannelState.All, "the list is filtered as before");
                await Until(() => Tree(toastHost).OfType<Button>().Any(button => Texts(button).Contains("Undo")), "the toast with Undo");
                await Task.Delay(400);
                await CaptureAsync(root, "admin-tv-channels-saved-1440.png");
                Invoke(Tree(toastHost).OfType<Button>().First(button => Texts(button).Contains("Undo")));
                await Until(() => server.Writes.Any(write => write.Body?["restore"] != null), "Undo");
                Check(true, "Undo gives the numbers back");
            });

            // --- Adding ---------------------------------------------------------------------------------------------------------------
            await Step("adding channels", async () =>
            {
                Check(Find<Button>(page, "TvChannelsGuidePreview") is { IsEnabled: true, Opacity: 1 }, "Guide preview is offered while Live is on");
                await Click(Find<Button>(page, "TvChannelsGuidePreview"));
                Check(live.Opened == 1, "Guide preview opens the viewer's Live page");
                await Click(Find<Button>(page, "TvChannelsAdd"));
                var dialog = await DialogAsync(root, "TvChannelsSetupDialog");
                await CaptureAsync(Ground(dialog), "admin-tv-channels-setup.png");
                await Click(Find<Button>(dialog, "TvChannelsSetupBuild"), reveal: false);
                dialog = await DialogAsync(root, "TvChannelsPresetDialog");
                Check(new[] { "series", "genre", "decade", "person", "studio", "library", "collection", "list", "bulk" }.All(id => Find<Button>(dialog, "TvChannelsPreset_" + id) != null), "every template is offered");
                await CaptureAsync(Ground(dialog), "admin-tv-channels-presets.png");
                await Click(Find<Button>(dialog, "TvChannelsPreset_bulk"), reveal: false);
                await Until(() => GenreProxy.Shown == 1 && OpenDialog(root) == null, "One channel per genre after the dialog is gone");
                await Until(() => Drawn() && Controller().Warnings.Count == 2, "what the new schedules found");
                await Task.Delay(100);
                await CaptureAsync(root, "admin-tv-channels-warnings-1440.png");
            });

            // --- What is said of the lineup as a whole -----------------------------------------------------------------------------------
            await Step("notices, failure and an empty lineup", async () =>
            {
                server.Failing = true;
                await OpenAsync("/admin/live/channels");
                Check(Texts(page).Any(text => text.Contains("Harbour playlist")) && Find<Button>(page, "TvChannelsFailing_src-1") != null, "a source that keeps failing is named, with its page");
                await CaptureAsync(root, "admin-tv-channels-failing-1440.png");
                server.Failing = false;
                server.LiveEnabled = false;
                await OpenAsync("/admin/live/channels");
                Check(IsShown(Find<TextBlock>(page, "TvChannelsLiveOffNotice")), "live channels that are off are said to be");
                await CaptureAsync(root, "admin-tv-channels-live-off-1440.png");
                server.LiveEnabled = true;
                server.Enabled = false;
                await OpenAsync("/admin/live/channels");
                Check(IsShown(Find<TextBlock>(page, "TvChannelsOffNotice")) && !IsShown(Find<Button>(page, "TvChannelsGuidePreview")), "Live that is off is said to be, and has no preview");
                await CaptureAsync(root, "admin-tv-channels-off-1440.png");
                server.Lineup[7].Name = "Off-air edit";
                realtime.RaiseLineup(server.Enabled);
                await Until(() => Names(page).Contains("Off-air edit"), "an admin event while TV is off");
                server.Lineup[7].Name = "Decade Hits";
                server.Enabled = true;

                server.FailChannels = true;
                await OpenAsync("/admin/live/channels", drawn: false);
                await Until(() => IsShown(Find<Button>(page, "TvChannelsRetry")), "a list that could not be read");
                Check(IsShown(Find<TextBox>(page, "TvChannelsSearch")) && Texts(page).Contains("Could not load channels."), "the filters stay");
                await CaptureAsync(root, "admin-tv-channels-failed-1440.png");
                server.FailChannels = false;
                await Click(Find<Button>(page, "TvChannelsRetry"));
                await Until(Drawn, "Retry reads it");

                var lineup = server.Lineup;
                server.Lineup = [];
                foreach (var width in new[] { 1440, 420 })
                {
                    await SizeAsync(width);
                    await OpenAsync("/admin/live/channels", drawn: false);
                    await Until(() => IsShown(Find<TextBlock>(page, "TvChannelsEmpty")), "an empty lineup");
                    await Until(() => Find<Button>(page, "TvChannelsEmptyBuild") != null && Find<Button>(page, "TvChannelsEmptyImport") != null, "the two ways to start");
                    await Task.Delay(100);
                    await CaptureAsync(root, $"admin-tv-channels-empty-{width}.png");
                }
                server.Lineup = lineup;

                await SizeAsync(1440);
                server.HasLivePart = false;
                await OpenAsync("/admin/live/channels");
                Check(Math.Abs(Bounds(Find<TextBox>(page, "TvChannelsSearch")!, page).X - Bounds((FrameworkElement)Field(page, "_tablePanel")!, page).X) < 1, "the search then starts where the list does");
                Check(!IsShown(Find<ComboBox>(page, "TvChannelsSource")) && !IsShown(Find<Button>(page, "TvChannelsGroup")) && !IsShown(Find<Button>(page, "TvChannelsKindLive")), "a server without live channels has no source and no group to filter by");
                await CaptureAsync(root, "admin-tv-channels-no-live-part-1440.png");
                server.HasLivePart = true;
            });

            // --- Narrow windows ----------------------------------------------------------------------------------------------------------
            foreach (var width in new[] { 700, 420 })
                await Step("narrow page at " + width, async () =>
                {
                    await SizeAsync(width);
                    await OpenAsync("/admin/live/channels?show=all");
                    ((ScrollViewer)Field(page, "_scroll")!).ChangeView(null, width == 420 ? 620 : 420, null, true);
                    await Task.Delay(300);
                    await CaptureAsync(root, $"admin-tv-channels-rows-{width}.png");
                    ((ScrollViewer)Field(page, "_scroll")!).ChangeView(null, 0, null, true);
                    await Click(Find<CheckBox>(page, "TvChannelSelect_ch-8"));
                    await Click(Find<CheckBox>(page, "TvChannelSelect_ch-9"));
                    await Until(() => Controller().ChosenCount == 2 && IsShown(Find<Button>(page, "TvChannelsClear")), "two chosen");
                    Find<Button>(page, "TvChannelsArrange")!.StartBringIntoView(new() { AnimationDesired = false, VerticalAlignmentRatio = .2 });
                    await Task.Delay(300);
                    await CaptureAsync(root, $"admin-tv-channels-chosen-{width}.png");
                    await Click(Find<Button>(page, "TvChannelsCollect"));
                    var collect = await DialogAsync(root, "TvChannelsCollectDialog");
                    await Click(Find<Button>(collect, "TvChannelsNewCollection"), reveal: false);
                    await Until(() => IsShown(Find<TextBox>(collect, "TvChannelsNewCollectionName")), "the fields of a new collection");
                    await Task.Delay(400);
                    Check(Ground(collect).ActualWidth <= root.ActualWidth, width + ": the new collection fits the window");
                    await CaptureAsync(Ground(collect), $"admin-tv-channels-collect-new-{width}.png");
                    await Click(Find<Button>(collect, "TvChannelsCollectCancel"), reveal: false);
                    await Until(() => OpenDialog(root) == null, "the question closed");
                    await Click(Find<Button>(page, "TvChannelsMove"));
                    await Until(() => Drawn() && IsShown(Find<Border>(page, "TvChannelsPlacingBar")) && Find<Button>(page, "TvChannelPlace_ch-1") != null, "places to pick");
                    await Task.Delay(300);
                    var bar = Find<Border>(page, "TvChannelsPlacingBar")!;
                    var form = Bounds(Find<Button>(page, "TvChannelsPlacePreview")!, bar);
                    Check(form.Right <= bar.ActualWidth && form.Bottom <= bar.ActualHeight, width + ": the bar holds its number and buttons");
                    await CaptureAsync(root, $"admin-tv-channels-placing-{width}.png");
                    await Click(Find<Button>(page, "TvChannelPlace_ch-1"));
                    var dialog = await DialogAsync(root, "TvChannelsNumbersDialog");
                    await Until(() => Texts(dialog).Contains("Decade Hits"), "the changes");
                    Check(Ground(dialog).ActualWidth <= root.ActualWidth, width + ": the dialog fits the window");
                    await CaptureAsync(Ground(dialog), $"admin-tv-channels-numbers-{width}.png");
                    await Click(Find<Button>(dialog, "TvChannelsNumbersCancel"), reveal: false);
                    await Until(() => OpenDialog(root) == null, "the question closed");
                    Check(IsShown(bar), width + ": picking goes on after the question");
                    await Click(Find<Button>(page, "TvChannelsPlacingCancel"), reveal: false);
                    await Until(() => Drawn() && !IsShown(bar), "the list as it was");
                    await Click(Find<Button>(page, "TvChannelsAdd"));
                    dialog = await DialogAsync(root, "TvChannelsSetupDialog");
                    await CaptureAsync(Ground(dialog), $"admin-tv-channels-setup-{width}.png");
                    await Click(Find<Button>(dialog, "TvChannelsSetupBuild"), reveal: false);
                    dialog = await DialogAsync(root, "TvChannelsPresetDialog");
                    await CaptureAsync(Ground(dialog), $"admin-tv-channels-presets-{width}.png");
                    await Click(Find<Button>(dialog, "TvChannelsPresetCancel"), reveal: false);
                    await Until(() => OpenDialog(root) == null, "the templates closed");
                });

            // --- Leaving ---------------------------------------------------------------------------------------------------------------------
            await Step("leaving", async () =>
            {
                await SizeAsync(1440);
                await OpenAsync("/admin/live/channels");
                await Click(Find<Button>(page, "TvChannelOpen_ch-1"));
                await Until(() => Inner().Content is not AdminTvChannelsPage, "the channel's page");
                Check(page.Controller == null && realtime.Leases == 0, "the page left reads and follows nothing more");
            });

            // --- Dragging, last: it brings the window to the screen -----------------------------------------------------------------------------
            await Step("arranging and dragging", async () =>
            {
                await SizeAsync(1440);
                await OpenAsync("/admin/live/channels?show=all");
                await Click(Find<Button>(page, "TvChannelsArrange"));
                await Until(() => Drawn() && IsShown(Find<FrameworkElement>(page, "TvChannelGrip_ch-1")), "the grips");
                await CaptureAsync(root, "admin-tv-channels-arrange-1440.png");

                if (presenter != null) presenter.IsAlwaysOnTop = true;
                window.Activate();
                // A window started hidden can come up minimized.
                await Until(() =>
                {
                    if (presenter?.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized) presenter.Restore(true);
                    window.AppWindow.Move(new Windows.Graphics.PointInt32(8, 8));
                    var origin = new ScreenPoint();
                    return ClientToScreen(hwnd, ref origin) && origin.X is > 0 and < 100;
                }, "the window on the screen");
                await SizeAsync(1440);
                var hadPointer = GetCursorPos(out var pointer);
                try
                {
                    // A press on the title brings the window to the front; the drag is then what an administrator does.
                    root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) => Program.Log("INFO: press at " + args.GetCurrentPoint(root).Position)), true);
                    for (var attempt = 1; attempt <= 6 && !OwnsForeground(); attempt++)
                    {
                        window.Activate();
                        MoveTo(Find<TextBlock>(page, "TvChannelsSubtitle")!);
                        await Task.Delay(100);
                        mouse_event(2, 0, 0, 0, 0);
                        await Task.Delay(40);
                        mouse_event(4, 0, 0, 0, 0);
                        for (var wait = 0; wait < 20 && !OwnsForeground(); wait++) await Task.Delay(25);
                        Program.Log($"INFO: attempt {attempt} to bring the window to the front: {OwnsForeground()}");
                    }
                    await Until(() => OwnsForeground(), "the window in front");
                    // Hold the low-priority batches so a keyboard press sees only the initial 14 rows.
                    server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    await OpenAsync("/admin/live/channels?show=all", drawn: false);
                    var queued = typeof(AdminTvChannelsPage).GetField("_rowsQueued", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    queued.SetValue(page, true);
                    Controller().ToggleArranging();
                    server.Hold.TrySetResult();
                    server.Hold = null;
                    await Until(() => Rows(page).Count() == 14 && Controller().Settled, "first batch");
                    var last = (Control)Find<FrameworkElement>(page, "TvChannelGrip_ch-14")!;
                    last.Focus(FocusState.Keyboard);
                    await Until(() => ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), last), "last realized grip");
                    await KeyAsync(0x20);
                    await KeyAsync(0x28);
                    Check(Field(page, "_drag") == null, "keyboard rearrangement waits for the full page");
                    queued.SetValue(page, false);
                    typeof(AdminTvChannelsPage).GetMethod("QueueRows", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(page, null);
                    await Until(Drawn, "remaining rows");
                    ((ScrollViewer)Field(page, "_scroll")!).ChangeView(null, 0, null, true);
                    await Task.Delay(300);
                    MoveTo(Find<FrameworkElement>(page, "TvChannelGrip_ch-1")!);
                    await Task.Delay(150);
                    mouse_event(2, 0, 0, 0, 0);
                    await Task.Delay(120);
                    MoveTo(Find<FrameworkElement>(page, "TvChannelGrip_ch-2")!);
                    await Task.Delay(120);
                    MoveTo(Find<FrameworkElement>(page, "TvChannelGrip_ch-4")!);
                    await Until(() => ((Panel)Field(page, "_dragLayer")!).Children.Count == 1, "a dragged row");
                    await Until(() => Rows(page).First().Opacity < .5 && ((UIElement)Field(Field(page, "_table")!, "_drop")!).Visibility == Visibility.Visible, "where it was, and where it would go");
                    await CaptureAsync(root, "admin-tv-channels-dragging-1440.png");
                    mouse_event(4, 0, 0, 0, 0);
                    var dialog = await DialogAsync(root, "TvChannelsNumbersDialog");
                    Check(Controller().Numbering?.Place is AdminTvNumberPlace.Beside { After: true, Anchor.Id: "ch-4" }, "a drop asks about the place after the row it lands on");
                    await Until(() => Find<Button>(dialog, "TvChannelsNumbersCancel") is { IsLoaded: true }, "the dialog's buttons");
                    await Click(Find<Button>(dialog, "TvChannelsNumbersCancel"), reveal: false);
                    await Until(() => OpenDialog(root) == null, "the question closed");
                    Check(Rows(page).First().Opacity == 1 && Names(page)[0] == "Harbour News", "no row moved");
                    Check(Rows(page).First() is Panel { Background: SolidColorBrush { Color.A: 0 } }, "the row that was dragged is not lit once the pointer let it go elsewhere");

                    await Until(() => OwnsForeground(), "the window in front");
                    var grip = (Control)Find<FrameworkElement>(page, "TvChannelGrip_ch-7")!;
                    grip.Focus(FocusState.Keyboard);
                    await Until(() => ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), grip), "the grip has the keyboard");
                    await KeyAsync(0x20);
                    await Until(() => Field(page, "_drag") != null, "picked up by the keyboard");
                    await KeyAsync(0x26);
                    await KeyAsync(0x26);
                    await Until(() => ((UIElement)Field(Field(page, "_table")!, "_drop")!).Visibility == Visibility.Visible, "the line follows the keyboard");
                    await CaptureAsync(root, "admin-tv-channels-dragging-keyboard-1440.png");
                    await KeyAsync(0x1B);
                    await Until(() => Field(page, "_drag") == null, "Escape");
                    Check(Controller().Numbering == null && OpenDialog(root) == null, "Escape asks nothing");
                    await KeyAsync(0x20);
                    await Until(() => Field(page, "_drag") != null, "picked up again");
                    await KeyAsync(0x26);
                    await KeyAsync(0x20);
                    dialog = await DialogAsync(root, "TvChannelsNumbersDialog");
                    Check(Controller().Numbering?.Place is AdminTvNumberPlace.Beside { After: false, Anchor.Id: "ch-6" }, "the keyboard drops it before the row above");
                    await Click(Find<Button>(dialog, "TvChannelsNumbersCancel"), reveal: false);
                    await Until(() => OpenDialog(root) == null, "the question closed");
                }
                finally
                {
                    mouse_event(4, 0, 0, 0, 0);
                    if (hadPointer) SetCursorPos(pointer.X, pointer.Y);
                    if (presenter != null) presenter.IsAlwaysOnTop = false;
                    window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
                }
                await Click(Find<Button>(page, "TvChannelsArrange"));

                void MoveTo(FrameworkElement target)
                {
                    var bounds = Bounds(target, root);
                    var scale = root.XamlRoot.RasterizationScale;
                    var point = new ScreenPoint { X = (int)Math.Round((bounds.X + bounds.Width / 2) * scale), Y = (int)Math.Round((bounds.Y + bounds.Height / 2) * scale) };
                    if (!ClientToScreen(hwnd, ref point)) throw new InvalidOperationException("The window has no place on the screen.");
                    GetWindowThreadProcessId(WindowFromPoint(point), out var under);
                    if (under != (uint)Environment.ProcessId) throw new InvalidOperationException($"Something of another program lies over the window at {point.X},{point.Y}.");
                    var x = (uint)Math.Clamp(Math.Round((point.X - GetSystemMetrics(76)) * 65535d / (GetSystemMetrics(78) - 1)), 0, 65535);
                    var y = (uint)Math.Clamp(Math.Round((point.Y - GetSystemMetrics(77)) * 65535d / (GetSystemMetrics(79) - 1)), 0, 65535);
                    mouse_event(0xE001, x, y, 0, 0);
                    if (!GetCursorPos(out var actual) || Math.Abs(actual.X - point.X) > 1 || Math.Abs(actual.Y - point.Y) > 1) SetCursorPos(point.X, point.Y);
                }
                async Task KeyAsync(byte key)
                {
                    if (!OwnsForeground()) throw new InvalidOperationException("Another window took the keyboard.");
                    keybd_event(key, 0, 0, 0);
                    await Task.Delay(30);
                    keybd_event(key, 0, 2, 0);
                    await Task.Delay(120);
                }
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
        if (Failures.Count > 0) throw new InvalidOperationException("Live channels fixture failures: " + string.Join("; ", Failures));
        Program.Log("PASS: Live channels native fixture completed; synthetic data, current DPI only.");
    }

    // --- Reading the page ------------------------------------------------------------------------------------------------------------------------

    private static object? Field(object target, string name) => target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target);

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

    /// <summary>The rows shown, from the top.</summary>
    private static IEnumerable<FrameworkElement> Rows(AdminTvChannelsPage page) =>
        ((System.Collections.IList)Field(page, "_rows")!).Cast<FrameworkElement>().Where(row => row.Visibility == Visibility.Visible);

    private static List<string> Names(AdminTvChannelsPage page) => Rows(page).Where(row => row.IsLoaded).Select(row => Tree(row).OfType<TextBlock>()
        .First(text => AutomationProperties.GetAutomationId(text).StartsWith("TvChannelName_")).Text).ToList();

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

    private static IEnumerable<UIElement> Popups(FrameworkElement root) => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Select(popup => popup.Child).OfType<UIElement>();
    private static List<string> PopupTexts(FrameworkElement root) => Popups(root).SelectMany(Texts).ToList();
    private static T? PopupFind<T>(FrameworkElement root, string id) where T : FrameworkElement => Popups(root).Select(popup => Find<T>(popup, id)).FirstOrDefault(found => found != null);

    private static async Task ClosePopupsAsync(AdminTvChannelsPage page, FrameworkElement root)
    {
        foreach (var name in new[] { "_menu", "_rest", "_groupFlyout" }) (Field(page, name) as Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase)?.Hide();
        await Until(() => !Popups(root).Any(popup => popup is not ToolTip), "the menu closed");
        await Task.Delay(100);
    }

    private static ContentDialog? OpenDialog(FrameworkElement root) => Popups(root).SelectMany(Tree).OfType<ContentDialog>().FirstOrDefault();

    /// <summary>The dialog once it is open, laid out and done with its own opening.</summary>
    private static async Task<ContentDialog> DialogAsync(FrameworkElement root, string id)
    {
        await Until(() => OpenDialog(root) is { IsLoaded: true } dialog && AutomationProperties.GetAutomationId(dialog) == id && Tree(dialog).OfType<Border>().Any(border => border is { Name: "BackgroundElement", ActualHeight: > 0 }), id);
        await Task.Delay(450);
        return OpenDialog(root)!;
    }

    private static Border Ground(ContentDialog dialog) => Tree(dialog).OfType<Border>().First(border => border.Name == "BackgroundElement");

    // --- Driving it --------------------------------------------------------------------------------------------------------------------------------

    private static void Invoke(FrameworkElement element)
    {
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(element);
        if (peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke) throw new InvalidOperationException("No press: " + AutomationProperties.GetAutomationId(element));
        invoke.Invoke();
    }

    /// <summary>Presses a button, or a checkbox as its own Click does.</summary>
    private static async Task Click(Control? control, bool reveal = true)
    {
        if (control == null) throw new InvalidOperationException("Missing command.");
        var id = AutomationProperties.GetAutomationId(control);
        await Until(() => control is { IsLoaded: true, IsEnabled: true }, id + " can be pressed");
        if (reveal) { control.StartBringIntoView(new() { AnimationDesired = false }); await Task.Delay(60); }
        if (control is CheckBox) ((IToggleProvider)FrameworkElementAutomationPeer.CreatePeerForElement(control).GetPattern(PatternInterface.Toggle)).Toggle();
        else Invoke(control);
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

    private static async Task CapturePopupAsync(FrameworkElement root, string name)
    {
        await Task.Delay(250);
        var popup = Popups(root).OfType<FrameworkElement>().Where(shown => shown is not ToolTip).MaxBy(shown => shown.ActualWidth * shown.ActualHeight)!;
        // A flyout's presenter draws nothing by itself here: its content does.
        await CaptureAsync(popup is FlyoutPresenter { Content: FrameworkElement content } ? content : popup, name);
    }

    /// <summary>A disc on a clear ground, as a channel's logo.</summary>
    private static async Task<byte[]> PictureAsync(Windows.UI.Color ink)
    {
        const int size = 128;
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                if ((x - 64) * (x - 64) + (y - 64) * (y - 64) > 56 * 56) continue;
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

    private static bool OwnsForeground()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out var process);
        return process == (uint)Environment.ProcessId;
    }

    [StructLayout(LayoutKind.Sequential)] private struct ScreenPoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out ScreenPoint point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref ScreenPoint point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(ScreenPoint point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint x, uint y, uint data, nuint extra);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
}
