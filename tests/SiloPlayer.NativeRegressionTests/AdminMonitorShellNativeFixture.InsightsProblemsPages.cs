using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;

/// <summary>
/// Insights › Problems on a server with the paged read (official #6431): each list's pages, the kind filters and distributions, the card
/// jumps, answers that arrive late, the remembered view, and a node without the route. Synthetic data only.
/// </summary>
internal static partial class AdminMonitorShellNativeFixture
{
    private static async Task InsightsProblemsPagesAsync(Window window, Server server, NavigationService navigation)
    {
        var data = server.Insights;
        server.SessionCount = 2;
        server.RestartRequired = false;
        var frame = new Frame { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        window.Content = frame;
        navigation.Frame = frame;
        AdminRouteRequest Request(params (string, string)[] query) =>
            new(AdminRoute.Insights, query.ToDictionary(pair => pair.Item1, pair => pair.Item2, StringComparer.Ordinal));
        data.HasProblems = data.HasProblemPages = true;
        data.ProblemsShape = "full";
        frame.Navigate(typeof(AdminShellPage), Request(("tab", "playback")));
        var shell = (AdminShellPage)frame.Content;
        var inner = (Frame)Field(shell, "_frame")!;
        var insights = (AdminInsightsPage)inner.Content;

        T? Find<T>(string id) where T : DependencyObject =>
            Descendants(insights).OfType<T>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id);
        FrameworkElement? Part(string id) => Find<FrameworkElement>("AdminInsightsProblems" + id);
        Button? Pager(string list, string action) => Find<Button>($"AdminInsightsProblemsPage_{list}_{action}");
        string Summary(string list) => Find<TextBlock>($"AdminInsightsProblemsPage_{list}_Summary")?.Text ?? "";
        async Task Wait(Func<bool> condition, int milliseconds = 8000) => await Until(() => { try { return condition(); } catch (Exception) { return false; } }, milliseconds);
        string[] Reads(string needle) { lock (data.Calls) return data.Calls.Where(call => call.Contains(needle, StringComparison.Ordinal)).ToArray(); }
        // After a Refresh earlier in the run, reads carry refresh=true for a few seconds; that flag is not what these checks are about.
        string LastPage() => (Reads("/insights/problems/page?").LastOrDefault() ?? "").Replace("&refresh=true", "", StringComparison.Ordinal);
        bool Has(DependencyObject? root, string text) => root != null && Descendants(root).OfType<TextBlock>().Any(label => label.Text == text);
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
        async Task Press(Func<Button?> find, string what)
        {
            await Wait(() => find() is { IsLoaded: true, IsEnabled: true });
            var button = find();
            Check(button is { IsLoaded: true, IsEnabled: true }, what + " was ready to press");
            if (button != null) Invoke(button);
        }
        async Task Loaded() => await Wait(() => Part("Card_problems") != null && Summary("Problems").Length > 0);
        async Task BackToProblems()
        {
            var previous = insights;
            inner.GoBack();
            await Wait(() => inner.Content is AdminInsightsPage page && !ReferenceEquals(page, previous));
            insights = (AdminInsightsPage)inner.Content;
            await Loaded();
        }
        async Task Choose(string automation, string text)
        {
            await Wait(() => Find<Button>(automation) is { IsLoaded: true });
            var menu = Find<Button>(automation)!;
            var flyout = (MenuFlyout)menu.Flyout;
            flyout.ShowAt(menu);
            await Wait(() => flyout.IsOpen);
            var item = flyout.Items.OfType<MenuFlyoutItem>().FirstOrDefault(candidate => candidate.Text == text);
            Check(item != null, $"the menu offers {text}");
            if (item != null) ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)!).Invoke();
            flyout.Hide();
            await Task.Delay(150);
        }

        try
        {
            await Resize(1440);

            // ── The first page of each list ──────────────────
            var oldReads = Reads("/insights/problems?").Length;
            await Open(Request(("tab", "problems")));
            await Loaded();
            Check(Regex.IsMatch(LastPage(), @"/problems/page\?range=30d&tz=[^&]+&group_by=client&include_total=true&groups_limit=10&problems_limit=10&refusals_limit=10$") &&
                Reads("/insights/problems?").Length == oldReads, $"pages: the first read asks for ten rows of each list: {LastPage()}");
            Check(Summary("Groups") == "Showing 1–10 of 14 items" && Summary("Problems") == "Showing 1–10 of 23 items" && Summary("Refusals") == "Showing 1–10 of 12 items",
                $"pages: each pager says its range: {Summary("Groups")} | {Summary("Problems")} | {Summary("Refusals")}");
            Check(Pager("Problems", "Previous") is { IsEnabled: false } && Pager("Problems", "First") is { IsEnabled: false } && Pager("Problems", "Next") is { IsEnabled: true } &&
                Pager("Problems", "Last") == null && Has(Part("Pager_Problems"), "Page 1"), "pages: the first page offers Next alone, with no page numbers and no last page");
            Check(AutomationProperties.GetName(Pager("Problems", "Next")!) == "Next page" && AutomationProperties.GetName(Pager("Problems", "Previous")!) == "Previous page" &&
                AutomationProperties.GetName(Pager("Problems", "First")!) == "First page" && Pager("Problems", "Next")!.IsTabStop, "pages: the buttons are named and reachable by keyboard");
            Check(Part("Chart_Problems") is { } chart && AutomationProperties.GetName(chart) == "Recent problems" && Part("Chart_Refusals") != null, "pages: each list has its distribution");
            var cells = Descendants(Part("Chart_Problems")!).OfType<ContentControl>().Where(cell => cell is not Button && AutomationProperties.GetName(cell).Contains(':')).ToArray();
            Check(cells.Length == 30 && cells.All(cell => cell.IsTabStop), $"pages: the distribution has a focusable column for each of the thirty days ({cells.Length})");
            cells[^1].Focus(FocusState.Keyboard);
            await Task.Delay(200);
            var chartRoot = Part("Chart_Problems")!;
            Check(Has(chartRoot, "Failed start") && Has(chartRoot, "Ended before picture") && Has(chartRoot, "Total"), "pages: a focused column reads out its counts and their total");
            await CaptureAsync((FrameworkElement)Part("Recent")!, "insights-problems-pages-readout-1440.png");
            Check(Part("Legend_Problems_failed_start") is Button { } legend && AutomationProperties.GetItemStatus(legend) == "" &&
                Part("Legend_Refusals_policy") != null && Has(Part("Recent"), "Sessions  23") && Has(Part("Refused"), "Attempts  12"), "pages: the legend and the total count the whole window, not the list");

            // ── Turning one list leaves the rest alone ───────
            var groupsBefore = Part("Groups")!;
            var cardsBefore = Part("Card_problems")!;
            var groupRow = Find<Button>("AdminInsightsProblemsGroup_Client 01");
            var chartBefore = Part("Chart_Problems")!;
            await Press(() => Pager("Problems", "Next"), "pages: Next");
            await Wait(() => Summary("Problems") == "Showing 11–20 of 23 items");
            Check(Summary("Problems") == "Showing 11–20 of 23 items" && LastPage().Contains("problems_limit=10&problems_cursor=problems%3A10&", StringComparison.Ordinal) &&
                !LastPage().Contains("groups_cursor", StringComparison.Ordinal), $"pages: Next reads that list's cursor only: {LastPage()}");
            Check(ReferenceEquals(Part("Groups"), groupsBefore) && ReferenceEquals(Find<Button>("AdminInsightsProblemsGroup_Client 01"), groupRow) &&
                ReferenceEquals(Part("Card_problems"), cardsBefore), "pages: turning a page keeps the cards and the other lists as they were");
            Check(Has(Part("Pager_Problems"), "Page 2") && FocusedId(insights) == "AdminInsightsProblemsPage_Problems_Next", $"pages: the focus stays on Next ({FocusedId(insights)})");
            await Press(() => Pager("Problems", "Next"), "pages: Next again");
            await Wait(() => Summary("Problems") == "Showing 21–23 of 23 items");
            Check(Pager("Problems", "Next") is { IsEnabled: false } && FocusedId(insights).StartsWith("AdminInsightsProblemsPage_Problems_", StringComparison.Ordinal),
                $"pages: the last page disables Next and the focus stays in the pager ({FocusedId(insights)})");
            var reads = Reads("/problems/page?").Length;
            await Press(() => Pager("Problems", "Previous"), "pages: Previous");
            await Wait(() => Summary("Problems") == "Showing 11–20 of 23 items");
            Check(Summary("Problems") == "Showing 11–20 of 23 items" && Reads("/problems/page?").Length == reads, "pages: Previous returns to the page just read, without another read");
            await Press(() => Pager("Problems", "First"), "pages: First");
            await Wait(() => Summary("Problems") == "Showing 1–10 of 23 items");
            Check(Summary("Problems") == "Showing 1–10 of 23 items", "pages: First returns to page 1");

            // ── Page size ────────────────────────────────────
            var size = Find<ComboBox>("AdminInsightsProblemsPage_Problems_Size")!;
            Check(AutomationProperties.GetName(size) == "Rows" && size.Items.Count == 4, "pages: the rows menu offers four sizes");
            size.SelectedIndex = 1;
            await Wait(() => Summary("Problems") == "Showing 1–23 of 23 items");
            Check(LastPage().Contains("groups_limit=10&problems_limit=25&refusals_limit=10", StringComparison.Ordinal), $"pages: one list's size changes alone: {LastPage()}");

            // ── A filter returns every list to page 1 ────────
            await Press(() => Pager("Groups", "Next"), "pages: the groups' Next");
            await Wait(() => Summary("Groups") == "Showing 11–14 of 14 items");
            await Choose("AdminInsightsFilter_problemsPlayMethod", "Transcode");
            await Wait(() => Summary("Groups") == "Showing 1–10 of 14 items");
            Check(LastPage().Contains("play_method=transcode", StringComparison.Ordinal) && !LastPage().Contains("_cursor=", StringComparison.Ordinal), $"pages: a filter reads page 1: {LastPage()}");
            await Choose("AdminInsightsFilter_problemsPlayMethod", "All methods");
            await Wait(() => !LastPage().Contains("play_method", StringComparison.Ordinal));

            // ── Legend, menu and card jumps ──────────────────
            var filterMenu = Find<Button>("AdminInsightsFilter_problemsPlayMethod");
            await Press(() => (Button?)Part("Legend_Problems_heavy_buffering"), "pages: the heavy buffering legend");
            await Wait(() => shell.CurrentRequest.Get("problem_kind") == "heavy_buffering" && Summary("Problems") == "Showing 1–8 of 8 items");
            Check(LastPage().EndsWith("&problem_kind=heavy_buffering", StringComparison.Ordinal) && Part("Legend_Problems_heavy_buffering") is Button pressed &&
                AutomationProperties.GetItemStatus(pressed) == "pressed" && Has(Part("Recent"), "Sessions  23"), $"pages: the legend filters the list and keeps the window's counts: {Summary("Problems")}");
            Check(filterMenu != null && ReferenceEquals(Find<Button>("AdminInsightsFilter_problemsPlayMethod"), filterMenu), "pages: a kind filter leaves the filter row as it was");
            await Press(() => (Button?)Part("Legend_Problems_heavy_buffering"), "pages: the pressed legend");
            await Wait(() => shell.CurrentRequest.Get("problem_kind") == null);
            Check(shell.CurrentRequest.Get("problem_kind") == null, "pages: a second press clears the filter");
            await Choose("AdminInsightsFilter_problemsRefusalKind", "Policy");
            await Wait(() => Summary("Refusals") == "Showing 1–4 of 4 items");
            Check(shell.CurrentRequest.Get("refusal_kind") == "policy" && LastPage().EndsWith("&refusal_kind=policy", StringComparison.Ordinal), "pages: the kind menu filters Refused starts");
            var scroll = (ScrollViewer)Field(insights, "_scroll")!;
            scroll.ChangeView(null, 0, null, true);
            await Task.Delay(200);
            await Press(() => (Button?)Part("Jump_failed"), "pages: the Failed starts card");
            await Wait(() => shell.CurrentRequest.Get("problem_kind") == "failed_start" && FocusedId(insights) == "AdminInsightsProblemsRecentHeading" && scroll.VerticalOffset > 0);
            Check(shell.CurrentRequest.Get("problem_kind") == "failed_start" && FocusedId(insights) == "AdminInsightsProblemsRecentHeading" && scroll.VerticalOffset > 0,
                $"pages: the card filters, scrolls to its list and focuses the heading ({FocusedId(insights)}, {scroll.VerticalOffset:0})");
            scroll.ChangeView(null, 0, null, true);
            await Task.Delay(200);
            await Press(() => (Button?)Part("RefusedLink_problems_fault"), "pages: the refused starts count");
            await Wait(() => shell.CurrentRequest.Get("refusal_kind") == "fault" && FocusedId(insights) == "AdminInsightsProblemsRefusedHeading");
            Check(shell.CurrentRequest.Get("refusal_kind") == "fault" && FocusedId(insights) == "AdminInsightsProblemsRefusedHeading", "pages: a refused count jumps to Refused starts");

            // ── The remembered view ──────────────────────────
            await Press(() => Find<Button>("AdminInsightsTab_playback"), "pages: the Playback tab");
            await Wait(() => Part("Card_problems") == null);
            reads = Reads("/insights/problems").Length;
            await Open(Request(("tab", "problems")));
            await Loaded();
            await Task.Delay(400);
            Check(shell.CurrentRequest.Get("problem_kind") == "failed_start" && shell.CurrentRequest.Get("refusal_kind") == "fault", $"pages: opening the tab clean brings the filters back: {shell.CurrentRequest.Href}");
            Check(Reads("/insights/problems").Length == reads + 1 && LastPage().Contains("problems_limit=25", StringComparison.Ordinal) &&
                LastPage().Contains("problem_kind=failed_start", StringComparison.Ordinal), $"pages: one read, already filtered and sized ({Reads("/insights/problems").Length - reads})");
            await Open(Request(("tab", "problems"), ("client_name", "Silo Web")));
            await Loaded();
            Check(shell.CurrentRequest.Get("problem_kind") == null && LastPage().Contains("client_name=Silo%20Web", StringComparison.Ordinal), "pages: a link with filters is shown as it is");
            await Open(Request(("tab", "problems")));
            await Loaded();
            Check(shell.CurrentRequest.Get("problem_kind") == "failed_start" && shell.CurrentRequest.Get("client_name") == null, "pages: and leaves the remembered view alone");
            await Press(() => Find<Button>("AdminInsightsReset"), "pages: Reset");
            await Wait(() => shell.CurrentRequest.Href == "/admin/insights?tab=problems" && LastPage().Contains("problems_limit=10", StringComparison.Ordinal));
            Check(shell.CurrentRequest.Href == "/admin/insights?tab=problems" && LastPage().Contains("problems_limit=10", StringComparison.Ordinal) &&
                !LastPage().Contains("_kind=", StringComparison.Ordinal), $"pages: Reset forgets the filters and sizes: {LastPage()}");
            await Wait(() => Summary("Problems") == "Showing 1–10 of 23 items");
            Check(Find<Button>("AdminInsightsReset") is null or { Visibility: Visibility.Collapsed }, "pages: with nothing to clear, Reset goes");

            // ── A page that answers late ─────────────────────
            // A view not read before, so its next page is not already at hand.
            await Choose("AdminInsightsFilter_problemsPlayMethod", "Remux");
            await Wait(() => LastPage().Contains("play_method=remux", StringComparison.Ordinal) && Pager("Problems", "Next") is { IsEnabled: true });
            var held = data.HoldProblemCursor = new TaskCompletionSource();
            await Press(() => Pager("Problems", "Next"), "pages: Next before a filter change");
            await Wait(() => LastPage().Contains("problems_cursor=", StringComparison.Ordinal));
            await Wait(() => Has(Part("Pager_Problems"), "Page 2") && Pager("Problems", "Next") is { } drawn && !PagerEnabled(drawn));
            Check(Has(Part("Pager_Problems"), "Page 2") && Pager("Problems", "Next") is { } waiting && !PagerEnabled(waiting),
                "pages: while the next page loads, the pager takes no press");
            await Choose("AdminInsightsFilter_problemsReason", "Connection too slow");
            await Wait(() => LastPage().Contains("adaptation_reason=bandwidth_limit", StringComparison.Ordinal) && Summary("Problems") == "Showing 1–10 of 23 items");
            held.SetResult();
            data.HoldProblemCursor = null;
            await Task.Delay(500);
            Check(Summary("Problems") == "Showing 1–10 of 23 items" && Part("Session_page-1_failed_start") != null && Part("Session_page-11_heavy_buffering") == null,
                $"pages: the late page does not replace the filtered one ({Summary("Problems")})");
            await Choose("AdminInsightsFilter_problemsReason", "All reasons");
            await Choose("AdminInsightsFilter_problemsPlayMethod", "All methods");
            await Wait(() => Summary("Problems") == "Showing 1–10 of 23 items" && shell.CurrentRequest.Get("play_method") == null);

            // ── A page whose rows are gone ───────────────────
            data.SweptProblemPages = true;
            await Press(() => Find<Button>("AdminInsightsRefresh"), "pages: Refresh");
            await Task.Delay(800);
            await Wait(() => Summary("Problems") == "Showing 1–10 of 23 items");
            await Press(() => Pager("Problems", "Next"), "pages: Next onto a swept page");
            await Wait(() => Has(Part("Pager_Problems"), "Page 1") && Summary("Problems") == "Showing 1–10 of 23 items" && Pager("Problems", "Previous") is { IsEnabled: false }, 10000);
            Check(Summary("Problems") == "Showing 1–10 of 23 items" && Has(Part("Pager_Problems"), "Page 1"), $"pages: an empty page after the first returns to page 1 ({Summary("Problems")})");
            data.SweptProblemPages = false;

            // ── A session, and back from History ─────────────
            await Press(() => Pager("Groups", "Next"), "pages: the groups' second page");
            await Wait(() => Summary("Groups") == "Showing 11–14 of 14 items");
            await Press(() => Pager("Problems", "Next"), "pages: the second page before a session");
            await Wait(() => Summary("Problems") == "Showing 11–20 of 23 items");
            await Press(() => Pager("Problems", "Next"), "pages: the third page before a session");
            await Wait(() => Summary("Problems") == "Showing 21–23 of 23 items");
            var leftScroll = (ScrollViewer)Field(insights, "_scroll")!;
            var session = Find<Button>("AdminInsightsProblemsSession_page-21_ended_before_picture")!;
            session.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.5 });
            await Task.Delay(400);
            var openedOffset = leftScroll.VerticalOffset;
            var leaving = insights;
            // The session opens over the tab; its sheet is in the shell's overlay, not under the Insights page.
            T? Overlay<T>(string id) where T : FrameworkElement => Descendants((Grid)Field(shell, "_root")!).OfType<T>()
                .FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id && element.Visibility == Visibility.Visible);
            Invoke(session);
            await Wait(() => Has(Overlay<Grid>("AdminInsightsProblemSession"), "page-21"));
            Check(shell.CurrentRequest.Route == AdminRoute.Insights && ReferenceEquals(inner.Content, leaving) && Has(Overlay<Grid>("AdminInsightsProblemSession"), "page-21"),
                "pages: a row opens its session over the third page");
            async Task CloseSession()
            {
                // The page's own hidden title sheet has the same close button id, so look inside the session sheet.
                await Press(() => Overlay<Grid>("AdminInsightsProblemSession") is { } open
                    ? Descendants(open).OfType<Button>().FirstOrDefault(button => AutomationProperties.GetAutomationId(button) == "LogsDetailClose") : null, "pages: closing the session");
                await Wait(() => Overlay<Grid>("AdminInsightsProblemSession") == null);
            }
            await CloseSession();
            await Task.Delay(400);
            Check(Overlay<Grid>("AdminInsightsProblemSession") == null && Summary("Problems") == "Showing 21–23 of 23 items" && Summary("Groups") == "Showing 11–14 of 14 items" &&
                Math.Abs(leftScroll.VerticalOffset - openedOffset) <= 2, $"pages: closing it leaves the lists and the scroll where they were ({leftScroll.VerticalOffset:0} of {openedOffset:0})");
            var leftOffset = leftScroll.VerticalOffset;
            shell.Navigate(new AdminRouteRequest(AdminRoute.PlaybackHistory));
            await Wait(() => shell.CurrentRequest.Route == AdminRoute.PlaybackHistory);
            await Task.Delay(400);
            var kept = typeof(AdminInsightsPage).GetField("ProblemsReturns", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            object?[] found = [leaving.Location, null];
            var stored = (bool)kept.GetType().GetMethod("TryGetValue")!.Invoke(kept, found)!;
            Program.Log($"TRACE problems kept: {stored}, offset {(stored ? found[1]!.GetType().GetProperty("Offset")!.GetValue(found[1]) : null)}");
            inner.GoBack();
            await Wait(() => inner.Content is AdminInsightsPage page && !ReferenceEquals(page, leaving));
            insights = (AdminInsightsPage)inner.Content;
            await Loaded();
            var returned = (ScrollViewer)Field(insights, "_scroll")!;
            await Wait(() => Math.Abs(returned.VerticalOffset - leftOffset) <= 2, 4000);
            Program.Log($"TRACE problems return: offset {returned.VerticalOffset:0} of {leftOffset:0}, scrollable {returned.ScrollableHeight:0}");
            Check(leftOffset > 0 && Summary("Problems") == "Showing 21–23 of 23 items" && Summary("Groups") == "Showing 11–14 of 14 items" &&
                Summary("Refusals") == "Showing 1–10 of 12 items", $"pages: Back from History returns to each list's page: {Summary("Groups")} | {Summary("Problems")} | {Summary("Refusals")}");
            Check(Math.Abs(returned.VerticalOffset - leftOffset) <= 2, $"pages: and to the scroll position ({returned.VerticalOffset:0} of {leftOffset:0})");
            await CaptureAsync(frame, "insights-problems-pages-returned-page3-1440.png");
            await Press(() => Pager("Problems", "Previous"), "pages: Previous after returning");
            await Wait(() => Summary("Problems") == "Showing 11–20 of 23 items");
            Check(Summary("Problems") == "Showing 11–20 of 23 items", "pages: the returned-to list still knows the page before");

            // Leave an offset beyond the normal report height so Back has to wait for layout.
            await Wait(() => FocusedId(insights) == "AdminInsightsProblemsPage_Problems_Previous");
            ((FrameworkElement)Field(insights, "_body")!).MinHeight = 10000;
            returned.UpdateLayout();
            returned.ChangeView(null, 8000, null, true);
            await Wait(() => returned.VerticalOffset > 7000);
            Check(returned.VerticalOffset > 7000, "pages: the departing visit has an offset beyond the normal report");
            await Open(Request(("tab", "problems")));
            await Loaded();
            Check(Summary("Problems") == "Showing 1–10 of 23 items" && Summary("Groups") == "Showing 1–10 of 14 items" &&
                ((ScrollViewer)Field(insights, "_scroll")!).VerticalOffset == 0, "pages: a new visit starts on page 1 at the top");

            // A second visit changes both the kind and the size, not the first visit's unfiltered page 2.
            Find<ComboBox>("AdminInsightsProblemsPage_Problems_Size")!.SelectedIndex = 1;
            await Wait(() => Summary("Problems") == "Showing 1–23 of 23 items");
            await Press(() => (Button?)Part("Legend_Problems_failed_start"), "pages: another visit's kind");
            await Wait(() => Summary("Problems") == "Showing 1–8 of 8 items");
            Check(LastPage().Contains("problems_limit=25", StringComparison.Ordinal) && shell.CurrentRequest.Get("problem_kind") == "failed_start",
                "pages: the second visit changed its preferences");
            await BackToProblems();
            Check(shell.CurrentRequest.Href == "/admin/insights?tab=problems" && Summary("Problems") == "Showing 11–20 of 23 items" &&
                LastPage().Contains("problems_limit=10&problems_cursor=problems%3A10", StringComparison.Ordinal),
                $"pages: Back keeps the clean entry's filters, size and cursor: {LastPage()}");
            var switchedScroll = (ScrollViewer)Field(insights, "_scroll")!;
            await Task.Delay(100);
            await Press(() => Find<Button>("AdminInsightsTab_playback"), "pages: switch while waiting for layout");
            await Wait(() => shell.CurrentRequest.Get("tab") == "playback");
            ((FrameworkElement)Field(insights, "_body")!).MinHeight = 10000;
            switchedScroll.UpdateLayout();
            await Task.Delay(600);
            Check(shell.CurrentRequest.Get("tab") == "playback" && switchedScroll.VerticalOffset == 0,
                $"pages: a pending Problems restore cannot move Playback ({switchedScroll.VerticalOffset:0})");
            await Open(Request(("tab", "problems")));
            await Loaded();
            Check(shell.CurrentRequest.Get("problem_kind") == "failed_start" && LastPage().Contains("problems_limit=25", StringComparison.Ordinal),
                "pages: returning to history did not overwrite the newer defaults");
            await Press(() => Find<Button>("AdminInsightsReset"), "pages: Reset the second visit's preferences");
            await Wait(() => Summary("Problems") == "Showing 1–10 of 23 items");

            // Leave the bottom of a report slightly taller than the one Back will draw.
            var tallScroll = (ScrollViewer)Field(insights, "_scroll")!;
            var tallBody = (FrameworkElement)Field(insights, "_body")!;
            tallScroll.UpdateLayout();
            tallBody.MinHeight = tallBody.ActualHeight + 160;
            tallScroll.UpdateLayout();
            tallScroll.ChangeView(null, tallScroll.ScrollableHeight, null, true);
            await Wait(() => Math.Abs(tallScroll.VerticalOffset - tallScroll.ScrollableHeight) <= 2);
            var bottom = tallScroll.VerticalOffset;
            await Open(Request(("tab", "problems")));
            await Loaded();
            Find<ComboBox>("AdminInsightsProblemsPage_Problems_Size")!.SelectedIndex = 1;
            await Wait(() => Summary("Problems") == "Showing 1–23 of 23 items");
            await Press(() => (Button?)Part("Legend_Problems_failed_start"), "pages: save a newer kind");
            await Wait(() => Summary("Problems") == "Showing 1–8 of 8 items");
            await BackToProblems();
            var shorter = (ScrollViewer)Field(insights, "_scroll")!;
            await Wait(() => shorter.VerticalOffset > 0 && Math.Abs(shorter.VerticalOffset - shorter.ScrollableHeight) <= 2);
            Check(bottom > shorter.ScrollableHeight && shorter.VerticalOffset > 0 && Math.Abs(shorter.VerticalOffset - shorter.ScrollableHeight) <= 2,
                $"pages: Back clamps to the shorter report's bottom ({shorter.VerticalOffset:0} of {shorter.ScrollableHeight:0}, left at {bottom:0})");

            // Editing the old visit changes just that preference, not the other lists on screen or in storage.
            Find<ComboBox>("AdminInsightsProblemsPage_Groups_Size")!.SelectedIndex = 2;
            await Wait(() => Summary("Groups") == "Showing 1–14 of 14 items");
            Check(Summary("Problems") == "Showing 1–10 of 23 items" && LastPage().Contains("groups_limit=50&problems_limit=10", StringComparison.Ordinal),
                $"pages: changing Groups after Back keeps the displayed Problems size: {LastPage()}");
            await Open(Request(("tab", "problems")));
            await Loaded();
            Check(shell.CurrentRequest.Get("problem_kind") == "failed_start" && LastPage().Contains("groups_limit=50&problems_limit=25", StringComparison.Ordinal),
                $"pages: changing Groups after Back preserves the newer kind and Problems size: {LastPage()}");
            await BackToProblems();
            await Press(() => (Button?)Part("Legend_Refusals_policy"), "pages: change a kind after Back");
            await Wait(() => Summary("Refusals") == "Showing 1–4 of 4 items");
            Check(Summary("Problems") == "Showing 1–10 of 23 items", "pages: a filter edit keeps the returned visit's sizes");
            await Open(Request(("tab", "problems")));
            await Loaded();
            Check(shell.CurrentRequest.Get("refusal_kind") == "policy" && LastPage().Contains("groups_limit=50&problems_limit=25", StringComparison.Ordinal),
                $"pages: a filter edit after Back preserves the newer sizes: {LastPage()}");
            await Press(() => Find<Button>("AdminInsightsReset"), "pages: Reset after editing history");
            await Wait(() => Summary("Problems") == "Showing 1–10 of 23 items");

            // ── A card superseded by Reset ───────────────────
            // Start in another range so the default read Reset requests is not cached.
            await Open(Request(("tab", "problems"), ("range", "7d")));
            await Loaded();
            var superseded = data.HoldProblemKind = new TaskCompletionSource();
            await Press(() => (Button?)Part("Jump_failed"), "pages: the card before Reset");
            await Wait(() => LastPage().Contains("problems_limit=10", StringComparison.Ordinal) && LastPage().Contains("problem_kind=failed_start", StringComparison.Ordinal));
            Check(Pager("Problems", "Next") is { } disabled && !PagerEnabled(disabled), "pages: the card request is pending");
            reads = Reads("/problems/page?").Length;
            await Press(() => Find<Button>("AdminInsightsReset"), "pages: Reset while the card read waits");
            await Wait(() => shell.CurrentRequest.Get("problem_kind") == null && Pager("Problems", "Next") is { } ready && PagerEnabled(ready));
            Check(Reads("/problems/page?").Length > reads && LastPage().Contains("range=30d", StringComparison.Ordinal) &&
                !LastPage().Contains("problem_kind=", StringComparison.Ordinal), "pages: Reset replaced the held request with the unfiltered report");
            superseded.SetResult();
            data.HoldProblemKind = null;
            await Press(() => (Button?)Part("Legend_Problems_failed_start"), "pages: manually select the superseded kind");
            await Wait(() => Summary("Problems") == "Showing 1–8 of 8 items");
            await Task.Delay(200);
            Check(Summary("Problems") == "Showing 1–8 of 8 items" && FocusedId(insights) == "AdminInsightsProblemsLegend_Problems_failed_start",
                $"pages: a superseded card leaves focus on the legend ({FocusedId(insights)})");
            await Press(() => Find<Button>("AdminInsightsReset"), "pages: Reset after the legend");
            await Wait(() => Summary("Problems") == "Showing 1–10 of 23 items");

            // ── A card whose rows are cached and stale ───────
            await Press(() => (Button?)Part("Jump_failed"), "pages: the Failed starts card once");
            await Wait(() => FocusedId(insights) == "AdminInsightsProblemsRecentHeading");
            await Choose("AdminInsightsFilter_problemsProblemKind", "All types");
            await Wait(() => shell.CurrentRequest.Get("problem_kind") == null);
            await Task.Delay(AdminInsightsIntervals.TabStale + TimeSpan.FromSeconds(1));
            var jumpScroll = (ScrollViewer)Field(insights, "_scroll")!;
            jumpScroll.ChangeView(null, 0, null, true);
            await Task.Delay(300);
            var reread = data.HoldProblemKind = new TaskCompletionSource();
            // A press focuses the card first; an invoked one would leave the focus on the menu below, which scrolls when rebuilt.
            ((Button)Part("Jump_failed")!).Focus(FocusState.Pointer);
            await Task.Delay(150);
            await Press(() => (Button?)Part("Jump_failed"), "pages: the card over stale rows");
            await Wait(() => shell.CurrentRequest.Get("problem_kind") == "failed_start" && Summary("Problems") == "Showing 1–8 of 8 items");
            await Task.Delay(800);
            Check(Pager("Problems", "Next") is not { } early || !PagerEnabled(early), "pages: the cached rows are being read again");
            Check(jumpScroll.VerticalOffset == 0 && FocusedId(insights) != "AdminInsightsProblemsRecentHeading",
                $"pages: the card waits for that read before moving ({jumpScroll.VerticalOffset:0}, {FocusedId(insights)})");
            reread.SetResult();
            data.HoldProblemKind = null;
            await Wait(() => FocusedId(insights) == "AdminInsightsProblemsRecentHeading" && jumpScroll.VerticalOffset > 0);
            Check(FocusedId(insights) == "AdminInsightsProblemsRecentHeading" && jumpScroll.VerticalOffset > 0,
                $"pages: and then scrolls to its list ({jumpScroll.VerticalOffset:0}, {FocusedId(insights)})");
            await Press(() => Find<Button>("AdminInsightsReset"), "pages: Reset after the card");
            await Wait(() => shell.CurrentRequest.Href == "/admin/insights?tab=problems");

            // ── The pager follows its width ──────────────────
            bool Stacked(out string seen)
            {
                var pager = Part("Pager_Problems")!;
                var next = Pager("Problems", "Next")!;
                var previous = Pager("Problems", "First")!;
                var summary = Find<TextBlock>("AdminInsightsProblemsPage_Problems_Summary")!;
                var rows = Descendants(pager).OfType<TextBlock>().FirstOrDefault(text => text.Text == "Rows" && text.FontSize > 0);
                var shownRows = rows is { Visibility: Visibility.Visible };
                var start = previous.TransformToVisual(pager).TransformPoint(default);
                var top = start.Y - summary.TransformToVisual(pager).TransformPoint(default).Y;
                seen = $"width {pager.ActualWidth:0}, buttons at {start.X:0} and {top:0} under the summary, Rows label {(shownRows ? "shown" : "hidden")}";
                return start.X < 2 && top > 20 && !shownRows && next.ActualWidth > 0;
            }
            await Open(Request(("tab", "problems")));
            await Loaded();
            Check(!Stacked(out var wide), "pages: a wide pager is one row with its Rows label: " + wide);
            await Resize(560);
            await Task.Delay(300);
            Check(Stacked(out var narrow) && AutomationProperties.GetName(Find<ComboBox>("AdminInsightsProblemsPage_Problems_Size")!) == "Rows",
                "pages: narrowed, the same pager stacks from the start edge and hides the label: " + narrow);
            await Resize(1440);
            await Task.Delay(300);
            Check(!Stacked(out var again), "pages: widened again it is one row: " + again);

            // ── Widths and text sizes ────────────────────────
            var settings = SiloPlayer.App.Services.GetRequiredService<SettingsService>();
            var accessibility = SiloPlayer.App.Services.GetRequiredService<AccessibilityService>();
            foreach (var scale in new[] { "default", "x-large" })
            {
                var preferences = settings.Load(); preferences.UiTextScale = scale; settings.Save(preferences);
                foreach (var width in new[] { 1440, 1024, 560 })
                {
                    await Resize(width);
                    await Open(Request(("tab", "problems")));
                    await Loaded();
                    accessibility.ApplySaved(insights);
                    await Task.Delay(600);
                    var body = (FrameworkElement)Field(insights, "_body")!;
                    foreach (var id in new[] { "Card_problems", "Card_unsupported", "Groups", "Recent", "Refused", "Chart_Problems", "Legend_Problems_ended_before_picture", "Pager_Problems" })
                    {
                        var part = Part(id)!;
                        var left = part.TransformToVisual(body).TransformPoint(default).X;
                        Check(left >= -0.5 && left + part.ActualWidth <= body.ActualWidth + 0.5 && part.ActualWidth > 20, $"pages {width} {scale}: {id} stays inside the page ({left:0}+{part.ActualWidth:0} of {body.ActualWidth:0})");
                    }
                    if (scale == "x-large")
                        Check(Find<TextBlock>("AdminInsightsProblemsPage_Problems_Summary")!.FontSize > 14.9, $"pages {width}: the pager takes the largest text");
                    if (width == 560)
                    {
                        Check(Stacked(out var seen), $"pages {width} {scale}: the pager is stacked: {seen}");
                        Part("Pager_Problems")!.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.5 });
                        await Task.Delay(400);
                        await CaptureAsync(Part("Recent")!, $"insights-problems-pages-pager-{scale}-560.png");
                    }
                    var view = (ScrollViewer)Field(insights, "_scroll")!;
                    var step = Math.Max(200, view.ViewportHeight - 120);
                    var shot = 0;
                    for (var offset = 0d; shot < 16; offset += step)
                    {
                        view.ChangeView(null, Math.Min(offset, view.ScrollableHeight), null, true);
                        await Task.Delay(250);
                        await CaptureAsync(frame, $"insights-problems-pages-{scale}-{width}-{shot++}.png");
                        if (offset >= view.ScrollableHeight) break;
                    }
                    view.ChangeView(null, 0, null, true);
                }
                if (scale == "x-large")
                {
                    await Press(() => Find<Button>("AdminInsightsProblemsSession_page-1_failed_start"), "pages: opening a session at x-large");
                    await Wait(() => Has(Overlay<Grid>("AdminInsightsProblemSession"), "page-1"));
                    var problemSheet = Overlay<Grid>("AdminInsightsProblemSession")!;
                    var historySheet = (Grid)Field(new AdminPlaybackHistoryPage(), "_detailSheet")!;
                    accessibility.ApplySaved(historySheet);
                    foreach (var (field, baseline) in new[] { ("_title", 16), ("_description", 14) })
                    {
                        var actual = ((TextBlock)Field(problemSheet, field)!).FontSize;
                        var expected = ((TextBlock)Field(historySheet, field)!).FontSize;
                        Check(actual > baseline && Math.Abs(actual - expected) < 0.01,
                            $"pages: x-large session {field} matches Playback History ({actual} vs {expected})");
                    }
                    await CloseSession();
                }
            }
            { var preferences = settings.Load(); preferences.UiTextScale = "default"; settings.Save(preferences); }
            await Resize(1440);

            // ── A node without the route ─────────────────────
            data.ProblemPageMissing = true;
            await Open(Request(("tab", "problems"), ("problem_kind", "failed_start")));
            await Wait(() => Part("Card_problems") != null && Part("Unsupported") != null);
            Check(Reads("/insights/problems?").Length >= 1 && Part("Unsupported") is TextBlock && Part("Pager_Problems") == null && Part("Chart_Problems") == null && Part("Jump_failed") == null,
                "pages: a node without the route falls back to the old read, without the new controls, and says the filter cannot be applied");
            await CaptureAsync(frame, "insights-problems-pages-fallback-1440.png");
            data.ProblemPageMissing = false;
        }
        finally
        {
            data.HoldProblemCursor?.TrySetResult();
            data.HoldProblemCursor = null;
            data.HoldProblemKind?.TrySetResult();
            data.HoldProblemKind = null;
            data.HasProblems = data.HasProblemPages = data.SweptProblemPages = data.ProblemPageMissing = false;
            frame.Navigate(typeof(Page));
            navigation.Frame = null;
            server.RestartRequired = true;
            server.SessionCount = 3;
        }
    }

    private static string FocusedId(FrameworkElement root) =>
        Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root.XamlRoot) is DependencyObject focused ? AutomationProperties.GetAutomationId(focused) : "";

    /// <summary>Whether the control and everything above it take input.</summary>
    private static bool PagerEnabled(DependencyObject node)
    {
        for (var current = node; current != null; current = VisualTreeHelper.GetParent(current))
            if (current is Control { IsEnabled: false }) return false;
        return true;
    }

    /// <summary>The paged read over twenty-three sessions, twelve refusals and fourteen groups, cut where the query says.</summary>
    private static class InsightsProblemPagesData
    {
        private static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        public static string Page(DateTimeOffset now, string query, InsightsTabsState state)
        {
            string? Value(string name) => Regex.Match(query, "[?&]" + name + "=([^&]*)") is { Success: true } match ? Uri.UnescapeDataString(match.Groups[1].Value) : null;
            // One report cutoff for the section, as continuation cursors give: a later page does not move the window.
            now = state.ProblemCutoff ??= now;
            var body = JsonNode.Parse(InsightsProblemsData.Problems(now, query, state))!.AsObject();
            foreach (var key in new[] { "groups_truncated", "problems_truncated", "refusals_truncated" }) body.Remove(key);
            var groupSample = body["groups"]!.AsArray().First()!;
            var problemSample = body["problems"]!.AsArray().First()!;
            var refusalSample = body["refusals"]!.AsArray().First()!;
            JsonNode Copy(JsonNode sample, params (string Key, JsonNode Value)[] changes)
            {
                var copy = (JsonObject)sample.DeepClone();
                foreach (var (key, value) in changes) copy[key] = value;
                return copy;
            }
            var groups = Enumerable.Range(1, 14).Select(index => Copy(groupSample, ("key", $"Client {index:00}"), ("sessions", 200 - index))).ToList();
            string[] kinds = ["failed_start", "heavy_buffering", "ended_before_picture"];
            var problems = Enumerable.Range(1, 23).Select(index => Copy(problemSample, ("kind", kinds[(index - 1) % 3]), ("session_id", "page-" + index),
                ("title", $"Synthetic session {index}"), ("series_title", ""), ("started_at", Iso(now.AddHours(-1 - (index - 1) * 29))), ("ended_at", Iso(now.AddHours(-1 - (index - 1) * 29).AddSeconds(kinds[(index - 1) % 3] == "ended_before_picture" ? 9 : 460))), ("client_version", "1.3.0"), ("client_build", "31"))).ToList();
            string[] refusalKinds = ["fault", "not_supported", "policy"];
            var refusals = Enumerable.Range(1, 12).Select(index => Copy(refusalSample, ("kind", refusalKinds[(index - 1) % 3]), ("title", $"Synthetic refusal {index}"),
                ("count", 1), ("last_at", Iso(now.AddHours(-1 - (index - 1) * 53))), ("client_version", "2.0"))).ToList();
            // The cards and the distributions count the same rows the lists page through, kind filters aside.
            long Sessions(string name) => problems.Count(row => row["kind"]!.GetValue<string>() == name);
            long Attempts(string name) => refusals.Count(row => row["kind"]!.GetValue<string>() == name);
            body["totals"] = new JsonObject
            {
                ["problems"] = Sessions("failed_start") + Sessions("heavy_buffering"), ["failed_starts"] = Sessions("failed_start"),
                ["refused_starts"] = new JsonObject { ["fault"] = Attempts("fault"), ["not_supported"] = Attempts("not_supported"), ["policy"] = Attempts("policy") },
                ["heavy_buffering"] = Sessions("heavy_buffering"), ["ended_before_picture"] = Sessions("ended_before_picture"),
            };
            body["not_supported_reasons"] = new JsonArray(new JsonObject
            {
                ["reason"] = "client_hls_unsupported", ["count"] = Attempts("not_supported"), ["clients"] = new JsonArray("Silo Roku", "Silo Web"),
            });
            string Day(JsonNode row, string field) => row[field]!.GetValue<string>()[..10];
            var startedOn = problems.Select(row => (Day: Day(row, "started_at"), Kind: row["kind"]!.GetValue<string>())).ToArray();
            var refusedOn = refusals.Select(row => (Day: Day(row, "last_at"), Kind: row["kind"]!.GetValue<string>())).ToArray();
            var kind = Value("problem_kind");
            if (kind == "problems") problems = problems.Where(row => row["kind"]!.GetValue<string>() != "ended_before_picture").ToList();
            else if (kind != null) problems = problems.Where(row => row["kind"]!.GetValue<string>() == kind).ToList();
            if (Value("refusal_kind") is { } refused) refusals = refusals.Where(row => row["kind"]!.GetValue<string>() == refused).ToList();

            void List(string name, List<JsonNode> rows)
            {
                var limit = int.Parse(Value(name + "_limit")!, CultureInfo.InvariantCulture);
                var offset = Value(name + "_cursor") is { } cursor ? int.Parse(cursor[(cursor.IndexOf(':') + 1)..], CultureInfo.InvariantCulture) : 0;
                var shown = name == "problems" && offset > 0 && state.SweptProblemPages ? [] : rows.Skip(offset).Take(limit).ToArray();
                var info = new JsonObject { ["has_more"] = offset + limit < rows.Count };
                if (offset + limit < rows.Count) info["next_cursor"] = name + ":" + (offset + limit);
                body[name] = new JsonArray(shown.Select(row => row.DeepClone()).ToArray());
                body[name + "_page"] = info;
                body[name + "_total"] = rows.Count;
                body[name + "_before"] = offset;
            }
            List("groups", groups);
            List("problems", problems);
            List("refusals", refusals);
            body["as_of"] = Iso(now);
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            body["tz"] = "UTC";
            // Thirty whole days, the last one today.
            body["from"] = Iso(new DateTimeOffset(today.AddDays(-29).ToDateTime(default), TimeSpan.Zero));
            body["to"] = Iso(now);
            body["timeline"] = new JsonArray(Enumerable.Range(0, 30).Select(back =>
            {
                var date = today.AddDays(-back).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return (JsonNode)new JsonObject
                {
                    ["date"] = date,
                    ["failed_starts"] = startedOn.Count(row => row == (date, "failed_start")),
                    ["heavy_buffering"] = startedOn.Count(row => row == (date, "heavy_buffering")),
                    ["ended_before_picture"] = startedOn.Count(row => row == (date, "ended_before_picture")),
                    ["fault"] = refusedOn.Count(row => row == (date, "fault")), ["not_supported"] = refusedOn.Count(row => row == (date, "not_supported")),
                    ["policy"] = refusedOn.Count(row => row == (date, "policy")),
                };
            }).Reverse().ToArray());
            return body.ToJsonString();
        }
    }
}
