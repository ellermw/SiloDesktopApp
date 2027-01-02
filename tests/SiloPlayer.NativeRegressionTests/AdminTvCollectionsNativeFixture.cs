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
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using SiloPlayer.Views.Admin.Tv;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

/// <summary>
/// Live > Channel collections, the list and the page of one, through its production registration, the real Admin shell and its nested Frame, against a
/// made-up lineup of 150 channels. It shows every state of the page and its dialogs at 1440 and on narrow windows, checks that the regions keep their
/// places from the placeholders to what is loaded, and drives making, ordering, adding, leaving out, granting, saving, a conflict and deleting. It never
/// takes the mouse: buttons are pressed through automation, keys are posted to the window, and a drag is moved through the page's own methods.
/// Groups report independently. Dispatch SILO_NATIVE_TEST_ONLY=admin-tv-collections.
/// </summary>
internal static partial class AdminTvCollectionsNativeFixture
{
    private const string ListPage = "/admin/live/collections", Evening = ListPage + "/c2";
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
    /// <summary>What is captured when a group fails.</summary>
    private static FrameworkElement? Screen;

    private static async Task Step(string name, Func<Task> body)
    {
        Program.Log("GROUP: " + name);
        try { await body(); return; }
        catch (Exception error)
        {
            if (Screen != null) try { await CaptureAsync(Screen, "failed-" + Failures.Count + ".png"); } catch (Exception) { }
            Check(false, name + " threw " + error.GetType().Name + ": " + error.Message + " " + error.StackTrace?.Split('\n').Skip(1).FirstOrDefault()?.Trim());
        }
        try { if (Recover != null) await Recover(); }
        catch (Exception error) { Program.Log("INFO: not recovered: " + error.Message); }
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

        // A new one has kept nothing: what is opened with it is read from the server.
        ServiceProvider Build() => new ServiceCollection().AddSingleton(client).AddSingleton(http).AddSingleton(auth).AddSingleton(authority).AddSingleton(monitor).AddSingleton(store)
            .AddSingleton(navigation).AddSingleton(toasts).AddSingleton(images).AddSingleton(new SettingsService(Program.ResultDirectory))
            .AddSingleton(new AdminTvChannelsRealtime(realtime)).AddAdminTvCollections().BuildServiceProvider();

        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousServices = field.GetValue(null);
        var previousContent = window.Content;
        var outer = new Frame();
        var toastHost = new ToastContainer();
        var root = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        root.Children.Add(outer);
        root.Children.Add(new Border { Child = toastHost });
        AdminShellPage shell = null!;
        AdminTvCollectionsPage page = null!;
        var services = Build();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        try
        {
            window.Content = Screen = root;
            navigation.Frame = outer;
            toasts.Register(toastHost, window.DispatcherQueue);
            field.SetValue(null, services);
            await SizeAsync(1440);

            Frame Inner() => (Frame)Field(shell, "_frame")!;
            AdminTvCollectionEditorController Editor() => page.Editor!;
            ScrollViewer Scroll() => (ScrollViewer)Field(page, "_scroll")!;
            T Part<T>(string name) where T : class => (T)Field(page, name)!;
            FrameworkElement Card(string name) => (FrameworkElement)Property(Field(page, name)!, "Root")!;
            FrameworkElement[] OwnRows() => [.. ((System.Collections.IEnumerable)Property(Field(page, "_own")!, "Rows")!).Cast<FrameworkElement>()];
            List<string> OwnIds() => [.. OwnRows().Select(row => AutomationProperties.GetAutomationId(row).Replace("TvCollectionOwn_", ""))];
            // What the page holds is read, and is on screen.
            bool Settled() => page.IsDrawn && page.Editor is { State: AdminTvCollectionState.Ready, IsBusy: false, GrantsLoading: false, Preview.IsReading: false, Own.Settled: true, LeftOut.Settled: true } editor
                && OwnRows().Length == (editor.Own.Failed ? 0 : editor.Own.Rows.Count) && OwnRows().All(row => row.IsLoaded) && Field(page, "_queued") is false;

            async Task SizeAsync(int width, int height = 900)
            {
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height));
                await Until(() => root.XamlRoot != null && Math.Abs(root.XamlRoot.Size.Width * root.XamlRoot.RasterizationScale - width) < 2 && Math.Abs(root.ActualWidth - root.XamlRoot.Size.Width) < 1
                    && Math.Abs(root.XamlRoot.Size.Height * root.XamlRoot.RasterizationScale - height) < 2, "window of " + width);
                await Task.Delay(200);
            }

            async Task OpenAsync(string href, bool drawn = true, bool cold = false)
            {
                if (outer.Content is AdminShellPage) { outer.Navigate(typeof(Page)); await Until(() => outer.Content is not AdminShellPage, "the shell to be left"); }
                if (cold) field.SetValue(null, services = Build());
                Check(AdminShellPage.TryOpenHref(href) is { OpensRoute: true }, href + " opens in the Admin shell");
                await Until(() => outer.Content is AdminShellPage, "shell");
                shell = (AdminShellPage)outer.Content;
                await FollowAsync();
                if (!drawn) return;
                if (href == ListPage) await Until(() => page is { IsDrawn: true, List.Rows: not null }, "the list");
                else await Until(Settled, "the page of " + href);
                await Task.Delay(120);
            }

            // The page that is on screen now.
            async Task FollowAsync()
            {
                await Until(() => Inner().Content is AdminTvCollectionsPage { IsLoaded: true }, "page");
                page = (AdminTvCollectionsPage)Inner().Content;
            }

            async Task ScrollAsync(double offset)
            {
                Scroll().UpdateLayout();
                offset = Math.Min(offset, Scroll().ScrollableHeight);
                Scroll().ChangeView(null, offset, null, true);
                await Until(() => Math.Abs(Scroll().VerticalOffset - offset) < 1, "scrolled to " + offset);
                await Task.Delay(150);
            }

            // So that the part starts under what stays at the top.
            Task ScrollToAsync(FrameworkElement part, double under = 160) => ScrollAsync(Math.Max(0, Bounds(part, Part<FrameworkElement>("_body")).Y - under));

            // A press of the key on what has the keyboard, posted to this process's own window.
            async Task KeyAsync(int key, Func<bool> took, string what)
            {
                if (GetAncestor(GetFocus(), 2) != hwnd) SetActiveWindow(hwnd);
                await Until(() => GetAncestor(GetFocus(), 2) == hwnd, "the window to take keys");
                var target = GetFocus();
                PostMessageW(target, 0x0100, key, 1);
                PostMessageW(target, 0x0101, key, unchecked((nint)0xC0000001u));
                await Until(took, what, 4000);
            }

            Recover = async () =>
            {
                (server.Hold, server.Intercept, server.HasLivePart, server.Mode) = (_ => null, _ => null, true, "restricted");
                (server.Lineup, server.Collections) = (Server.FreshLineup(), Server.FreshCollections());
                page?.List?.CloseCreating();
                page?.Editor?.CloseAdd();
                page?.Editor?.CloseDelete();
                page?.Editor?.Discard();
                (page == null ? null : Field(page, "_menu") as Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase)?.Hide();
                await Task.Delay(400);
                if (OpenDialog(root) is { } left) { Program.Log("INFO: left open: " + string.Join(" | ", Texts(left).Take(20))); left.Hide(); }
                await Task.Delay(500);
            };

            await Step("a server without Live TV administration", async () =>
            {
                server.HasTv = false;
                using (var lease = authority.Capture()) await services.GetRequiredService<AdminTvAvailability>().ProbeAsync(lease);
                Check(services.GetRequiredService<AdminTvAvailability>().Current == false && !AdminShellPage.CanOpenHref(ListPage), "a server that answers 404 has no Channel collections page");
                server.HasTv = true;
                field.SetValue(null, services = Build());
            });

