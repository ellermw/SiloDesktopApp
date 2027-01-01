using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

/// <summary>
/// The channels of a live source through their production registration, in a plain page as wide as the source's page is, against a made-up source of
/// 130 channels. It shows every state of the section, the guide picker and the dialogs at 1440 and on narrow windows, checks that the regions keep
/// their places from the placeholders to the loaded list and that what opens keeps its size when answers come, and presses everything by automation:
/// neither the pointer nor the foreground window is taken. Groups report independently. Dispatch SILO_NATIVE_TEST_ONLY=admin-tv-source-channels.
/// </summary>
internal static partial class AdminTvSourceChannelsNativeFixture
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

    /// <summary>Closes what a group that failed left open, so that the next one starts from the section.</summary>
    private static Func<Task>? Recover;

    private static async Task Step(string name, Func<Task> body)
    {
        Program.Log("GROUP: " + name);
        try { await body(); return; }
        catch (Exception error) { Check(false, name + " threw " + error.GetType().Name + ": " + error.Message + " " + error.StackTrace?.Split('\n').FirstOrDefault(line => line.Contains("RunAsync"))?.Trim()); }
        try { if (Recover != null) await Recover(); }
        catch (Exception error) { Program.Log("INFO: not recovered: " + error.Message); }
    }

    /// <summary>
    /// The section by its contract, which is internal to the app: <c>IAdminTvSourceChannelsFactory.Create</c> and the calls the source's page makes.
    /// </summary>
    private sealed class Section
    {
        private static readonly Assembly App = typeof(AdminTvSourceChannelsRegistration).Assembly;
        private static readonly Type Contract = App.GetType("SiloPlayer.Views.Admin.Tv.IAdminTvSourceChannels", throwOnError: true)!;
        private readonly object _section;

        internal Section(IServiceProvider services, MonitorAuthorityLease owner, Page page, Action sourceChanged)
        {
            var context = Activator.CreateInstance(App.GetType("SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsContext", throwOnError: true)!, owner, page, "s1", sourceChanged)!;
            var factory = App.GetType("SiloPlayer.Views.Admin.Tv.IAdminTvSourceChannelsFactory", throwOnError: true)!;
            _section = factory.GetMethod("Create")!.Invoke(services.GetRequiredService(factory), [context])!;
            Root = (FrameworkElement)Contract.GetProperty("Root")!.GetValue(_section)!;
            Controller = (AdminTvSourceChannelsController)Property(_section, "Controller")!;
        }

        internal FrameworkElement Root { get; }
        internal AdminTvSourceChannelsController Controller { get; }
        internal bool IsDrawn => (bool)Property(_section, "IsDrawn")!;
        internal FrameworkElement Part(string field) => (FrameworkElement)Field(_section, field)!;
        internal object? Own(string field) => Field(_section, field);
        internal void Show(JsonObject source, IReadOnlyList<JsonObject> guides) => Contract.GetMethod("Show")!.Invoke(_section, [source, guides]);
        internal void ChannelsAdded() => Contract.GetMethod("ChannelsAdded")!.Invoke(_section, null);
        internal void Dispose() => ((IDisposable)_section).Dispose();

        /// <summary>The rows shown, from the top.</summary>
        internal IEnumerable<FrameworkElement> Rows => ((System.Collections.IList)Field(_section, "_rows")!).Cast<FrameworkElement>().Where(row => row.Visibility == Visibility.Visible);
        internal List<string> Names => Rows.Where(row => row.IsLoaded).Select(row => Tree(row).OfType<TextBlock>()
            .First(text => AutomationProperties.GetAutomationId(text).StartsWith("TvSourceChannelName_")).Text).ToList();
        /// <summary>The list asked for is the list on screen.</summary>
        internal bool Drawn => IsDrawn && Controller is { IsOpening: false, Settled: true, Working: false } && Controller.Rows.Select(row => row.Name).SequenceEqual(Names)
            && Part("_tablePanel").Opacity == 1;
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
        var navigation = new NavigationService();
        var toasts = new ToastService();
        var realtime = new Realtime();
        var registrations = new ServiceCollection().AddSingleton(client).AddAdminTvSourceChannels();
        // The standalone checks inspect the section itself; the shell uses its realtime decorator.
        await using var standalone = registrations.BuildServiceProvider();
        await using var services = registrations.AddSingleton(http).AddSingleton(auth).AddSingleton(authority)
            .AddSingleton(navigation).AddSingleton(toasts).AddSingleton(images).AddSingleton(new SettingsService(Program.ResultDirectory))
            .AddSingleton(new AdminTvChannelsRealtime(realtime)).AddAdminTvSources().BuildServiceProvider();

        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousServices = field.GetValue(null);
        var previousContent = window.Content;
        var outer = new Frame();
        var toastHost = new ToastContainer();
        var root = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        root.Children.Add(outer);
        root.Children.Add(new Border { Child = toastHost });
        Page page = null!;
        ScrollViewer scroll = null!;
        Section section = null!;
        MonitorAuthorityLease? lease = null;
        try
        {
            field.SetValue(null, services);
            window.Content = root;
            navigation.Frame = outer;
            toasts.Register(toastHost, window.DispatcherQueue);
            await SizeAsync(1440);

            AdminTvSourceChannelsController Controller() => section.Controller;
            UIElement? Focused() => FocusManager.GetFocusedElement(root.XamlRoot) as UIElement;

            async Task SizeAsync(int width, int height = 900)
            {
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height));
                await Until(() => root.XamlRoot != null && Math.Abs(root.XamlRoot.Size.Width * root.XamlRoot.RasterizationScale - width) < 2 && Math.Abs(root.ActualWidth - root.XamlRoot.Size.Width) < 1,
                    "window of " + width);
                await Task.Delay(200);
            }

            // What the source's page does: it reads its source and the guide sources, and gives them to the section after every read.
            void Tell() => section.Show(server.Source(), [.. server.Guides]);

            void Leave()
            {
                section?.Dispose();
                lease?.Dispose();
                lease = null;
            }

            async Task OpenAsync(bool drawn = true)
            {
                Leave();
                outer.Navigate(typeof(Page));
                await Until(() => outer.Content is Page { IsLoaded: true } fresh && !ReferenceEquals(fresh, page), "a page");
                page = (Page)outer.Content;
                var gutter = root.ActualWidth < 640 ? 16 : 32;
                lease = authority.Capture();
                section = new(standalone, lease, page, () => window.DispatcherQueue.TryEnqueue(Tell));
                scroll = new ScrollViewer
                {
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = new Grid { Padding = new(gutter, 24, gutter, 48), MaxWidth = 1216, Children = { section.Root } },
                };
                page.Content = scroll;
                await Until(() => section.Root.IsLoaded, "the section");
                Tell();
                if (drawn) await Until(() => section.Drawn, "the list");
                await Task.Delay(120);
            }

            async Task TopAsync()
            {
                scroll.ChangeView(null, 0, null, true);
                await Until(() => scroll.VerticalOffset < 1, "the top");
            }

            void Reset()
            {
                foreach (var hold in new[] { server.HoldChannels, server.HoldStreams, server.HoldSuggestions, server.HoldSearch }) hold?.TrySetResult();
                server.HoldChannels = server.HoldStreams = server.HoldSuggestions = server.HoldSearch = null;
                (server.FailChannels, server.FailGroups, server.HasGroups, server.SourceEnabled, server.CountChanges, server.ChangedElsewhere, server.RefreshEnds) = (false, false, true, true, false, null, "succeeded");
                server.Watched = [];
                server.Guides = [Server.Guide()];
                server.List = Server.Fresh();
            }

            async Task PopupsGoneAsync(string label)
            {
                await Until(() => !Popups(root).Any(popup => popup is not ToolTip), label);
                await Task.Delay(100);
            }

            async Task ClosePickerAsync()
            {
                Controller().ClosePicker();
                await PopupsGoneAsync("the picker closed");
            }

            Recover = async () =>
            {
                Program.Log("INFO: left open: " + string.Join(" | ", PopupTexts(root).Take(20)));
                Reset();
                OpenDialog(root)?.Hide();
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)) popup.IsOpen = false;
                await Task.Delay(400);
                await SizeAsync(1440);
                await OpenAsync();
            };

            // --- From the placeholders to the list -----------------------------------------------------------------------
            foreach (var width in new[] { 1440, 1100, 700, 420 })
                await Step("placeholders to list at " + width, async () =>
                {
                    await SizeAsync(width);
                    server.HoldChannels = Server.Hold();
                    await OpenAsync(drawn: false);
                    // The other reads are in: only the list is waited for.
                    await Until(() => Controller().Source.ChannelCount == 130 && !Controller().Groups.Loading && IsShown(section.Part("_advice")), "the source and its groups");
                    await Task.Delay(300);
                    var wide = section.Root.ActualWidth >= 768;
                    var parts = new[] { "_advice", "_filters", "_barPlace", "_tablePanel" };
                    var before = parts.ToDictionary(name => name, name => Bounds(section.Part(name), page));
                    var rowBefore = Bounds(((System.Collections.IList)section.Own("_placeholders")!).Cast<FrameworkElement>().First(), page);
                    double Column() => Bounds(Tree(section.Part("_table")).OfType<TextBlock>().First(text => text.Text == "Guide"), page).X;
                    var columnBefore = wide ? Column() : 0;
                    Check(!section.IsDrawn && section.Names.Count == 0, width + ": the placeholders stand while the list is read");
                    await CaptureAsync(root, width == 1440 ? "admin-tv-source-channels-loading.png" : $"admin-tv-source-channels-loading-{width}.png");
                    server.HoldChannels.TrySetResult();
                    server.HoldChannels = null;
                    await Until(() => section.Drawn, "the list");
                    await Task.Delay(150);
                    foreach (var name in parts)
                    {
                        var after = Bounds(section.Part(name), page);
                        var moved = Math.Abs(after.X - before[name].X) + Math.Abs(after.Y - before[name].Y) + Math.Abs(after.Width - before[name].Width);
                        // The list is as long as its rows; the others keep their height too.
                        if (name != "_tablePanel") moved += Math.Abs(after.Height - before[name].Height);
                        Check(moved < 1.5, $"{width}: {name} keeps its place ({before[name]} -> {after})");
                    }
                    var row = Bounds(section.Rows.First(), page);
                    Check(Near(row, rowBefore), $"{width}: the first row stands where its placeholder stood ({rowBefore} -> {row})");
                    if (wide)
                    {
                        var columnAfter = Column();
                        Check(Math.Abs(columnAfter - columnBefore) < 1.5, $"{width}: the columns keep their place ({columnBefore} -> {columnAfter})");
                    }
                    Check(section.Rows.All(view => view.ActualWidth <= section.Part("_tablePanel").ActualWidth + .5), width + ": no row is wider than the list");
                    Check(section.Root.ActualWidth <= root.ActualWidth, width + ": the section fits the window");
                    Check(IsShown(Find<Button>(page, "TvSourceChannelsSelectWhole")) && !IsShown(Find<Button>(page, "TvSourceChannelsEnable")), width + ": the bar offers actions only for what is chosen");
                    await CaptureAsync(root, $"admin-tv-source-channels-{width}.png");
                });

            await Step("every channel at 1440", async () =>
            {
                await SizeAsync(1440);
                await OpenAsync();
                var texts = Texts(page);
                Check(texts.Contains("Channels") && texts.Contains("130 channels \u00B7 97 enabled \u00B7 101 with guide"), "the heading and what the source holds");
                Check(texts.Contains("Showing 1-50 of 130") && texts.Contains("1 / 3"), "what is shown, and the page of how many");
                Check(texts.Contains("Unlisted (removes in 5 days)") && texts.Contains("Unlisted") && texts.Contains("Unplayable") && texts.Any(text => text.StartsWith("Video ")), "unlisted and unplayable channels are marked");
                Check(new[] { "Matched by guide ID", "Manual", "No match", "Shared guide ID", "Matched by name", "No guide" }.All(texts.Contains), "every kind of match is said");
                Check(texts.Count(text => text == "Select match") >= 2, "a channel without a guide asks for one");
                Check(Find<ToggleSwitch>(page, "TvSourceChannelSwitch_ch-1") is { IsOn: true } && Find<ToggleSwitch>(page, "TvSourceChannelSwitch_ch-4") is { IsOn: false }, "the switches stand as the channels are");
                await Until(() => section.Rows.SelectMany(Tree).OfType<Image>().Count(image => image.Source != null && image.Opacity == 1) >= 2, "two logos");
                await CaptureAsync(root, "admin-tv-source-channels-rows-1440.png");
            });

            // --- The list changes in place ---------------------------------------------------------------------------------
            await Step("paging in place", async () =>
            {
                var views = section.Rows.ToArray();
                scroll.ChangeView(null, 640, null, true);
                await Until(() => Math.Abs(scroll.VerticalOffset - 640) < 1, "scrolled");
                await Click(Find<Button>(page, "TvSourceChannelsNext"), reveal: false);
                await Until(() => section.Drawn && Texts(page).Contains("2 / 3"), "page 2");
                Check(views.SequenceEqual(section.Rows), "the second page is drawn in the same 50 rows");
                Check(Math.Abs(scroll.VerticalOffset - 640) < 1, "the page keeps its scroll position while the list is paged");
                await Click(Find<Button>(page, "TvSourceChannelsNext"), reveal: false);
                await Until(() => section.Drawn && Texts(page).Contains("3 / 3"), "page 3");
                Check(!Find<Button>(page, "TvSourceChannelsNext")!.IsEnabled && section.Rows.Count() == 30, "there is no page after the last");
                await Click(Find<Button>(page, "TvSourceChannelsPrevious"), reveal: false);
                await Until(() => section.Drawn && Texts(page).Contains("2 / 3"), "page 2 again");
                await Click(Find<Button>(page, "TvSourceChannelsPrevious"), reveal: false);
                await Until(() => section.Drawn && Texts(page).Contains("1 / 3"), "page 1 again");

                scroll.ChangeView(null, 300, null, true);
                await Until(() => Math.Abs(scroll.VerticalOffset - 300) < 1, "scrolled");
                var focused = Find<CheckBox>(page, "TvSourceChannelSelect_ch-8")!;
                focused.Focus(FocusState.Programmatic);
                await Task.Delay(100);
                var offset = scroll.VerticalOffset;
                server.Row(3).Name = "Lakeside Weather renamed";
                server.Row(12).Present = false;
                // The source was refreshed: the page tells it, and the list is read again.
                var refreshed = server.Source();
                refreshed["last_refresh_at"] = "2026-12-25T09:00:00.000Z";
                section.Show(refreshed, [.. server.Guides]);
                await Until(() => section.Names.Contains("Lakeside Weather renamed"), "the renamed channel");
                Check(views.SequenceEqual(section.Rows) && Math.Abs(scroll.VerticalOffset - offset) < 1, "a refresh of the source changes the row in place and keeps the scroll position");
                Check(ReferenceEquals(Focused(), focused), "a refresh keeps the keyboard focus");
                var badge = Tree(section.Rows.ElementAt(11)).OfType<TextBlock>().FirstOrDefault(text => text.Text == "Unlisted");
                Check(IsShown(badge) && Bounds(badge!, page).Left > Bounds(Find<TextBlock>(page, "TvSourceChannelName_ch-12")!, page).Right, "a channel the source stopped listing is marked in its row");
                await TopAsync();
            });

            // --- Filters ------------------------------------------------------------------------------------------------------
            await Step("filters and groups", async () =>
            {
                Reset();
                await OpenAsync();
                var filters = Bounds(section.Part("_filters"), page);
                await Click(Find<Button>(page, "TvSourceChannelsGroup"));
                await Until(() => PopupTexts(root).Contains("Classics") && IsShown(PopupFind<Button>(root, "TvSourceChannelsGroupNext")), "the source groups");
                await CapturePopupAsync(root, "admin-tv-source-channels-groups.png");
                PopupFind<TextBox>(root, "TvSourceChannelsGroupSearch")!.Text = "New";
                await Until(() => PopupTexts(root).Contains("News") && !PopupTexts(root).Contains("Classics"), "groups found on the server");
                await Click(PopupFind<Button>(root, "TvChannelsGroup_News"), reveal: false);
                await PopupsGoneAsync("the menu closed");
                await Until(() => section.Drawn && Controller().Group == "News" && !section.Names.Contains("Old Town Radio"), "the channels of a group");
                Check(Near(Bounds(section.Part("_filters"), page), filters), "a group that is chosen takes no more room");
                Check(Find<Button>(page, "TvSourceChannelsMakeCollection") is { IsEnabled: true }, "a collection can be made of the group");
                Find<ComboBox>(page, "TvSourceChannelsState")!.SelectedItem = "Disabled";
                await Until(() => section.Drawn && Controller().State == AdminTvSourceChannelState.Off && Controller().Rows.All(row => !row.Enabled), "disabled channels");
                Find<TextBox>(page, "TvSourceChannelsSearch")!.Text = "old town";
                await Until(() => section.Drawn && section.Names.Count > 0 && section.Names.All(name => name.StartsWith("Old Town")), "the search");
                await CaptureAsync(root, "admin-tv-source-channels-filtered.png");
                Find<TextBox>(page, "TvSourceChannelsSearch")!.Text = "nothing like it";
                await Until(() => IsShown(Find<TextBlock>(page, "TvSourceChannelsNoMatch")) && Controller().Settled, "no rows");
                await CaptureAsync(root, "admin-tv-source-channels-no-match.png");
                Find<TextBox>(page, "TvSourceChannelsSearch")!.Text = "";
                await Until(() => section.Drawn && section.Names.Count > 0, "rows again");
            });

            await Step("a collection from a group", async () =>
            {
                await Click(Find<Button>(page, "TvSourceChannelsMakeCollection"));
                var dialog = await DialogAsync(root, "TvGroupCollectionDialog");
                Check(Find<TextBox>(dialog, "TvGroupCollectionName")!.Text == "News" && Find<RadioButton>(dialog, "TvGroupCollectionLink")!.IsChecked == true, "it has the group's name and keeps in sync");
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-group-collection.png");
                await Choose(Find<RadioButton>(dialog, "TvGroupCollectionCopy"));
                await Until(() => Controller().Making is { Follows: false }, "once");
                Find<TextBox>(dialog, "TvGroupCollectionName")!.Text = "Morning news";
                await Until(() => Controller().Making is { Name: "Morning news" }, "a name");
                await Click(Find<Button>(dialog, "TvGroupCollectionSubmit"), reveal: false);
                await PopupsGoneAsync("the dialog closed");
                var sent = server.Writes.Last(write => write.Op == "POST /api/v2/admin/tv/collections").Body!;
                Check(sent["name"]!.GetValue<string>() == "Morning news" && sent["from_group"] != null && sent["follows"] == null, "one that starts with the group's channels is made");
                await Until(() => Texts(toastHost).Any(text => text.Contains("Created Morning news")), "it is said");
            });

            // --- Choosing and switching -----------------------------------------------------------------------------------------
            await Step("choosing", async () =>
            {
                Reset();
                await OpenAsync();
                var table = Bounds(section.Part("_tablePanel"), page);
                await Click(Find<CheckBox>(page, "TvSourceChannelSelect_ch-1"));
                await Click(Find<CheckBox>(page, "TvSourceChannelSelect_ch-3"));
                await Until(() => Controller().ChosenCount == 2 && Texts(page).Contains("2 selected"), "what is chosen");
                var after = Bounds(section.Part("_tablePanel"), page);
                Check(Near(after, table), $"the commands do not move the list ({table} -> {after})");
                await Task.Delay(300);
                await CaptureAsync(root, "admin-tv-source-channels-selected.png");
                await Click(Find<Button>(page, "TvSourceChannelsNext"));
                await Until(() => section.Drawn && Controller().ChosenElsewhere == 2, "the next page");
                var elsewhere = (TextBlock)section.Own("_elsewhere")!;
                var (count, whole) = (Bounds(Find<TextBlock>(page, "TvSourceChannelsChosen")!, page), Bounds(Find<Button>(page, "TvSourceChannelsSelectWhole")!, page));
                Check(elsewhere.Text == "2 on other pages" && IsShown(elsewhere) && Bounds(elsewhere, page) is var said && said.Left >= count.Right && said.Right <= whole.Left, "those on another page are counted beside the count");
                await TopAsync();
                await CaptureAsync(root, "admin-tv-source-channels-selected-elsewhere.png");
                await Click(Find<Button>(page, "TvSourceChannelsClear"));
                await Until(() => Controller().ChosenCount == 0, "nothing chosen");
                await Click(Find<CheckBox>(page, "TvSourceChannelsSelectAll"));
                await Until(() => Controller().ChosenOnPage == 50, "the page");
                await Click(Find<CheckBox>(page, "TvSourceChannelsSelectAll"));
                await Until(() => Controller().ChosenCount == 0, "none of it");
            });

            await Step("disabling everything a filter keeps", async () =>
            {
                Controller().SetGroup("News");
                await Until(() => section.Drawn && Controller().Group == "News", "the group");
                await Click(Find<Button>(page, "TvSourceChannelsSelectWhole"));
                var all = Controller().Total!.Value;
                await Until(() => Controller().Choice.IsWhole && Texts(page).Contains(all + " selected") && !IsShown(Find<Button>(page, "TvSourceChannelsCollect")), "all of them");
                await Task.Delay(300);
                await CaptureAsync(root, "admin-tv-source-channels-whole.png");
                server.Watched = ["ch-1", "ch-1", "ch-2"];
                server.HoldStreams = Server.Hold();
                await Click(Find<Button>(page, "TvSourceChannelsDisable"));
                var dialog = await DialogAsync(root, "TvSourceChannelsOffDialog");
                var size = Ground(dialog).ActualSize;
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-disable-checking.png");
                server.HoldStreams.TrySetResult();
                server.HoldStreams = null;
                await Until(() => Texts(dialog).Any(text => text.Contains("2 active viewers")), "who of them is watched");
                Check(Ground(dialog).ActualSize == size, "the question keeps its size when the answer comes");
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-disable.png");
                server.CountChanges = true;
                await Click(Find<Button>(dialog, "TvSourceChannelsOffConfirm"), reveal: false);
                await Until(() => IsShown(Find<TextBlock>(dialog, "TvSourceChannelsOffError")) && Controller().CanConfirmOff, "the list has changed");
                Check(ReferenceEquals(OpenDialog(root), dialog) && dialog.Title is string title && title.Contains((all - 1).ToString()), "the same question asks about the new count");
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-disable-changed.png");
                await Click(Find<Button>(dialog, "TvSourceChannelsOffConfirm"), reveal: false);
                await PopupsGoneAsync("the question closed");
                await Until(() => section.Drawn && server.List.Where(row => row.Group == "News").All(row => !row.Enabled) && Controller().ChosenCount == 0, "all of them off");
                var sent = server.Writes.Last(write => write.Op.EndsWith("/channels/switch")).Body!;
                Check(sent["channel_ids"] == null && sent["filter"]!["group"]!.GetValue<string>() == "News" && sent["expected_matched"]!.GetValue<int>() == all - 1, "it is sent as the filter, with the count");
                Check(section.Rows.SelectMany(Tree).OfType<ToggleSwitch>().All(toggle => !toggle.IsOn), "every switch on the page is off");
                Controller().SetGroup(null);
                await Until(() => section.Drawn && Controller().Group == null, "every group");
            });

            await Step("a row's own switch", async () =>
            {
                Reset();
                await OpenAsync();
                var toggle = Find<ToggleSwitch>(page, "TvSourceChannelSwitch_ch-1")!;
                Toggle(toggle);
                await Until(() => section.Drawn && !server.Row(1).Enabled && !toggle.IsOn, "off");
                Check(OpenDialog(root) == null, "one that nobody watches is turned off without a question");
                Toggle(toggle);
                await Until(() => section.Drawn && server.Row(1).Enabled && toggle.IsOn, "on again");
                server.Watched = ["ch-1"];
                Toggle(toggle);
                var dialog = await DialogAsync(root, "TvSourceChannelsOffDialog");
                Check(toggle.IsOn && Texts(dialog).Any(text => text.Contains("1 active viewer")), "one that is watched stands as it was while it is asked about");
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-disable-one.png");
                await Click(Find<Button>(dialog, "TvSourceChannelsOffCancel"), reveal: false);
                await PopupsGoneAsync("the question closed");
                Check(server.Row(1).Enabled && toggle.IsOn, "Cancel switches nothing");
            });

            await Step("adding to a collection", async () =>
            {
                Reset();
                await OpenAsync();
                await Click(Find<CheckBox>(page, "TvSourceChannelSelect_ch-1"));
                await Click(Find<CheckBox>(page, "TvSourceChannelSelect_ch-3"));
                await Click(Find<Button>(page, "TvSourceChannelsCollect"));
                var dialog = await DialogAsync(root, "TvSourceCollectDialog");
                await Until(() => Find<ComboBox>(dialog, "TvSourceCollectSelect") is { Items.Count: >= 3 }, "the collections");
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-collect.png");
                await Click(Find<Button>(dialog, "TvSourceCollectNew"), reveal: false);
                await Until(() => IsShown(Find<TextBox>(dialog, "TvSourceCollectName")), "the fields of a new collection");
                await Task.Delay(400);
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-collect-new.png");
                await Click(Find<Button>(dialog, "TvSourceCollectBack"), reveal: false);
                await Until(() => IsShown(Find<ComboBox>(dialog, "TvSourceCollectSelect")), "back at the list");
                Find<ComboBox>(dialog, "TvSourceCollectSelect")!.SelectedIndex = 1;
                await Click(Find<Button>(dialog, "TvSourceCollectSubmit"), reveal: false);
                await PopupsGoneAsync("the dialog closed");
                var sent = server.Writes.Last(write => write.Op.Contains("/collections/")).Body!;
                Check(sent["channel_ids"]!.AsArray().Select(id => id!.GetValue<string>()).SequenceEqual(["ch-1", "ch-3"]) && Controller().ChosenCount == 0, "the channels are added at the end, and let go of");
            });

            // --- The guide picker -------------------------------------------------------------------------------------------------
            await Step("the guide picker", async () =>
            {
                Reset();
                await OpenAsync();
                AdminTvGuidePickerModel Picker() => Controller().Picker!;
                FrameworkElement Content() => PopupFind<TextBlock>(root, "TvGuidePickerTitle") is { } title ? (FrameworkElement)VisualTreeHelper.GetParent(title) : throw new InvalidOperationException("No picker.");
                async Task OpenPickerAsync(string id)
                {
                    var cell = Find<Button>(page, "TvSourceChannelGuide_" + id)!;
                    cell.Focus(FocusState.Programmatic);
                    await Click(cell);
                    await Until(() => PopupFind<TextBlock>(root, "TvGuidePickerTitle") is { IsLoaded: true, ActualHeight: > 0 }, "the picker");
                    await Task.Delay(100);
                }

                server.HoldSuggestions = Server.Hold();
                await OpenPickerAsync("ch-4");
                Check(PopupTexts(root).Contains("Guide for Old Town Radio") && Picker().IsWaiting, "it names the channel while the suggestions are read");
                var size = Content().ActualSize;
                await CaptureAsync(Content(), "admin-tv-source-channels-picker-loading.png");
                server.HoldSuggestions.TrySetResult();
                server.HoldSuggestions = null;
                await Until(() => PopupFind<Button>(root, "TvGuideOffer_g1_lakeside.weather") is { ActualHeight: > 0 }, "the suggestions");
                Check(Content().ActualSize == size, $"the picker keeps its size when they come ({size} -> {Content().ActualSize})");
                Check(PopupTexts(root).Contains("Guide ID match") && PopupTexts(root).Contains("Exact name") && PopupTexts(root).Contains("Similar name"), "each says why it is suggested");
                Check(PopupTexts(root).Any(text => text.StartsWith("Guide ID is shared")) && PopupFind<Button>(root, "TvGuideOffer_g1_old.town.shared") == null, "a shared guide ID is shown and cannot be picked");
                var offers = PopupTree(root).OfType<Button>().Where(button => AutomationProperties.GetAutomationId(button).StartsWith("TvGuideOffer_")).Select(button => Bounds(button, Content())).OrderBy(at => at.Y).ToArray();
                Check(offers.Length == 4 && offers.Zip(offers.Skip(1)).All(pair => pair.Second.Top - pair.First.Bottom is > 4 and < 8) && offers.All(at => at.Right <= size.X + .5 && Math.Abs(at.Width - offers[0].Width) < 1),
                    "the offers stand under one another, as wide as the picker: " + string.Join(" ", offers));
                await CaptureAsync(Content(), "admin-tv-source-channels-picker.png");

                server.HoldSearch = Server.Hold();
                PopupFind<TextBox>(root, "TvGuidePickerSearch")!.Text = "lake";
                await Until(() => Picker().Search.IsPending, "the search");
                Check(Content().ActualSize == size, "it keeps its size while it searches");
                server.HoldSearch.TrySetResult();
                server.HoldSearch = null;
                await Until(() => Picker().Search.Offers.Count == 100 && PopupFind<Button>(root, "TvGuideOffer_g1_g1.lake.001") is { ActualHeight: > 0 }, "what was found");
                Check(Content().ActualSize == size, "it keeps its size when they are found");
                Check(PopupTree(root).OfType<Button>().Count(button => AutomationProperties.GetAutomationId(button).StartsWith("TvGuideOffer_")) < 60, "only the offers near the ones shown have a view");
                await CaptureAsync(Content(), "admin-tv-source-channels-picker-search.png");
                await Click(PopupFind<Button>(root, "TvGuidePickerMore"));
                await Until(() => Picker().Search.Offers.Count == 140 && !IsShown(PopupFind<Button>(root, "TvGuidePickerMore")), "the rest");
                PopupFind<TextBox>(root, "TvGuidePickerSearch")!.Text = "no such channel";
                await Until(() => PopupTexts(root).Contains("No matching guide channels."), "nothing found");
                await CaptureAsync(Content(), "admin-tv-source-channels-picker-none.png");
                PopupFind<TextBox>(root, "TvGuidePickerSearch")!.Text = "";
                await Until(() => PopupFind<Button>(root, "TvGuideOffer_g1_lakeside.weather") is { ActualHeight: > 0 }, "the suggestions again");

                server.ChangedElsewhere = row => row.Placeholder = 1800;
                await Click(PopupFind<Button>(root, "TvGuideOffer_g1_lakeside.weather"), reveal: false);
                await Until(() => IsShown(PopupFind<TextBlock>(root, "TvGuidePickerError")), "a channel that was changed elsewhere");
                Check(Content().ActualSize == size, "it keeps its size when it says so");
                await CaptureAsync(Content(), "admin-tv-source-channels-picker-changed.png");
                await Until(() => section.Drawn && Picker().Target.Etag == server.Row(4).Etag, "the channel read again");
                await Click(PopupFind<Button>(root, "TvGuideOffer_g1_lakeside.weather"), reveal: false);
                await PopupsGoneAsync("a pick closes it");
                await Until(() => section.Drawn && server.Row(4) is { Match: "override", Key: "lakeside.weather" } && Texts(section.Rows.ElementAt(3)).Contains("Manual"), "the channel has it");
                var sent = server.Writes.Last(write => write.Op.EndsWith("/guide")).Body!;
                Check(sent["placeholder_seconds"] == null, "the length of the empty slots is left alone");
                Check(ReferenceEquals(Focused(), Find<Button>(page, "TvSourceChannelGuide_ch-4")), "the keyboard is back on the guide of the row: " + (Focused() is { } at ? at.GetType().Name + " " + AutomationProperties.GetAutomationId(at) : "nothing"));
                await Until(() => Texts(toastHost).Any(text => text.Contains("Old Town Radio mapped to Lakeside Weather")), "it is said");

                await OpenPickerAsync("ch-4");
                await Until(() => PopupTexts(root).Contains("Current"), "the one it has");
                Check(IsShown(PopupFind<Button>(root, "TvGuidePickerOff")) && IsShown(PopupFind<Button>(root, "TvGuidePickerAuto")), "a guide picked by hand can be taken away or handed back");
                await CaptureAsync(Content(), "admin-tv-source-channels-picker-current.png");
                await Click(PopupFind<Button>(root, "TvGuidePickerOff"), reveal: false);
                await PopupsGoneAsync("No guide closes it");
                await Until(() => section.Drawn && server.Row(4).Match == "off", "no guide");

                await OpenPickerAsync("ch-9");
                await Until(() => PopupTexts(root).Any(text => text.StartsWith("No close matches")) && PopupTexts(root).Any(text => text.StartsWith("A guide is too large")), "nothing suggested");
                await CaptureAsync(Content(), "admin-tv-source-channels-picker-no-suggestions.png");
                await ClosePickerAsync();

                server.Guides = [Server.Guide(), Server.Guide("g2", "Regional listings of the northern coast"), Server.Guide("g3", "Old guide", enabled: false)];
                Tell();
                await Until(() => Controller().Guides.Count == 3, "three guides");
                await OpenPickerAsync("ch-3");
                await Until(() => PopupFind<Button>(root, "TvGuideOffer_g2_lakeside.weather.hd") is { ActualHeight: > 0 }, "the suggestions of both");
                Check(PopupFind<ComboBox>(root, "TvGuidePickerGuide") is { Items.Count: 3 } && PopupTexts(root).Contains("Regional listings of the northern coast"), "each names its guide, and the search can look in one that is on");
                await CaptureAsync(Content(), "admin-tv-source-channels-picker-guides.png");
                PopupFind<ComboBox>(root, "TvGuidePickerGuide")!.SelectedIndex = 2;
                PopupFind<TextBox>(root, "TvGuidePickerSearch")!.Text = "lake";
                await Until(() => Picker().Search.Offers.Count == 100 && Picker().Search.Offers.All(offer => offer.GuideSourceId == "g2"), "one guide searched");
                Picker().SearchIn(null);
                await ClosePickerAsync();
            });

            // --- The editor --------------------------------------------------------------------------------------------------------
            await Step("the editor", async () =>
            {
                Reset();
                server.Guides = [Server.Guide(), Server.Guide("g2", "Regional listings of the northern coast"), Server.Guide("g3", "Old guide", enabled: false)];
                await OpenAsync();
                var edit = Find<Button>(page, "TvSourceChannelEdit_ch-3")!;
                edit.Focus(FocusState.Programmatic);
                await Click(edit);
                var dialog = await DialogAsync(root, "TvSourceChannelDialog");
                await Until(() => Find<RadioButton>(dialog, "TvSourceChannelSuggested_g1_lakeside.weather") is { ActualHeight: > 0 }, "the suggestions");
                var size = Ground(dialog).ActualSize;
                Check(dialog.Title as string == "Edit Lakeside Weather" && Find<TextBox>(dialog, "TvSourceChannelNumberInput")!.Text == "3", "it shows the channel");
                Check(!Find<Button>(dialog, "TvSourceChannelSave")!.IsEnabled, "there is nothing to save yet");
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-edit.png");
                var fields = (ScrollViewer)Tree(dialog).OfType<ScrollViewer>().First(view => Find<TextBox>(view, "TvSourceChannelNameInput") != null && view.Name.Length == 0);
                fields.ChangeView(null, 10_000, null, true);
                await Task.Delay(300);
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-edit-end.png");
                fields.ChangeView(null, 0, null, true);

                Find<TextBox>(dialog, "TvSourceChannelNumberInput")!.Text = "3x";
                await Until(() => IsShown(Find<TextBlock>(dialog, "TvSourceChannelNumberError")), "a number that is none");
                Check(Find<Button>(dialog, "TvSourceChannelUseSourceNumber") is { Opacity: 1 }, "the source's number is offered");
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-edit-number.png");
                await Click(Find<Button>(dialog, "TvSourceChannelUseSourceNumber"));
                await Until(() => Find<TextBox>(dialog, "TvSourceChannelNumberInput")!.Text == "3" && !IsShown(Find<TextBlock>(dialog, "TvSourceChannelNumberError")), "the source's number");

                await Choose(Find<RadioButton>(dialog, "TvSourceChannelWayPick"));
                await Until(() => Controller().Editing is { Guide.Way: AdminTvGuideWay.Pick } && IsShown(Find<TextBox>(dialog, "TvSourceChannelGuideSearch")), "picking by hand");
                // Only what is in sight has a view.
                Find<TextBox>(dialog, "TvSourceChannelGuideSearch")!.StartBringIntoView(new() { AnimationDesired = false, VerticalAlignmentRatio = .3 });
                Find<TextBox>(dialog, "TvSourceChannelGuideSearch")!.Text = "lake";
                await Until(() => Find<RadioButton>(dialog, "TvSourceChannelFound_g1_g1.lake.002") is { ActualHeight: > 0 }, "what the search found");
                await Choose(Find<RadioButton>(dialog, "TvSourceChannelFound_g1_g1.lake.002"));
                await Until(() => Controller().Editing is { Guide.Key: "g1.lake.002" } && Texts(dialog).Contains("g1.lake.002"), "one of them");
                Check(Ground(dialog).ActualSize == size, $"the dialog keeps its size through all of it ({size} -> {Ground(dialog).ActualSize})");
                Find<TextBox>(dialog, "TvSourceChannelGuideSearch")!.StartBringIntoView(new() { AnimationDesired = false, VerticalAlignmentRatio = .3 });
                await Task.Delay(400);
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-edit-pick.png");

                Find<TextBox>(dialog, "TvSourceChannelNameInput")!.Text = "Lakeside Forecast";
                server.ChangedElsewhere = row => (row.Number, row.Kind) = ("33", "news");
                await Click(Find<Button>(dialog, "TvSourceChannelSave"), reveal: false);
                await Until(() => IsShown(Find<FrameworkElement>(dialog, "TvSourceChannelChanged")) && Controller().Editing is { IsSaving: false }, "a channel that was changed elsewhere");
                Check(Find<TextBox>(dialog, "TvSourceChannelNameInput")!.Text == "Lakeside Forecast" && Find<TextBox>(dialog, "TvSourceChannelNumberInput")!.Text == "33", "what was typed stays, and the rest is as it is now");
                Check(Texts(dialog).Any(text => text.Contains("Number") && text.Contains("Program type") && text.StartsWith("Updated elsewhere")), "it names what changed");
                Check(Ground(dialog).ActualSize == size, "the dialog keeps its size when it says so");
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-edit-changed.png");
                await Click(Find<Button>(dialog, "TvSourceChannelSave"), reveal: false);
                await PopupsGoneAsync("saved");
                await Until(() => section.Drawn && server.Row(3) is { Name: "Lakeside Forecast", Match: "override", Key: "g1.lake.002" } && section.Names.Contains("Lakeside Forecast"), "both writes, and the row");
                Check(ReferenceEquals(Focused(), Find<Button>(page, "TvSourceChannelEdit_ch-3")), "the keyboard is back on the row's Edit: " + (Focused() is { } at ? at.GetType().Name + " " + AutomationProperties.GetAutomationId(at) : "nothing"));

                // One that has a guide: nothing is suggested until another is wanted.
                await Click(Find<Button>(page, "TvSourceChannelEdit_ch-1"));
                dialog = await DialogAsync(root, "TvSourceChannelDialog");
                size = Ground(dialog).ActualSize;
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-edit-matched.png");
                var way = Bounds(Find<RadioButton>(dialog, "TvSourceChannelWayPick")!, dialog);
                await Choose(Find<RadioButton>(dialog, "TvSourceChannelWayPick"));
                await Until(() => Find<RadioButton>(dialog, "TvSourceChannelSuggested_g1_lakeside.weather") is { ActualHeight: > 0 }, "the suggestions");
                Check(Ground(dialog).ActualSize == size && Near(Bounds(Find<RadioButton>(dialog, "TvSourceChannelWayPick")!, dialog), way), "what comes with the wish to pick leaves the way just pressed where it is");
                await Task.Delay(300);
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-edit-matched-pick.png");
                await Click(Find<Button>(dialog, "TvSourceChannelCancel"), reveal: false);
                await PopupsGoneAsync("cancelled");
                Check(server.Row(1).Match == "guide_id", "Cancel writes nothing");
            });

            // --- What is said about guides ------------------------------------------------------------------------------------------
            await Step("the line about guides", async () =>
            {
                Reset();
                server.Guides = [Server.Guide(status: "pending", read: false)];
                server.RefreshEnds = null;
                await OpenAsync();
                Check(IsShown(Find<Button>(page, "TvSourceChannelsRefreshGuide")) && Texts(page).Any(text => text.Contains("no guide data yet")), "a guide that was never read is said to be behind");
                await CaptureAsync(root, "admin-tv-source-channels-guide-behind.png");
                var line = Bounds(section.Part("_advice"), page);
                await Click(Find<Button>(page, "TvSourceChannelsRefreshGuide"));
                await Until(() => Texts(page).Contains("Refreshing guide"), "the refresh");
                Check(Near(Bounds(section.Part("_advice"), page), line), "the line keeps its size while the guide is read");
                await CaptureAsync(root, "admin-tv-source-channels-guide-refreshing.png");
                server.Guides = [Server.Guide()];
                server.RefreshEnds = "succeeded";
                await Until(() => Texts(toastHost).Any(text => text.Contains("Guide refreshed")) && !IsShown(Find<Button>(page, "TvSourceChannelsRefreshGuide")), "the guide read");
                section.ChannelsAdded();
                await Until(() => IsShown(Find<Button>(page, "TvSourceChannelsRefreshGuide")), "new channels wait for a read again");

                server.Guides = [Server.Guide(), Server.Guide("g2", "Regional listings", status: "failed")];
                Tell();
                await Until(() => IsShown(Find<Button>(page, "TvSourceChannelsOpenGuide")), "a guide source in trouble");
                Check(Texts(page).Contains("Open Regional listings") && !IsShown(Find<Button>(page, "TvSourceChannelsRefreshGuide")), "it is named, with its page");
                await CaptureAsync(root, "admin-tv-source-channels-guide-trouble.png");
                await Click(Find<Button>(page, "TvSourceChannelsShowUnmatched"));
                await Until(() => section.Drawn && Controller().State == AdminTvSourceChannelState.NoGuide && !IsShown(Find<Button>(page, "TvSourceChannelsShowUnmatched")), "the channels without a guide");
                Check(Find<ComboBox>(page, "TvSourceChannelsState")!.SelectedItem as string == "Without guide", "the menu says the same");
            });

            // --- Other states --------------------------------------------------------------------------------------------------------
            await Step("without guides, without groups, off, failed and empty", async () =>
            {
                Reset();
                server.Guides = [];
                server.HasGroups = false;
                server.List = [.. server.List.Take(9).Select(row => new Channel { Place = row.Place, Name = row.Name, Number = row.Number, Match = row.Match, Key = row.Key, Present = row.Present, RemovalInSeconds = row.RemovalInSeconds, Enabled = row.Enabled })];
                server.SourceEnabled = false;
                await OpenAsync();
                Check(!IsShown(Find<Button>(page, "TvSourceChannelsGroup")) && !IsShown(Find<Button>(page, "TvSourceChannelsMakeCollection")) && !IsShown(section.Part("_advice")), "nothing is offered that the source does not have");
                Check(!IsShown(Find<Button>(page, "TvSourceChannelGuide_ch-3")) && Texts(page).Contains("Unlisted (kept while source is disabled)") && !IsShown(section.Part("_pager")), "guides are said and not offered, and nothing is counted down");
                await CaptureAsync(root, "admin-tv-source-channels-plain.png");

                Reset();
                server.FailChannels = true;
                await OpenAsync(drawn: false);
                await Until(() => IsShown(Find<Button>(page, "TvSourceChannelsRetry")), "a list that could not be read");
                Check(IsShown(Find<TextBox>(page, "TvSourceChannelsSearch")) && Texts(page).Contains("Could not load channels."), "the filters stay");
                await CaptureAsync(root, "admin-tv-source-channels-failed.png");
                server.FailChannels = false;
                await Click(Find<Button>(page, "TvSourceChannelsRetry"));
                await Until(() => section.Drawn, "Retry reads it");
                server.FailGroups = true;
                await OpenAsync();
                await Until(() => IsShown(Find<Button>(page, "TvSourceChannelsGroupsRetry")), "groups that could not be read");
                await CaptureAsync(root, "admin-tv-source-channels-groups-failed.png");
                server.FailGroups = false;
                await Click(Find<Button>(page, "TvSourceChannelsGroupsRetry"));
                await Until(() => !IsShown(Find<Button>(page, "TvSourceChannelsGroupsRetry")) && Find<Button>(page, "TvSourceChannelsGroup") is { IsEnabled: true }, "Retry reads them");

                server.List = [];
                await OpenAsync(drawn: false);
                await Until(() => IsShown(Find<TextBlock>(page, "TvSourceChannelsNone")) && !IsShown(section.Part("_list")), "a source without channels");
                await CaptureAsync(root, "admin-tv-source-channels-empty.png");
                Reset();
            });

            // --- Narrow windows ----------------------------------------------------------------------------------------------------------
            foreach (var width in new[] { 560, 420 })
                await Step("narrow window of " + width, async () =>
                {
                    Reset();
                    await SizeAsync(width);
                    await OpenAsync();
                    if (width == 560) await CaptureAsync(root, "admin-tv-source-channels-560.png");
                    section.Part("_tablePanel").StartBringIntoView(new() { AnimationDesired = false, VerticalAlignmentRatio = 0 });
                    await Task.Delay(300);
                    await CaptureAsync(root, $"admin-tv-source-channels-rows-{width}.png");
                    await Click(Find<CheckBox>(page, "TvSourceChannelSelect_ch-1"));
                    await Click(Find<CheckBox>(page, "TvSourceChannelSelect_ch-3"));
                    await Until(() => Controller().ChosenCount == 2 && IsShown(Find<Button>(page, "TvSourceChannelsClear")), "two chosen");
                    section.Part("_barPlace").StartBringIntoView(new() { AnimationDesired = false, VerticalAlignmentRatio = .1 });
                    await Task.Delay(300);
                    await CaptureAsync(root, $"admin-tv-source-channels-selected-{width}.png");
                    Check(Tree(section.Part("_barPlace")).OfType<Button>().Where(IsShown).All(button => Bounds(button, section.Root).Right <= section.Root.ActualWidth + .5), width + ": the bar holds its buttons");
                    await Click(Find<Button>(page, "TvSourceChannelsCollect"));
                    var dialog = await DialogAsync(root, "TvSourceCollectDialog");
                    await Click(Find<Button>(dialog, "TvSourceCollectNew"), reveal: false);
                    await Task.Delay(400);
                    await CaptureAsync(Ground(dialog), $"admin-tv-source-channels-collect-new-{width}.png");
                    Fits(dialog);
                    await Click(Find<Button>(dialog, "TvSourceCollectCancel"), reveal: false);
                    await PopupsGoneAsync("closed");

                    await Click(Find<Button>(page, "TvSourceChannelGuide_ch-4"));
                    await Until(() => PopupFind<Button>(root, "TvGuideOffer_g1_lakeside.weather") is { ActualHeight: > 0 }, "the picker");
                    var content = (FrameworkElement)VisualTreeHelper.GetParent(PopupFind<TextBlock>(root, "TvGuidePickerTitle")!);
                    Check(content.ActualWidth + 32 <= root.ActualWidth && Bounds(content, root) is { Left: >= 0 } at && at.Right <= root.ActualWidth && at.Bottom <= root.ActualHeight, width + ": the picker fits the window");
                    await CaptureAsync(content, $"admin-tv-source-channels-picker-{width}.png");
                    await ClosePickerAsync();

                    await Click(Find<Button>(page, "TvSourceChannelEdit_ch-3"));
                    dialog = await DialogAsync(root, "TvSourceChannelDialog");
                    await Choose(Find<RadioButton>(dialog, "TvSourceChannelWayPick"));
                    Find<TextBox>(dialog, "TvSourceChannelGuideSearch")!.Text = "lake";
                    await Until(() => Find<RadioButton>(dialog, "TvSourceChannelFound_g1_g1.lake.001") is { ActualHeight: > 0 }, "what the search found");
                    await CaptureAsync(Ground(dialog), $"admin-tv-source-channels-edit-{width}.png");
                    Find<TextBox>(dialog, "TvSourceChannelGuideSearch")!.StartBringIntoView(new() { AnimationDesired = false, VerticalAlignmentRatio = .3 });
                    await Task.Delay(400);
                    await CaptureAsync(Ground(dialog), $"admin-tv-source-channels-edit-pick-{width}.png");
                    Fits(dialog);
                    await Click(Find<Button>(dialog, "TvSourceChannelCancel"), reveal: false);
                    await PopupsGoneAsync("closed");

                    void Fits(ContentDialog shown)
                    {
                        var at = Bounds(Ground(shown), root);
                        Check(at.Left >= 0 && at.Right <= root.ActualWidth && at.Top >= 0 && at.Bottom <= root.ActualHeight, $"{width}: {AutomationProperties.GetAutomationId(shown)} fits the window ({at})");
                        var cut = Tree(shown).OfType<Button>().Where(IsShown).Where(button => Bounds(button, root).Right > at.Right + .5).Select(AutomationProperties.GetAutomationId).ToArray();
                        Check(cut.Length == 0, $"{width}: its buttons stand in it {string.Join(", ", cut)}");
                    }
                });

            await Step("a low window", async () =>
            {
                Reset();
                await SizeAsync(1100, 560);
                await OpenAsync();
                await Click(Find<Button>(page, "TvSourceChannelGuide_ch-4"));
                await Until(() => PopupFind<Button>(root, "TvGuideOffer_g1_lakeside.weather") is { ActualHeight: > 0 }, "the picker");
                var content = (FrameworkElement)VisualTreeHelper.GetParent(PopupFind<TextBlock>(root, "TvGuidePickerTitle")!);
                Check(Bounds(content, root) is { Top: >= 0 } at && at.Bottom <= root.ActualHeight && IsShown(PopupFind<Button>(root, "TvGuidePickerOff")), "the picker and what is under its list fit a low window");
                await CaptureAsync(content, "admin-tv-source-channels-picker-low.png");
                await ClosePickerAsync();
                await Click(Find<Button>(page, "TvSourceChannelEdit_ch-3"));
                var dialog = await DialogAsync(root, "TvSourceChannelDialog");
                var ground = Bounds(Ground(dialog), root);
                Check(ground.Top >= 0 && ground.Bottom <= root.ActualHeight && Bounds(Find<Button>(dialog, "TvSourceChannelSave")!, root).Bottom <= ground.Bottom, $"the editor and its buttons fit a low window ({ground})");
                await CaptureAsync(Ground(dialog), "admin-tv-source-channels-edit-low.png");

                // The page is left while a dialog is open.
                Leave();
                await PopupsGoneAsync("the dialog went with the section");
            });

            await Step("manage a source through the production Admin shell", async () =>
            {
                Leave();
                Reset();
                await SizeAsync(1440);
                Check(AdminShellPage.CanOpenHref("/admin/live/sources?add=tuner"), "Sources supports adding a tuner");
                Check(AdminShellPage.TryOpenHref("/admin/live/sources") is { OpensRoute: true }, "Sources opens in Admin");
                await Until(() => outer.Content is AdminShellPage && IsShown(Find<Button>(outer, "TvSourcesOpen_s1")), "the source list");
                var shell = (AdminShellPage)outer.Content;
                async Task OpenSourceAsync()
                {
                    await Click(Find<Button>(shell, "TvSourcesOpen_s1"));
                    await Until(() => IsShown(Find<Button>(shell, "TvSourceChannelsSelectWhole")), "the source's channels");
                    Check(realtime is { Active: 1, Handlers: 1 }, "one subscription and handler for the open source");
                }
                await OpenSourceAsync();
                Check(shell.CurrentRequest is { Route: AdminRoute.TvSources, Segments: ["s1"] }, "the route names the selected source");
                await Click(Find<Button>(shell, "TvSourceChannelsSelectWhole"));
                await Click(Find<Button>(shell, "TvSourceChannelsEnable"));
                await Until(() => server.List.All(row => row.Enabled) && Texts(shell).Contains("130 channels · 130 enabled · 101 with guide"), "the enabled count");
                await Click(Find<Button>(shell, "TvSourceChannelGuide_ch-4"));
                await Until(() => IsShown(PopupFind<Button>(root, "TvGuideOffer_g1_lakeside.weather")), "a guide offer");
                await Click(PopupFind<Button>(root, "TvGuideOffer_g1_lakeside.weather"), reveal: false);
                await PopupsGoneAsync("the guide match was saved");
                await Until(() => server.Row(4) is { Match: "override", Key: "lakeside.weather" } && Texts(shell).Contains("130 channels · 130 enabled · 102 with guide"), "the guide count");

                // The editor's write has its own lease. Fail it only after the source page has gone.
                await Click(Find<Button>(shell, "TvSourceChannelEdit_ch-3"));
                var dialog = await DialogAsync(root, "TvSourceChannelDialog");
                Find<TextBox>(dialog, "TvSourceChannelNameInput")!.Text = "Late rename";
                server.ChangedElsewhere = row => row.Number = "33";
                var hold = server.HoldEdit = Server.Hold();
                try
                {
                    var writes = server.Writes.Count;
                    await Click(Find<Button>(dialog, "TvSourceChannelSave"), reveal: false);
                    await Until(() => server.Writes.Skip(writes).Any(write => write.Op == "PATCH /api/v2/admin/tv/channels/bulk"), "the pending edit");
                    Check(AdminShellPage.TryOpenHref("/admin/live/sources") is { OpensRoute: true }, "return to the list inside Admin");
                    await Until(() => IsShown(Find<Button>(shell, "TvSourcesOpen_s1")), "back at the source list");
                    await PopupsGoneAsync("navigation closes the source's editor");
                    Check(realtime is { Active: 0, Handlers: 0 }, "navigation releases the subscription and handler");
                }
                finally { hold.TrySetResult(); server.HoldEdit = null; }
                await Until(() => Texts(toastHost).Contains("It changed."), "the late edit failure is reported after navigation");

                await OpenSourceAsync();
                await Click(Find<Button>(shell, "TvSourceChannelGuide_ch-3"));
                await Until(() => IsShown(PopupFind<TextBlock>(root, "TvGuidePickerTitle")), "another guide picker");
                outer.Navigate(typeof(Page));
                await PopupsGoneAsync("leaving Admin closes the source's guide picker");
                Check(realtime is { Active: 0, Handlers: 0 }, "suspending Admin releases the subscription and handler");
            });

            var log = Path.Combine(Program.ResultDirectory, "admin_monitor.txt");
            var errors = File.Exists(log) ? File.ReadAllLines(log).Where(line => line.Contains("tv sources ") || line.Contains("tv source channel") || line.Contains("tv guide picker")).ToArray() : [];
            Check(errors.Length == 0, "nothing went wrong unseen while the section was drawn" + (errors.Length > 0 ? ": " + errors[0] : ""));
        }
        finally
        {
            Recover = null;
            Reset();
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)) (popup.Child as ContentDialog)?.Hide();
            section?.Dispose();
            lease?.Dispose();
            outer.Navigate(typeof(Page));
            await Task.Delay(100);
            toasts.Unregister();
            window.Content = previousContent;
            field.SetValue(null, previousServices);

            void Reset()
            {
                foreach (var hold in new[] { server.HoldChannels, server.HoldStreams, server.HoldSuggestions, server.HoldSearch }) hold?.TrySetResult();
            }
        }
        if (Failures.Count > 0) throw new InvalidOperationException("Source channels fixture failures: " + string.Join("; ", Failures));
        Program.Log("PASS: Source channels native fixture completed; synthetic data, current DPI only.");
    }

    // --- Reading the section ------------------------------------------------------------------------------------------------------------------------

    private static object? Field(object target, string name) => target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target);
    private static object? Property(object target, string name) => target.GetType().GetProperty(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target);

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
            if (at is UIElement { Visibility: Visibility.Collapsed } or UIElement { Opacity: 0 }) return;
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
    private static IEnumerable<DependencyObject> PopupTree(FrameworkElement root) => Popups(root).SelectMany(Tree);
    private static List<string> PopupTexts(FrameworkElement root) => Popups(root).SelectMany(Texts).ToList();
    private static T? PopupFind<T>(FrameworkElement root, string id) where T : FrameworkElement => Popups(root).Select(popup => Find<T>(popup, id)).FirstOrDefault(found => found != null);

    private static ContentDialog? OpenDialog(FrameworkElement root) => PopupTree(root).OfType<ContentDialog>().FirstOrDefault();

    /// <summary>The dialog once it is open, laid out and done with its own opening.</summary>
    private static async Task<ContentDialog> DialogAsync(FrameworkElement root, string id)
    {
        await Until(() => OpenDialog(root) is { IsLoaded: true } dialog && AutomationProperties.GetAutomationId(dialog) == id && Tree(dialog).OfType<Border>().Any(border => border is { Name: "BackgroundElement", ActualHeight: > 0 }), id);
        await Task.Delay(450);
        return OpenDialog(root)!;
    }

    private static Border Ground(ContentDialog dialog) => Tree(dialog).OfType<Border>().First(border => border.Name == "BackgroundElement");

    // --- Driving it --------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Presses a button, or a checkbox as its own Click does.</summary>
    private static async Task Click(Control? control, bool reveal = true)
    {
        if (control == null) throw new InvalidOperationException("Missing command.");
        await Until(() => control is { IsLoaded: true, IsEnabled: true }, AutomationProperties.GetAutomationId(control) + " can be pressed");
        if (reveal) { control.StartBringIntoView(new() { AnimationDesired = false }); await Task.Delay(60); }
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(control);
        if (control is CheckBox) ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)).Toggle();
        else ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
        await Task.Delay(80);
    }

    private static async Task Choose(RadioButton? button)
    {
        if (button == null) throw new InvalidOperationException("Missing choice.");
        await Until(() => button is { IsLoaded: true, IsEnabled: true }, AutomationProperties.GetAutomationId(button) + " can be chosen");
        ((ISelectionItemProvider)FrameworkElementAutomationPeer.CreatePeerForElement(button).GetPattern(PatternInterface.SelectionItem)).Select();
        await Task.Delay(80);
    }

    private static void Toggle(ToggleSwitch toggle) => ((IToggleProvider)FrameworkElementAutomationPeer.CreatePeerForElement(toggle).GetPattern(PatternInterface.Toggle)).Toggle();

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
}
