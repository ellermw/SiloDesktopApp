using System.Net;
using System.Reflection;
using System.Text.Json;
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
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

/// <summary>
/// The viewer's Issues page (official #5579, pages/Issues.tsx and RequireIssuesEnabled at bc17dc056) on synthetic data:
/// the status gate (loading, failed with Try again, turned off), the list (skeleton, 25 rows with Load more, Loading…,
/// empty under All and under a status, load error with Try again), captured at 1440 and 800 wide and at Extra Large
/// text, with bounds checks for clipped text and for the scrollbar. <see cref="RunSidebarAsync"/> then checks the
/// sidebar entry in a real shell.
/// </summary>
internal static class IssuesListNativeFixture
{
    private const string Host = "https://issues-list.invalid";

    internal static async Task RunAsync(StackPanel parent, Window window)
    {
        var field = typeof(App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl(Host); client.SetProfile("viewer");
        using var auth = new AuthService(client, new AuthApi(client)); auth.SelectProfile("viewer");
        var api = new IssuesApi(client);
        var clock = new StatusClock();
        using var store = new IssueStatusStore(api, client, auth, clock);
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "issues-list-settings"));
        var prefs = settings.Load(); prefs.UiTextScale = "default"; settings.Save(prefs);
        var theme = new ThemeService(settings, new SettingsApi(client));
        var accessibility = new AccessibilityService(settings, theme);
        var navigation = new NavigationService();
        var requested = new List<Type>();
        using var owned = new ServiceCollection().AddSingleton(client).AddSingleton(api).AddSingleton(store).AddSingleton(auth)
            .AddSingleton(settings).AddSingleton(accessibility).AddSingleton(navigation).AddSingleton(new ToastService())
            .AddTransient(_ => new IssuesListViewModel(api)).BuildServiceProvider();
        field.SetValue(null, new Services(owned, previous));
        var frame = new Frame { Width = 1440, Height = 900 }; parent.Children.Add(frame);
        navigation.Frame = frame;
        navigation.NavigationRequestHandler = (type, _) => { requested.Add(type); return true; };
        try
        {
            foreach (var width in new[] { 1440, 800 })
            {
                await Resize(frame, window, width);
                store.Reset(); wire.Reset();

                // --- gate: loading, then failed with Try again (RequireIssuesEnabled) -----------------------------
                wire.StatusHold = new();
                frame.Navigate(typeof(IssuesPage)); var page = (IssuesPage)frame.Content;
                // The page is retained between visits; start this width from an empty list.
                page.ViewModel.Clear();
                await Until(() => page.IsLoaded && Visible(page, "GateLoadingText"));
                Require(!Visible(page, "IssuesList") && !Visible(page, "TitleRow") && !Visible(page, "FilterGroup"), "the page waits behind the status gate");
                Require(Text(page, "GateLoadingText") == "Loading...", "gate loading text (web.ui.loading): " + Text(page, "GateLoadingText"));
                await Capture(frame, $"issues-gate-loading-{width}.png");
                wire.StatusMode = "fail"; wire.StatusHold.SetResult();
                await Until(() => Visible(page, "GateErrorPanel"));
                Require(Text(page, "GateErrorText").Length > 0 && Visible(page, "GateRetryButton"), "the gate explains the failed status read and offers Try again");
                Require(!Visible(page, "IssuesList"), "a failed status read shows only the gate error");
                Program.Log("Gate failure text: " + Text(page, "GateErrorText"));
                RequireUnclipped(page, width, "gate failed");
                await Capture(frame, $"issues-gate-failed-{width}.png");
                wire.StatusMode = "available"; wire.ListHold = new();
                Invoke((Button)page.FindName("GateRetryButton"));

                // --- list: skeleton, then the first page ------------------------------------------------------------
                await Until(() => Visible(page, "LoadingSkeleton"));
                Require(Visible(page, "TitleRow") && Visible(page, "SubtitleText") && Visible(page, "FilterGroup"), "the open page shows its header");
                await Capture(frame, $"issues-list-loading-{width}.png");
                wire.ListHold.SetResult();
                await Until(() => page.ViewModel.Rows.Count == 25 && !page.ViewModel.IsLoading && Rows(page).Length > 0);
                page.UpdateLayout(); await Task.Delay(250);
                Require(Text(page, "TitleText") == "Issues", "page title");
                await PageHeaderNativeCheck.RequireAsync(page, "TitleText", fullBleed: false, $"header-issues-{width}.png");
                Require(Text(page, "SubtitleText") == "Issues you reported on this server.", "page subtitle");
                var filters = new[] { "FilterAll", "FilterOpen", "FilterResolved", "FilterDismissed" }.Select(name => (ToggleButton)page.FindName(name)).ToArray();
                Require(filters.Select(button => (string)button.Content).SequenceEqual(new[] { "All", "Open", "Resolved", "Dismissed" }), "filter labels");
                Require(filters[0].IsChecked == true && filters.Skip(1).All(button => button.IsChecked == false), "All is the pressed filter");
                Require(AutomationProperties.GetName((FrameworkElement)page.FindName("FilterGroup")) == "Filter by status", "filter group name");
                var rows = Rows(page);
                var first = rows.Single(row => row.Report?.Id == "r01");
                Require(RowTexts(first).SequenceEqual(new[] { "Severance", "S01E03 · In Perpetuity · Subtitles · Nov 29, 2026", "Open" }), "episode row: " + string.Join(" | ", RowTexts(first)));
                Require(RowTexts(rows.Single(row => row.Report?.Id == "r02")).SequenceEqual(new[] { "1917", "Video · Nov 28, 2026", "Resolved" }), "movie row: " + string.Join(" | ", RowTexts(rows.Single(row => row.Report?.Id == "r02"))));
                Require(RowTexts(rows.Single(row => row.Report?.Id == "r03")).SequenceEqual(new[] { "The Bear", "Season 2 · Audio · Nov 27, 2026", "Dismissed" }), "season row");
                Require(RowTexts(rows.Single(row => row.Report?.Id == "r04")).SequenceEqual(new[] { "A title you can no longer open", "Details or artwork · Nov 26, 2026", "Resolved" }), "receipt row");
                var container = (ListViewItem)((ListView)page.FindName("IssuesList")).ContainerFromIndex(0);
                Require(AutomationProperties.GetName(container) == "Severance, S01E03 · In Perpetuity · Subtitles · Nov 29, 2026, Open", "row name: " + AutomationProperties.GetName(container));
                var loadMore = (Button)page.FindName("LoadMoreButton");
                Require(loadMore.Visibility == Visibility.Visible && Text(page, "LoadMoreText") == "Load more", "Load more shows while the server has more");
                RequireCard(page, rows);
                RequireUnclipped(page, width, "list");
                await RequireScroller(page, width);
                await Capture(frame, $"issues-list-{width}.png");

                // --- Load more: Loading…, then the last page --------------------------------------------------------
                wire.ListHold = new();
                Invoke(loadMore);
                await Until(() => Text(page, "LoadMoreText") == "Loading…" && !loadMore.IsEnabled);
                await ScrollToEnd(page);
                await Capture(frame, $"issues-list-loading-more-{width}.png");
                wire.ListHold.SetResult();
                await Until(() => page.ViewModel.Rows.Count == 28 && loadMore.Visibility == Visibility.Collapsed);
                Require(wire.Lists.Last() == "/api/v2/issues?cursor=p2&limit=25", "Load more sends the cursor: " + wire.Lists.Last());
                await ScrollToEnd(page); page.UpdateLayout(); await Task.Delay(200);
                RequireCard(page, Rows(page));
                Program.Log($"PASS: issues list at {width}px: gate loading/failed/retry, skeleton, 25 rows with Load more, Loading…, 28 rows.");

                // --- a status with nothing, a failed read with Try again, nothing at all -----------------------------
                await ScrollToTop(page);
                Invoke(filters[3]);
                await Until(() => Visible(page, "EmptyCard") && page.ViewModel.Filter == "dismissed");
                Require(Text(page, "EmptyTitleText") == "No issues with this status" && !Visible(page, "EmptyDetailText"), "empty under a status");
                Require(filters[3].IsChecked == true && filters[0].IsChecked == false, "Dismissed is pressed");
                Require(wire.Lists.Last() == "/api/v2/issues?status=dismissed&limit=25", "the filter is sent");
                RequireUnclipped(page, width, "empty filter");
                await Capture(frame, $"issues-list-empty-filter-{width}.png");

                wire.FailResolved = true;
                Invoke(filters[2]);
                await Until(() => Visible(page, "ErrorCard"));
                Require(Descendants((FrameworkElement)page.FindName("ErrorCard")).OfType<TextBlock>().Any(text => text.Text == "Couldn't load your issues."), "load error text");
                RequireUnclipped(page, width, "list error");
                await Capture(frame, $"issues-list-error-{width}.png");
                wire.FailResolved = false;
                Invoke((Button)page.FindName("ListRetryButton"));
                await Until(() => !Visible(page, "ErrorCard") && page.ViewModel.Rows.Count == 1);

                wire.EmptyAll = true;
                Invoke(filters[0]);
                await Until(() => Visible(page, "EmptyCard") && page.ViewModel.Filter == "all");
                Require(Text(page, "EmptyTitleText") == "No issues yet" && Visible(page, "EmptyDetailText") &&
                    Text(page, "EmptyDetailText") == "If something doesn't play right or looks wrong, choose Report an issue from a title's menu or the player.", $"empty under All: title '{Text(page, "EmptyTitleText")}', hint shown {Visible(page, "EmptyDetailText")}");
                RequireUnclipped(page, width, "empty all");
                await Capture(frame, $"issues-list-empty-all-{width}.png");
                wire.EmptyAll = false;
                Program.Log($"PASS: issues list at {width}px: empty under a status, load error with Try again, empty under All.");

                // --- reporting turned off while the page is open: Home, without a Back entry --------------------------
                requested.Clear();
                wire.StatusMode = "denied";
                await store.GetFreshAsync();
                await Until(() => requested.Contains(typeof(HomePage)));
                Program.Log($"PASS: issues list at {width}px: turning reporting off takes the page Home.");

                requested.Clear();
                frame.Navigate(typeof(Page));
                await Until(() => !page.IsLoaded);
                frame.Navigate(typeof(IssuesPage));
                Require(ReferenceEquals(frame.Content, page), "the denied revisit uses the retained Issues page");
                await Until(() => requested.Count(type => type == typeof(HomePage)) == 1);

                // --- Extra Large text --------------------------------------------------------------------------------
                wire.StatusMode = "available"; store.Reset(); page.ViewModel.Clear();
                prefs = settings.Load(); prefs.UiTextScale = "x-large"; settings.Save(prefs);
                frame.Navigate(typeof(Page)); await Task.Delay(100);
                frame.Navigate(typeof(IssuesPage)); page = (IssuesPage)frame.Content;
                await Until(() => page.IsLoaded && page.ViewModel.Rows.Count == 25 && Rows(page).Length > 0);
                accessibility.ApplySaved(page); page.UpdateLayout(); await Task.Delay(300);
                var title = (TextBlock)page.FindName("TitleText");
                Require(title.FontSize > PageHeaderMetrics.TitleSize(width), "the heading keeps the Extra Large text size over its layout size: " + title.FontSize);
                Require(Rows(page).All(row => Descendants(row).OfType<TextBlock>().First().FontSize >= 17.4), "row titles are scaled to Extra Large");
                RequireUnclipped(page, width, "extra large");
                RequireCard(page, Rows(page));
                await RequireScroller(page, width);
                await Capture(frame, $"issues-list-xl-{width}.png");
                prefs = settings.Load(); prefs.UiTextScale = "default"; settings.Save(prefs);
                accessibility.ApplySaved(page);
                Program.Log($"PASS: issues list at {width}px with Extra Large text: nothing clipped; title {title.FontSize}px.");
                frame.Navigate(typeof(Page));
                await Until(() => !page.IsLoaded);

                // The shell already read the new profile's status, but it is stale when the retained page opens.
                auth.SelectProfile("second");
                await store.GetAsync();
                clock.Advance(IssueStatusStore.StaleAfter);
                var statusReads = wire.StatusProfiles.Count;
                var listReads = wire.Lists.Count;
                var heldStatus = wire.StatusHold = new TaskCompletionSource();
                wire.EmptyAll = true;
                frame.Navigate(typeof(IssuesPage));
                Require(ReferenceEquals(frame.Content, page), "the profile switch uses the retained Issues page");
                await Until(() => page.IsLoaded && wire.StatusProfiles.Count > statusReads && Visible(page, "GateLoadingText"));
                Require(wire.StatusProfiles.Last() == "second", "the status read is for the new profile");
                Require(!Visible(page, "IssuesList") && !Visible(page, "LoadMoreButton") && page.ViewModel.Rows.Count == 0 && !page.ViewModel.HasMore,
                    "the previous profile's reports and paging cursor are discarded while status is pending");
                Require(wire.Lists.Count == listReads, "no list request starts behind the gate");
                heldStatus.SetResult();
                await Until(() => Visible(page, "EmptyCard"));
                Require(wire.Lists.Skip(listReads).SequenceEqual(new[] { "/api/v2/issues?limit=25" }), "the new profile starts from the first page");
                frame.Navigate(typeof(Page));
                await Until(() => !page.IsLoaded);
                auth.SelectProfile("viewer");
            }
        }
        finally
        {
            await NotificationFixtureUi.DetachAsync(frame, () => { frame.Navigate(typeof(Page)); parent.Children.Remove(frame); });
            navigation.Frame = null; navigation.NavigationRequestHandler = null; field.SetValue(null, previous);
        }
    }

    // --- the sidebar entry in a real shell (run from ProfileMenuNavigationNativeFixture's host) ------------------------

    private static readonly Wire SidebarWire = new();

    internal static Task<HttpResponseMessage> RespondSidebarAsync(HttpRequestMessage request, CancellationToken ct) => SidebarWire.Answer(request, ct);

    internal static async Task RunSidebarAsync(SiloPlayer.MainWindow window, IServiceProvider provider)
    {
        var root = (FrameworkElement)window.Content;
        var nav = (NavigationView)root.FindName("NavView");
        var item = (NavigationViewItem)root.FindName("IssuesNavItem");
        var store = provider.GetRequiredService<IssueStatusStore>();
        var auth = provider.GetRequiredService<AuthService>();
        var navigation = provider.GetRequiredService<NavigationService>();
        nav.IsPaneVisible = true; nav.IsPaneOpen = true;

        SidebarWire.StatusMode = "available";
        window.ShowMainNavigation();
        await Until(() => item.Visibility == Visibility.Visible);
        var menu = nav.MenuItems.OfType<NavigationViewItem>().Select(entry => entry.Tag as string).ToList();
        Require(menu.IndexOf("Issues") == menu.IndexOf("History") + 1, "Issues comes right after History: " + string.Join(",", menu));
        Require((string)item.Content == "Issues" && item.Icon is ImageIcon, "Issues reads Issues with the flag icon");
        await Capture(nav, "issues-sidebar-visible.png");

        navigation.Navigate<IssuesPage>();
        await Until(() => navigation.Frame?.Content is IssuesPage && ReferenceEquals(nav.SelectedItem, item));
        Program.Log("PASS: issues sidebar: shown for an available status, after History; opening Issues selects it.");

        foreach (var (mode, why) in new[] { ("disabled", "reporting turned off"), ("denied", "this viewer may not report"), ("not_configured", "no tracker configured") })
        {
            SidebarWire.StatusMode = mode;
            await store.GetFreshAsync();
            await Until(() => item.Visibility == Visibility.Collapsed);
            SidebarWire.StatusMode = "available";
            await store.GetFreshAsync();
            await Until(() => item.Visibility == Visibility.Visible);
            Program.Log($"PASS: issues sidebar hides without a restart when {why}, and shows again when it is back.");
        }

        SidebarWire.StatusMode = "missing"; store.Reset();
        await Until(() => item.Visibility == Visibility.Collapsed);
        await store.GetFreshAsync();
        Require(item.Visibility == Visibility.Collapsed, "a server without issues keeps it hidden");
        SidebarWire.StatusMode = "fail"; store.Reset();
        try { await store.GetFreshAsync(); } catch (ApiException) { }
        await Task.Delay(200);
        Require(item.Visibility == Visibility.Collapsed, "a failed status read keeps it hidden");
        await Capture(nav, "issues-sidebar-hidden.png");
        Program.Log("PASS: issues sidebar stays hidden for a server without issues and for a failed status read.");

        SidebarWire.StatusMode = "available";
        await store.GetFreshAsync();
        await Until(() => item.Visibility == Visibility.Visible);
        // The new profile may not report: the entry it inherited goes, and the shell's fresh read keeps it gone.
        SidebarWire.StatusMode = "denied";
        auth.SelectProfile("second", profile: new() { Id = "second", Name = "Second" });
        await Until(() => item.Visibility == Visibility.Collapsed);
        await store.GetAsync();
        await Task.Delay(500);
        Require(item.Visibility == Visibility.Collapsed, "the new profile's status keeps Issues hidden");
        SidebarWire.StatusMode = "available";
        await store.GetFreshAsync();
        await Until(() => item.Visibility == Visibility.Visible);
        Require(SidebarWire.StatusProfiles.Contains("second"), "the new profile's status was read");
        Program.Log("PASS: issues sidebar: a profile switch hides it until the new profile's status says it can report.");
    }

    // --- checks ---------------------------------------------------------------------------------------------------------

    private static IssueRowView[] Rows(IssuesPage page) => Descendants((DependencyObject)page.FindName("IssuesList")).OfType<IssueRowView>()
        .Where(row => row.Report != null && row.ActualHeight > 0).ToArray();

    private static string[] RowTexts(IssueRowView row) => Descendants(row).OfType<TextBlock>().Select(text => text.Text).ToArray();

    /// <summary>The rows read as one card: the first has the top border and rounded top, the last the rounded bottom.</summary>
    private static void RequireCard(IssuesPage page, IssueRowView[] rows)
    {
        var count = page.ViewModel.Rows.Count;
        foreach (var row in rows)
        {
            var frame = (Border)row.Content;
            var index = page.ViewModel.Rows.IndexOf(row.Report!);
            Require(frame.BorderThickness.Top == (index == 0 ? 1 : 0) && frame.BorderThickness.Bottom == 1, $"row {index} borders {frame.BorderThickness}");
            Require(frame.CornerRadius.TopLeft == (index == 0 ? 12 : 0) && frame.CornerRadius.BottomLeft == (index == count - 1 ? 12 : 0), $"row {index} corners {frame.CornerRadius}");
        }
    }

    /// <summary>
    /// No text is cut: wrapping text shows every line, unwrapped text without an ellipsis (the status badges) has its full
    /// width, and every shown text ends inside the column, short of the scrollbar's gutter.
    /// </summary>
    private static void RequireUnclipped(IssuesPage page, int width, string where)
    {
        var gutter = PageHeaderMetrics.Gutter(width);
        foreach (var text in Descendants(page).OfType<TextBlock>().Where(text => Shown(text, page) && text.ActualWidth > 0 && text.Text.Length > 0))
        {
            var bounds = text.TransformToVisual(page).TransformBounds(new Windows.Foundation.Rect(0, 0, text.ActualWidth, text.ActualHeight));
            Require(bounds.Right <= page.ActualWidth - gutter + 1, $"{where}: \"{text.Text}\" ends at {bounds.Right:0} past the column ({page.ActualWidth - gutter:0})");
            if (text.TextTrimming == TextTrimming.None)
            {
                var probe = new TextBlock { Text = text.Text, FontSize = text.FontSize, FontWeight = text.FontWeight, FontFamily = text.FontFamily, LineHeight = text.LineHeight, LineStackingStrategy = text.LineStackingStrategy };
                probe.Measure(new Windows.Foundation.Size(text.TextWrapping == TextWrapping.NoWrap ? double.PositiveInfinity : text.ActualWidth, double.PositiveInfinity));
                Require(text.ActualWidth + 1.5 >= Math.Min(probe.DesiredSize.Width, text.TextWrapping == TextWrapping.NoWrap ? double.MaxValue : text.ActualWidth) &&
                        text.ActualHeight + 1.5 >= probe.DesiredSize.Height, $"{where}: \"{text.Text}\" is cut: {text.ActualWidth:0}x{text.ActualHeight:0} of {probe.DesiredSize.Width:0}x{probe.DesiredSize.Height:0}");
            }
        }
    }

    /// <summary>The list spans the page; its column keeps the WebUI's max-w-4xl and gutters; the expanded scrollbar sits past the rows.</summary>
    private static async Task RequireScroller(IssuesPage page, int width)
    {
        var list = (ListView)page.FindName("IssuesList"); var header = (FrameworkElement)page.FindName("ListHeader");
        var gutter = PageHeaderMetrics.Gutter(width); var column = Math.Min(page.ActualWidth - 2 * gutter, 896d);
        var headerLeft = header.TransformToVisual(page).TransformPoint(new()).X;
        Require(Math.Abs(list.ActualWidth - page.ActualWidth) < 1, $"the issues scroller spans the page: {list.ActualWidth} of {page.ActualWidth}");
        // Official #6752: max-w-4xl from the page's left gutter, not centred.
        Require(Math.Abs(header.ActualWidth - column) < 1 && Math.Abs(headerLeft - gutter) < 1,
            $"the column keeps max-w-4xl and the left gutter: left {headerLeft:0}, width {header.ActualWidth:0}");
        var rowsRight = Rows(page).Max(row => row.TransformToVisual(page).TransformPoint(new(row.ActualWidth, 0)).X);
        Require(rowsRight <= page.ActualWidth - gutter + 1, $"rows end {gutter}px short of the window edge: {rowsRight:0} of {page.ActualWidth:0}");
        var scroller = Descendants(list).OfType<ScrollViewer>().First();
        Require(scroller.ScrollableHeight > 0, "25 rows make the list scroll");
        VisualStateManager.GoToState(scroller, "MouseIndicator", false); await Task.Delay(250);
        var bar = Descendants(scroller).OfType<ScrollBar>().First(candidate => candidate.Orientation == Orientation.Vertical);
        bar.UpdateLayout();
        var barLeft = bar.TransformToVisual(page).TransformPoint(new()).X;
        Require(bar.ActualWidth > 0 && barLeft >= rowsRight - 1 && barLeft + bar.ActualWidth <= page.ActualWidth + 1,
            $"the scrollbar ({barLeft:0}..{barLeft + bar.ActualWidth:0}) sits between the rows ({rowsRight:0}) and the window edge ({page.ActualWidth:0})");
        Program.Log($"Issues scroller {list.ActualWidth:0} wide, rows end at {rowsRight:0}, scrollbar at {barLeft:0}.");
    }

    private static async Task ScrollToEnd(IssuesPage page)
    {
        var scroller = Descendants((DependencyObject)page.FindName("IssuesList")).OfType<ScrollViewer>().First();
        scroller.ChangeView(null, scroller.ScrollableHeight, null, true); await Task.Delay(200);
    }

    private static async Task ScrollToTop(IssuesPage page)
    {
        var scroller = Descendants((DependencyObject)page.FindName("IssuesList")).OfType<ScrollViewer>().First();
        scroller.ChangeView(null, 0, null, true); await Task.Delay(150);
    }

    private static bool Shown(FrameworkElement element, FrameworkElement root)
    {
        for (DependencyObject? node = element; node != null && !ReferenceEquals(node, root); node = VisualTreeHelper.GetParent(node))
            if (node is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }

    private static bool Visible(Page page, string name) => page.FindName(name) is FrameworkElement element && Shown(element, page) && element.ActualHeight > 0;
    private static string Text(Page page, string name) => ((TextBlock)page.FindName(name)).Text;

    internal static async Task Capture(FrameworkElement element, string name)
    {
        element.UpdateLayout(); await Task.Delay(120);
        await MediaParityNativeFixture.CaptureAsync(element, name);
    }

    internal static async Task Resize(Frame frame, Window window, int width)
    {
        frame.Width = width; frame.Height = 900;
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, 900)); window.AppWindow.Show(false); await Task.Delay(250);
    }

    internal static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
    internal static void Invoke(ButtonBase button)
    {
        if (button is ToggleButton toggle) { ((IToggleProvider)new ToggleButtonAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)).Toggle(); return; }
        ((IInvokeProvider)new ButtonAutomationPeer((Button)button).GetPattern(PatternInterface.Invoke)).Invoke();
    }
    internal static async Task Until(Func<bool> ready, int seconds = 8)
    {
        // Never judge a state before a layout pass: a card collapsed earlier can keep its old height until the next one,
        // while the text shown inside it this turn still reads 0 (w03-c "empty under All").
        for (var attempt = 0; attempt < seconds * 50; attempt++)
        {
            await Task.Delay(20);
            if (ready()) { await Task.Delay(60); if (ready()) return; }
        }
        throw new InvalidOperationException("Issues fixture did not settle.");
    }
    internal static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) { var child = VisualTreeHelper.GetChild(root, i); yield return child; foreach (var d in Descendants(child)) yield return d; }
    }
    private sealed class Services(IServiceProvider owned, IServiceProvider previous) : IServiceProvider
    { public object? GetService(Type type) => owned.GetService(type) ?? previous.GetService(type); }

    private sealed class StatusClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        internal void Advance(TimeSpan time) => Interlocked.Add(ref _ticks, time.Ticks);
    }

    internal sealed class Wire : HttpMessageHandler
    {
        internal string StatusMode = "available";
        internal TaskCompletionSource? StatusHold, ListHold;
        internal bool FailResolved, EmptyAll;
        internal readonly List<string> Lists = [];
        internal readonly List<string> StatusProfiles = [];

        internal void Reset() { StatusMode = "available"; StatusHold = ListHold = null; FailResolved = EmptyAll = false; Lists.Clear(); }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = new StringContent(value as string ?? JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json") };
        private static HttpResponseMessage Problem(HttpStatusCode status, string type) => new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { type = "https://silo.invalid/docs/api/v2/problems/" + type, status = (int)status, detail = "Synthetic " + type }),
                System.Text.Encoding.UTF8, "application/problem+json"),
        };

        internal static object Report(string id, string status, string category, object target, int daysAgo, bool receipt = false) => new
        {
            id, issue_id = "i-" + id, status, category, receipt, target, version = (object?)null, description = "", playback_attached = false,
            created_at = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero).AddDays(-daysAgo).ToString("O"),
            updated_at = "2026-11-29T12:00:00Z", resolved_at = (string?)null,
        };

        private static IEnumerable<object> FirstPage()
        {
            yield return Report("r01", "open", "subtitles", new { kind = "episode", content_id = "ep-3", series_id = "sev", season_number = 1, episode_number = 3, title = "Severance", episode_title = "In Perpetuity" }, 0);
            yield return Report("r02", "resolved", "video", new { kind = "movie", content_id = "m-1917", title = "1917", year = 2019 }, 1);
            yield return Report("r03", "dismissed", "audio", new { kind = "season", content_id = "bear-2", series_id = "bear", season_number = 2, title = "The Bear" }, 2);
            yield return Report("r04", "resolved", "metadata", new { kind = "movie", content_id = "" }, 3, receipt: true);
            yield return Report("r05", "open", "version", new { kind = "movie", content_id = "m-lotr", title = "The Lord of the Rings: The Return of the King (Extended Edition) with the Director's and Cast Commentary" }, 4);
            var categories = new[] { "video", "audio", "subtitles", "metadata", "version", "other" };
            var statuses = new[] { "open", "resolved", "dismissed" };
            for (var index = 6; index <= 25; index++)
                yield return Report($"r{index:00}", statuses[index % 3], categories[index % 6], new { kind = "movie", content_id = "m-" + index, title = "Fixture title " + index }, index);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Answer(request, ct);

        internal async Task<HttpResponseMessage> Answer(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath; var query = request.RequestUri.Query;
            if (path == "/api/v2/issues/status")
            {
                StatusProfiles.Add(request.Headers.TryGetValues("X-Profile-Id", out var profiles) ? profiles.Single() : "");
                if (StatusHold is { } hold) { await hold.Task.WaitAsync(ct); StatusHold = null; }
                return StatusMode switch
                {
                    "fail" => Problem(HttpStatusCode.InternalServerError, "internal"),
                    "missing" => Problem(HttpStatusCode.NotFound, "not_found"),
                    "denied" => Json(new { allowed = false, categories = new[] { "video", "audio", "subtitles", "metadata", "version", "other" }, comments_supported = true, revision = "r-denied", shared_with_tracker = false, state = "available" }),
                    "disabled" or "not_configured" => Json(new { allowed = false, categories = Array.Empty<string>(), comments_supported = false, revision = "r-" + StatusMode, shared_with_tracker = false, state = StatusMode }),
                    _ => Json(new { allowed = true, categories = new[] { "video", "audio", "subtitles", "metadata", "version", "other" }, comments_supported = true, revision = "r-on", shared_with_tracker = false, state = "available" }),
                };
            }
            if (path == "/api/v2/issues")
            {
                Lists.Add(request.RequestUri.PathAndQuery);
                if (ListHold is { } hold) { await hold.Task.WaitAsync(ct); ListHold = null; }
                if (query.Contains("status=resolved") && FailResolved) return Problem(HttpStatusCode.InternalServerError, "internal");
                if (query.Contains("status=dismissed")) return Json(new { items = Array.Empty<object>(), page = new { has_more = false } });
                if (query.Contains("status=resolved")) return Json(new { items = new[] { FirstPage().ElementAt(1) }, page = new { has_more = false } });
                if (query.Contains("cursor=p2"))
                    return Json(new { items = Enumerable.Range(26, 3).Select(index => Report($"r{index}", "open", "other", new { kind = "movie", content_id = "m-" + index, title = "Fixture title " + index }, index)).ToArray(), page = new { has_more = false } });
                if (EmptyAll) return Json(new { items = Array.Empty<object>(), page = new { has_more = false } });
                return Json(new { items = FirstPage().ToArray(), page = new { has_more = true, next_cursor = "p2" } });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