            // --- The list ---------------------------------------------------------------------------------------------------------
            foreach (var width in new[] { 1440, 1100, 700, 420 })
                await Step("placeholders to list at " + width, async () =>
                {
                    await SizeAsync(width);
                    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    server.Hold = asked => asked.Op == "GET " + Server.Tv + "collections" ? hold.Task : null;
                    await OpenAsync(ListPage, drawn: false, cold: true);
                    await Task.Delay(300);
                    var panel = Part<FrameworkElement>("_collectionsPanel");
                    var (before, button) = (Bounds(panel, page), Bounds(Find<Button>(page, "TvCollectionsNew")!, page));
                    var row = Tree(panel).OfType<Button>().First().ActualHeight;
                    Check(!page.IsDrawn && Find<Button>(page, "TvCollection_c1") == null, width + ": placeholders stand while the list is read");
                    await CaptureAsync(root, $"admin-tv-collections-loading-{width}.png");
                    hold.SetResult();
                    server.Hold = _ => null;
                    await Until(() => page.IsDrawn && Find<Button>(page, "TvCollection_c5") is { ActualHeight: > 0 }, "the list");
                    await Task.Delay(120);
                    var after = Bounds(panel, page);
                    Check(Math.Abs(after.X - before.X) + Math.Abs(after.Y - before.Y) + Math.Abs(after.Width - before.Width) < 1.5, $"{width}: the list keeps its place ({before} -> {after})");
                    Check(Near(Bounds(Find<Button>(page, "TvCollectionsNew")!, page), button), width + ": New collection keeps its place");
                    var loaded = Tree(panel).OfType<Button>().First().ActualHeight;
                    Check(Math.Abs(loaded - row) < 1.5, $"{width}: a row is as high as its placeholder ({row} -> {loaded})");
                    Check(Tree(panel).OfType<Button>().All(view => view.ActualWidth <= panel.ActualWidth), width + ": no row is wider than the list");
                    var texts = Texts(page);
                    var guideLabel = panel.ActualWidth >= 768 ? "Granted profiles only" : "Guide filter for granted profiles only";
                    Check(new[] { "8 channels", guideLabel, "2 profiles granted", "0 profiles granted", "Group missing", "Source deleted", "Synced from Local", "By channel number", "By name", "Manual order", "0 channels" }.All(texts.Contains),
                        width + ": every collection says how much it holds, who sees it, its order and its sync");
                    await CaptureAsync(root, $"admin-tv-collections-list-{width}.png");
                    var grip = Find<FrameworkElement>(page, "TvCollectionMove_c1")!;
                    Check(grip.ActualWidth > 0 && AutomationProperties.GetName(grip) == "Reorder Kids", $"{width}: the collection has a named move handle");
                    if (width == 420)
                    {
                        var first = ((System.Collections.IEnumerable)Property(Field(page, "_collections")!, "Rows")!).Cast<FrameworkElement>().First();
                        bool Key(Windows.System.VirtualKey key) => Call(page, "CollectionKey", first, key) is true;
                        var beforeDrop = server.Requests.Count;
                        Check(Key(Windows.System.VirtualKey.Space) && Key(Windows.System.VirtualKey.Down) && Key(Windows.System.VirtualKey.Escape)
                            && !server.Requests.Skip(beforeDrop).Any(r => r.Op.Contains("collection-order")), "cancel does not write an order");
                        Check(grip.Focus(FocusState.Keyboard), "the move handle takes keyboard focus");
                        await KeyAsync(0x0D, () => Field(page, "_move") != null, "Enter picks up the collection");
                        await KeyAsync(0x28, () => Field(page, "_move") is { } move && Field(move, "Over") is 1, "Down moves it one place");
                        var orderHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        server.Hold = asked => asked.Op == "GET " + Server.Tv + "collection-order" ? orderHold.Task : null;
                        try
                        {
                            await KeyAsync(0x20, () => page.List!.SavingOrder && AutomationProperties.GetAutomationId(grip) == "TvCollectionMove_c2",
                                "Space drops the collection and draws the pending order");
                            Check(ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), grip), "saving does not displace keyboard focus");
                        }
                        finally { server.Hold = _ => null; orderHold.TrySetResult(); }
                        await Until(() => page.List is { SavingOrder: false } list && list.Rows?[0].Id == "c2" && server.Collections[0].Id == "c2", "saved order reloads");
                        await Until(() => FocusedId(root) == "TvCollectionMove_c1", "keyboard focus follows the moved collection");
                        Check(server.Requests.Skip(beforeDrop).Count(r => r.Op.StartsWith("PUT ") && r.Op.EndsWith("collection-order")) == 1,
                            "one guarded write moves the collection");

                        // Changed runs after the new order arrives but before the queued redraw rebinds the first grip.
                        var refreshed = page.List!;
                        bool? stalePickup = null;
                        void PickBeforeDraw()
                        {
                            if (refreshed.Rows?[0].Id == "c1" && AutomationProperties.GetAutomationId(grip) == "TvCollectionMove_c2")
                                stalePickup = Key(Windows.System.VirtualKey.Space);
                        }
                        server.Collections = Server.FreshCollections();
                        refreshed.Changed += PickBeforeDraw;
                        try { await refreshed.RetryAsync(); }
                        finally { refreshed.Changed -= PickBeforeDraw; }
                        Check(stalePickup == false, "a same-size refresh cannot pick up a different collection before redraw");
                    }
                });

            await Step("the list in place, failed and empty", async () =>
            {
                await SizeAsync(1440);
                await OpenAsync(ListPage);
                var row = Find<Button>(page, "TvCollection_c1")!;
                row.Focus(FocusState.Programmatic);
                server.Collections[0].Name = "Kids and cartoons";
                realtime.RaiseCollections();
                await Until(() => Texts(page).Contains("Kids and cartoons"), "the renamed collection");
                Check(ReferenceEquals(Find<Button>(page, "TvCollection_c1"), row) && ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), row), "news changes the row in place and keeps the keyboard");
                server.Collections[0].Name = "Kids";
                server.Intercept = asked => asked.Op == "GET " + Server.Tv + "collections" ? Server.Problem(503, "unavailable", "The lineup is being rebuilt.") : null;
                await OpenAsync(ListPage, drawn: false, cold: true);
                await Until(() => IsShown(Find<Button>(page, "TvCollectionsFailedRetry")), "a list that could not be read");
                Check(Texts(page).Contains("Could not load collections."), "it says so");
                await CaptureAsync(root, "admin-tv-collections-failed-1440.png");
                server.Intercept = _ => null;
                await Click(Find<Button>(page, "TvCollectionsFailedRetry"));
                await Until(() => Find<Button>(page, "TvCollection_c5") is { ActualHeight: > 0 }, "Retry reads it");
                server.Collections = [];
                foreach (var width in new[] { 1440, 420 })
                {
                    await SizeAsync(width);
                    await OpenAsync(ListPage, cold: true);
                    Check(IsShown(Find<TextBlock>(page, "TvCollectionsEmpty")), width + ": an empty list says so");
                    await CaptureAsync(root, $"admin-tv-collections-empty-{width}.png");
                }
                server.Collections = Server.FreshCollections();
            });

            // --- Making one -----------------------------------------------------------------------------------------------------------
            await Step("a new collection by hand", async () =>
            {
                await SizeAsync(1440);
                await OpenAsync(ListPage, cold: true);
                await Click(Find<Button>(page, "TvCollectionsNew"));
                var dialog = await DialogAsync(root, "TvCollectionsChooseDialog");
                Check(Find<Button>(dialog, "TvCollectionsFromGroup") is { IsEnabled: true, Visibility: Visibility.Visible }, "a source group is offered while there is a source");
                await CaptureAsync(Ground(dialog), "admin-tv-collections-choose.png");
                await Click(Find<Button>(dialog, "TvCollectionsManual"), reveal: false);
                dialog = await DialogAsync(root, "TvCollectionsCreateDialog");
                await CaptureAsync(Ground(dialog), "admin-tv-collections-create.png");
                await Click(Find<Button>(dialog, "TvCollectionsCreateSubmit"), reveal: false);
                await Until(() => Texts(dialog).Contains("Enter a name."), "a name is asked for");
                await CaptureAsync(Ground(dialog), "admin-tv-collections-create-error.png");
                Find<TextBox>(dialog, "TvCollectionsCreateName")!.Text = "Taken";
                await Until(() => page.List!.Creating!.Name == "Taken", "the name");
                await Click(Find<Button>(dialog, "TvCollectionsCreateSubmit"), reveal: false);
                await Until(() => Texts(dialog).Any(text => text.StartsWith("Collection limit reached")), "the limit of 200 in words");
                Find<TextBox>(dialog, "TvCollectionsCreateName")!.Text = "Late night";
                Select(Find<RadioButton>(dialog, "TvCollectionsCreate_grantedOnly")!);
                await Until(() => page.List!.Creating is { Name: "Late night", Everyone: false }, "who sees it");
                await Click(Find<Button>(dialog, "TvCollectionsCreateSubmit"), reveal: false);
                await Until(() => OpenDialog(root) == null && Inner().Content is AdminTvCollectionsPage { Editor: not null }, "its page");
                await FollowAsync();
                await Until(Settled, "the page of the new collection");
                Check(server.Collections[^1] is { Name: "Late night", Visible: false } && Texts(page).Contains("Late night"), "it is made hidden, and its page opens");
                Check(IsShown(Find<Button>(page, "TvCollectionAddFirst")) && !IsShown(Find<Button>(page, "TvCollectionAdd")), "an empty one offers to add in the middle, not in the head");
                await CaptureAsync(root, "admin-tv-collections-page-empty-1440.png");
                await Click(Find<Button>(page, "TvCollectionBack"));
                await Until(() => Inner().Content is AdminTvCollectionsPage { List: not null }, "back at the list");
                await FollowAsync();
                Check(Texts(page).Contains("Late night"), "the list has it at once");
            });

            await Step("a new collection of a source group", async () =>
            {
                await Click(Find<Button>(page, "TvCollectionsNew"));
                var dialog = await DialogAsync(root, "TvCollectionsChooseDialog");
                await Click(Find<Button>(dialog, "TvCollectionsFromGroup"), reveal: false);
                dialog = await DialogAsync(root, "TvCollectionsPickDialog");
                Check(!Find<Button>(dialog, "TvCollectionsPickGroup")!.IsEnabled && !Find<Button>(dialog, "TvCollectionsPickContinue")!.IsEnabled, "the group waits for a source");
                await Click(Find<Button>(dialog, "TvCollectionsPickSource"), reveal: false);
                await Until(() => PopupFind<Button>(root, "TvCollectionsOption_Harbour playlist") is { ActualHeight: > 0 }, "the sources");
                await Click(PopupFind<Button>(root, "TvCollectionsOption_Harbour playlist"), reveal: false);
                await Until(() => page.List!.Creating!.Source?.Id == "src-1" && page.List.Creating.Groups.Rows != null && Find<Button>(dialog, "TvCollectionsPickGroup")!.IsEnabled, "its groups");
                await Task.Delay(300);
                await Click(Find<Button>(dialog, "TvCollectionsPickGroup"), reveal: false);
                await Until(() => PopupFind<Button>(root, "TvCollectionsOption_News") is { ActualHeight: > 0 } && IsShown(PopupFind<Button>(root, "TvCollectionsPickGroupMore")), "the groups, and more of them");
                await CapturePopupAsync(root, "admin-tv-collections-pick-groups.png");
                await Click(PopupFind<Button>(root, "TvCollectionsOption_News"), reveal: false);
                await Until(() => page.List!.Creating!.Group?.Name == "News" && Find<Button>(dialog, "TvCollectionsPickContinue")!.IsEnabled, "the group");
                await Task.Delay(300);
                await CaptureAsync(Ground(dialog), "admin-tv-collections-pick.png");
                await Click(Find<Button>(dialog, "TvCollectionsPickContinue"), reveal: false);
                dialog = await DialogAsync(root, "TvCollectionsFromGroupDialog");
                Check(Find<TextBox>(dialog, "TvCollectionsCreateName")!.Text == "News", "it is named after the group");
                await CaptureAsync(Ground(dialog), "admin-tv-collections-from-group.png");
                await Click(Find<Button>(dialog, "TvCollectionsCreateSubmit"), reveal: false);
                await Until(() => OpenDialog(root) == null && Inner().Content is AdminTvCollectionsPage { Editor: not null }, "its page");
                await FollowAsync();
                await Until(Settled, "the page of the new collection");
                Check(server.Collections[^1].Groups.Single() == ("src-1", "News", "following") && Texts(page).Contains("Yours first, then by number"), "it follows the group");
                server.HasLivePart = false;
                await OpenAsync(ListPage, cold: true);
                await Click(Find<Button>(page, "TvCollectionsNew"));
                dialog = await DialogAsync(root, "TvCollectionsChooseDialog");
                await Until(() => !IsShown(Find<Button>(dialog, "TvCollectionsFromGroup")), "only channels to choose");
                Check(true, "a server without live channels offers no source group");
                await Click(Find<Button>(dialog, "TvCollectionsChooseCancel"), reveal: false);
                await Until(() => OpenDialog(root) == null, "the question closed");
                server.HasLivePart = true;
                server.Collections = Server.FreshCollections();
            });

            // --- One collection: from its placeholders --------------------------------------------------------------------------------
            foreach (var (width, known) in new[] { (1440, false), (1440, true), (1100, true), (700, true), (420, true) })
                await Step($"placeholders to page at {width}{(known ? ", from the list" : "")}", async () =>
                {
                    await SizeAsync(width);
                    if (known) await OpenAsync(ListPage, cold: true);
                    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var holdChannels = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    server.Hold = asked => asked.Op == "GET " + Server.Tv + "collections/c2" ? hold.Task : asked.Op == "GET " + Server.Tv + "channels" ? holdChannels.Task : null;
                    if (known)
                    {
                        // From its row, as an administrator does.
                        var list = page;
                        await Click(Find<Button>(page, "TvCollection_c2"));
                        await Until(() => !ReferenceEquals(Inner().Content, list), "its page");
                        await FollowAsync();
                    }
                    else await OpenAsync(Evening, drawn: false, cold: true);
                    await Task.Delay(300);
                    Dictionary<string, Rect> Places() => new()
                    {
                        // As wide as what is in it.
                        ["the title's line"] = Bounds((FrameworkElement)VisualTreeHelper.GetParent(Part<FrameworkElement>("_heading")), page) with { Width = 0 }, ["Delete"] = Bounds(Find<Button>(page, "TvCollectionDelete")!, page),
                        ["the details"] = Bounds(Card("_details"), page), ["the name"] = Bounds(Find<TextBox>(page, "TvCollectionName")!, page), ["the preview"] = Bounds(Card("_preview"), page),
                        ["Add"] = Bounds(Find<Button>(page, "TvCollectionAdd")!, page),
                        ["the guide filter"] = Bounds(Find<StackPanel>(page, "TvCollectionGuide")!, page),
                    };
                    void Same(Dictionary<string, Rect> was, string when)
                    {
                        foreach (var (name, now) in Places()) Check(Near(now, was[name]), $"{width}: {name} keeps its place {when} ({was[name]} -> {now})");
                    }
                    var before = Places();
                    var waiting = Part<StackPanel>("_waiting");
                    var ownBefore = known ? Bounds((FrameworkElement)waiting.Children[1], page).Y : 0;
                    Check(!page.IsDrawn, width + ": the placeholders stand while it is read");
                    Check(known == Texts(page).Contains("Evening line-up"), width + (known ? ": the list gives its name at once" : ": nothing is known of it"));
                    await CaptureAsync(root, $"admin-tv-collections-page-loading-{width}{(known ? "" : "-cold")}.png");
                    hold.SetResult();
                    await Until(() => page.IsDrawn, "the collection");
                    await Task.Delay(200);
                    Same(before, "when it is read");
                    if (known)
                    {
                        var own = Bounds(Card("_ownPart"), page).Y;
                        Check(Math.Abs(own - ownBefore) < 1.5, $"{width}: its own channels stand where their placeholders did ({ownBefore} -> {own})");
                    }
                    var height = Card("_contents").ActualHeight;
                    holdChannels.SetResult();
                    server.Hold = _ => null;
                    await Until(Settled, "its channels");
                    await Until(() => Texts(Card("_preview")).Contains("Harbour Drama") || Texts(Card("_preview")).Any(text => text.StartsWith("The long way")), "the preview");
                    await Task.Delay(200);
                    Same(before, "when its channels are named");
                    Check(Math.Abs(Card("_contents").ActualHeight - height) < 1.5, $"{width}: the names of the channels move nothing ({height} -> {Card("_contents").ActualHeight})");
                    Check(Fits(Part<FrameworkElement>("_content")), width + ": nothing is wider than the page");
                    await CaptureAsync(root, $"admin-tv-collections-page-{width}{(known ? "" : "-cold")}.png");
                    if (!known) return;
                    await ScrollToAsync(Card("_contents"), width >= 1024 ? 160 : 24);
                    await CaptureAsync(root, $"admin-tv-collections-contents-{width}.png");
                    await ScrollToAsync(Card("_leftOutPart"), 500);
                    await CaptureAsync(root, $"admin-tv-collections-left-out-{width}.png");
                    var pinned = Find<Border>(page, "TvCollectionPinnedPreview");
                    if (width < 1024) { Check(!IsShown(pinned), width + ": the preview scrolls away"); return; }
                    var (place, first) = (Bounds(pinned!, page), Bounds(Card("_details"), page));
                    Check(IsShown(pinned) && Math.Abs(place.Y - 8) < 1 && Math.Abs(place.X - first.X) < 1 && Math.Abs(place.Width - first.Width) < 1, $"{width}: the preview stays at the top, in the page's column ({place} / {first})");
                    Check(Card("_preview").Opacity == 0, width + ": its place in the page is empty meanwhile");
                    Check(Math.Abs(place.Height - Card("_preview").ActualHeight) < 1, width + ": what stays is as high as its place in the page");
                    await ScrollAsync(0);
                    Check(!IsShown(pinned) && Card("_preview").Opacity == 1, width + ": it goes back into the page");
                });

            // --- What it holds -----------------------------------------------------------------------------------------------------------
            await Step("a synced group", async () =>
            {
                await SizeAsync(1440);
                await OpenAsync(Evening, cold: true);
                await Until(() => Texts(page).Contains("Harbour playlist \u00B7 8 channels \u00B7 1 left out") || Texts(page).Any(text => text.Contains("1 left out")), "what the groups give");
                await ScrollToAsync(Card("_contents"));
                await Click(Find<Button>(page, "TvCollectionGroup_SportsSync"));
                await Until(() => PopupTexts(root).Contains("Show channels"), "the menu");
                Check(PopupTexts(root).Contains("Stop syncing") && !PopupTexts(root).Contains("Open source"), "it can stop; the source's page is not in this build");
                await CapturePopupAsync(root, "admin-tv-collections-sync-menu.png");
                await Click(PopupFind<Button>(root, "TvCollectionGroupMenuToggle"), reveal: false);
                await Until(() => Find<Button>(page, "TvCollectionLeaveOut_ch-11") is { ActualHeight: > 0 } && Texts(page).Contains("Put back"), "its channels");
                await Task.Delay(300);
                Check(Find<Button>(page, "TvCollectionLeaveOut_ch-50") == null, "only the channels in sight have a row");
                await CaptureAsync(root, "admin-tv-collections-group-open-1440.png");
                await Click(Find<Button>(page, "TvCollectionLeaveOut_ch-11"), reveal: false);
                await Until(() => Settled() && Editor().Contents.LeftOut.Contains("ch-11") && Find<Button>(page, "TvCollectionPutBack_ch-11") != null, "one more left out");
                Check(Texts(page).Contains("With your unsaved changes") && IsShown(Find<Border>(page, "TvCollectionSaveBar")), "the preview and the bar say that it is not saved");
                await CaptureAsync(root, "admin-tv-collections-edited-1440.png");
                await Click(Find<Button>(page, "TvCollectionGroupChannelsNext"), reveal: false);
                await Until(() => Find<Button>(page, "TvCollectionLeaveOut_ch-62") is { ActualHeight: > 0 }, "the second page of the group");
                await Click(Find<Button>(page, "TvCollectionPutBack_ch-11"));
                await Until(() => Settled() && !Editor().IsDirty && !IsShown(Find<Border>(page, "TvCollectionSaveBar")), "as it was saved");

                await Click(Find<Button>(page, "TvCollectionGroup_NewsSync"));
                await Until(() => PopupTexts(root).Contains("Stop syncing"), "the menu");
                await Click(PopupFind<Button>(root, "TvCollectionGroupMenuStop"), reveal: false);
                await Until(() => Settled() && Editor().Groups.Count == 2 && Editor().Contents.ChannelIds.Count == 64, "its channels are the collection's own");
                Check(!Editor().Contents.LeftOut.Contains("ch-3") && !Editor().Contents.ChannelIds.Contains("ch-3"), "one that was left out does not come with them");
                await Until(() => ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), Property(Field(page, "_contents")!, "Heading")), "the keyboard on the panel's title");
                await Click(Find<Button>(page, "TvCollectionGroup_RegionalRemove"));
                await Until(() => Settled() && Editor().Groups.Count == 1, "the missing group is gone");
                await Click(Find<Button>(page, "TvCollectionDiscard"), reveal: false);
                await Until(() => Settled() && Editor() is { IsDirty: false, Groups.Count: 3 }, "Discard");
            });

            await Step("ordering its own channels", async () =>
            {
                await ScrollToAsync(OwnRows()[0]);
                Check(!Find<Button>(page, "TvCollectionUp_ch-85")!.IsEnabled && Texts(page).Contains("1 / 2"), "the first has nothing over it, and there are two pages");
                var down = Find<Button>(page, "TvCollectionDown_ch-85")!;
                down.Focus(FocusState.Programmatic);
                await Click(down, reveal: false);
                await Until(() => Settled() && OwnIds()[1] == "ch-85" && FocusedId(root) == "TvCollectionDown_ch-85", "one down, with the keyboard on the same button");
                Check(OwnIds()[0] == "ch-86", "the other took its place");
                await Click(Find<Button>(page, "TvCollectionUp_ch-85"), reveal: false);
                await Until(() => Settled() && !Editor().IsDirty && OwnIds()[0] == "ch-85", "back up");
                await Until(() => FocusedId(root) == "TvCollectionDown_ch-85", "the button that is still on has the keyboard");
                await Click(Find<Button>(page, "TvCollectionDown_ch-134"));
                await Until(() => Settled() && Editor().Own.Page == 1 && OwnIds()[0] == "ch-134", "the last of the page goes on to the next page");
                Check(FocusedId(root) == "TvCollectionDown_ch-134" && OwnRows().Length == 6, "the page turns with it");
                await CaptureAsync(root, "admin-tv-collections-page-two-1440.png");
                await Click(Find<Button>(page, "TvCollectionOwnPrevious"), reveal: false);
                await Until(() => Settled() && Editor().Own.Page == 0 && OwnIds()[0] == "ch-85", "the first page");

                // Dragging by the keyboard.
                await ScrollToAsync(OwnRows()[0]);
                var grip = (Control)Find<FrameworkElement>(page, "TvCollectionGrip_ch-87")!;
                grip.Focus(FocusState.Keyboard);
                await Until(() => FocusedId(root) == "TvCollectionGrip_ch-87", "the grip has the keyboard");
                await KeyAsync(0x20, () => Field(page, "_drag") != null, "picked up by Space");
                await KeyAsync(0x28, () => IsShown(Part<FrameworkElement>("_dropLine")), "the line shows where it would go");
                await KeyAsync(0x28, () => (int)Property(Field(page, "_drag")!, "Over")! == 4, "two places down");
                var (line, over) = (Bounds(Part<FrameworkElement>("_dropLine"), page), Bounds(OwnRows()[4], page));
                Check(Math.Abs(line.Y + 1 - (over.Bottom + 3)) < 1.5, $"the line stands between the rows ({line} / {over})");
                await CaptureAsync(root, "admin-tv-collections-drag-keyboard-1440.png");
                await KeyAsync(0x1B, () => Field(page, "_drag") == null, "Escape");
                Check(OwnIds()[2] == "ch-87" && !IsShown(Part<FrameworkElement>("_dropLine")), "Escape moves nothing");
                await KeyAsync(0x20, () => Field(page, "_drag") != null, "picked up again");
                await KeyAsync(0x28, () => (int)Property(Field(page, "_drag")!, "Over")! == 3, "one place down");
                await KeyAsync(0x20, () => Field(page, "_drag") == null && Settled() && OwnIds()[3] == "ch-87", "dropped by Space");
                await Until(() => FocusedId(root) == "TvCollectionGrip_ch-87", "the keyboard stays with it");

                // Dragging by the pointer, moved through the page's own methods: no real mouse is taken.
                var row = OwnRows()[0];
                var pressed = Bounds((FrameworkElement)Property(row, "Grip")!, Scroll());
                var drag = Call(page, "StartDrag", row, false, new Point(pressed.X + 14, pressed.Y + 14))!;
                Field(page, "_drag", drag);
                Call(page, "LiftDrag", drag);
                var card = (Border)Call(page, "DragCard", drag)!;
                Property(drag, "Card", card);
                Part<Canvas>("_dragLayer").Children.Add(card);
                var onto = Bounds(OwnRows()[2], Scroll());
                Property(drag, "Pointer", new Point(pressed.X + 14, onto.Y + onto.Height / 2));
                Call(page, "FollowPointer", drag);
                await Until(() => row.Opacity < .5 && IsShown(Part<FrameworkElement>("_dropLine")), "it fades where it was");
                await CaptureAsync(root, "admin-tv-collections-drag-pointer-1440.png");
                Call(page, "LetGo", drag);
                await Until(() => Settled() && OwnIds()[2] == "ch-85" && row.Opacity == 1, "dropped by the pointer");
                Check(Part<Canvas>("_dragLayer").Children.Count == 0, "the card under the pointer is gone");
                await Click(Find<Button>(page, "TvCollectionRemove_ch-86"), reveal: false);
                await Until(() => Settled() && !Editor().Contents.ChannelIds.Contains("ch-86"), "one removed");

                // The order and the name, and one save of it all.
                var name = Find<TextBox>(page, "TvCollectionName")!;
                name.Text = "Evening mix";
                await Until(() => Editor().Details.Name == "Evening mix", "the name typed");
                Find<ComboBox>(page, "TvCollectionOrder")!.SelectedIndex = 1;
                await Until(() => Settled() && Editor().Details.Order == "number" && Texts(page).Any(text => text.Contains("sorted by the order above")), "the order chosen");
                var bar = Find<Border>(page, "TvCollectionSaveBar")!;
                await Until(() => Texts(bar).Any(text => text.StartsWith("Unsaved: ")), "what is unsaved");
                Check(Texts(bar).Any(text => text.Contains("Details") && text.Contains("channels")), "the bar names the parts: " + string.Join(" | ", Texts(bar)));
                server.Requests.Clear();
                await Click(Find<Button>(page, "TvCollectionSave"), reveal: false);
                await Until(() => Settled() && !Editor().IsDirty && !IsShown(bar), "saved");
                Check(server.Writes.SequenceEqual(["PATCH collections/c2", "PUT collections/c2/contents"]), "the details are written before the contents: " + string.Join(", ", server.Writes));
                Check(Texts(page).Contains("Evening mix") && server.The.Own.Take(3).SequenceEqual(["ch-88", "ch-85", "ch-87"]) && server.The.Order == "number", "the page has what was saved");
                await ScrollAsync(0);
                await Task.Delay(400);
                await CaptureAsync(root, "admin-tv-collections-saved-1440.png");
            });

            // --- When something is wrong --------------------------------------------------------------------------------------------------
            await Step("changed elsewhere", async () =>
            {
                server.Collections = Server.FreshCollections();
                await OpenAsync(Evening, cold: true);
                await Click(Find<Button>(page, "TvCollectionDown_ch-85"));
                Find<TextBox>(page, "TvCollectionName")!.Text = "My evening";
                await Until(() => Settled() && Editor() is { ContentsDirty: true, Details.Name: "My evening" }, "two edits");
                (server.The.Name, server.The.Own) = ("Their evening", [.. server.The.Own.Take(4)]);
                server.The.Revision++;
                await Click(Find<Button>(page, "TvCollectionSave"), reveal: false);
                await Until(() => IsShown(Find<TextBlock>(page, "TvCollectionConflict")), "the conflict");
                Check(!Find<Button>(page, "TvCollectionSave")!.IsEnabled, "nothing can be saved before the latest is read");
                await ScrollAsync(0);
                await CaptureAsync(root, "admin-tv-collections-conflict-1440.png");
                await Click(Find<Button>(page, "TvCollectionReload"));
                await Until(() => Settled() && IsShown(Find<Border>(page, "TvCollectionReloaded")) && IsShown(Find<Border>(page, "TvCollectionShelved")), "what the reload did, and the list set aside");
                Check(Find<TextBox>(page, "TvCollectionName")!.Text == "My evening" && OwnRows().Length == 4, "the name typed stays; the channels are theirs");
                await ScrollAsync(0);
                await CaptureAsync(root, "admin-tv-collections-reloaded-1440.png");
                await Click(Find<Button>(page, "TvCollectionUseShelved"));
                await Until(() => Settled() && Editor().Contents.ChannelIds.Count == 56 && !IsShown(Find<Border>(page, "TvCollectionShelved")), "the list put back");
                await Click(Find<Button>(page, "TvCollectionSave"), reveal: false);
                await Until(() => Settled() && !Editor().IsDirty && server.The is { Name: "My evening", Own.Count: 56 }, "saved over theirs");
            });

            await Step("a deleted channel and refused writes", async () =>
            {
                (server.Collections, server.Lineup) = (Server.FreshCollections(), [.. Server.FreshLineup().Where(channel => channel.Place is not 88 and not 91)]);
                await OpenAsync(Evening, cold: true);
                await Until(() => IsShown(Find<TextBlock>(page, "TvCollectionMissing")), "that two are deleted");
                Check(Texts(page).Contains("Deleted channel ch-88"), "each is named by its id");
                await ScrollToAsync(Card("_contents"));
                await CaptureAsync(root, "admin-tv-collections-missing-1440.png");
                await ScrollToAsync(Find<FrameworkElement>(page, "TvCollectionOwn_ch-88")!, 260);
                await Click(Find<Button>(page, "TvCollectionDown_ch-85"), reveal: false);
                await Until(() => Texts(page).Contains("Remove deleted channels before saving."), "why it cannot be saved");
                await CaptureAsync(root, "admin-tv-collections-missing-rows-1440.png");
                await Click(Find<Button>(page, "TvCollectionRemoveMissing"));
                await Until(() => Settled() && Editor() is { CanSave: true, Contents.ChannelIds.Count: 54 }, "both removed");
                server.Intercept = asked => asked.Op.StartsWith("PUT ") ? Server.Problem(503, "unavailable", "The lineup is being rebuilt.") : null;
                await Click(Find<Button>(page, "TvCollectionSave"), reveal: false);
                await Until(() => IsShown(Find<TextBlock>(page, "TvCollectionWriteError")) && Texts(page).Contains("Try again"), "a refused save");
                await ScrollAsync(0);
                await CaptureAsync(root, "admin-tv-collections-write-error-1440.png");
                server.Intercept = _ => null;
                await Click(Find<Button>(page, "TvCollectionSave"), reveal: false);
                await Until(() => Settled() && !Editor().IsDirty && server.The.Own.Count == 54, "saved the second time");
                Find<TextBox>(page, "TvCollectionName")!.Text = "";
                await Until(() => Editor().Details.Name == "", "no name");
                await Click(Find<Button>(page, "TvCollectionSave"), reveal: false);
                await Until(() => IsShown(Find<TextBlock>(page, "TvCollectionNameError")) && FocusedId(root) == "TvCollectionName", "a name is asked for");
                await CaptureAsync(root, "admin-tv-collections-name-error-1440.png");
                await Click(Find<Button>(page, "TvCollectionDiscard"), reveal: false);
                await Until(() => !Editor().IsDirty, "Discard");
                server.Lineup = Server.FreshLineup();

                server.Intercept = asked => asked.Op == "GET " + Server.Tv + "channels" ? Server.Problem(503, "unavailable", "The lineup is being rebuilt.") : null;
                await OpenAsync(Evening, drawn: false, cold: true);
                await Until(() => IsShown(Find<Button>(page, "TvCollectionPreviewFailedRetry")) && IsShown(Find<Button>(page, "TvCollectionOwnFailedRetry")), "channels that could not be read");
                await Task.Delay(200);
                var height = Card("_preview").ActualHeight;
                await CaptureAsync(root, "admin-tv-collections-channels-failed-1440.png");
                server.Intercept = _ => null;
                await Click(Find<Button>(page, "TvCollectionPreviewFailedRetry"));
                await Click(Find<Button>(page, "TvCollectionOwnFailedRetry"));
                if (IsShown(Find<Button>(page, "TvCollectionLeftOutFailedRetry"))) await Click(Find<Button>(page, "TvCollectionLeftOutFailedRetry"));
                await Until(Settled, "Retry reads them");
                Check(Math.Abs(Card("_preview").ActualHeight - height) < 1, $"the preview is as high when it failed ({height} / {Card("_preview").ActualHeight})");
            });

            await Step("not there", async () =>
            {
                await OpenAsync(ListPage + "/c99", drawn: false);
                await Until(() => IsShown(Find<TextBlock>(page, "TvCollectionUnavailable")), "a collection that is not there");
                await CaptureAsync(root, "admin-tv-collections-not-found-1440.png");
                Check(Texts(page).Contains("Collection not found") && IsShown(Find<Button>(page, "TvCollectionAll")), "it says so, with the way to all of them");
                server.Intercept = asked => asked.Op == "GET " + Server.Tv + "collections/c2" ? Server.Problem(503, "unavailable", "The lineup is being rebuilt.") : null;
                await OpenAsync(Evening, drawn: false, cold: true);
                await Until(() => IsShown(Find<Button>(page, "TvCollectionLoadRetry")), "one that could not be read");
                await CaptureAsync(root, "admin-tv-collections-load-failed-1440.png");
                server.Intercept = _ => null;
                await Click(Find<Button>(page, "TvCollectionLoadRetry"));
                await Until(Settled, "Retry reads it");
            });

            // --- Adding -----------------------------------------------------------------------------------------------------------------------
            foreach (var width in new[] { 1440, 700, 420 })
                await Step("adding at " + width, async () =>
                {
                    server.Collections = Server.FreshCollections();
                    await SizeAsync(width);
                    await OpenAsync(Evening, cold: true);
                    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    server.Hold = asked => asked.Op == "GET " + Server.Tv + "channels" ? hold.Task : null;
                    await Click(Find<Button>(page, "TvCollectionAdd"));
                    var dialog = await DialogAsync(root, "TvCollectionAddDialog");
                    var size = Ground(dialog).ActualSize;
                    await CaptureAsync(Ground(dialog), $"admin-tv-collections-add-loading-{width}.png");
                    hold.SetResult();
                    server.Hold = _ => null;
                    var picker = Editor().Add!.Channels;
                    await Until(() => picker.Settled && Find<CheckBox>(dialog, "TvCollectionPick_ch-10") is { ActualHeight: > 0 }, "the channels");
                    await Task.Delay(250);
                    Check(Ground(dialog).ActualSize == size, width + ": the dialog keeps its size when the channels come");
                    Check(Texts(dialog).Contains("Synced") && Find<CheckBox>(dialog, "TvCollectionPick_ch-60") == null, width + ": synced ones say so, and only those in sight have a row");
                    await CaptureAsync(Ground(dialog), $"admin-tv-collections-add-channels-{width}.png");
                    await Click(Find<Button>(dialog, "TvCollectionAddFilters"), reveal: false);
                    await Until(() => IsShown(Find<ComboBox>(dialog, "TvCollectionAddCollection")), "the filters");
                    await Task.Delay(200);
                    Check(Fits(Ground(dialog)), width + ": the filters fit the dialog");
                    await CaptureAsync(Ground(dialog), $"admin-tv-collections-add-filters-{width}.png");
                    if (width == 1440)
                    {
                        await Click(Find<Button>(dialog, "TvCollectionAddGroup"), reveal: false);
                        await Until(() => PopupTexts(root).Contains("Region 01") || PopupTexts(root).Contains("Sports"), "the source groups");
                        await CapturePopupAsync(root, "admin-tv-collections-add-filter-groups.png");
                        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Where(popup => popup.Child is FlyoutPresenter)) popup.IsOpen = false;
                        Find<ComboBox>(dialog, "TvCollectionAddMostly")!.SelectedIndex = 3;
                        await Until(() => picker is { Mostly: "sports", Settled: true } && Texts(dialog).Any(text => text.StartsWith("More than half")), "one type of program");
                        Check(picker.IsLimited || picker.Title.Contains("64"), "the title counts what is found: " + picker.Title);
                        Find<ComboBox>(dialog, "TvCollectionAddMostly")!.SelectedIndex = 0;
                        await Until(() => picker is { Mostly: null, Settled: true }, "any type");
                    }
                    await Click(Find<Button>(dialog, "TvCollectionAddFilters"), reveal: false);
                    Find<TextBox>(dialog, "TvCollectionAddSearch")!.Text = "Kitchen";
                    await Until(() => picker is { Settled: true, CanAddAll: true } && picker.Title.Contains(" found") && picker.Rows!.All(row => row.Channel.Name.Contains("Kitchen")) && Texts(dialog).Any(text => text.Contains("Kitchen")), "a search");
                    var pick = picker.Rows!.First(row => row.State is AdminTvCollectionChannelState.On && !row.IsTicked);
                    var before = Editor().Contents.ChannelIds.Count;
                    var tick = Find<CheckBox>(dialog, "TvCollectionPick_" + pick.Channel.Id);
                    if (tick == null) { picker.Tick(pick.Channel.Id, true); }
                    else await Click(tick, reveal: false);
                    await Until(() => picker.CanAddSelected && Texts(dialog).Contains("Add selected (1)"), "one ticked");
                    await Task.Delay(400);
                    await CaptureAsync(Ground(dialog), $"admin-tv-collections-add-ticked-{width}.png");
                    await Click(Find<Button>(dialog, "TvCollectionAddSelected"), reveal: false);
                    await Until(() => Editor().Contents.ChannelIds.Count == before + 1 && Texts(dialog).Contains("1 channel added"), "one added");
                    await Click(Find<Button>(dialog, "TvCollectionAddAll"), reveal: false);
                    await Until(() => Editor().Contents.ChannelIds.Count > before + 1 && Texts(dialog).Any(text => text.EndsWith("channels added")), "all that match added");
                    Check(!Editor().Contents.ChannelIds.Any(id => int.Parse(id[3..]) is >= 10 and <= 73), width + ": those it has through a synced group are not made its own");

                    await Click(Find<Button>(dialog, "TvCollectionAddTabGroups"), reveal: false);
                    var groups = Editor().Add!.Groups;
                    await Until(() => groups.Rows != null && Find<CheckBox>(dialog, "TvCollectionPickGroup_News") is { ActualHeight: > 0 }, "the groups");
                    await Task.Delay(200);
                    Check(Find<CheckBox>(dialog, "TvCollectionPickGroup_News") is { IsEnabled: false, IsChecked: true } && Texts(dialog).Contains("Already synced"), width + ": one that is synced is ticked and off");
                    await Click(Find<CheckBox>(dialog, "TvCollectionPickGroup_Kids and family programmes from every region of the country"), reveal: false);
                    await Click(Find<CheckBox>(dialog, "TvCollectionPickGroup_Region 05"), reveal: false);
                    await Until(() => Texts(dialog).Contains("Add 2 groups"), "two ticked");
                    Check(IsShown(Find<TextBlock>(dialog, "TvCollectionAddWarning")) && Texts(dialog).Any(text => text.StartsWith("1 child profile can see")), width + ": a child that sees the collection is warned of");
                    Check(Ground(dialog).ActualSize == size, width + ": the dialog has one size for both tabs");
                    Check(Fits(Ground(dialog)), width + ": the groups fit the dialog");
                    await Task.Delay(400);
                    await CaptureAsync(Ground(dialog), $"admin-tv-collections-add-groups-{width}.png");
                    Select(Find<RadioButton>(dialog, "TvCollectionAddHow_once")!);
                    await Until(() => !groups.KeepsInSync && Texts(dialog).Contains("Adds today\u2019s 11 channels, and nothing after that."), "added once");
                    if (width != 420)
                    {
                        await Task.Delay(200);
                        await CaptureAsync(Ground(dialog), $"admin-tv-collections-add-once-{width}.png");
                    }
                    Select(Find<RadioButton>(dialog, "TvCollectionAddHow_sync")!);
                    await Until(() => groups.KeepsInSync, "kept in sync");
                    await Click(Find<Button>(dialog, "TvCollectionAddGroups"), reveal: false);
                    await Until(() => Editor().Groups.Count == 5 && Texts(dialog).Contains("2 groups added"), "both added");
                    await Click(Find<Button>(dialog, "TvCollectionAddDone"), reveal: false);
                    await Until(() => OpenDialog(root) == null && Settled(), "the dialog closed");
                    await Until(() => ReferenceEquals(FocusManager.GetFocusedElement(root.XamlRoot), Property(Field(page, "_contents")!, "Heading")), "the keyboard is on the panel's title");
                    // The title is brought into view by itself, which may take a scroll: that has to have happened before the page is scrolled from here.
                    var title = (FrameworkElement)Property(Field(page, "_contents")!, "Heading")!;
                    await Until(() => Bounds(title, Scroll()) is var place && place.Y >= 0 && place.Bottom <= Scroll().ActualHeight, "that title in sight");
                    await Task.Delay(200);
                    await ScrollToAsync(Card("_contents"), width >= 1024 ? 160 : 24);
                    await CaptureAsync(root, $"admin-tv-collections-added-{width}.png");
                    if (width != 1440) return;
                    server.Requests.Clear();
                    await Click(Find<Button>(page, "TvCollectionSave"), reveal: false);
                    await Until(() => Settled() && !Editor().IsDirty && server.The.Groups.Count == 5, "saved");
                    Check(server.Writes.SequenceEqual(["PUT collections/c2/contents"]), "one write holds all of it");
                });

            await Step("adding where there is no source", async () =>
            {
                await SizeAsync(1440);
                server.Collections = Server.FreshCollections();
                server.HasLivePart = false;
                await OpenAsync(ListPage + "/c1", cold: true);
                await Click(Find<Button>(page, "TvCollectionAdd"));
                var dialog = await DialogAsync(root, "TvCollectionAddDialog");
                await Until(() => !IsShown(Find<Button>(dialog, "TvCollectionAddTabGroups")) && Find<CheckBox>(dialog, "TvCollectionPick_ch-1") is { ActualHeight: > 0 }, "only channels");
                await Task.Delay(200);
                await CaptureAsync(Ground(dialog), "admin-tv-collections-add-no-live-1440.png");
                Check(true, "a server without live channels has no tab for source groups");
                await Click(Find<Button>(dialog, "TvCollectionAddDone"), reveal: false);
                await Until(() => OpenDialog(root) == null, "the dialog closed");
                server.HasLivePart = true;
            });

            // --- The guide filter, who has access, profile permissions ------------------------------------------------------------------------------
            foreach (var width in new[] { 1440, 700, 420 })
                await Step("the guide filter and the two panels at " + width, async () =>
                {
                    server.Collections = Server.FreshCollections();
                    await SizeAsync(width);
                    await OpenAsync(Evening, cold: true);
                    // Where a part stands in the page, however far that is scrolled.
                    Rect Placed(FrameworkElement part) => Bounds(part, Part<FrameworkElement>("_body"));
                    var under = width >= 1024 ? 160 : 16;
                    FrameworkElement reachPanel = Part<FrameworkElement>("_reachPanel"), permissions = Part<FrameworkElement>("_permissionsPanel"), guide = Find<StackPanel>(page, "TvCollectionGuide")!;
                    var (details, filter) = (Placed(Card("_details")), Placed(guide));
                    Check(filter.Y > details.Y && filter.Y + filter.Height < details.Y + details.Height && filter.Y > Placed(Find<TextBox>(page, "TvCollectionName")!).Y, width + ": the guide filter is in the details, after name and order");
                    Check(new[] { "Guide filter", "Show by default", "Granted profiles only" }.All(Texts(guide).Contains) && Find<RadioButton>(page, "TvCollectionGuide_everyone") is { IsChecked: true, IsEnabled: true }, width + ": it says what is chosen");
                    Check(Placed(reachPanel).Y > Placed(Card("_contents")).Y && Placed(permissions).Y > Placed(reachPanel).Y, width + ": after the contents, who has access, then profile permissions");
                    Check(Texts(permissions).Contains("3 profiles \u00B7 1 child profile") && Texts(permissions).Contains("Profile permissions") && !Texts(page).Contains("Who can see it"), width + ": while it is closed it says how many hold it");
                    await ScrollToAsync(Card("_details"), width >= 1024 ? 160 : 24);
                    await CaptureAsync(root, $"admin-tv-collections-details-guide-{width}.png");
                    await ScrollAsync(100_000);
                    await CaptureAsync(root, $"admin-tv-collections-panels-closed-{width}.png");

                    Select(Find<RadioButton>(page, "TvCollectionGuide_chosen")!);
                    await Until(() => !Editor().Details.DefaultVisible && IsShown(Find<Border>(page, "TvCollectionSaveBar")), "the edit and the bar");
                    await Task.Delay(300);
                    Check(Near(Placed(Card("_details")), details) && Texts(permissions).Contains("3 profiles \u00B7 1 child profile"), width + ": choosing moves nothing, and the count stays");
                    await ScrollToAsync(Card("_details"), width >= 1024 ? 160 : 24);
                    await CaptureAsync(root, $"admin-tv-collections-guide-chosen-{width}.png");

                    await Click(Find<Button>(page, "TvCollectionReachHead"));
                    await Until(() => Texts(page).Contains("Group: Family and friends") && IsShown(Find<Button>(page, "TvCollectionReachMore")), "who has access");
                    Check(Editor().Accounts == null && Near(Placed(Card("_details")), details), width + ": it reads only its own, and moves nothing above it");
                    await Click(Find<Button>(page, "TvCollectionReachMore"));
                    await Until(() => Texts(page).Contains("Kid (sam, child)") && !IsShown(Find<Button>(page, "TvCollectionReachMore")), "the rest of them");
                    Check(Texts(page).Contains("Collection: Evening line-up") && Texts(page).Contains("Partial"), width + ": through what, and how much");
                    Check(Fits(reachPanel), width + ": it fits its panel");
                    await ScrollToAsync(reachPanel, under);
                    await CaptureAsync(root, $"admin-tv-collections-reach-{width}.png");
                    await Click(Find<Button>(page, "TvCollectionReachHead"));
                    await Until(() => Texts(reachPanel).Any(text => text.StartsWith("Selected groups, accounts, and profiles")), "what it says closed");
                    await ScrollAsync(100_000);
                    await CaptureAsync(root, $"admin-tv-collections-reach-closed-{width}.png");

                    await Click(Find<Button>(page, "TvCollectionPermissionsHead"));
                    await ScrollToAsync(permissions, under);
                    await Until(() => Find<CheckBox>(page, "TvCollectionGranted_5_p2") is { ActualHeight: > 0 } && IsShown(Find<Border>(page, "TvCollectionAccounts")), "who holds it, and the accounts");
                    Check(Near(Placed(Card("_details")), details), width + ": the grants move nothing above them");
                    await CaptureAsync(root, $"admin-tv-collections-permissions-{width}.png");
                    await ScrollToAsync(Find<TextBox>(page, "TvCollectionAccountSearch")!, 260);
                    await Until(() => Find<Button>(page, "TvCollectionAccount_7") is { ActualHeight: > 0 }, "an account");
                    await Click(Find<Button>(page, "TvCollectionAccount_7"));
                    await Until(() => Find<CheckBox>(page, "TvCollectionAccount_7_p7c") is { ActualHeight: > 0 } && IsShown(Find<Button>(page, "TvCollectionGrantAll_7")), "the profiles of an account");
                    await Click(Find<Button>(page, "TvCollectionGrantAll_7"), reveal: false);
                    await Until(() => Editor().IsDirty && Texts(page).Contains("Granted to 6 profiles"), "granted to all of them");
                    await Task.Delay(500);
                    Program.Log($"INFO: {width}: held at {Bounds(Part<FrameworkElement>("_grantsTitle"), page).Y}, offset {Scroll().VerticalOffset}, first of the new {Find<CheckBox>(page, "TvCollectionGranted_7_p7b")?.ActualHeight}");
                    await ScrollToAsync(Part<FrameworkElement>("_grantsTitle"), under);
                    // A view that the list reuses keeps its id while it is hidden: the one on screen is looked for.
                    await Until(() => Tree(page).OfType<CheckBox>().Any(box => box.ActualHeight > 0 && AutomationProperties.GetAutomationId(box) == "TvCollectionGranted_7_p7a"), "their ticks among those that hold it");
                    Program.Log($"INFO: {width}: views with that id: {string.Join(", ", Tree(page).OfType<CheckBox>().Where(box => AutomationProperties.GetAutomationId(box) == "TvCollectionGranted_7_p7a").Select(box => box.ActualHeight))}");
                    await Task.Delay(300);
                    await ScrollToAsync(permissions, under);
                    await CaptureAsync(root, $"admin-tv-collections-permissions-granted-{width}.png");
                    Check(Fits(permissions) && Fits(Card("_details")), width + ": it fits its panel");
                    if (width != 1440) return;
                    await Click(Find<Button>(page, "TvCollectionRevoke_5"));
                    await Until(() => Texts(page).Contains("Granted to 4 profiles"), "taken from one account");
                    await Click(Find<Button>(page, "TvCollectionDown_ch-85"));
                    await Until(() => Settled() && Editor().ContentsDirty, "and another order");
                    server.Requests.Clear();
                    await Click(Find<Button>(page, "TvCollectionSave"), reveal: false);
                    await Until(() => Settled() && !Editor().IsDirty, "saved");
                    Check(server.Writes.SequenceEqual(["PUT collections/c2/profiles", "PATCH collections/c2", "PUT collections/c2/contents", "PUT collections/c2/profiles"]),
                        "who loses it loses it first, then the rest is written: " + string.Join(", ", server.Writes));
                    Check(server.The.Profiles.Count == 4 && server.The.Profiles.All(held => held.User != "5"), "the grants are as they were drawn");
                    Find<TextBox>(page, "TvCollectionAccountSearch")!.Text = "nobody like it";
                    await Until(() => Texts(page).Contains("No matching accounts."), "no account found");
                    server.Mode = "everyone";
                    await OpenAsync(Evening, cold: true);
                    await Click(Find<Button>(page, "TvCollectionReachHead"));
                    await Until(() => Texts(page).Any(text => text.Contains("is open to everyone")), "that it is open");
                    await ScrollAsync(100_000);
                    await CaptureAsync(root, "admin-tv-collections-reach-everyone-1440.png");
                    await Click(Find<Button>(page, "TvCollectionReachHead"));
                    await Until(() => Texts(Part<FrameworkElement>("_reachPanel")).Any(text => text.StartsWith("Open to everyone")), "open to everyone, said closed");
                    server.Mode = "restricted";
                });

            // --- Leaving and deleting -----------------------------------------------------------------------------------------------------------------
            await Step("leaving with an edit, and deleting", async () =>
            {
                await SizeAsync(1440);
                server.Collections = Server.FreshCollections();
                await OpenAsync(ListPage + "/c4", cold: true);
                Check(Texts(page).Any(text => text.StartsWith("The source was deleted")), "a group of a deleted source says that it gives nothing");
                await CaptureAsync(root, "admin-tv-collections-page-long-1440.png");
                await Click(Find<Button>(page, "TvCollectionDown_ch-86"));
                await Until(() => Editor().IsDirty, "an edit");
                await Click(Find<Button>(page, "TvCollectionBack"));
                await Until(() => OpenDialog(root) != null, "the question about the edit");
                Check(ReferenceEquals(Inner().Content, page), "the page stays while it is asked");
                OpenDialog(root)!.Hide();
                await Until(() => OpenDialog(root) == null, "the question answered with no");
                Check(ReferenceEquals(Inner().Content, page) && Editor().IsDirty, "the edit is still there");
                await Click(Find<Button>(page, "TvCollectionDiscard"), reveal: false);
                await Until(() => Settled() && !Editor().IsDirty, "Discard");
                foreach (var width in new[] { 420, 1440 })
                {
                    await SizeAsync(width);
                    await Click(Find<Button>(page, "TvCollectionDelete"));
                    var dialog = await DialogAsync(root, "TvCollectionDeleteDialog");
                    await CaptureAsync(Ground(dialog), $"admin-tv-collections-delete-{width}.png");
                    if (width == 420) { await Click(Find<Button>(dialog, "TvCollectionDeleteCancel"), reveal: false); await Until(() => OpenDialog(root) == null, "Cancel"); continue; }
                    await Click(Find<Button>(dialog, "TvCollectionDeleteConfirm"), reveal: false);
                }
                await Until(() => OpenDialog(root) == null && Inner().Content is AdminTvCollectionsPage { List: not null }, "the list");
                await FollowAsync();
                Check(server.Collections.All(row => row.Id != "c4") && Find<Button>(page, "TvCollection_c4") == null && Find<Button>(page, "TvCollection_c1") != null, "it is gone from the list at once");
                var left = page;
                outer.Navigate(typeof(Page));
                await Until(() => left.List == null && realtime.Leases == 0, "the page left reads and follows nothing more");
            });

            // --- Narrow dialogs --------------------------------------------------------------------------------------------------------------------------
            await Step("making one at 420", async () =>
            {
                await SizeAsync(420);
                server.Collections = Server.FreshCollections();
                await OpenAsync(ListPage, cold: true);
                await Click(Find<Button>(page, "TvCollectionsNew"));
                var dialog = await DialogAsync(root, "TvCollectionsChooseDialog");
                await CaptureAsync(Ground(dialog), "admin-tv-collections-choose-420.png");
                await Click(Find<Button>(dialog, "TvCollectionsManual"), reveal: false);
                dialog = await DialogAsync(root, "TvCollectionsCreateDialog");
                await CaptureAsync(Ground(dialog), "admin-tv-collections-create-420.png");
                Check(Ground(dialog).ActualWidth <= root.ActualWidth && Fits(Ground(dialog)), "the dialog fits a narrow window");
                await Click(Find<Button>(dialog, "TvCollectionsCreateCancel"), reveal: false);
                await Until(() => OpenDialog(root) == null, "the question closed");
            });
        }
        finally
        {
            (Recover, Screen) = (null, null);
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)) (popup.Child as ContentDialog)?.Hide();
            page?.SuspendAdminPage();
            outer.Navigate(typeof(Page));
            for (var i = 0; i < 100 && page is { IsLoaded: true }; i++) await Task.Delay(25);
            toasts.Unregister();
            window.Content = previousContent;
            field.SetValue(null, previousServices);
        }
        if (Failures.Count > 0) throw new InvalidOperationException("Channel collections fixture failures: " + string.Join("; ", Failures));
        Program.Log("PASS: Channel collections native fixture completed; synthetic data, current DPI only.");
    }

    // --- Reading the page ------------------------------------------------------------------------------------------------------------------------

    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
    private static object? Field(object target, string name) => target.GetType().GetField(name, Any)!.GetValue(target);
    private static void Field(object target, string name, object? value) => target.GetType().GetField(name, Any)!.SetValue(target, value);
    private static object? Property(object target, string name) => target.GetType().GetProperty(name, Any)!.GetValue(target);
    private static void Property(object target, string name, object? value) => target.GetType().GetProperty(name, Any)!.SetValue(target, value);
    private static object? Call(object target, string name, params object?[] values) => target.GetType().GetMethod(name, Any)!.Invoke(target, values);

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

    private static string FocusedId(FrameworkElement root) => FocusManager.GetFocusedElement(root.XamlRoot) is DependencyObject focused ? AutomationProperties.GetAutomationId(focused) : "";

    private static List<string> Texts(DependencyObject root)
    {
        var texts = new List<string>();
        void Add(DependencyObject at)
        {
            if (at is UIElement { Visibility: Visibility.Collapsed }) return;
            if (at is TextBlock text) texts.Add(text.Text.Length > 0 ? text.Text : string.Concat(text.Inlines.Select(Words)));
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(at); i++) Add(VisualTreeHelper.GetChild(at, i));
        }
        Add(root);
        return texts;

        static string Words(Microsoft.UI.Xaml.Documents.Inline inline) => inline switch
        {
            Microsoft.UI.Xaml.Documents.Run run => run.Text,
            Microsoft.UI.Xaml.Documents.Span span => string.Concat(span.Inlines.Select(Words)),
            _ => "",
        };
    }

    /// <summary>No control and no words reach out of the box they are in; what scrolls sideways by itself is left out.</summary>
    private static bool Fits(FrameworkElement box)
    {
        var over = new List<string>();
        void Add(DependencyObject at)
        {
            if (at is UIElement { Visibility: Visibility.Collapsed } or ScrollViewer { HorizontalScrollBarVisibility: ScrollBarVisibility.Auto }) return;
            // The way back starts before the column, so that its arrow stands at the column's edge.
            if (at is Control or TextBlock && at is FrameworkElement { ActualWidth: > 0, IsLoaded: true } element && AutomationProperties.GetAutomationId(element) != "TvCollectionBack")
            {
                var bounds = Bounds(element, box);
                // A list keeps the rows it no longer shows far outside.
                if (bounds.X is > -5000 and < -1 || bounds.X >= 0 && bounds.Right > box.ActualWidth + 1)
                    over.Add($"{element.GetType().Name} {AutomationProperties.GetAutomationId(element)} {(element as TextBlock)?.Text} {bounds.X:0}..{bounds.Right:0} of {box.ActualWidth:0}");
            }
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(at); i++) Add(VisualTreeHelper.GetChild(at, i));
        }
        Add(box);
        foreach (var line in over.Take(12)) Program.Log("INFO: too wide: " + line);
        return over.Count == 0;
    }

    private static Rect Bounds(FrameworkElement element, UIElement of) => element.TransformToVisual(of).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static bool Near(Rect left, Rect right) =>
        Math.Abs(left.X - right.X) < 1.5 && Math.Abs(left.Y - right.Y) < 1.5 && Math.Abs(left.Width - right.Width) < 1.5 && Math.Abs(left.Height - right.Height) < 1.5;

    private static IEnumerable<UIElement> Popups(FrameworkElement root) => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Select(popup => popup.Child).OfType<UIElement>();
    private static List<string> PopupTexts(FrameworkElement root) => Popups(root).SelectMany(Texts).ToList();
    private static T? PopupFind<T>(FrameworkElement root, string id) where T : FrameworkElement => Popups(root).Select(popup => Find<T>(popup, id)).FirstOrDefault(found => found != null);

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

    /// <summary>Presses a button, or turns a checkbox.</summary>
    private static async Task Click(Control? control, bool reveal = true)
    {
        if (control == null) throw new InvalidOperationException("Missing command.");
        var id = AutomationProperties.GetAutomationId(control);
        await Until(() => control is { IsLoaded: true, IsEnabled: true }, id + " can be pressed");
        if (reveal) { control.StartBringIntoView(new() { AnimationDesired = false }); await Task.Delay(100); }
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(control);
        if (control is CheckBox) ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)).Toggle();
        else if (peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke) invoke.Invoke();
        else throw new InvalidOperationException("No press: " + id);
        await Task.Delay(80);
    }

    private static void Select(RadioButton radio) => ((ISelectionItemProvider)FrameworkElementAutomationPeer.CreatePeerForElement(radio).GetPattern(PatternInterface.SelectionItem)).Select();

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
        var popup = Popups(root).OfType<FlyoutPresenter>().MaxBy(shown => shown.ActualWidth * shown.ActualHeight) ?? throw new InvalidOperationException("Nothing is open for " + name);
        // A flyout's presenter draws nothing by itself here: its content does.
        await CaptureAsync(popup is { Content: FrameworkElement content } ? content : popup, name);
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

    [DllImport("user32.dll")] private static extern nint GetFocus();
    [DllImport("user32.dll")] private static extern nint SetActiveWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, uint message, nint key, nint state);
}
