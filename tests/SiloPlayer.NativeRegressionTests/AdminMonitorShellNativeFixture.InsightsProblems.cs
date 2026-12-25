using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Views.Admin;

/// <summary>
/// Insights › Problems (official e0fef3293, #6210) over a synthetic read, at 1440 and 560 wide: a server without the tab, a capabilities
/// read that fails and is read again, the tab with data, its grouping and filters and the requests they send, the empty, loading and
/// failed states, and a recent problem opened in Playback History. No live server, account or user data.
/// </summary>
internal static partial class AdminMonitorShellNativeFixture
{
    [DllImport("user32.dll", EntryPoint = "GetFocus")] private static extern nint ProblemsFocusedWindow();
    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")] private static extern uint ProblemsWindowProcess(nint window, out uint process);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] private static extern bool ProblemsPostKey(nint window, uint message, nuint key, nint position);

    private static async Task InsightsProblemsAsync(Window window, Server server, AuthService auth, NavigationService navigation)
    {
        var data = server.Insights;
        server.SessionCount = 2;
        server.RestartRequired = false;
        auth.SetCurrentUser(new SiloPlayer.Core.Models.Auth.UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        var frame = new Frame { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        window.Content = frame;
        navigation.Frame = frame;
        AdminRouteRequest Request(params (string, string)[] query) =>
            new(AdminRoute.Insights, query.Length == 0 ? null : query.ToDictionary(pair => pair.Item1, pair => pair.Item2, StringComparer.Ordinal));
        frame.Navigate(typeof(AdminShellPage), Request());
        var shell = (AdminShellPage)frame.Content;
        var inner = (Frame)Field(shell, "_frame")!;
        var insights = (AdminInsightsPage)inner.Content;

        T? Find<T>(DependencyObject root, string id) where T : DependencyObject =>
            Descendants(root).OfType<T>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id);
        Button? Named(DependencyObject root, string name) => Descendants(root).OfType<Button>().FirstOrDefault(button => AutomationProperties.GetName(button) == name);
        async Task Wait(Func<bool> condition, int milliseconds = 8000) => await Until(() => { try { return condition(); } catch (Exception) { return false; } }, milliseconds);
        bool Has(DependencyObject? root, string text) => root != null && Descendants(root).OfType<TextBlock>().Any(label => label.Text == text);
        bool HasContaining(DependencyObject? root, string text) => root != null && Descendants(root).OfType<TextBlock>().Any(label => label.Text.Contains(text, StringComparison.Ordinal));
        Button? Tab(string tab) => Find<Button>(insights, "AdminInsightsTab_" + tab);
        bool Shown(string tab) => Tab(tab) is { Visibility: Visibility.Visible };
        bool Selected(string tab) => Tab(tab) is { } button && AutomationProperties.GetItemStatus(button) == "selected";
        bool Live() => Descendants(insights).OfType<AdminActivityPage>().Any();
        FrameworkElement? Part(string id) => Find<FrameworkElement>(insights, "AdminInsightsProblems" + id);
        FrameworkElement? Card(string id) => Part("Card_" + id);
        int ReadsOf(string needle) { lock (data.Calls) return data.Calls.Count(call => call.Contains(needle, StringComparison.Ordinal)); }
        string LastRead() { lock (data.Calls) return data.Calls.LastOrDefault(call => call.Contains("/insights/problems?", StringComparison.Ordinal)) ?? ""; }
        async Task Resize(int width)
        {
            var scale = frame.XamlRoot?.RasterizationScale ?? 1;
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(900 * scale)));
            await Task.Delay(350);
        }
        async Task Open(AdminRouteRequest request)
        {
            var previous = insights;
            shell.Navigate(request);
            await Wait(() => inner.Content is AdminInsightsPage page && !ReferenceEquals(page, previous));
            insights = (AdminInsightsPage)inner.Content;
        }
        async Task Click(Func<Button?> find)
        {
            await Wait(() => find() is { IsLoaded: true, IsEnabled: true });
            var button = find();
            Check(button is { IsLoaded: true }, "a control to press was ready");
            if (button != null) Invoke(button);
        }
        async Task Choose(string key, string text)
        {
            Button? Menu() => Find<Button>(insights, "AdminInsightsFilter_problems" + key);
            await Wait(() => Menu() is { IsLoaded: true });
            var menu = Menu()!;
            var flyout = (MenuFlyout)menu.Flyout;
            flyout.ShowAt(menu);
            await Wait(() => flyout.IsOpen);
            var item = flyout.Items.OfType<MenuFlyoutItem>().FirstOrDefault(candidate => candidate.Text == text);
            Check(item != null, $"the {key} menu offers {text}");
            if (item != null) ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)!).Invoke();
            flyout.Hide();
            await Task.Delay(150);
        }
        async Task CaptureTab(string name, int width)
        {
            var scroll = (ScrollViewer)Field(insights, "_scroll")!;
            scroll.ChangeView(null, 0, null, true);
            await Task.Delay(200);
            await CaptureAsync(frame, $"insights-problems-{name}-{width}.png");
            var step = Math.Max(200, scroll.ViewportHeight - 120);
            var shot = 1;
            for (var offset = step; shot < 14 && scroll.ScrollableHeight > 0; offset += step)
            {
                scroll.ChangeView(null, Math.Min(offset, scroll.ScrollableHeight), null, true);
                await Task.Delay(250);
                await CaptureAsync(frame, $"insights-problems-{name}-{width}-s{shot++}.png");
                if (offset >= scroll.ScrollableHeight) break;
            }
            scroll.ChangeView(null, 0, null, true);
            await Task.Delay(150);
            await CaptureAsync((FrameworkElement)Field(insights, "_body")!, $"insights-problems-{name}-{width}-full.png");
        }
        async Task Loaded() => await Wait(() => Card("problems") != null && Part("Groups") != null && Part("Recent") != null);
        static void CloseRefreshWindow() => typeof(AdminInsightsRefreshGate).GetField("_untilTicks", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(SiloPlayer.App.Services.GetRequiredService<AdminInsightsRefreshGate>(), long.MinValue);
        async Task<bool> PressRight(Button tab)
        {
            tab.Focus(FocusState.Keyboard);
            await Task.Delay(150);
            // Posted to the fixture's own focused window only, never as global keyboard input.
            var target = ProblemsFocusedWindow();
            return target != 0 && ProblemsWindowProcess(target, out var process) != 0 && process == (uint)Environment.ProcessId
                && ProblemsPostKey(target, 0x0100, 0x27, 0x014D0001) && ProblemsPostKey(target, 0x0101, 0x27, unchecked((nint)0xC14D0001u));
        }
        void Reset()
        {
            data.HasProblems = data.ServeCapabilities = data.FailCapabilities = data.FailProblems = data.ProblemsTruncated = false;
            data.ProblemsShape = "full";
            data.HoldProblems = data.HoldCapabilities = null;
        }

        foreach (var width in new[] { 1440, 560 })
        {
            await Resize(width);
            Reset();

            // ── A server without the tab ─────────────────────
            foreach (var served in new[] { false, true })
            {
                data.ServeCapabilities = served;
                var older = served ? "capabilities without the flag" : "no capabilities route";
                var before = ReadsOf("/insights/problems");
                await Open(Request(("tab", "problems")));
                await Wait(() => Live());
                await Task.Delay(400);
                Check(Live() && !Shown("problems") && Selected("activity") && Part("Card_problems") == null,
                    $"{width}: {older}: a location naming Problems shows the live tab and no Problems tab");
                Check(ReadsOf("/insights/problems") == before && shell.CurrentRequest.Get("tab") == "problems", $"{width}: {older}: nothing reads problems and the location is kept");
                await Open(Request(("tab", "playback")));
                await Wait(() => Tab("playback") is { IsLoaded: true });
                await Task.Delay(800);
                Check(!Shown("problems") && Shown("titles") && Shown("playback"), $"{width}: {older}: the strip is the one it was");
                await CaptureAsync(frame, $"insights-problems-absent-{(served ? "flag" : "route")}-{width}.png");
            }
            var posted = await PressRight(Tab("playback")!);
            Check(posted, $"{width}: posted an arrow to the focused Playback tab");
            await Wait(() => Selected("titles"), 3000);
            Check(Selected("titles"), $"{width}: without the tab, Right from Playback goes to Titles");

            // ── A capabilities read that fails ───────────────
            data.HasProblems = true;
            data.FailCapabilities = true;
            await Open(Request(("tab", "problems")));
            await Wait(() => Live());
            await Task.Delay(400);
            Check(!Shown("problems") && Live(), $"{width}: a failed capabilities read leaves the tab out");
            data.FailCapabilities = false;
            var reads = ReadsOf("/insights/capabilities");
            await Click(() => Find<Button>(insights, "AdminInsightsRefresh"));
            await Loaded();
            Check(ReadsOf("/insights/capabilities") == reads + 1 && Shown("problems") && Selected("problems") && Card("problems") != null,
                $"{width}: Refresh reads the capabilities again and the tab the location names appears");

            // ── Checking, then loading ───────────────────────
            var held = data.HoldCapabilities = new TaskCompletionSource();
            var problemReads = ReadsOf("/insights/problems?");
            await Open(Request(("tab", "problems")));
            await Wait(() => Find<FrameworkElement>(insights, "AdminInsightsCheckingProblems") != null);
            Check(Find<FrameworkElement>(insights, "AdminInsightsCheckingProblems") != null && !Live() && !Shown("problems") && Selected("activity"),
                $"{width}: while the server has not answered, the page waits without mounting another tab");
            await CaptureAsync(frame, $"insights-problems-checking-{width}.png");
            var loading = data.HoldProblems = new TaskCompletionSource();
            held.SetResult();
            data.HoldCapabilities = null;
            await Wait(() => Part("Loading") != null);
            Check(Part("Loading") != null && !Live() && Shown("problems") && ReadsOf("/insights/problems?") == problemReads + 1,
                $"{width}: once the server answers, the tab appears and its first read shows the skeleton");
            await CaptureAsync(frame, $"insights-problems-loading-{width}.png");
            loading.SetResult();
            data.HoldProblems = null;
            await Loaded();

            // ── With data ────────────────────────────────────
            // A Refresh marks reads for a few seconds, and this fixture's clock does not move; the first read checked below is a plain one.
            CloseRefreshWindow();
            data.ProblemsTruncated = true;
            reads = ReadsOf("/insights/capabilities");
            await Open(Request(("tab", "problems")));
            await Loaded();
            Check(ReadsOf("/insights/capabilities") == reads + 1, $"{width}: capabilities are read once for the visit");
            Check(Regex.IsMatch(LastRead(), @"/problems\?range=30d&tz=[^&]+&group_by=client$"), $"{width}: the first read sends the window and the grouping only: {LastRead()}");
            Check(Tab("problems") is { } strip && AutomationProperties.GetName(strip) == "Problems" && Selected("problems") &&
                AdminInsightsTabs.Shown(true).Select(tab => Tab(tab.Wire())).All(button => button is { Visibility: Visibility.Visible }), $"{width}: Problems is shown and selected");
            Check(Find<FrameworkElement>(insights, "AdminInsightsFilter_allLibraries") != null && Find<FrameworkElement>(insights, "AdminInsightsFilter_allAccounts") != null &&
                Find<FrameworkElement>(insights, "AdminInsightsFilter_timezone") != null, $"{width}: the toolbar keeps the library, account and time zone filters");
            Check(Has(Card("problems"), "Problems") && Has(Card("problems"), "37") && Has(Card("problems"), "32 in 1,240 sessions") && Has(Card("problems"), "5 refused starts"),
                $"{width}: the Problems card counts sessions and refused starts");
            Check(Has(Card("failed"), "Failed starts") && Has(Card("failed"), "17") && Has(Card("failed"), "12 in sessions") && Has(Card("failed"), "5 refused by server"),
                $"{width}: the Failed starts card");
            Check(Has(Card("buffering"), "Heavy buffering") && Has(Card("buffering"), "20") && Has(Card("buffering"), "3 web sessions unverified"), $"{width}: the Heavy buffering card");
            var info = Find<Button>(insights, "AdminInsightsProblemsUnverified");
            Check(info != null && ToolTipService.GetToolTip(info) is ToolTip { Content: TextBlock tip } && tip.Text.StartsWith("Silo Web players loaded before this update", StringComparison.Ordinal) &&
                AutomationProperties.GetName(info) == tip.Text, $"{width}: the unverified web sessions are explained by the info button");
            Check(Has(Card("ended"), "Ended before picture") && Has(Card("ended"), "21") && Has(Card("ended"), "Not counted as problems"), $"{width}: the Ended before picture card");
            var unsupported = Card("unsupported");
            Check(Has(unsupported, "Not supported") && Has(unsupported, "14") && Has(unsupported, "HLS not supported by client") && Has(unsupported, "Silo Roku, Silo Web, Unknown") &&
                Has(unsupported, "Playback unavailable (brand_new_code)"), $"{width}: the Not supported card lists each reason with its clients");
            Check(HasContaining(Part("Notes"), "Picture reported in 1,060 of 1,240 sessions. 138 sessions sent no reports. Reports since ") &&
                Has(Part("Notes"), "Refused by policy: 18. Not counted as problems.") && Has(Part("Notes"), "Refused starts are kept for 90 days.") == false,
                $"{width}: the notes say what was reported and what policy refused");
            var groups = Part("Groups");
            Check(new[] { "Group by", "Click a row to filter by it", "Client", "Sessions", "With picture", "Failed starts", "Ended before picture", "Heavy buffering", "Refused starts" }
                .All(label => Has(groups, label)), $"{width}: the breakdown has its seven headings");
            Check(Has(groups, "Silo Apple TV") && Has(groups, "Unknown") && Has(groups, "(3 unverified)") && Has(groups, "Showing the 4 groups with the most sessions. Narrow the range or filters to see more."),
                $"{width}: groups name their clients, unverified web sessions and the cut");
            var recent = Part("Recent");
            Check(new[] { "Recent problems", "When", "Problem", "Title", "Who", "Client / device", "Method", "Evidence" }.All(label => Has(recent, label)), $"{width}: Recent problems has its columns");
            Check(Has(recent, "Failed start") && Has(recent, "Heavy buffering") && Has(recent, "Ended before picture") && Has(recent, "52s stalled in 6m 50s (11%)") &&
                Has(recent, "Player error: decode_error") && Has(recent, "Server ended the session") && Has(recent, "Player error: Unknown") &&
                Has(recent, "Stopped 9s after start with no picture"), $"{width}: each kind of problem says its evidence");
            Check(Has(recent, "Severance") && Has(recent, "S01E02 · Good News About Hell") && Has(recent, "Pixel 9") && Has(recent, "Direct Play") && Has(recent, "—") &&
                Has(recent, "Showing the newest 5 rows. Narrow the range or filters to see more."), $"{width}: rows carry title, device, method and the cut");
            var refused = Part("Refused");
            Check(new[] { "Refused starts", "Last", "Reason", "Kind", "Times", "Title", "Who", "Client / device" }.All(label => Has(refused, label)), $"{width}: Refused starts has its columns");
            Check(new[] { "Server error", "HLS not supported by client", "Stream limit reached", "Playback unavailable (brand_new_code)",
                "That subtitle track can't be used (subtitle_artifact_unavailable)", "Fault", "Not supported", "Policy" }.All(label => Has(refused, label)) &&
                Has(refused, "Showing the newest 5 rows. Narrow the range or filters to see more."), $"{width}: each refusal names its reason and kind");
            // Names are cut at their 256px cap; nothing else in a table is cut, since a table too wide for its card scrolls.
            var cut = new[] { "Groups", "Recent", "Refused" }.SelectMany(id => Descendants(Part(id)!).OfType<TextBlock>())
                .Where(block => block.IsTextTrimmed && block.ActualWidth < 230).Select(block => block.Text).ToArray();
            Check(cut.Length == 0, $"{width}: a table cuts only a name at its cap (cut: {string.Join(" | ", cut)})");
            var page = (FrameworkElement)Field(insights, "_body")!;
            foreach (var id in new[] { "Card_problems", "Card_failed", "Card_buffering", "Card_ended", "Card_unsupported", "Groups", "Recent", "Refused" })
            {
                var part = Part(id)!;
                var left = part.TransformToVisual(page).TransformPoint(default).X;
                Check(left >= -0.5 && left + part.ActualWidth <= page.ActualWidth + 0.5 && part.ActualWidth > 100, $"{width}: {id} stays inside the page ({left:0}+{part.ActualWidth:0} of {page.ActualWidth:0})");
            }
            foreach (var id in new[] { "Groups", "Recent", "Refused" })
            {
                var table = Descendants(Part(id)!).OfType<Grid>().First(grid => grid.GetType().Name == "AdminInsightsTable");
                var scroller = Descendants(table).OfType<ScrollViewer>().First();
                Program.Log($"INFO: {width}: {id} table is {scroller.ActualWidth:0} wide with {scroller.ScrollableWidth:0} to scroll");
                if (width < 1024) Check(scroller.ScrollableWidth > 0, $"{width}: the {id} table scrolls inside its card instead of squeezing its columns");
            }
            if (width == 1440)
            {
                var cards = new[] { "problems", "failed", "buffering", "ended", "unsupported" }.Select(id => Card(id)!.TransformToVisual(page).TransformPoint(default).Y).ToArray();
                Check(cards.All(top => Math.Abs(top - cards[0]) < 1), "1440: the five cards share one row");
            }
            else
                Check(Card("unsupported")!.ActualWidth >= page.ActualWidth - 1, "560: the Not supported card takes the whole row");
            await CaptureTab("data", width);
            foreach (var id in new[] { "Recent", "Refused" })
            {
                var table = Descendants(Part(id)!).OfType<Grid>().First(grid => grid.GetType().Name == "AdminInsightsTable");
                var scroller = Descendants(table).OfType<ScrollViewer>().First();
                if (scroller.ScrollableWidth <= 0) continue;
                scroller.ChangeView(scroller.ScrollableWidth, null, null, true);
                await Task.Delay(250);
                await CaptureAsync(Part(id)!, $"insights-problems-{id.ToLowerInvariant()}-end-{width}.png");
                scroller.ChangeView(0, null, null, true);
            }
            data.ProblemsTruncated = false;

            // ── Grouping and filters ─────────────────────────
            loading = data.HoldProblems = new TaskCompletionSource();
            await Choose("GroupBy", "Device");
            await Wait(() => LastRead().Contains("group_by=device", StringComparison.Ordinal));
            Check(LastRead().Contains("group_by=device", StringComparison.Ordinal) && shell.CurrentRequest.Get("group_by") == "device", $"{width}: choosing Device reads and writes group_by=device");
            Check(Has(Part("Groups"), "Client") && Has(Part("Groups"), "Silo Apple TV") && Named(insights, "Group by") is { } pending && AutomationProperties.GetItemStatus(pending) == "Device",
                $"{width}: while the new grouping loads, the rows keep the grouping they were read with");
            loading.SetResult();
            data.HoldProblems = null;
            await Wait(() => Has(Part("Groups"), "Apple TV 4K"));
            Check(Has(Part("Groups"), "Device") && Has(Part("Groups"), "Apple TV 4K"), $"{width}: the table follows the answer's grouping");
            await Click(() => Find<Button>(insights, "AdminInsightsProblemsGroup_Apple TV 4K"));
            await Wait(() => Has(insights, "Device: Apple TV 4K") && LastRead().Contains("device_model=", StringComparison.Ordinal));
            Check(LastRead().Contains("group_by=device&device_model=Apple%20TV%204K", StringComparison.Ordinal) && shell.CurrentRequest.Get("device_model") == "Apple TV 4K" &&
                Named(insights, "Remove Device: Apple TV 4K filter") != null, $"{width}: a device row sets a removable filter and sends it");
            await Choose("PlayMethod", "Transcode");
            await Choose("Reason", "Connection too slow");
            await Wait(() => LastRead().Contains("adaptation_reason=", StringComparison.Ordinal));
            Check(LastRead().Contains("group_by=device&device_model=Apple%20TV%204K&play_method=transcode&adaptation_reason=bandwidth_limit", StringComparison.Ordinal),
                $"{width}: the filters are sent in the official order: {LastRead()}");
            await Wait(() => Part("Groups") != null && Has(insights, "Device: Apple TV 4K"));
            await Task.Delay(300);
            await CaptureAsync(frame, $"insights-problems-filtered-{width}.png");

            // Another tab and back: the location keeps the grouping and filters.
            await Click(() => Tab("playback"));
            await Wait(() => Selected("playback"));
            await Click(() => Tab("problems"));
            await Loaded();
            Check(shell.CurrentRequest.Get("group_by") == "device" && shell.CurrentRequest.Get("device_model") == "Apple TV 4K" && Has(insights, "Device: Apple TV 4K"),
                $"{width}: the grouping and filters survive another tab");

            await Click(() => Named(insights, "Remove Device: Apple TV 4K filter"));
            await Wait(() => !Has(insights, "Device: Apple TV 4K") && !LastRead().Contains("device_model=", StringComparison.Ordinal));
            Check(!Has(insights, "Device: Apple TV 4K") && shell.CurrentRequest.Get("device_model") == null && !LastRead().Contains("device_model", StringComparison.Ordinal),
                $"{width}: removing the chip removes the filter");
            await Choose("PlayMethod", "All methods");
            await Choose("Reason", "All reasons");
            await Choose("GroupBy", "Play method");
            await Wait(() => Has(Part("Groups"), "Direct Play"));
            Check(Has(Part("Groups"), "Remux") && Has(Part("Groups"), "Unknown") && Find<Button>(insights, "AdminInsightsProblemsGroup_unknown") == null &&
                Find<Button>(insights, "AdminInsightsProblemsGroup_transcode") != null && shell.CurrentRequest.Get("play_method") == null,
                $"{width}: play method rows are labelled and the unknown row is not a filter");
            await Choose("GroupBy", "Conversion reason");
            await Wait(() => Has(Part("Groups"), "No conversion"));
            Check(Has(Part("Groups"), "No conversion") && Has(Part("Groups"), "Video codec not supported") && Find<Button>(insights, "AdminInsightsProblemsGroup_none") == null,
                $"{width}: conversion reason rows are labelled and No conversion is not a filter");
            await CaptureAsync(Part("Groups")!, $"insights-problems-groups-reason-{width}.png");
            await Choose("GroupBy", "Platform");
            await Wait(() => Has(Part("Groups"), "tvos"));
            Check(Has(Part("Groups"), "Platform") && Has(Part("Groups"), "tvos"), $"{width}: platform grouping");

            // A server without the paged read: once the choice has settled, later draws leave the keyboard where the viewer put it.
            var elsewhere = Find<Button>(insights, "AdminInsightsRefresh")!;
            elsewhere.Focus(FocusState.Keyboard);
            await Task.Delay(150);
            await Click(() => Find<Button>(insights, "AdminInsightsRefresh"));
            await Task.Delay(1200);
            Check(!FocusedId(insights).StartsWith("AdminInsightsFilter_", StringComparison.Ordinal),
                $"{width}: a later redraw does not pull the focus back to the menu ({FocusedId(insights)})");
            CloseRefreshWindow();

            // ── A recent problem ─────────────────────────────
            var legacyScroll = (ScrollViewer)Field(insights, "_scroll")!;
            legacyScroll.ChangeView(null, legacyScroll.ScrollableHeight, null, true);
            await Wait(() => legacyScroll.VerticalOffset > 0);
            Check(legacyScroll.VerticalOffset > 0, $"{width}: leaving the fixed lists scrolled down");
            await Click(() => Find<Button>(insights, "AdminInsightsProblemsSession_problem-1_heavy_buffering"));
            await Wait(() => shell.CurrentRequest.Route == AdminRoute.PlaybackHistory);
            Check(shell.CurrentRequest.Route == AdminRoute.PlaybackHistory && shell.CurrentRequest.Get("session") == "problem-1", $"{width}: a recent problem opens that session in Playback History");
            var history = (AdminPlaybackHistoryPage)inner.Content;
            // The open session's sheet is moved to the shell's overlay, so its controls are not under the History page.
            await Click(() => Find<Button>((Grid)Field(shell, "_root")!, "AdminHistoryDetailNext"));
            await Wait(() => shell.CurrentRequest.Get("session") == "problem-2");
            Check(shell.CurrentRequest.Get("session") == "problem-2", $"{width}: Next follows the Problems list outside the History page");
            await Click(() => Find<Button>((Grid)Field(shell, "_root")!, "AdminHistoryDetailPrevious"));
            await Wait(() => shell.CurrentRequest.Get("session") == "problem-1");
            Check(shell.CurrentRequest.Get("session") == "problem-1", $"{width}: Previous returns to the first problem");
            inner.GoBack();
            await Wait(() => inner.Content is AdminInsightsPage returned && !ReferenceEquals(inner.Content, history));
            insights = (AdminInsightsPage)inner.Content;
            await Loaded();
            Check(shell.CurrentRequest.Get("tab") == "problems" && shell.CurrentRequest.Get("group_by") == "platform" && Selected("problems") && Has(Part("Groups"), "tvos"),
                $"{width}: Back returns to Problems with its grouping");
            legacyScroll = (ScrollViewer)Field(insights, "_scroll")!;
            legacyScroll.ChangeView(null, 0, null, true);
            await Wait(() => legacyScroll.VerticalOffset == 0);
            problemReads = ReadsOf("/insights/problems?");
            await Click(() => Find<Button>(insights, "AdminInsightsRefresh"));
            await Wait(() => ReadsOf("/insights/problems?") > problemReads && Find<Button>(insights, "AdminInsightsRefresh") is { IsEnabled: true });
            Check(ReadsOf("/insights/problems?") > problemReads && legacyScroll.VerticalOffset == 0,
                $"{width}: Refresh after Back leaves the fixed lists at the top ({legacyScroll.VerticalOffset:0})");
            CloseRefreshWindow();

            // ── Arrow keys with the tab ──────────────────────
            await Click(() => Tab("playback"));
            await Wait(() => Selected("playback"));
            posted = await PressRight(Tab("playback")!);
            Check(posted, $"{width}: posted an arrow to the focused Playback tab");
            await Wait(() => Selected("problems"), 3000);
            Check(Selected("problems"), $"{width}: with the tab, Right from Playback goes to Problems");

            // ── Empty states ─────────────────────────────────
            foreach (var (shape, message) in new[]
            {
                ("no-sessions", "No sessions in this range."),
                ("no-reports", "No playback reports are available for these sessions. Reports start with this update, and some apps, such as Jellyfin players, never send them."),
                ("no-problems", "No problems in this range."),
            })
            {
                data.ProblemsShape = shape;
                await Open(Request(("tab", "problems")));
                await Loaded();
                await Wait(() => Has(Part("Recent"), message));
                Check(Has(Part("Recent"), message) && Part("Refused") == null, $"{width}: {shape}: the list says why it is empty and Refused starts is hidden");
                Check(shape == "no-problems" ? !Has(Part("Groups"), message) : Has(Part("Groups"), message), $"{width}: {shape}: the breakdown");
                Check(Has(Card("problems"), "0") && Find<Button>(insights, "AdminInsightsProblemsUnverified") == null, $"{width}: {shape}: zero cards, no unverified note");
                await CaptureTab(shape, width);
            }
            data.ProblemsShape = "full";

            // ── A failed read ────────────────────────────────
            data.FailProblems = true;
            await Open(Request(("tab", "problems"), ("range", "7d")));
            await Wait(() => Find<Border>(insights, "AdminInsightsSectionError") != null);
            Check(Find<Border>(insights, "AdminInsightsSectionError") != null && Part("Card_problems") == null, $"{width}: a failed read shows the load error");
            await CaptureAsync(frame, $"insights-problems-error-{width}.png");
            data.FailProblems = false;
            await Click(() => Named(Find<Border>(insights, "AdminInsightsSectionError")!, "Retry"));
            await Loaded();
            Check(Card("problems") != null && LastRead().Contains("range=7d", StringComparison.Ordinal), $"{width}: Retry reads Problems again");

            // Reset keeps the tab and drops its grouping and filters.
            await Open(Request(("tab", "problems"), ("range", "7d"), ("group_by", "device"), ("client_name", "Silo Web")));
            await Loaded();
            Check(Has(insights, "Client: Silo Web") && LastRead().Contains("group_by=device&client_name=Silo%20Web", StringComparison.Ordinal), $"{width}: a linked location opens filtered");
            await Click(() => Find<Button>(insights, "AdminInsightsReset"));
            await Wait(() => shell.CurrentRequest.Href == "/admin/insights?tab=problems");
            Check(shell.CurrentRequest.Href == "/admin/insights?tab=problems", $"{width}: Reset keeps only the tab");
        }

        // Keep [1, 2] visible while the filter's [1, 3] is held. Release only after the placeholder click ran.
        async Task<TaskCompletionSource> ClickPendingProblem()
        {
            await Open(Request(("tab", "problems"), ("group_by", "platform"), ("range", "7d")));
            await Loaded();
            var hold = data.HoldProblems = new TaskCompletionSource();
            await Click(() => Find<Button>(insights, "AdminInsightsProblemsGroup_tvos"));
            await Wait(() => LastRead().Contains("device_platform=tvos", StringComparison.Ordinal));
            Check(LastRead().Contains("device_platform=tvos", StringComparison.Ordinal) &&
                Find<Button>(insights, "AdminInsightsProblemsSession_problem-2_failed_start") != null, "the pending filter still shows the old neighbor");
            Button? FirstProblem() => Find<Button>(insights, "AdminInsightsProblemsSession_problem-1_heavy_buffering");
            await Wait(() => FirstProblem() is { IsLoaded: true, IsEnabled: true });
            var trigger = FirstProblem()!;
            var clicked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            trigger.Click += (_, _) => clicked.TrySetResult();
            Invoke(trigger);
            await clicked.Task.WaitAsync(TimeSpan.FromSeconds(8));
            return hold;
        }

        var filtered = await ClickPendingProblem();
        var platformReads = ReadsOf("device_platform=tvos");
        await Click(() => Find<Button>(insights, "AdminInsightsProblemsRemove_device_platform"));
        await Wait(() => shell.CurrentRequest.Get("device_platform") == null);
        await Click(() => Find<Button>(insights, "AdminInsightsProblemsGroup_tvos"));
        await Wait(() => shell.CurrentRequest.Get("device_platform") == "tvos");
        filtered.SetResult();
        data.HoldProblems = null;
        await Wait(() => Part("Session_problem-3_failed_start") != null || inner.Content != insights);
        await Task.Yield();
        Check(inner.Content == insights && Selected("problems") && shell.CurrentRequest.Get("device_platform") == "tvos" &&
            Part("Session_problem-3_failed_start") != null && ReadsOf("device_platform=tvos") == platformReads,
            "reselecting the in-flight filter shows its result without reviving the earlier session click");

        filtered = await ClickPendingProblem();
        filtered.SetResult();
        data.HoldProblems = null;
        await Wait(() => inner.Content is AdminPlaybackHistoryPage { IsLoaded: true, Controller.State.IsOpen: true });
        var detail = (AdminPlaybackHistoryPage)inner.Content;
        Check(shell.CurrentRequest.Get("session") == "problem-1" && detail.Controller?.State.AdjacentSession(1) == "problem-3",
            "opening the placeholder uses the resolved filter's next session");

        await Open(Request(("tab", "playback")));
        await Wait(() => insights.IsLoaded);
        auth.SelectProfile("problems-other", null, new Profile { Id = "problems-other", IsPrimary = true });
        inner.GoBack();
        await Wait(() => inner.Content is AdminPlaybackHistoryPage { IsLoaded: true, Controller.State.IsOpen: true });
        var restored = (inner.Content as AdminPlaybackHistoryPage)?.Controller?.State;
        Check(restored is { IsOpen: true, Filter.SessionId: "problem-1" } && restored.AdjacentSession(1) == null,
            "Back under a new primary profile discards the old Problems order");
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        inner.GoBack();
        await Wait(() => inner.Content is AdminInsightsPage);
        insights = (AdminInsightsPage)inner.Content;
        await Loaded();

        Check(frame.Navigate(typeof(Page)), "Insights can be left through the outer frame after using Problems");
        await Wait(() => !insights.IsLoaded);
        await Resize(1440);
        Reset();
        navigation.Frame = null;
        server.RestartRequired = true;
        server.SessionCount = 3;
    }

    /// <summary>A synthetic Problems read (official e0fef3293 schema): every kind of problem and refusal, grouped as asked.</summary>
    private static class InsightsProblemsData
    {
        private static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        public static string Problems(DateTimeOffset now, string query, InsightsTabsState state)
        {
            var groupBy = Regex.Match(query, "[?&]group_by=([^&]*)") is { Success: true } match ? Uri.UnescapeDataString(match.Groups[1].Value) : "client";
            var full = state.ProblemsShape == "full";
            var sessions = state.ProblemsShape == "no-sessions" ? 0 : 1240;
            var reporting = state.ProblemsShape is "no-sessions" or "no-reports" ? 0 : 1102;
            long Count(long value) => full ? value : 0;

            var keys = groupBy switch
            {
                "platform" => new[] { "tvos", "web", "android", "" },
                "device" => ["Apple TV 4K", "Chrome on a living room computer with a rather long device model name", "Pixel 9", "Unknown"],
                "play_method" => ["direct", "transcode", "remux", "unknown"],
                "adaptation_reason" => ["none", "video_codec_unsupported", "bandwidth_limit", "unknown"],
                _ => ["Silo Apple TV", "Silo Web", "Silo Android", ""],
            };
            var groups = new JsonArray();
            // Without sessions or reports there is nothing to group; with reports and no problems the rows remain.
            if (state.ProblemsShape is "full" or "no-problems")
                for (var index = 0; index < keys.Length; index++)
                    groups.Add(new JsonObject
                    {
                        ["key"] = keys[index], ["sessions"] = 1410 - index * 340, ["pictured_sessions"] = 1200 - index * 300,
                        ["failed_starts"] = Count(7 - index), ["ended_before_picture"] = Count(9 - index * 2), ["heavy_buffering"] = Count(12 - index * 3),
                        ["unverified_web_sessions"] = Count(index == 1 ? 3 : 0), ["refused_starts"] = Count(6 - index),
                    });

            JsonObject Problem(string kind, string id, double hoursAgo, double seconds, string title, string series, int? season, int? episode, string user, string profile,
                string client, string device, string method, string end, long played, long stalled, string? failure) => new()
            {
                ["kind"] = kind, ["session_id"] = id, ["started_at"] = Iso(now.AddHours(-hoursAgo)), ["ended_at"] = Iso(now.AddHours(-hoursAgo).AddSeconds(seconds)),
                ["media_item_id"] = "item-" + id, ["media_type"] = series.Length > 0 ? "episode" : "movie", ["title"] = title, ["series_title"] = series,
                ["season_number"] = season, ["episode_number"] = episode, ["user_id"] = "7", ["user_name"] = user, ["profile_id"] = "p1", ["profile_name"] = profile,
                ["client_name"] = client, ["device_platform"] = "synthetic", ["device_model"] = device, ["play_method"] = method, ["adaptation_reasons"] = new JsonArray(),
                ["end_reason"] = end, ["played_ms"] = played, ["stall_total_ms"] = stalled, ["stall_count"] = 2, ["failure_classification"] = failure,
            };
            var problems = !full ? new JsonArray() : new JsonArray(
                Problem("heavy_buffering", "problem-1", 1, 460, "Good News About Hell", "Severance", 1, 2, "alex", "Kids", "Silo Android", "Pixel 9", "direct", "stopped", 410_000, 52_000, null),
                Problem("failed_start", "problem-2", 3, 0, "A Synthetic Film With A Title Long Enough To Be Cut Short In Its Column", "", null, null, "morgan", "morgan", "Silo Web", "", "transcode", "stopped", 0, 0, "decode_error"),
                Problem("failed_start", "problem-3", 5, 0, "Dune", "", null, null, "sam", "Movie Night", "Silo Apple TV", "Apple TV 4K", "remux", "aborted", 0, 0, null),
                Problem("failed_start", "problem-4", 26, 0, "Arrival", "", null, null, "sam", "sam", "", "Unknown", "", "stopped", 0, 0, null),
                Problem("ended_before_picture", "problem-5", 49, 9, "Pilot", "Pilot", null, null, "alex", "alex", "Silo Web", "Chrome", "direct", "stopped", 0, 0, null));

            if (full && groupBy == "platform" && query.Contains("range=7d", StringComparison.Ordinal))
            {
                var neighbor = query.Contains("device_platform=tvos", StringComparison.Ordinal) ? 2 : 1;
                problems = new JsonArray(problems[0]!.DeepClone(), problems[neighbor]!.DeepClone());
            }

            JsonObject Refusal(string reason, string kind, long count, double hoursAgo, string title, string user, string profile, string client, string device) => new()
            {
                ["reason"] = reason, ["kind"] = kind, ["count"] = count, ["last_at"] = Iso(now.AddHours(-hoursAgo)), ["media_item_id"] = "item-" + reason,
                ["media_type"] = "movie", ["title"] = title, ["user_id"] = "7", ["user_name"] = user, ["profile_id"] = "p1", ["profile_name"] = profile,
                ["client_name"] = client, ["device_platform"] = "synthetic", ["device_model"] = device,
            };
            var refusals = !full ? new JsonArray() : new JsonArray(
                Refusal("internal_error", "fault", 5, 2, "Dune", "alex", "Kids", "Silo Apple TV", "Apple TV 4K"),
                Refusal("client_hls_unsupported", "not_supported", 1400, 8, "Arrival", "morgan", "morgan", "Silo Roku", "Ultra"),
                Refusal("stream_limit_reached", "policy", 18, 30, "Heat", "sam", "Movie Night", "Silo Web", ""),
                Refusal("brand_new_code", "not_supported", 2, 54, "", "sam", "sam", "", "Unknown"),
                Refusal("subtitle_artifact_unavailable", "fault", 1, 80, "Severance", "alex", "alex", "Silo Android", "Pixel 9"));

            var reasons = !full ? new JsonArray() : new JsonArray(
                new JsonObject { ["reason"] = "client_hls_unsupported", ["count"] = 12, ["clients"] = new JsonArray("Silo Roku", "Silo Web", "Unknown") },
                new JsonObject { ["reason"] = "brand_new_code", ["count"] = 2, ["clients"] = new JsonArray("Silo Android") });

            return new JsonObject
            {
                ["from"] = Iso(now.AddDays(-30)), ["to"] = Iso(now), ["tz"] = "UTC",
                ["coverage"] = new JsonObject
                {
                    ["sessions"] = sessions, ["reporting_sessions"] = reporting, ["pictured_sessions"] = reporting == 0 ? 0 : 1060,
                    ["unreported_sessions"] = sessions == 0 ? 0 : reporting == 0 ? sessions : 138, ["unverified_web_sessions"] = Count(3),
                    ["reports_since"] = reporting == 0 ? null : Iso(now.AddDays(-20)), ["refusals_since"] = Iso(now.AddDays(-90)),
                },
                ["totals"] = new JsonObject
                {
                    ["problems"] = Count(37), ["failed_starts"] = Count(12),
                    ["refused_starts"] = new JsonObject { ["fault"] = Count(5), ["not_supported"] = Count(14), ["policy"] = Count(18) },
                    ["heavy_buffering"] = Count(20), ["ended_before_picture"] = Count(21),
                },
                ["not_supported_reasons"] = reasons, ["group_by"] = groupBy, ["groups"] = groups, ["groups_truncated"] = state.ProblemsTruncated,
                ["problems"] = problems, ["problems_truncated"] = state.ProblemsTruncated, ["refusals"] = refusals, ["refusals_truncated"] = state.ProblemsTruncated,
            }.ToJsonString();
        }
    }
}
