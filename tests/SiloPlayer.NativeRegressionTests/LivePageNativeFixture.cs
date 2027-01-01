using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views;
using Windows.Foundation;

/// <summary>
/// The Live page in a real shell (official #7062): when its entry shows, the header, the filters and the dialogs, On Now in its three
/// layouts, the search, the program details, what a live update may and may not move, and the empty, failed and unavailable states.
/// A fake player is registered: without one the page is not in the app. Every part runs and is reported by itself.
/// </summary>
internal static partial class LivePageNativeFixture
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly List<string> Failures = [];
    private static MainWindow s_window = null!;
    private static FrameworkElement s_root = null!;

    private sealed class FakePlayer : ILiveChannelPlayer
    {
        internal readonly List<LiveChannelRequest> Opened = [];
        public Task OpenAsync(LiveChannelRequest request, CancellationToken cancellationToken = default) { Opened.Add(request); return Task.CompletedTask; }
    }

    private static string? Only => Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY");
    internal static bool Selected => Only is "live-page" or "live-guide" or "live-guide-mouse" or "scroll-smoothness-guide";

    internal static void Configure(IServiceCollection services)
    {
        typeof(App).Assembly.GetType("SiloPlayer.Services.LiveTvServices", throwOnError: true)!.GetMethod("AddLiveTv", Any)!.Invoke(null, [services]);
        services.AddSingleton<ILiveChannelPlayer>(new FakePlayer());
    }

    internal static async Task RunAsync(MainWindow window, IServiceProvider provider)
    {
        (s_window, s_root) = (window, (FrameworkElement)window.Content);
        var nav = (NavigationView)s_root.FindName("NavView");
        var entry = (NavigationViewItem)s_root.FindName("LiveNavItem");
        var capability = provider.GetRequiredService<LiveTvCapabilityStore>();
        var reads = provider.GetRequiredService<TvReadCoordinator>();
        var navigation = provider.GetRequiredService<NavigationService>();
        var player = (FakePlayer)provider.GetRequiredService<ILiveChannelPlayer>();
        var settings = provider.GetRequiredService<SettingsService>();
        var client = provider.GetRequiredService<SiloApiClient>();
        var live = provider.GetRequiredService<ILivePage>();
        // This page needs no picture: keep the shell from making a player host.
        typeof(MainWindow).GetField("_playerPrewarmed", Any)!.SetValue(window, true);
        await ResizeAsync(1440, 1000);
        if (Only != "live-page")
        {
            await RunGuideAsync(provider);
            if (Failures.Count > 0) throw new InvalidOperationException($"{Failures.Count} checks of the guide failed; the first: {Failures[0]}");
            return;
        }

        FrameworkElement Page() => navigation.Frame?.Content as LivePage ?? throw new InvalidOperationException("The Live page is not open.");
        void Leave(LiveGuideChoices choices) { LiveGuidePreferences.Set(settings.Load(), client.BaseUrl, "first", choices); settings.Save(settings.Load()); }

        // ---- the entry ---------------------------------------------------------------------------------------------
        await Part("entry", async () =>
        {
            window.ShowMainNavigation();
            await Until(() => Server.Count("capabilities") > 0, "the shell asks whether there is live TV");
            await Task.Delay(400);
            Check(entry.Visibility == Visibility.Collapsed, "a server without live TV (404) has no Live entry");
            lock (Server.Asked) Check(Server.Asked.All(path => path.EndsWith("/capabilities", StringComparison.Ordinal)), "and is asked nothing else about it");
            foreach (var mode in new[] { "disabled", "denied" })
            {
                Server.Mode = mode;
                await capability.GetFreshAsync();
                await Task.Delay(100);
                Check(entry.Visibility == Visibility.Collapsed, $"no Live entry while it is {mode}");
            }
            Server.Mode = "available";
            await capability.GetFreshAsync();
            await Until(() => entry.Visibility == Visibility.Visible, "the entry shows once the profile has live TV");
            var tags = nav.MenuItems.OfType<NavigationViewItem>().Select(item => item.Tag as string).ToList();
            Check(tags.IndexOf("Live") == tags.IndexOf("Calendar") + 1 && tags.IndexOf("Notifications") == tags.IndexOf("Live") + 1, "Live stands between Calendar and Notifications");
            Check(entry.Content as string == "Live" && entry.Icon is ImageIcon, "the entry reads Live, with its icon");
        });

        // ---- the first drawing, and what the answers may not move ----------------------------------------------------
        await Part("first drawing", async () =>
        {
            Leave(new() { View = LiveView.OnNow, Layout = OnNowLayout.Cards });
            // The fixture's evening, as an earlier answer of the server would have told: the time does not jump as the page fills.
            provider.GetRequiredService<TvServerClock>().Note(ServerNow - DateTimeOffset.UtcNow);
            await Task.Delay(300);
            Server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            live.Open(null, null);
            await Until(() => navigation.Frame?.Content is LivePage { IsLoaded: true } opening && Cells(opening).Count >= 8, "places for the cards are drawn while everything is on its way");
            var page = Page();
            Check(ReferenceEquals(nav.SelectedItem, entry), "the entry is the selected one");
            await Task.Delay(200);
            await CaptureAsync(s_root, "live-on-now-loading-1440.png");
            var before = Regions(page);
            Server.Hold.SetResult();
            Server.Hold = null;
            await Until(() => Items(page).Length >= 8 && Shows(page, "117 channels"), "the cards fill");
            await Task.Delay(500);
            var after = Regions(page);
            foreach (var (name, was) in before)
                Check(after.TryGetValue(name, out var now) && Near(was, now), $"{name} stands where its place was: {Say(was)} then {(after.TryGetValue(name, out var found) ? Say(found) : "gone")}");
            Check(before.Count >= 9, "all regions were there from the start: " + string.Join(", ", before.Keys));
            await Until(() => Pictures(page) >= 4, "pictures arrive");
            await Task.Delay(600);
            await CaptureAsync(s_root, "live-on-now-cards-1440.png");
            var faint = await FaintAsync(page);
            Check(faint.Length == 0, "what stands over the pictures is drawn in full" + (faint.Length == 0 ? "" : ", not faint as on " + string.Join(", ", faint)));
            Check(Unclipped(page), "no text of a card runs out of its card");
            Check(Server.Count("on-now?limit=50") == 1, "the first screen is one read of fifty channels");
            Check(Cells(page).Count < 60, $"only the cards near the screen are made: {Cells(page).Count} of {Lineup}");
        });

        await Part("scrolling and a live update", async () =>
        {
            var page = Page();
            var scroller = Scroller(page);
            Check(scroller.ScrollableHeight > 3000, $"the page has the height of all its channels from the start ({scroller.ScrollableHeight:0})");
            scroller.ChangeView(null, 1500, null, true);
            await Until(() => Math.Abs(scroller.VerticalOffset - 1500) < 1 && OnScreen(page).All(cell => ItemOf(cell) != null) && OnScreen(page).Count > 6, "cards further down fill");
            await Task.Delay(700);
            await CaptureAsync(s_root, "live-on-now-cards-scrolled-1440.png");
            var cells = OnScreen(page).ToDictionary(cell => ItemOf(cell)!.Channel.Id, cell => (Cell: cell, At: Bounds(cell, page)));
            var asked = Server.Count("on-now");
            Server.Revision = "rev-guide";
            reads.Apply(TvFrameKind.Event, "tv.guide_changed", "rev-guide");
            await Until(() => Server.Count("on-now") > asked, "a change of the schedule is read");
            await Task.Delay(800);
            Check(Math.Abs(scroller.VerticalOffset - 1500) < 1, "a live update leaves the page where it was scrolled to");
            var held = OnScreen(page).ToDictionary(cell => ItemOf(cell)?.Channel.Id ?? "", cell => cell);
            Check(cells.All(pair => held.TryGetValue(pair.Key, out var cell) && ReferenceEquals(cell, pair.Value.Cell) && Near(Bounds(cell, page), pair.Value.At)), "and every card keeps its channel, its place and its element");
            scroller.ChangeView(null, scroller.ScrollableHeight, null, true);
            await Until(() => OnScreen(page).Any(cell => ItemOf(cell)?.Channel.Id == "ch-119"), "the last channel is there at the end");
            await Task.Delay(300);
            scroller.ChangeView(null, 0, null, true);
            await Until(() => scroller.VerticalOffset < 1 && OnScreen(page).All(cell => ItemOf(cell) != null), "and the first at the start");
        });

        await Part("favorite and watching", async () =>
        {
            var page = Page();
            var card = CellOf(page, "ch-1");
            var star = Named<Button>(card, "Add 101 Harbor News 24 to favorites");
            star.Focus(FocusState.Keyboard);
            Press(star);
            await Until(() => ItemOf(CellOf(page, "ch-1"))!.Channel.Favorite && Server.Written.Contains("PUT favorites/ch-1"), "the star turns at once and is written");
            await Until(() => Shows(page, "13"), "the count of favorites follows");
            Check(ReferenceEquals(CellOf(page, "ch-1"), card) && star.FocusState != FocusState.Unfocused, "the card stays, and the star keeps the focus");
            Press(star);
            await Until(() => Server.Written.Contains("DELETE favorites/ch-1") && Shows(page, "12"), "and back again");
            Server.FailWrites = true;
            Press(star);
            await Until(() => Descendants((FrameworkElement)s_root.FindName("ToastHost")).OfType<TextBlock>().Any(text => text.Text.Contains("The server is busy.", StringComparison.Ordinal)), "a star the server refuses is said");
            Check(!ItemOf(CellOf(page, "ch-1"))!.Channel.Favorite, "and turns back");
            Server.FailWrites = false;
            Press(Named<Button>(card, "Watch 101 Harbor News 24"));
            await Until(() => player.Opened.Count == 1, "the picture plays the channel");
            Check(player.Opened[0] is { ChannelId: "ch-1", ProfileId: "first", Replace: false }, "with the channel, the profile and the way back: " + player.Opened[0]);
        });

        await Part("details", async () =>
        {
            var page = Page();
            var opener = Named<Button>(CellOf(page, "ch-0"), "Details of The Glass Horizon (2024)");
            opener.Focus(FocusState.Keyboard);
            Press(opener);
            await Until(() => Overlay() is { IsLoaded: true } sheet && Shows(sheet, "After The Glass Horizon (2024)"), "the sheet names what follows");
            await Task.Delay(900);
            await CaptureAsync(Overlay()!, "live-details-library-1440.png");
            Check(Surface() is { } first && Math.Abs(Bounds(first, Overlay()!).Right - Overlay()!.ActualWidth) < 1 && Math.Abs(first.ActualWidth - 448) < 1, "the sheet stands at the side, 448 wide");
            Press(Named<Button>(Overlay()!, "Close"));
            await Until(() => Overlay() == null && opener.FocusState != FocusState.Unfocused, "closing gives the focus back to the button that opened it");
            Press(Named<Button>(CellOf(page, "ch-1"), "Details of Evening Report"));
            await Until(() => Overlay() is { } sheet && Shows(sheet, "Cast and crew"), "a program the library does not know is read by itself");
            await Task.Delay(700);
            Check(Shows(Overlay()!, "More"), "its long description offers the rest");
            await CaptureAsync(Overlay()!, "live-details-guide-1440.png");
            Press(Descendants(Overlay()!).OfType<Button>().First(button => Shows(button, "Cast and crew")));
            Press(Descendants(Overlay()!).OfType<Button>().First(button => button.Content as string == "More"));
            await Task.Delay(300);
            await CaptureAsync(Overlay()!, "live-details-guide-open-1440.png");
            await CloseOverlayAsync();
        });

        // ---- the other two layouts ---------------------------------------------------------------------------------
        await Part("shelves", async () =>
        {
            var page = Page();
            Press(Named<Button>(page, "Shelves"));
            await Until(() => Shows(page, "Movies tonight") && OnScreen(page).Count >= 6 && OnScreen(page).All(cell => ItemOf(cell) != null), "the shelves fill");
            await Task.Delay(900);
            await CaptureAsync(s_root, "live-on-now-shelves-1440.png");
            Check(Shows(page, "See all 12") && Descendants(page).OfType<Button>().Any(button => AutomationProperties.GetName(button) == "Scroll right"), "a shelf of more than eight offers all of them, and arrows");
            var scroller = Scroller(page);
            scroller.ChangeView(null, 1250, null, true);
            await Until(() => Shows(page, "Other channels") && OnScreen(page).Count >= 6 && OnScreen(page).All(cell => ItemOf(cell) != null), "the channels in no collection are the grid at the foot");
            await Task.Delay(900);
            await CaptureAsync(s_root, "live-on-now-shelves-foot-1440.png");
            Check((await FaintAsync(page)).Length == 0, "and drawn in full there too");
            scroller.ChangeView(null, 0, null, true);
            await Task.Delay(200);
            Press(Descendants(page).OfType<Button>().First(button => button.Content as string == "See all 12"));
            await Until(() => Items(page).Length >= 8 && Items(page).All(item => item.Channel.Favorite), "See all shows the favorites alone");
            Press(ByStart(page, "All, "));
            await Task.Delay(300);
        });

        await Part("list", async () =>
        {
            var page = Page();
            Press(Named<Button>(page, "List"));
            await Until(() => OnScreen(page).Count >= 8 && OnScreen(page).All(cell => cell.GetType().Name == "LiveChannelRow" && ItemOf(cell) != null), "the rows fill");
            await Task.Delay(900);
            await CaptureAsync(s_root, "live-on-now-list-1440.png");
            Check(Unclipped(page), "no text of a row runs out of its row");
            Check(OnScreen(page).Select(cell => cell.ActualHeight).Distinct().Count() == 1, "every row has one height");
        });

        // ---- search and type ---------------------------------------------------------------------------------------
        await Part("search", async () =>
        {
            var page = Page();
            var box = Descendants(page).OfType<TextBox>().First();
            foreach (var typed in new[] { "n", "ne", "new", "news" }) box.Text = typed;
            await Until(() => Items(page) is { Length: > 0 } items && items.All(item => item.Channel.Name.Contains("News", StringComparison.Ordinal) || item.Channel.Matched != null), "the search is answered");
            await Task.Delay(700);
            lock (Server.Asked) Check(!Server.Asked.Any(path => path.Contains("q=n", StringComparison.Ordinal) && !path.Contains("q=news", StringComparison.Ordinal)), "only what was typed in the end is asked for");
            Check(!Descendants(page).Any(node => node.GetType().Name == "ContinueLivePanel" && ((FrameworkElement)node).Visibility == Visibility.Visible), "Continue watching is not there while searching");
            await CaptureAsync(s_root, "live-search-list-1440.png");
            Press(Named<Button>(page, "Cards"));
            await Until(() => OnScreen(page).Count > 0 && OnScreen(page).All(cell => cell.GetType().Name == "LiveChannelCard" && ItemOf(cell) != null), "the matches as cards");
            await Task.Delay(700);
            await CaptureAsync(s_root, "live-search-cards-1440.png");
            Check(Descendants(page).OfType<TextBlock>().Any(text => text.Text.StartsWith("Harbor News Special", StringComparison.Ordinal) && Visible(text)), "a channel found by a later program says which");
            box.Text = "zzz";
            await Until(() => Shows(page, "No channels match your search"), "a search that finds nothing says so");
            await Task.Delay(200);
            await CaptureAsync(s_root, "live-empty-search-1440.png");
            Server.RefuseSearch = true;
            box.Text = "%%%";
            await Until(() => Shows(page, "Silo can\u2019t search for that"), "a search the server refuses offers to clear it");
            await CaptureAsync(page, "live-search-refused-1440.png");
            Server.RefuseSearch = false;
            Press(Descendants(page).OfType<Button>().First(button => button.Content as string == "Clear search"));
            await Until(() => box.Text.Length == 0 && Items(page).Length >= 8, "and clearing it brings the channels back");
        });

        await Part("program type", async () =>
        {
            var page = Page();
            Press(Named<Button>(page, "Program type"));
            await Until(() => Popups().Any(popup => popup.Child is MenuFlyoutPresenter { IsLoaded: true }), "the types open");
            await Task.Delay(400);
            var menu = (MenuFlyoutPresenter)Popups().First(popup => popup.Child is MenuFlyoutPresenter).Child;
            await CaptureAsync(menu, "live-type-menu.png");
            var shopping = Descendants(menu).OfType<MenuFlyoutItem>().Single(item => item.Text == "Shopping");
            Check(Descendants(menu).OfType<MenuFlyoutItem>().Count() == 9, "all types and eight of them");
            ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(shopping).GetPattern(PatternInterface.Invoke)).Invoke();
            await Until(() => Shows(page, "Nothing of this type is on now"), "a type nothing is on of says so");
            await Task.Delay(400);
            await CaptureAsync(s_root, "live-empty-type-1440.png");
            Press(Descendants(page).OfType<Button>().First(button => button.Content as string == "All types"));
            await Until(() => Items(page).Length >= 8, "and All types brings them back");
        });

        // ---- the Full Guide ----------------------------------------------------------------------------------------
        await Part("full guide", async () =>
        {
            var page = Page();
            Check(Bounds(Named<Button>(page, "Full Guide"), page).Left < Bounds(Named<Button>(page, "On Now"), page).Left, "the Full Guide is the first of the two views");
            Press(Named<Button>(page, "Full Guide"));
            await Until(() => GuideCells(page).Count >= 40 && Shows(page, "Arrow keys move through the guide. Enter watches the channel. Space shows details."), "the guide opens on its programs, with the details beside it");
            var grid = Descendants(page).OfType<Control>().First(node => node.GetType().Name == "GuideGridView");
            await Task.Delay(900);
            await CaptureAsync(s_root, "live-guide-1440.png");
            Check(!Descendants(grid).OfType<FrameworkElement>().Any(node => node.GetType().Name == "ProgramArtworkView"), "no cell of the guide holds a picture, the selected one either");
            Check(nav.IsPaneOpen, "the guide keeps the expanded sidebar in place");
            Check(Server.Count("guide?") is > 0 and <= 5, $"a few blocks of the lineup are read, not all of it: {Server.Count("guide?")}");
            Check(GuideCells(page).Count < 700, $"only the programs near the screen are made: {GuideCells(page).Count}");
            Check(Scroller(page).ScrollableHeight < 1, "the page itself does not scroll");
            bool Key(Windows.System.VirtualKey key) => (bool)grid.GetType().GetMethod("Key", Any)!.Invoke(grid, [key])!;
            grid.Focus(FocusState.Keyboard);
            foreach (var key in new[] { Windows.System.VirtualKey.Down, Windows.System.VirtualKey.Down, Windows.System.VirtualKey.Right }) Check(Key(key), key + " moves the keyboard in the guide");
            await Task.Delay(500);
            Check(grid.FocusState != FocusState.Unfocused, "and the guide keeps the focus");
            await CaptureAsync(s_root, "live-guide-keyboard-1440.png");
            // The card at the mouse, as a rest on the selected program's mark opens it.
            var guide = Descendants(page).OfType<FrameworkElement>().First(node => node.GetType().Name == "GuideView");
            var selected = ((SiloPlayer.ViewModels.FullGuideViewModel)guide.GetType().GetProperty("Model", Any)!.GetValue(guide)!).Selected!;
            var card = grid.GetType().GetField("_card", Any)!.GetValue(grid)!;
            FrameworkElement? Card() => card.GetType().GetProperty("Surface", Any)!.GetValue(card) as FrameworkElement;
            card.GetType().GetMethod("Over", Any)!.Invoke(card, [selected.Row, selected.Cell, 620d]);
            await Until(() => Card() is { Opacity: 1, ActualHeight: > 150 }, "the card at the mouse opens");
            await Task.Delay(700);
            await CaptureAsync(Card()!, "live-guide-hover-card.png");
            Check(grid.FocusState != FocusState.Unfocused, "and takes no focus");
            card.GetType().GetMethod("Pressed", Any)!.Invoke(card, [false]);
            Check(Card() == null, "a press anywhere puts it away");
            Press(Named<Button>(page, "Later"));
            await Task.Delay(1200);
            await CaptureAsync(s_root, "live-guide-later-1440.png");
            Press(Named<Button>(page, "Now"));
            await Task.Delay(400);
            // Moved in time by the wheel: the text of what began earlier stays in view, and runs over nothing.
            grid.GetType().GetMethod("Across", Any)!.Invoke(grid, [430d]);
            await Task.Delay(1500);
            await CaptureAsync(s_root, "live-guide-across-1440.png");
            Press(Named<Button>(page, "Now"));
            var choices = (SiloPlayer.ViewModels.LiveViewModel)guide.GetType().GetField("_page", Any)!.GetValue(guide)!;
            choices.SetColorBy(GuideColorBy.Channel);
            await Task.Delay(400);
            await CaptureAsync(s_root, "live-guide-by-channel-1440.png");
            choices.SetColorBy(GuideColorBy.Type);
            var box = Descendants(page).OfType<TextBox>().First();
            box.Text = "news";
            await Until(() => ByStart(page, "Harbor News Special") != null, "a search names over the guide what it found further on");
            await Task.Delay(700);
            await CaptureAsync(s_root, "live-guide-search-1440.png");
            Press(ByStart(page, "Harbor News Special")!);
            await Task.Delay(1200);
            await CaptureAsync(s_root, "live-guide-match-1440.png");
            box.Text = "";
            // The page draws before the box has told of the change.
            choices.PickKind("news");
            await Task.Delay(1000);
            Check(box.Text.Length == 0 && ByStart(page, "Harbor News Special") == null, "a search that is emptied stays empty while the page draws something else");
            await CaptureAsync(s_root, "live-guide-type-1440.png");
            // A list of fewer rows than fit goes to another time too.
            choices.ShowAll();
            Press(ByStart(page, "Favorites")!);
            Press(Named<Button>(page, "Compact rows"));
            await Task.Delay(500);
            Press(Named<Button>(page, "Now"));
            await Task.Delay(700);
            Check(Descendants(grid).OfType<TextBlock>().Any(text => text.Text.StartsWith("Now ", StringComparison.Ordinal) && text.Parent is Border { Opacity: 1 }), "a short list goes back to now");
            await CaptureAsync(s_root, "live-guide-favorites-1440.png");
            Check(Descendants(grid).OfType<Panel>().Where(lane => lane.GetType().Name == "GuideLane").SelectMany(lane => lane.Children.OfType<Border>()).Where(line => line.RenderTransform is ScaleTransform).ToList() is { Count: > 5 } lines
                && lines.All(line => Canvas.GetZIndex(line) > 0), "how far a program has played is drawn over every cell of its row");
            Press(Named<Button>(page, "Compact rows"));
            choices.ShowAll();
            choices.PickKind(null);
            Press(Named<Button>(page, "Now"));
            Press(Named<Button>(page, "Compact rows"));
            await Task.Delay(900);
            await CaptureAsync(s_root, "live-guide-compact-1440.png");
            Check(Descendants(grid).OfType<TextBlock>().Any(text => text.Text.StartsWith("Now ", StringComparison.Ordinal) && text.Parent is Border { Opacity: 1 }), "the guide is at now, as its button says");
            Press(Named<Button>(page, "Compact rows"));
            Press(Named<Button>(page, "Details panel"));
            await ResizeAsync(900, 1000);
            await Until(() => ByStart(page, "Details of ") != null, "a narrower window names the selection under the guide");
            await Task.Delay(700);
            await CaptureAsync(s_root, "live-guide-narrow-900.png");
            Press(ByStart(page, "Details of ")!);
            await Until(() => Overlay() is { IsLoaded: true }, "and opens its details in a sheet");
            await CloseOverlayAsync();
            await ResizeAsync(560, 1000);
            await Task.Delay(700);
            await CaptureAsync(s_root, "live-guide-narrow-560.png");
            await ResizeAsync(1440, 1000);
            Press(Named<Button>(page, "Details panel"));
            Press(Named<Button>(page, "On Now"));
            await Until(() => Items(page).Length >= 8 && nav.IsPaneOpen, "On Now comes back with the sidebar still open");
        });

        // ---- the dialogs -------------------------------------------------------------------------------------------
        await Part("picker", async () =>
        {
            var page = Page();
            Named<Button>(page, "Collections and groups").Focus(FocusState.Keyboard);
            Press(Named<Button>(page, "Collections and groups"));
            await Until(() => Overlay() is { IsLoaded: true } open && Shows(open, "Movies tonight") && Shows(open, "GROUPS"), "the picker lists collections and groups");
            await Task.Delay(500);
            await CaptureAsync(Overlay()!, "live-picker.png");
            var box = Descendants(Overlay()!).OfType<TextBox>().Single();
            Check(box.FocusState != FocusState.Unfocused, "the box has the focus");
            box.Text = "10 mov";
            await Until(() => !Shows(Overlay()!, "Kids") && !Shows(Overlay()!, "GROUPS"), "typing narrows the list by every word");
            box.Text = "nowhere";
            await Until(() => Shows(Overlay()!, "No collection or group has that name"), "nothing with the name is said");
            await Task.Delay(200);
            await CaptureAsync(Overlay()!, "live-picker-none.png");
            box.Text = "movies";
            await Until(() => Shows(Overlay()!, "Movies tonight"), "the collection is found");
            await Task.Delay(100);
            Press(Descendants(Overlay()!).OfType<Button>().First(button => Shows(button, "Movies tonight")));
            await Until(() => Overlay() == null && Items(page).Length >= 8 && Items(page).All(item => item.Channel.Id is { } id && int.Parse(id[3..]) % 12 is 0 or 9), "picking the collection shows its channels alone");
            await Until(() => Named<Button>(page, "Movies tonight") is { FocusState: not FocusState.Unfocused }, "the chip that took the picker's place has the focus");
            await Task.Delay(500);
            await CaptureAsync(s_root, "live-collection-1440.png");
            // Hidden from here: the filter goes, and the toast offers the way back.
            Press(Named<Button>(page, "Hide collection"));
            await Until(() => Server.Hidden.Contains("c-movies") && Items(page).Length > 0 && ByStart(page, "Collections and groups") != null, "the collection is hidden");
            var toasts = (FrameworkElement)s_root.FindName("ToastHost");
            await Until(() => Descendants(toasts).OfType<TextBlock>().Any(text => text.Text.StartsWith("Movies tonight is hidden from your guide.", StringComparison.Ordinal)), "and said, with Undo");
            await Task.Delay(500);
            await CaptureAsync(s_root, "live-hidden-toast-1440.png");
            Press(Descendants(toasts).OfType<Button>().First(button => button.Content as string == "Undo" || Shows(button, "Undo")));
            await Until(() => !Server.Hidden.Contains("c-movies"), "Undo shows it again");
        });

        await Part("manage collections", async () =>
        {
            var page = Page();
            Press(Named<Button>(page, "Manage collections"));
            await Until(() => Overlay() is { IsLoaded: true } open && Descendants(open).OfType<ToggleSwitch>().Count() == 4, "every collection has its switch, the hidden one too");
            await Task.Delay(600);
            await CaptureAsync(Overlay()!, "live-collections.png");
            var switches = Descendants(Overlay()!).OfType<ToggleSwitch>().ToDictionary(toggle => AutomationProperties.GetName(toggle));
            Check(switches["Kids"].IsOn && !switches["Shopping"].IsOn, "on for one that is shown, off for one that is hidden");
            switches["Kids"].IsOn = false;
            await Until(() => Server.Hidden.Contains("c-kids") && switches["Kids"].IsEnabled, "a switch turned off hides its collection");
            Check(Descendants(Overlay()!).OfType<ToggleSwitch>().Contains(switches["Kids"]), "and the rows stay as they are");
            switches["Kids"].IsOn = true;
            await Until(() => !Server.Hidden.Contains("c-kids") && switches["Kids"].IsEnabled, "and back");
            await CloseOverlayAsync();
        });

        await Part("time zone", async () =>
        {
            var page = Page();
            Check(Shows(page, "EST"), "the zone the profile chose is on its button");
            Press(ByStart(page, "Times in ")!);
            await Until(() => Overlay() is { IsLoaded: true } open && Descendants(open).OfType<RadioButton>().Count() == 2 && Descendants(open).OfType<TextBlock>().Any(text => text.Text.StartsWith("New York", StringComparison.Ordinal)), "the dialog opens on the zone in use");
            await Until(() => Descendants(Overlay()!).OfType<TextBlock>().Any(text => text.Text.StartsWith("Nassau", StringComparison.Ordinal) || text.Text.StartsWith("Nicosia", StringComparison.Ordinal)), "with its neighbors around it");
            await Task.Delay(300);
            await CaptureAsync(Overlay()!, "live-time-zone.png");
            var box = Descendants(Overlay()!).OfType<TextBox>().Single();
            box.Text = "berlin";
            await Until(() => Descendants(Overlay()!).OfType<Button>().Any(button => Descendants(button).OfType<TextBlock>().Any(text => text.Text.StartsWith("Berlin", StringComparison.Ordinal))), "a zone is found by its city");
            Press(Descendants(Overlay()!).OfType<Button>().First(button => Descendants(button).OfType<TextBlock>().Any(text => text.Text.StartsWith("Berlin", StringComparison.Ordinal))));
            Press(Descendants(Overlay()!).OfType<Button>().First(button => button.Content as string == "Save"));
            await Until(() => Overlay() == null && Server.ChosenZone == "Europe/Berlin", "Save writes it for the profile");
            await Until(() => Shows(page, "GMT+1") || Shows(page, "CET"), "and every time follows");
            Check(Descendants(page).OfType<TextBlock>().Any(text => Visible(text) && text.Text.Contains("Friday, December 4", StringComparison.Ordinal)), "the day is that zone's");
            // Back to New York, as the next visit reads it.
            Server.ChosenZone = Zone;
            navigation.Navigate<Page>();
            live.Open(null, null);
            await Until(() => Shows(Page(), "EST"), "the next visit reads the zone again");
        });

        // ---- what fails, and what is empty --------------------------------------------------------------------------
        await Part("failure and empty lists", async () =>
        {
            var page = Page();
            Server.FailOnNow = true;
            Press(ByStart(page, "Favorites")!);
            await Until(() => Shows(page, "The server could not read its guide."), "a list that cannot be read says why", 25);
            await Task.Delay(200);
            await CaptureAsync(s_root, "live-failed-1440.png");
            Server.FailOnNow = false;
            Press(Descendants(page).OfType<Button>().First(button => button.Content as string == "Try again"));
            await Until(() => Items(page).Length >= 8, "Try again reads it");
            var favorites = Server.Favorites.ToArray();
            Server.Favorites.Clear();
            Server.Revision = "rev-none";
            reads.Apply(TvFrameKind.Event, "tv.guide_changed", "rev-none");
            await Until(() => Shows(page, "No favorite channels"), "no favorites says how to mark one");
            await Task.Delay(200);
            await CaptureAsync(s_root, "live-empty-favorites-1440.png");
            foreach (var favorite in favorites) Server.Favorites.Add(favorite);
            Server.NoChannels = true;
            Press(ByStart(page, "All")!);
            Server.Revision = "rev-empty";
            reads.Apply(TvFrameKind.Event, "tv.guide_changed", "rev-empty");
            await Until(() => Shows(page, "No channels yet"), "a lineup of none says so");
            await Task.Delay(200);
            await CaptureAsync(s_root, "live-empty-lineup-1440.png");
            Server.NoChannels = false;
            Server.Revision = "rev-back";
            reads.Apply(TvFrameKind.Event, "tv.guide_changed", "rev-back");
            await Until(() => Items(page).Length >= 8, "and the channels come back by themselves");
        });

        // ---- narrower windows ---------------------------------------------------------------------------------------
        foreach (var width in new[] { 1100, 800, 560 })
            await Part($"at {width}", async () =>
            {
                var page = Page();
                await ResizeAsync(width, 1000);
                foreach (var layout in new[] { "Cards", "Shelves", "List" })
                {
                    Press(Named<Button>(page, layout));
                    Scroller(page).ChangeView(null, 0, null, true);
                    await Until(() => OnScreen(page).Count >= 2 && OnScreen(page).All(cell => ItemOf(cell) != null && cell.GetType().Name == (layout == "List" ? "LiveChannelRow" : "LiveChannelCard")), $"{layout} fill at {width}");
                    await Task.Delay(700);
                    await CaptureAsync(s_root, $"live-on-now-{layout.ToLowerInvariant()}-{(width == 560 ? "narrow-" : "")}{width}.png");
                    Check(Unclipped(page), $"no text runs out of its card or row in {layout} at {width}");
                    Check(Descendants(page).OfType<Button>().Where(Visible).All(button => Bounds(button, page) is var at && (at.Right <= page.ActualWidth + 1 && at.Left >= -1 || InRail(button))), $"every control is inside the page in {layout} at {width}");
                }
                if (width != 560) return;
                Press(Named<Button>(page, "Details of The Glass Horizon (2024)"));
                await Until(() => Overlay() is { IsLoaded: true } sheet && Shows(sheet, "After The Glass Horizon (2024)"), "the details at a phone's width");
                await Task.Delay(700);
                await CaptureAsync(Overlay()!, "live-details-narrow-560.png");
                await CloseOverlayAsync();
                Press(Named<Button>(page, "Collections and groups"));
                await Until(() => Overlay() is { IsLoaded: true } open && Shows(open, "Movies tonight"), "the picker at a phone's width");
                await Task.Delay(400);
                await CaptureAsync(Overlay()!, "live-picker-narrow-560.png");
                await CloseOverlayAsync();
                var header = (Button)s_root.FindName("MobileLiveButton");
                Check(header.Visibility == Visibility.Collapsed, "the narrow header has no Live button on the Live page itself");
                navigation.Navigate<Page>();
                await Until(() => header.Visibility == Visibility.Visible, "and has one everywhere else");
                await Task.Delay(300);
                await CaptureAsync((FrameworkElement)s_root.FindName("MobileShellHeader"), "live-narrow-header-560.png");
                Press(header);
                await Until(() => navigation.Frame?.Content is LivePage page2 && Items(page2).Length > 0, "which opens it");
            });

        await Part("large text", async () =>
        {
            await ResizeAsync(1440, 1000);
            navigation.Navigate<Page>();
            var prefs = settings.Load();
            prefs.UiTextScale = "x-large";
            settings.Save(prefs);
            try
            {
                live.Open(null, null);
                await Until(() => Items(Page()).Length > 0, "the page opens at the largest text");
                foreach (var layout in new[] { "Cards", "List" })
                {
                    Press(Named<Button>(Page(), layout));
                    await Until(() => OnScreen(Page()).Count >= 3 && OnScreen(Page()).All(cell => ItemOf(cell) != null), layout + " fill at the largest text");
                    await Task.Delay(700);
                    await CaptureAsync(s_root, $"live-on-now-{layout.ToLowerInvariant()}-large-text-1440.png");
                    Check(Unclipped(Page()), $"no text runs out of its card or row in {layout} at the largest text");
                }
            }
            finally
            {
                prefs.UiTextScale = "default";
                settings.Save(prefs);
            }
            navigation.Navigate<Page>();
        });

        // ---- beside the picture ------------------------------------------------------------------------------------
        await Part("dock", async () =>
        {
            using (var guide = live.CreateDock("ch-6", null))
            {
                var place = (Page)navigation.Frame!.Content;
                place.Content = new Border { Width = 900, Height = 600, Child = (FrameworkElement)guide.View, Background = (Brush)Application.Current.Resources["AppBackgroundBrush"], HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
                await Until(() => GuideCells((FrameworkElement)guide.View).Count >= 15 && ByStart((FrameworkElement)guide.View, "Details of Rivers of the North") != null, "the dock opens on the Full Guide, at the channel on the picture");
                await Task.Delay(700);
                await CaptureAsync((FrameworkElement)place.Content, "live-guide-docked.png");
                Check(guide.TryHandleKey(0x22), "Page Down is the docked guide's");
                place.Content = null;
            }
            using var dock = live.CreateDock("ch-6", "show=favorites&view=on-now");
            var host = (Page)navigation.Frame!.Content;
            host.Content = new Border { Width = 900, Height = 600, Child = (FrameworkElement)dock.View, Background = (Brush)Application.Current.Resources["AppBackgroundBrush"], HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            var view = (FrameworkElement)dock.View;
            await Until(() => Items(view).Length > 0 && Shows(view, "Planet Docs") && Shows(view, "Rivers of the North"), "the dock shows the channels, and the one on the picture first");
            Check(dock.Browse == "show=favorites&view=on-now", "at the address it was given: " + dock.Browse);
            await Task.Delay(500);
            await CaptureAsync((FrameworkElement)host.Content, "live-dock-900.png");
            Check(dock.TryHandleKey(0x22), "Page Down is the dock's");
            await Until(() => Scroller(view).VerticalOffset > 100, "and scrolls the channels");
            Check(dock.TryHandleKey(0x31) && Descendants(view).OfType<TextBox>().First().Text == "1", "a digit goes to the search");
            Check(!dock.TryHandleKey(0x41), "a letter is not the dock's");
            host.Content = null;
        });

        // ---- turned off --------------------------------------------------------------------------------------------
        await Part("turned off", async () =>
        {
            live.Open(null, null);
            await Until(() => Items(Page()).Length > 0, "the page is open");
            Server.Mode = "disabled";
            await capability.GetFreshAsync();
            await Until(() => Shows(Page(), "Live isn\u2019t available") && entry.Visibility == Visibility.Collapsed, "turned off while it is open, the page says so and the entry goes");
            await Task.Delay(200);
            await CaptureAsync(s_root, "live-unavailable-1440.png");
            Server.Mode = "available";
            await capability.GetFreshAsync();
            await Until(() => Items(Page()).Length > 0 && entry.Visibility == Visibility.Visible, "and both come back without a restart");
        });

        await Part("reconnect", async () =>
        {
            var page = Page();
            reads.Apply(TvFrameKind.Snapshot, null, Server.Revision);
            Press(Named<Button>(page, "List"));
            var box = Descendants(page).OfType<TextBox>().First();
            box.Text = "news";
            var type = Named<Button>(page, "Program type");
            Press(type);
            await Until(() => Popups().Any(popup => popup.Child is MenuFlyoutPresenter { IsLoaded: true }), "the types open for the search");
            var menu = (MenuFlyoutPresenter)Popups().First(popup => popup.Child is MenuFlyoutPresenter).Child;
            var news = Descendants(menu).OfType<MenuFlyoutItem>().Single(item => item.Text == "News");
            ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(news).GetPattern(PatternInterface.Invoke)).Invoke();
            var scroll = Scroller(page);
            await Until(() => Shows(type, "News") && scroll.ScrollableHeight > 100 && Items(page) is { Length: > 0 } items
                && items.All(item => item.Channel.Name.Contains("News", StringComparison.Ordinal)), "the filtered list fills");
            scroll.ChangeView(null, 100, null, true);
            await Until(() => Math.Abs(scroll.VerticalOffset - 100) < 1, "the filtered list is scrolled");

            var events = provider.GetRequiredService<EventChannelClient>();
            var catchUp = (Action<ApiRequestContext>)typeof(EventChannelClient).GetField(nameof(EventChannelClient.ReadCatchUpRequested), Any)!.GetValue(events)!;
            var playback = provider.GetRequiredService<PlayerService>();
            var hydration = typeof(MainWindow).GetField("_shellHydrationCts", Any)!;
            foreach (var covered in new[] { false, true })
            {
                var before = hydration.GetValue(window);
                try
                {
                    if (covered) playback.SetState(PlayerState.Expanded);
                    Check(client.TryInvalidateAccessContext(client.CaptureContext(), out var context, transportCatchUp: true), "the reconnect advances the read generation");
                    catchUp(context);
                    reads.Apply(TvFrameKind.Snapshot, null, Server.Revision);
                    if (covered)
                        await Until(() => typeof(MainWindow).GetField("_pendingDetailCatchUp", Any)!.GetValue(window) is true, "playback defers catch-up");
                }
                finally { if (covered) playback.SetState(PlayerState.Idle); }
                await Until(() => !ReferenceEquals(before, hydration.GetValue(window)), "the shell refreshes after reconnect");
                Check(ReferenceEquals(Page(), page) && box.Text == "news" && Shows(type, "News") && Math.Abs(scroll.VerticalOffset - 100) < 1,
                    $"reconnect keeps the Live page, search, type and scroll (covered: {covered})");
            }
        });

        if (Failures.Count > 0) throw new InvalidOperationException($"{Failures.Count} checks of the Live page failed; the first: {Failures[0]}");
    }

    // ---- what the page holds --------------------------------------------------------------------------------------

    private static List<FrameworkElement> Cells(FrameworkElement root) => Descendants(root).OfType<FrameworkElement>().Where(node => node.GetType().Name is "LiveChannelCard" or "LiveChannelRow" && Visible(node)).ToList();
    private static TvOnNowItem? ItemOf(FrameworkElement cell) => (TvOnNowItem?)cell.GetType().GetProperty("Item", Any)!.GetValue(cell);
    private static TvOnNowItem[] Items(FrameworkElement root) => Cells(root).Select(ItemOf).OfType<TvOnNowItem>().ToArray();
    private static FrameworkElement CellOf(FrameworkElement root, string channelId) => Cells(root).First(cell => ItemOf(cell)?.Channel.Id == channelId);
    private static int Pictures(FrameworkElement root) => Cells(root).SelectMany(Descendants).OfType<Image>().Count(image => image.Source != null && image.ActualWidth > 150 && image.Opacity > 0);
    private static List<FrameworkElement> GuideCells(FrameworkElement root) => Descendants(root).OfType<FrameworkElement>().Where(node => node.GetType().Name == "GuideCellShape" && Visible(node)).ToList();
    private static ScrollViewer Scroller(FrameworkElement root) => Descendants(root).OfType<ScrollViewer>().First();
    private static bool InRail(DependencyObject? node)
    {
        for (; node != null; node = VisualTreeHelper.GetParent(node)) if (node.GetType().Name == "CarouselRail") return true;
        return false;
    }

    private static List<FrameworkElement> OnScreen(FrameworkElement root)
    {
        var scroller = Scroller(root);
        return Cells(root).Where(cell => Bounds(cell, scroller) is var at && at.Bottom > 4 && at.Top < scroller.ActualHeight - 4 && at.Right > 4 && at.Left < scroller.ActualWidth - 4).ToList();
    }

    /// <summary>The page's main regions, by where each starts and how large it is.</summary>
    private static Dictionary<string, Rect> Regions(FrameworkElement page)
    {
        var regions = new Dictionary<string, Rect>();
        void Add(string name, FrameworkElement? element) { if (element != null && Visible(element)) regions[name] = Bounds(element, page); }
        Add("the title", Descendants(page).OfType<TextBlock>().FirstOrDefault(text => text.Text == "Live"));
        Add("the zone", ByStart(page, "Times in "));
        Add("the search", Descendants(page).OfType<TextBox>().FirstOrDefault());
        Add("All", ByStart(page, "All"));
        Add("the type filter", ByStart(page, "Program type"));
        Add("the picker", ByStart(page, "Collections and groups"));
        Add("Manage collections", ByStart(page, "Manage collections"));
        Add("the layouts", ByStart(page, "Cards"));
        Add("Continue watching", Descendants(page).OfType<FrameworkElement>().FirstOrDefault(node => node.GetType().Name == "ContinueLivePanel"));
        var cells = Cells(page).OrderBy(cell => Bounds(cell, page).Top).ThenBy(cell => Bounds(cell, page).Left).ToList();
        for (var at = 0; at < Math.Min(8, cells.Count); at++) Add($"card {at + 1}", cells[at]);
        return regions;
    }

    /// <summary>Whether every text of a card or a row ends inside it. A line cut with an ellipsis does.</summary>
    private static bool Unclipped(FrameworkElement root)
    {
        var good = true;
        foreach (var cell in OnScreen(root))
            foreach (var text in Descendants(cell).OfType<TextBlock>().Where(text => Visible(text) && text.Text.Length > 0))
            {
                var at = Bounds(text, cell);
                if (at.Bottom <= cell.ActualHeight + .75 && at.Right <= cell.ActualWidth + .75 && at.Left >= -.75) continue;
                good = false;
                Program.Log($"INFO: \"{text.Text}\" at {Say(at)} runs out of its {cell.GetType().Name} of {cell.ActualWidth:0}x{cell.ActualHeight:0} ({ItemOf(cell)?.Channel.Id})");
            }
        return good;
    }

    // ---- overlays ------------------------------------------------------------------------------------------------

    private static IReadOnlyList<Popup> Popups() => VisualTreeHelper.GetOpenPopupsForXamlRoot(s_root.XamlRoot);
    /// <summary>The scrim of the dialog or sheet that is open.</summary>
    private static FrameworkElement? Overlay() => Popups().Select(popup => popup.Child).OfType<FrameworkElement>().FirstOrDefault(child => child.GetType().Name == "DialogRoot");
    private static FrameworkElement? Surface() => (Overlay() as Panel)?.Children.OfType<FrameworkElement>().FirstOrDefault();

    private static async Task CloseOverlayAsync()
    {
        if (Overlay() is not { } open) return;
        Press(Named<Button>(open, "Close"));
        await Until(() => Overlay() == null, "the dialog closes");
    }

    // ---- helpers --------------------------------------------------------------------------------------------------

    private static async Task Part(string name, Func<Task> run)
    {
        try
        {
            await run();
            Program.Log("INFO: live page, " + name + ": done.");
        }
        catch (Exception error)
        {
            Failures.Add(name + ": " + error.Message);
            Program.Log($"FAIL: live page, {name}: {error.GetType().Name}: {error.Message}\n{error.StackTrace}");
            try { await CaptureAsync(s_root, "failed-" + name.Replace(' ', '-').Replace(',', '-') + ".png"); if (Overlay() is { } open) { await CaptureAsync(open, "failed-" + name.Replace(' ', '-') + "-dialog.png"); await CloseOverlayAsync(); } }
            catch (Exception second) { Program.Log("INFO: no capture: " + second.Message); }
            (Server.FailOnNow, Server.RefuseSearch, Server.NoChannels, Server.FailWrites) = (false, false, false, false);
            Server.FailGuide = static (_, _) => false;
            Server.Hold?.TrySetResult();
            Server.Hold = null;
        }
    }

    private static void Check(bool ok, string what)
    {
        Program.Log((ok ? "PASS: " : "FAIL: ") + what);
        if (!ok) Failures.Add(what);
    }

    private static async Task Until(Func<bool> ready, string what, int seconds = 12)
    {
        for (var attempt = 0; attempt < seconds * 40; attempt++)
        {
            await Task.Delay(25);
            if (!ready()) continue;
            Program.Log("PASS: " + what);
            return;
        }
        throw new InvalidOperationException("did not come: " + what);
    }

    private static async Task ResizeAsync(int width, int height)
    {
        var scale = s_root.XamlRoot?.RasterizationScale ?? 1;
        s_window.AppWindow.ResizeClient(new((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
        await Until(() => Math.Abs(s_root.ActualWidth - width) < 2, $"the window is {width} wide");
        await Task.Delay(400);
    }

    /// <summary>
    /// The channels on screen whose chip over the picture is not drawn in full white. A brush that spoils what is drawn after it shows
    /// only in the pixels: every element still says that it is opaque.
    /// </summary>
    private static async Task<string[]> FaintAsync(FrameworkElement root)
    {
        var faint = new List<string>();
        foreach (var cell in OnScreen(root).Where(cell => Bounds(cell, Scroller(root)).Top >= 0))
        {
            if (Descendants(cell).OfType<TextBlock>().FirstOrDefault(text => Visible(text) && text.Foreground is SolidColorBrush { Color: { R: 255, G: 255, B: 255 } }) is not { } chip) continue;
            var picture = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await picture.RenderAsync(cell);
            var pixels = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await picture.GetPixelsAsync());
            var (scale, at, brightest) = (picture.PixelWidth / cell.ActualWidth, Bounds(chip, cell), 0);
            for (var y = (int)(at.Top * scale); y < Math.Min(picture.PixelHeight, at.Bottom * scale); y++)
                for (var x = (int)(at.Left * scale); x < Math.Min(picture.PixelWidth, at.Right * scale); x++) brightest = Math.Max(brightest, pixels[(y * picture.PixelWidth + x) * 4 + 1]);
            if (brightest < 230) faint.Add($"{ItemOf(cell)?.Channel.Id} \"{chip.Text}\" {brightest}");
        }
        return [.. faint];
    }

    private static Task CaptureAsync(FrameworkElement element, string name) => MediaParityNativeFixture.CaptureAsync(element, name);

    private static void Press(Button button)
    {
        if (!button.IsEnabled) throw new InvalidOperationException("The button is disabled: " + AutomationProperties.GetName(button));
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static T Named<T>(FrameworkElement root, string name) where T : FrameworkElement
        => Descendants(root).OfType<T>().FirstOrDefault(element => AutomationProperties.GetName(element) == name && Visible(element)) ?? throw new InvalidOperationException($"There is no {typeof(T).Name} named \"{name}\".");

    private static Button? ByStart(FrameworkElement root, string name)
        => Descendants(root).OfType<Button>().FirstOrDefault(button => AutomationProperties.GetName(button).StartsWith(name, StringComparison.Ordinal) && Visible(button));

    private static bool Shows(FrameworkElement root, string words) => Descendants(root).OfType<TextBlock>().Any(text => (text.Text == words || text.Text.EndsWith(" " + words, StringComparison.Ordinal)) && Visible(text))
        || Descendants(root).OfType<Button>().Any(button => button.Content as string == words && Visible(button));

    private static bool Visible(FrameworkElement element)
    {
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
        for (DependencyObject? node = element; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }

    private static Rect Bounds(FrameworkElement element, UIElement within) => element.TransformToVisual(within).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
    private static bool Near(Rect a, Rect b) => Math.Abs(a.X - b.X) < 1 && Math.Abs(a.Y - b.Y) < 1 && Math.Abs(a.Width - b.Width) < 1 && Math.Abs(a.Height - b.Height) < 1;
    private static string Say(Rect at) => $"({at.X:0.#}, {at.Y:0.#}) {at.Width:0.#}x{at.Height:0.#}";

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var at = 0; at < VisualTreeHelper.GetChildrenCount(root); at++)
        {
            var child = VisualTreeHelper.GetChild(root, at);
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }
}
